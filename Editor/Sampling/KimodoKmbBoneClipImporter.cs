using System;
using System.Collections.Generic;
using KimodoBridge;
using UnityEngine;

namespace KimodoBridge.Editor
{
    /// <summary>Decodes the self-contained frame and hierarchy data in KMB
    /// directly into Transform curves. It needs no profile Avatar or muscle
    /// retargeting and deliberately leaves child bind positions unkeyed.</summary>
    public static class KimodoKmbBoneClipImporter
    {
        public static bool TryCreateBoneClip(
            byte[] payload,
            string clipName,
            out AnimationClip clip,
            out string modelName,
            out string error)
        {
            clip = null;
            modelName = string.Empty;
            error = string.Empty;
            if (!KimodoRawMotionUtility.TryParseFlatBuffer(payload, out KimodoRawMotionData motion, out error))
                return false;

            modelName = motion.ModelName?.Trim() ?? string.Empty;
            if (!TryBuildJointPaths(motion, out string[] jointPaths, out error))
                return false;

            int rotationJointCount = KimodoRawMotionUtility.ResolveRotationJointCount(motion);
            var samples = new List<BoneSample>(motion.FrameCount);
            for (int frame = 0; frame < motion.FrameCount; frame++)
            {
                var positions = new Vector3[motion.JointCount];
                var rotations = new Quaternion[motion.JointCount];
                for (int joint = 0; joint < motion.JointCount; joint++)
                {
                    if (!motion.TryReadUnityLocalRotation(frame, joint, rotationJointCount, out rotations[joint]))
                    {
                        error = $"KMB rotation is invalid at frame {frame}, joint '{motion.jointNames[joint]}'.";
                        return false;
                    }
                }
                if (!motion.TryReadUnityRootPosition(frame, out positions[motion.RootJointIndex]))
                {
                    error = $"KMB root position is invalid at frame {frame}.";
                    return false;
                }
                samples.Add(new BoneSample
                {
                    boneNames = jointPaths,
                    localPositions = positions,
                    localRotations = rotations
                });
            }

            float[] frameTimes = new float[motion.FrameCount];
            for (int frame = 0; frame < frameTimes.Length; frame++)
            {
                frameTimes[frame] = motion.HasGlobalTimeTrack
                    ? motion.TryReadGlobalTime(frame, out float time)
                        ? time
                        : float.NaN
                    : frame / Math.Max(1f, motion.FrameRate);
                if (float.IsNaN(frameTimes[frame]) || float.IsInfinity(frameTimes[frame]) ||
                    (frame > 0 && frameTimes[frame] <= frameTimes[frame - 1]))
                {
                    error = $"KMB frame time is invalid at frame {frame}.";
                    return false;
                }
            }
            float durationSeconds = motion.DurationSeconds;
            if (float.IsNaN(durationSeconds) || float.IsInfinity(durationSeconds) ||
                durationSeconds <= 0f || durationSeconds < frameTimes[frameTimes.Length - 1])
            {
                error = "KMB duration is invalid or precedes its last frame timestamp.";
                return false;
            }

            clip = new AnimationClip
            {
                name = string.IsNullOrWhiteSpace(clipName) ? $"KMB_{Guid.NewGuid():N}" : clipName,
                frameRate = motion.FrameRate,
                legacy = false,
                wrapMode = WrapMode.ClampForever
            };
            if (!KimodoRetargetClipWriter.WriteBoneCurves(
                    samples, frameTimes, durationSeconds, clip, out error, includeChildPositions: false))
            {
                UnityEngine.Object.DestroyImmediate(clip);
                clip = null;
                return false;
            }
            return true;
        }

        private static bool TryBuildJointPaths(KimodoRawMotionData motion, out string[] paths, out string error)
        {
            paths = null;
            error = string.Empty;
            if (motion == null || motion.FrameCount <= 0 || motion.JointCount <= 0 ||
                motion.jointNames == null || motion.jointNames.Length != motion.JointCount ||
                motion.jointParents == null || motion.jointParents.Length != motion.JointCount)
            {
                error = "KMB joint hierarchy or motion dimensions are invalid.";
                return false;
            }

            int root = -1;
            for (int joint = 0; joint < motion.JointCount; joint++)
            {
                string name = motion.jointNames[joint];
                int parent = motion.jointParents[joint];
                if (string.IsNullOrWhiteSpace(name) || name.Contains("/"))
                {
                    error = $"KMB joint name at index {joint} is empty or contains a path separator.";
                    return false;
                }
                if (parent < 0)
                {
                    if (root >= 0)
                    {
                        error = "KMB hierarchy must contain exactly one root joint.";
                        return false;
                    }
                    root = joint;
                }
                else if (parent >= motion.JointCount || parent == joint)
                {
                    error = $"KMB parent index {parent} is invalid for joint {joint}.";
                    return false;
                }
            }
            if (root < 0 || root != motion.RootJointIndex)
            {
                error = "KMB root_positions requires the sole hierarchy root to match root_joint_index.";
                return false;
            }

            paths = new string[motion.JointCount];
            var visiting = new bool[motion.JointCount];
            for (int joint = 0; joint < motion.JointCount; joint++)
                if (!TryBuildJointPath(motion, joint, visiting, paths, out error))
                    return false;

            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int joint = 0; joint < paths.Length; joint++)
            {
                if (!unique.Add(paths[joint]))
                {
                    error = $"KMB hierarchy produces duplicate Transform path '{paths[joint]}'.";
                    paths = null;
                    return false;
                }
            }
            return true;
        }

        private static bool TryBuildJointPath(
            KimodoRawMotionData motion,
            int joint,
            bool[] visiting,
            string[] paths,
            out string error)
        {
            error = string.Empty;
            if (paths[joint] != null)
                return true;
            if (visiting[joint])
            {
                error = $"KMB joint hierarchy contains a cycle at index {joint}.";
                return false;
            }
            visiting[joint] = true;
            int parent = motion.jointParents[joint];
            if (parent < 0)
                paths[joint] = string.Empty;
            else
            {
                if (!TryBuildJointPath(motion, parent, visiting, paths, out error))
                    return false;
                paths[joint] = string.IsNullOrEmpty(paths[parent])
                    ? motion.jointNames[joint]
                    : paths[parent] + "/" + motion.jointNames[joint];
            }
            visiting[joint] = false;
            return true;
        }
    }
}
