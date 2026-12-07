#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using NUnit.Framework;

namespace KimodoBridge.Editor.Tests
{
    public sealed class KimodoRetargetMuscleClipTests
    {
        private static readonly int[] ExpectedMuscleIndices =
        {
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
            21, 22, 23, 24, 25, 26, 27, 28,
            29, 30, 31, 32, 33, 34, 35, 36,
            37, 38, 39, 40, 41, 42, 43, 44, 45,
            46, 47, 48, 49, 50, 51, 52, 53, 54
        };

        [Test]
        public void ApplyMuscleClipSettings_BakesRootOrientationIntoPose()
        {
            var clip = new AnimationClip();
            try
            {
                KimodoEditorClipUtility.ApplyMuscleClipSettings(clip);

                AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
                Assert.That(settings.loopBlendPositionXZ, Is.True);
                Assert.That(settings.keepOriginalPositionXZ, Is.False);
                Assert.That(settings.loopBlendOrientation, Is.True);
                Assert.That(settings.keepOriginalOrientation, Is.True);
                Assert.That(settings.keepOriginalPositionY, Is.True);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void ApplyRootOrientationBakeSetting_EnablesInspectorBakeToggleBeforeHumanoidImport()
        {
            var clip = new AnimationClip();
            try
            {
                // A newly authored clip is not necessarily marked humanMotion
                // yet, but generated output must still carry the bake default.
                KimodoEditorClipUtility.ApplyRootOrientationBakeSetting(clip);

                AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
                Assert.That(settings.loopBlendOrientation, Is.True);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void ApplyMuscleClipSettings_PreservesRootQuaternionTransportForHumanoidPose()
        {
            var clip = new AnimationClip { frameRate = 30f };
            try
            {
                MuscleSample sample = CreateRootRotationSample(Quaternion.Euler(0f, 35f, 0f));
                Assert.That(
                    KimodoRetargetCoreUtility.WriteMuscleSampleToMuscleClip(
                        new[] { sample }, clip, out string error),
                    Is.True,
                    error);

                KimodoEditorClipUtility.ApplyMuscleClipSettings(clip);
                AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
                Assert.That(settings.loopBlendOrientation, Is.True);
                Assert.That(settings.keepOriginalOrientation, Is.True);
                Assert.That(settings.keepOriginalPositionXZ, Is.False,
                    "Planar translation remains extracted independently of orientation baking.");
                Assert.That(HasAnimatorCurve(clip, "RootQ.y"), Is.True,
                    "RootQ carries the Humanoid body orientation used when the clip is evaluated.");
                Assert.That(HasAnimatorCurve(clip, "RootT.x"), Is.True,
                    "Root translation remains available for locomotion.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void ApplyMuscleClipSettings_KeepsAnimatorRootStillAndAppliesHeadingToHumanoidPose()
        {
            Assert.That(KimodoRuntimeAvatarSkeletonBuilder.TryLoadAvatarByModelName(
                KimodoMotionModelProfiles.DefaultModelName, out Avatar avatar, out string avatarError),
                Is.True, avatarError);

            var clip = new AnimationClip { frameRate = 30f };
            RetargetSkeleton skeleton = null;
            KimodoRetargetClipSamplingUtility.ClipSamplingContext context = null;
            AnimationClip comparisonClip = null;
            RetargetSkeleton comparisonSkeleton = null;
            KimodoRetargetClipSamplingUtility.ClipSamplingContext comparisonContext = null;
            try
            {
                Quaternion heading = Quaternion.Euler(0f, 35f, 0f);
                var samples = new[]
                {
                    CreateRootRotationSample(heading),
                    CreateRootRotationSample(heading)
                };
                Assert.That(
                    KimodoRetargetCoreUtility.WriteMuscleSampleToMuscleClip(samples, clip, out string error),
                    Is.True,
                    error);
                KimodoEditorClipUtility.ApplyMuscleClipSettings(clip);

                Assert.That(KimodoRetargetAvatarUtility.TryBuildRetargetSkeleton(
                    avatar, "BakeRootOrientationPlaybackTest", out skeleton, out error), Is.True, error);
                Transform root = skeleton.root.transform;
                Transform hips = skeleton.animator.GetBoneTransform(HumanBodyBones.Hips);
                Assert.That(hips, Is.Not.Null);
                Quaternion rootBefore = root.localRotation;
                Quaternion hipsBefore = hips.rotation;

                Assert.That(KimodoRetargetClipSamplingUtility.TryBuildClipSamplingContext(
                    clip,
                    skeleton,
                    "BakeRootOrientationPlaybackTest",
                    KimodoRetargetClipSamplingUtility.ClipSamplingMode.Humanoid,
                    out context,
                    out error,
                    applyMotionXToDelta: true), Is.True, error);
                Assert.That(KimodoRetargetClipSamplingUtility.TryEvaluateClipSamplingContext(
                    context, 1f / 30f, out error), Is.True, error);

                Assert.That(Quaternion.Angle(rootBefore, root.localRotation), Is.LessThan(1f),
                    "Baked orientation must not rotate the Animator root.");
                Assert.That(Quaternion.Angle(hipsBefore, hips.rotation), Is.GreaterThan(20f),
                    "The Humanoid body pose must retain the generated heading.");

                comparisonClip = new AnimationClip { frameRate = 30f };
                Assert.That(KimodoRetargetCoreUtility.WriteMuscleSampleToMuscleClip(
                    samples, comparisonClip, out error), Is.True, error);
                AnimationClipSettings comparisonSettings = AnimationUtility.GetAnimationClipSettings(comparisonClip);
                // AnimationClipInspector's Rotation > Bake Into Pose toggle is
                // loopBlendOrientation. keepOriginalOrientation only selects
                // the separate Based Upon option and must not be used as the
                // non-baked comparison switch.
                comparisonSettings.loopBlendOrientation = false;
                AnimationUtility.SetAnimationClipSettings(comparisonClip, comparisonSettings);
                Assert.That(KimodoRetargetAvatarUtility.TryBuildRetargetSkeleton(
                    avatar, "RootOrientationComparison", out comparisonSkeleton, out error), Is.True, error);
                Transform comparisonRoot = comparisonSkeleton.root.transform;
                Quaternion comparisonRootBefore = comparisonRoot.localRotation;
                Assert.That(KimodoRetargetClipSamplingUtility.TryBuildClipSamplingContext(
                    comparisonClip,
                    comparisonSkeleton,
                    "RootOrientationComparison",
                    KimodoRetargetClipSamplingUtility.ClipSamplingMode.Humanoid,
                    out comparisonContext,
                    out error,
                    applyMotionXToDelta: true), Is.True, error);
                Assert.That(KimodoRetargetClipSamplingUtility.TryEvaluateClipSamplingContext(
                    comparisonContext, 1f / 30f, out error), Is.True, error);
                Assert.That(Quaternion.Angle(comparisonRootBefore, comparisonRoot.localRotation), Is.GreaterThan(20f),
                    "Without Bake Into Pose, the Humanoid evaluator extracts heading onto the Animator root.");
            }
            finally
            {
                context?.Dispose();
                skeleton?.Dispose();
                comparisonContext?.Dispose();
                comparisonSkeleton?.Dispose();
                if (comparisonClip != null)
                {
                    UnityEngine.Object.DestroyImmediate(comparisonClip);
                }
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void WriteMuscleClip_ExportsOnly49BodyMuscles()
        {
            var clip = new AnimationClip { frameRate = 30f };
            try
            {
                var pose = new HumanPose
                {
                    bodyPosition = Vector3.zero,
                    bodyRotation = Quaternion.identity,
                    muscles = new float[HumanTrait.MuscleCount]
                };
                for (int i = 0; i < pose.muscles.Length; i++)
                {
                    pose.muscles[i] = i;
                }

                MuscleSample sample = new MuscleSample();
                sample.SetRoot(pose.bodyPosition, pose.bodyRotation);
                for (int i = 0; i < KimodoSampleDataLayout.BodyMuscleCount; i++)
                {
                    sample.data[i] = pose.muscles[KimodoMuscleSampleHumanPoseAdapter.UnityBodyMuscleIndices[i]];
                }
                var samples = new List<MuscleSample> { sample };

                Assert.That(
                    KimodoRetargetCoreUtility.WriteMuscleSampleToMuscleClip(samples, clip, out string error),
                    Is.True,
                    error);

                EditorCurveBinding[] bindings = AnimationUtility.GetCurveBindings(clip);
                var actual = new Dictionary<string, float>(StringComparer.Ordinal);
                for (int i = 0; i < bindings.Length; i++)
                {
                    EditorCurveBinding binding = bindings[i];
                    if (binding.type == typeof(Animator) &&
                        !binding.propertyName.StartsWith("Root", StringComparison.Ordinal) &&
                        !binding.propertyName.StartsWith("LeftFoot", StringComparison.Ordinal) &&
                        !binding.propertyName.StartsWith("RightFoot", StringComparison.Ordinal))
                    {
                        actual[binding.propertyName] = AnimationUtility.GetEditorCurve(clip, binding).Evaluate(0f);
                    }
                }

                string[] muscleNames = HumanTrait.MuscleName;
                Assert.That(actual, Has.Count.EqualTo(ExpectedMuscleIndices.Length));
                for (int i = 0; i < ExpectedMuscleIndices.Length; i++)
                {
                    int unityIndex = ExpectedMuscleIndices[i];
                    string propertyName = KimodoRetargetClipWriter.GetAnimatorMusclePropertyName(muscleNames[unityIndex]);
                    Assert.That(actual.ContainsKey(propertyName), Is.True, propertyName);
                    Assert.That(actual[propertyName], Is.EqualTo(unityIndex).Within(1e-5f), propertyName);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void WriteMuscleClip_ExportsOptionalFingerMusclesWhenPresent()
        {
            var clip = new AnimationClip { frameRate = 30f };
            try
            {
                int[] fingerIndices = KimodoMuscleSampleHumanPoseAdapter.UnityFingerMuscleIndices;
                Assert.That(fingerIndices.Length, Is.EqualTo(40));

                var sample = new MuscleSample();
                sample.SetRoot(Vector3.zero, Quaternion.identity);
                sample.fingerMuscles = new float[fingerIndices.Length];
                for (int i = 0; i < sample.fingerMuscles.Length; i++)
                {
                    sample.fingerMuscles[i] = 0.1f + i * 0.01f;
                }

                MuscleSample clonedSample = sample.Clone();
                Assert.That(clonedSample.fingerMuscles, Is.Not.SameAs(sample.fingerMuscles));
                HumanPose reconstructedPose = KimodoMuscleSampleHumanPoseAdapter.ToHumanPose(clonedSample);
                for (int i = 0; i < fingerIndices.Length; i++)
                {
                    Assert.That(
                        reconstructedPose.muscles[fingerIndices[i]],
                        Is.EqualTo(clonedSample.fingerMuscles[i]).Within(1e-5f));
                }

                Assert.That(
                    KimodoRetargetCoreUtility.WriteMuscleSampleToMuscleClip(
                        new[] { clonedSample }, clip, out string error),
                    Is.True,
                    error);

                EditorCurveBinding[] bindings = AnimationUtility.GetCurveBindings(clip);
                var actualFingerProperties = new Dictionary<string, float>(StringComparer.Ordinal);
                for (int i = 0; i < bindings.Length; i++)
                {
                    EditorCurveBinding binding = bindings[i];
                    if (binding.type == typeof(Animator) &&
                        (binding.propertyName.StartsWith("LeftHand.", StringComparison.Ordinal) ||
                         binding.propertyName.StartsWith("RightHand.", StringComparison.Ordinal)))
                    {
                        actualFingerProperties[binding.propertyName] =
                            AnimationUtility.GetEditorCurve(clip, binding).Evaluate(0f);
                    }
                }

                string[] muscleNames = HumanTrait.MuscleName;
                Assert.That(actualFingerProperties, Has.Count.EqualTo(fingerIndices.Length));
                for (int i = 0; i < fingerIndices.Length; i++)
                {
                    string propertyName = KimodoRetargetClipWriter.GetAnimatorMusclePropertyName(
                        muscleNames[fingerIndices[i]]);
                    Assert.That(actualFingerProperties.ContainsKey(propertyName), Is.True, propertyName);
                    Assert.That(
                        actualFingerProperties[propertyName],
                        Is.EqualTo(clonedSample.fingerMuscles[i]).Within(1e-5f),
                        propertyName);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void WriteMuscleClip_DoesNotExportHandIkGoals()
        {
            var clip = new AnimationClip { frameRate = 30f };
            try
            {
                MuscleSample sample = CreateRootRotationSample(Quaternion.identity);

                Assert.That(
                    KimodoRetargetCoreUtility.WriteMuscleSampleToMuscleClip(new[] { sample }, clip, out string error),
                    Is.True,
                    error);

                Assert.That(HasAnimatorCurve(clip, "LeftHandT.x"), Is.False);
                Assert.That(HasAnimatorCurve(clip, "LeftHandQ.w"), Is.False);
                Assert.That(HasAnimatorCurve(clip, "RightHandT.z"), Is.False);
                Assert.That(HasAnimatorCurve(clip, "RightHandQ.y"), Is.False);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void WriteMuscleClip_ExportsFootIkGoals()
        {
            var clip = new AnimationClip { frameRate = 30f };
            try
            {
                MuscleSample sample = CreateRootRotationSample(Quaternion.identity);
                Quaternion expectedLeftFootRotation = new Quaternion(0.1f, 0.2f, 0.3f, 0.9f).normalized;
                Quaternion expectedRightFootRotation = new Quaternion(0.4f, 0.5f, 0.6f, 0.7f).normalized;
                sample.SetLeftFoot(
                    new Vector3(1f, 2f, 3f),
                    new Quaternion(0.1f, 0.2f, 0.3f, 0.9f));
                sample.SetRightFoot(
                    new Vector3(4f, 5f, 6f),
                    new Quaternion(0.4f, 0.5f, 0.6f, 0.7f));

                Assert.That(
                    KimodoRetargetCoreUtility.WriteMuscleSampleToMuscleClip(new[] { sample }, clip, out string error),
                    Is.True,
                    error);

                Assert.That(ReadAnimatorKey(clip, "LeftFootT.x"), Is.EqualTo(1f).Within(1e-5f));
                Assert.That(ReadAnimatorKey(clip, "LeftFootQ.w"), Is.EqualTo(expectedLeftFootRotation.w).Within(1e-5f));
                Assert.That(ReadAnimatorKey(clip, "RightFootT.z"), Is.EqualTo(6f).Within(1e-5f));
                Assert.That(ReadAnimatorKey(clip, "RightFootQ.y"), Is.EqualTo(expectedRightFootRotation.y).Within(1e-5f));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void TransientMuscleClip_ExportsFootGoalsButNotHandGoals()
        {
            AnimationClip clip = null;
            try
            {
                MuscleSample sample = CreateRootRotationSample(Quaternion.identity);
                sample.SetLeftFoot(new Vector3(10f, 20f, 30f), Quaternion.identity);
                sample.SetRightFoot(new Vector3(-10f, -20f, -30f), Quaternion.identity);

                Assert.That(
                    KimodoRetargetSamplingUtility.TryCreateTransientMuscleClip(
                        new[] { sample },
                        30f,
                        out clip,
                        out string error),
                    Is.True,
                    error);

                Assert.That(HasAnimatorCurve(clip, "LeftFootT.x"), Is.True);
                Assert.That(HasAnimatorCurve(clip, "RightFootQ.w"), Is.True);
                Assert.That(HasAnimatorCurve(clip, "LeftHandT.x"), Is.False);
                Assert.That(HasAnimatorCurve(clip, "RightHandQ.w"), Is.False);
            }
            finally
            {
                if (clip != null)
                {
                    UnityEngine.Object.DestroyImmediate(clip);
                }
            }
        }

        [Test]
        public void WriteMuscleClip_AlignsRootQuaternionHemisphere()
        {
            var clip = new AnimationClip { frameRate = 30f };
            try
            {
                var samples = new List<MuscleSample>
                {
                    CreateRootRotationSample(new Quaternion(-0.7f, 0f, 0f, -0.7f)),
                    CreateRootRotationSample(new Quaternion(0.7f, 0f, 0f, 0.7f))
                };

                Assert.That(
                    KimodoRetargetCoreUtility.WriteMuscleSampleToMuscleClip(samples, clip, out string error),
                    Is.True,
                    error);

                Quaternion first = ReadRootQuaternion(clip, 0);
                Quaternion second = ReadRootQuaternion(clip, 1);
                Assert.That(Quaternion.Dot(first, second), Is.GreaterThan(0f));
                Assert.That(second.x, Is.LessThan(0f));
                Assert.That(second.w, Is.LessThan(0f));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void WriteMuscleClip_UsesSourceTimestampsAndKeepsFullVideoDuration()
        {
            var clip = new AnimationClip { frameRate = 30f };
            try
            {
                var samples = new List<MuscleSample>
                {
                    CreateRootPositionSample(1f),
                    CreateRootPositionSample(2f),
                    CreateRootPositionSample(3f)
                };
                float[] frameTimes = { 1.5f, 1.5f + (1f / 30f), 16.566667f };
                const float sourceDuration = 18.0817f;

                Assert.That(
                    KimodoRetargetCoreUtility.WriteMuscleSampleToMuscleClip(
                        samples, frameTimes, sourceDuration, clip, out string error),
                    Is.True,
                    error);

                AnimationCurve rootX = AnimationUtility.GetEditorCurve(
                    clip,
                    EditorCurveBinding.FloatCurve(string.Empty, typeof(Animator), "RootT.x"));
                Assert.That(rootX, Is.Not.Null);
                Assert.That(rootX.keys[0].time, Is.EqualTo(0f).Within(1e-5f));
                Assert.That(rootX.keys[0].value, Is.EqualTo(1f).Within(1e-5f));
                Assert.That(rootX.keys[1].time, Is.EqualTo(frameTimes[0]).Within(1e-5f));
                Assert.That(rootX.keys[2].time, Is.EqualTo(frameTimes[1]).Within(1e-5f));
                Assert.That(rootX.keys[rootX.length - 2].time, Is.EqualTo(frameTimes[2]).Within(1e-5f));
                Assert.That(rootX.keys[rootX.length - 1].time, Is.EqualTo(sourceDuration).Within(1e-4f));
                Assert.That(rootX.keys[rootX.length - 1].value, Is.EqualTo(3f).Within(1e-5f));
                Assert.That(clip.length, Is.EqualTo(sourceDuration).Within(1e-4f));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void WriteBoneClip_UsesNonUniformKmbTimesAndHoldsFinalPoseToDuration()
        {
            var clip = new AnimationClip { frameRate = 30f };
            try
            {
                string[] names = { "Hips", "Hips/Spine" };
                var samples = new List<BoneSample>
                {
                    CreateBoneSample(names, 1f, Quaternion.identity),
                    CreateBoneSample(names, 2f, Quaternion.Euler(0f, 20f, 0f))
                };
                float[] frameTimes = { 0.25f, 0.9f };
                const float duration = 1.1f;

                Assert.That(
                    KimodoRetargetClipWriter.WriteBoneCurves(
                        samples, frameTimes, duration, clip, out string error, includeChildPositions: false),
                    Is.True,
                    error);

                AnimationCurve rootX = AnimationUtility.GetEditorCurve(
                    clip,
                    EditorCurveBinding.FloatCurve(string.Empty, typeof(Transform), "m_LocalPosition.x"));
                Assert.That(rootX, Is.Not.Null);
                Assert.That(rootX.keys.Length, Is.EqualTo(4));
                Assert.That(rootX.keys[0].time, Is.EqualTo(0f).Within(1e-5f));
                Assert.That(rootX.keys[1].time, Is.EqualTo(frameTimes[0]).Within(1e-5f));
                Assert.That(rootX.keys[2].time, Is.EqualTo(frameTimes[1]).Within(1e-5f));
                Assert.That(rootX.keys[3].time, Is.EqualTo(duration).Within(1e-5f));
                Assert.That(rootX.keys[3].value, Is.EqualTo(2f).Within(1e-5f));

                AnimationCurve rootY = AnimationUtility.GetEditorCurve(
                    clip,
                    EditorCurveBinding.FloatCurve(string.Empty, typeof(Transform), "m_LocalPosition.y"));
                Assert.That(rootY, Is.Not.Null);
                AnimationCurve childPosition = AnimationUtility.GetEditorCurve(
                    clip,
                    EditorCurveBinding.FloatCurve("Hips/Spine", typeof(Transform), "m_LocalPosition.y"));
                Assert.That(childPosition, Is.Null, "KMB does not encode static child bind offsets.");
                Assert.That(AnimationUtility.GetEditorCurve(
                    clip,
                    EditorCurveBinding.FloatCurve("Hips/Spine", typeof(Transform), "m_LocalRotation.y")), Is.Not.Null);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        private static BoneSample CreateBoneSample(string[] names, float rootX, Quaternion spineRotation)
        {
            return new BoneSample
            {
                boneNames = names,
                localPositions = new[] { new Vector3(rootX, 0f, 0f), new Vector3(0f, 1f, 0f) },
                localRotations = new[] { Quaternion.identity, spineRotation }
            };
        }

        private static MuscleSample CreateRootRotationSample(Quaternion rootRotation)
        {
            MuscleSample sample = new MuscleSample();
            sample.SetRoot(Vector3.zero, rootRotation);
            return sample;
        }

        private static MuscleSample CreateRootPositionSample(float x)
        {
            MuscleSample sample = new MuscleSample();
            sample.SetRoot(new Vector3(x, 0f, 0f), Quaternion.identity);
            return sample;
        }

        private static Quaternion ReadRootQuaternion(AnimationClip clip, int keyIndex)
        {
            return new Quaternion(
                ReadRootKey(clip, "RootQ.x", keyIndex),
                ReadRootKey(clip, "RootQ.y", keyIndex),
                ReadRootKey(clip, "RootQ.z", keyIndex),
                ReadRootKey(clip, "RootQ.w", keyIndex));
        }

        private static float ReadRootKey(AnimationClip clip, string propertyName, int keyIndex)
        {
            AnimationCurve curve = AnimationUtility.GetEditorCurve(
                clip,
                EditorCurveBinding.FloatCurve(string.Empty, typeof(Animator), propertyName));
            Assert.That(curve, Is.Not.Null, propertyName);
            Assert.That(curve.length, Is.GreaterThan(keyIndex), propertyName);
            return curve.keys[keyIndex].value;
        }

        private static float ReadAnimatorKey(AnimationClip clip, string propertyName)
        {
            return ReadRootKey(clip, propertyName, 0);
        }

        private static bool HasAnimatorCurve(AnimationClip clip, string propertyName)
        {
            return AnimationUtility.GetEditorCurve(
                clip,
                EditorCurveBinding.FloatCurve(string.Empty, typeof(Animator), propertyName)) != null;
        }
    }
}
#endif
