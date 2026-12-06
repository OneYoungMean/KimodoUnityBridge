using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace KimodoBridge.Editor
{
    internal static class KimodoFlowHmrMuscleClipImporter
    {
        internal static bool TryCreateMuscleClip(
            JObject analysis,
            Avatar targetAvatar,
            string clipName,
            out AnimationClip clip,
            out string assetPath,
            out string error,
            bool requireHumanDetectionTrack = true,
            bool requireGlobalTimeTrack = true)
        {
            clip = null;
            assetPath = string.Empty;
            error = string.Empty;
            if (!KimodoRetargetCoreUtility.IsValidHumanoid(targetAvatar))
            {
                error = "The Timeline character must have its own valid Humanoid Avatar.";
                return false;
            }
            string modelName = analysis?.Value<string>("model_name")?.Trim();
            if (string.IsNullOrWhiteSpace(modelName))
            {
                error = "KMB model_name is required to select its Kimodo source profile.";
                return false;
            }

            byte[] bytes;
            try { bytes = Convert.FromBase64String(analysis.Value<string>("kmb_payload_base64") ?? string.Empty); }
            catch (Exception ex) { error = $"KMB payload is invalid: {ex.Message}"; return false; }
            if (!KimodoRawMotionUtility.TryParseFlatBuffer(bytes, out KimodoRawMotionData motion, out error)) return false;

            KimodoRigProfileDatabase.ResolveProfile(modelName, out _, out string[] profileJointNames, out int[] profileParents);
            if (motion.FrameCount <= 0 || motion.JointCount != profileJointNames.Length)
            {
                error = $"KMB model '{modelName}' expects {profileJointNames.Length} joints; received {motion.JointCount}.";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(motion.ModelName) &&
                !string.Equals(motion.ModelName, modelName, StringComparison.OrdinalIgnoreCase))
            {
                error = $"KMB payload model_name '{motion.ModelName}' does not match requested profile '{modelName}'.";
                return false;
            }
            for (int i = 0; i < profileJointNames.Length; i++)
            {
                if (!string.Equals(motion.jointNames[i], profileJointNames[i], StringComparison.OrdinalIgnoreCase) ||
                    motion.jointParents[i] != profileParents[i])
                {
                    error = $"KMB joint layout does not match profile '{modelName}' at index {i}: " +
                            $"joint='{motion.jointNames[i]}', parent={motion.jointParents[i]}, " +
                            $"expected='{profileJointNames[i]}', parent={profileParents[i]}.";
                    return false;
                }
            }
            if (!KimodoRuntimeAvatarSkeletonBuilder.TryLoadAvatarByModelName(modelName, out Avatar sourceAvatar, out error) ||
                !KimodoRetargetAvatarUtility.TryBuildRetargetSkeleton(sourceAvatar, $"Kimodo_{modelName}_Source", out RetargetSkeleton source, out error))
                return false;
            if (!KimodoRetargetAvatarUtility.TryBuildRetargetSkeleton(targetAvatar, $"Kimodo_{modelName}_Target", out RetargetSkeleton target, out error))
            {
                source.Dispose();
                return false;
            }

            try
            {
                if (!KimodoProfileSkeletonUtility.TryResolveProfileSkeleton(modelName, source,
                        out _, out _, out Transform[] joints, out error)) return false;
                var bindRotations = new Quaternion[joints.Length];
                for (int i = 0; i < joints.Length; i++)
                {
                    if (!TryGetBindLocalRotation(source, joints[i], out bindRotations[i]))
                    {
                        error = $"Source Avatar for '{modelName}' has no bind rotation for '{motion.jointNames[i]}'.";
                        return false;
                    }
                }

                int frames = motion.FrameCount;
                var sourceSamples = new List<MuscleSample>(frames);
                if (!KimodoFlowHmrTiming.TryRead(
                    motion, analysis,
                    out float[] frameTimes, out float durationSeconds, out error, requireGlobalTimeTrack))
                    return false;
                if (requireHumanDetectionTrack && !motion.HasHumanDetectionTrack)
                {
                    error = "FlowHMR KMB is missing the required human_detection track.";
                    return false;
                }
                // A KMB can contain valid FlowHMR motion even when the detector
                // produced no ByteTrack hits.  The bbox stage may have used its
                // full-image fallback in that case, so keep the motion available
                // for inspection/import and let TryResolvePoseFrame use the raw
                // sample index.  The detection mask remains in the KMB and is
                // reported to callers for diagnosis.
                int rotationJoints = KimodoRawMotionUtility.ResolveRotationJointCount(motion);
                for (int frame = 0; frame < frames; frame++)
                {
                    if (!TryResolvePoseFrame(motion, frame, frames, out int poseFrame, out error, requireHumanDetectionTrack))
                    {
                        return false;
                    }
                    int applyJointCount = Math.Min(joints.Length, rotationJoints);
                    for (int joint = 0; joint < applyJointCount; joint++)
                    {
                        if (!motion.TryReadUnityLocalRotation(poseFrame, joint, rotationJoints, out Quaternion rotation))
                        {
                            error = $"KMB rotation is invalid at frame {poseFrame}, joint '{motion.jointNames[joint]}'.";
                            return false;
                        }
                        joints[joint].localRotation = bindRotations[joint] * rotation;
                    }
                    if (!motion.TryReadUnityRootPosition(poseFrame, out Vector3 rootPosition))
                    {
                        error = $"KMB root position is invalid at frame {poseFrame}.";
                        return false;
                    }
                    // Match KimodoRawMotionUtility playback semantics: root translation is
                    // carried by the profile root joint, while the virtual skeleton stays at origin.
                    joints[0].localPosition = rootPosition;
                    if (!KimodoRetargetSamplingUtility.TryCaptureSampleData(source, out MuscleSample sourceSample, out error))
                    {
                        error = $"Could not capture source frame {frame} for '{modelName}': {error}";
                        return false;
                    }
                    sourceSamples.Add(sourceSample);
                }

                if (!KimodoRetargetSamplingUtility.TryRetargetMuscleSamplesToBoneSamples(
                        sourceSamples, motion.FrameRate, target, out BoneSample[] targetBones, out error))
                    return false;
                var samples = new List<MuscleSample>(frames);
                for (int frame = 0; frame < targetBones.Length; frame++)
                {
                    if (!KimodoRetargetSamplingUtility.TryApplyBoneSampleToRetargetSkeleton(targetBones[frame], target, out error) ||
                        !KimodoRetargetSamplingUtility.TryCaptureSampleData(target, out MuscleSample targetSample, out error))
                    {
                        error = $"Could not capture retargeted KMB frame {frame} on the Timeline character Avatar: {error}";
                        return false;
                    }
                    samples.Add(targetSample);
                }

                clip = KimodoEditorClipWritebackService.CreateGeneratedAnimationClipAsset(clipName);
                clip.frameRate = motion.FrameRate;
                if (!KimodoRetargetCoreUtility.WriteMuscleSampleToMuscleClip(
                        samples, frameTimes, durationSeconds, clip, out error))
                {
                    clip = null;
                    return false;
                }
                KimodoEditorClipUtility.ApplyMuscleClipSettings(clip);
                assetPath = UnityEditor.AssetDatabase.GetAssetPath(clip);
                UnityEditor.EditorUtility.SetDirty(clip);
                KimodoEditorClipWritebackService.FlushWritebackAssets();
                return true;
            }
            finally
            {
                source.Dispose();
                target.Dispose();
            }
        }

        internal static bool TryResolvePoseFrame(
            KimodoRawMotionData motion,
            int sampleFrame,
            int frameCount,
            out int poseFrame,
            out string error,
            bool requireHumanDetectionTrack = true)
        {
            poseFrame = 0;
            error = string.Empty;
            if (motion == null || sampleFrame < 0 || sampleFrame >= frameCount || frameCount != motion.FrameCount)
            {
                error = "FlowHMR pose frame is outside the motion sample range.";
                return false;
            }

            if (!motion.HasHumanDetectionTrack)
            {
                if (!requireHumanDetectionTrack)
                {
                    poseFrame = sampleFrame;
                    return true;
                }
                error = "FlowHMR KMB is missing the required human_detection track.";
                return false;
            }
            if (!motion.TryResolveHumanDetectionFrame(sampleFrame, out poseFrame))
            {
                // No detector hit means there is no better neighbouring sample
                // to hold.  Preserve the FlowHMR sample itself instead of
                // rejecting an otherwise parseable motion (for example a
                // full-image fallback run).  A track is still required so that
                // callers can distinguish this case from legacy KMB data.
                if (motion.HasHumanDetectionTrack && !motion.HasAnyHumanDetection)
                {
                    poseFrame = sampleFrame;
                    return true;
                }
                error = $"FlowHMR human_detection has no valid pose near frame {sampleFrame}.";
                return false;
            }
            return true;
        }

        private static bool TryGetBindLocalRotation(RetargetSkeleton cache, Transform transform, out Quaternion rotation)
        {
            rotation = Quaternion.identity;
            if (cache?.boneTransforms == null || cache.bindLocalRotations == null) return false;
            for (int i = 0; i < cache.boneTransforms.Length && i < cache.bindLocalRotations.Length; i++)
            {
                if (cache.boneTransforms[i] != transform) continue;
                rotation = cache.bindLocalRotations[i];
                return true;
            }
            return false;
        }
    }
}
