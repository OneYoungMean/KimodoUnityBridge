using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Linq;
using KimodoBridge;
using KimodoBridge.Editor;
using UnityEditor;
using UnityEngine;

namespace KimodoUnityBridge.Command
{
    internal static partial class command_context
    {
        private const int MaxKmbPayloadBytes = 256 * 1024 * 1024;

        private static string ClipFromKmb(JObject arguments)
        {
            byte[] payload = ReadKmbPayload(arguments);
            if (!KimodoRawMotionUtility.TryParseFlatBuffer(
                    payload, out KimodoRawMotionData motion, out string parseError))
                throw new InvalidOperationException($"KMB payload is invalid: {parseError}");
            if (motion.FrameCount <= 0)
                throw new InvalidOperationException("KMB must contain at least one frame.");

            string clipName = arguments.Value<string>("clip_name");
            if (string.IsNullOrWhiteSpace(clipName))
                clipName = $"KMB_{Guid.NewGuid():N}";

            if (!KimodoKmbBoneClipImporter.TryCreateBoneClip(
                    payload, clipName, out AnimationClip transientClip, out string sourceModelName, out string importError))
            {
                throw new InvalidOperationException(importError);
            }

            AnimationClip clip = KimodoEditorClipWritebackService.CreateGeneratedAnimationClipAsset(clipName);
            KimodoEditorClipUtility.CopyClipData(transientClip, clip);
            clip.legacy = false;
            UnityEngine.Object.DestroyImmediate(transientClip);
            KimodoEditorClipWritebackService.FlushWritebackAssets();
            string assetPath = AssetDatabase.GetAssetPath(clip);

            JObject result = new JObject
            {
                ["clip"] = new JObject
                {
                    ["name"] = clip.name,
                    ["asset_path"] = assetPath,
                    ["kind"] = "bone",
                    ["rig_model"] = sourceModelName,
                    ["frame_rate"] = clip.frameRate,
                    ["duration_seconds"] = clip.length,
                    ["frame_count"] = motion.FrameCount
                },
                ["kmb"] = DescribeKmbPayload(payload, motion, string.Empty),
                ["source"] = "kmb",
                ["bone_clip"] = true
            };
            return Ok(result);
        }

        private static string ClipToKmb(JObject arguments)
        {
            TimelineSessionRecord session = RequireCurrentTimelineSession();
            AnimationClip clip = ResolveAnimationClip(RequiredStringValue(arguments, "clip"));
            if (!TryFindKmbRecord(session, clip, out TimelineCharacterRecord character,
                    out TimelineAnimationRecord animation) ||
                animation == null ||
                animation.KmbBytes == null ||
                animation.KmbBytes.Length == 0)
            {
                throw new InvalidOperationException(
                    "clip.tokmb requires a Session animation that retains a KMB payload. " +
                    "Use a completed KMB-backed generation result.");
            }

            byte[] payload = animation.KmbBytes;
            if (!KimodoRawMotionUtility.TryParseFlatBuffer(
                    payload, out KimodoRawMotionData motion, out string parseError))
                throw new InvalidOperationException($"Stored KMB payload is invalid: {parseError}");

            string requestedOutput = arguments.Value<string>("output_path");
            string outputPath = string.Empty;
            if (!string.IsNullOrWhiteSpace(requestedOutput))
            {
                string absolute = ProjectRelativePathToAbsolute(requestedOutput);
                Directory.CreateDirectory(Path.GetDirectoryName(absolute));
                File.WriteAllBytes(absolute, payload);
                outputPath = absolute.Replace(Path.DirectorySeparatorChar, '/');
            }

            JObject result = DescribeKmbPayload(payload, motion, outputPath);
            result["clip"] = new JObject
            {
                ["name"] = animation.Name,
                ["asset_path"] = AssetDatabase.GetAssetPath(clip),
                ["character"] = character != null ? character.Name : string.Empty
            };
            result["source"] = animation.Source;
            return Ok(result);
        }

        private static byte[] ReadKmbPayload(JObject arguments)
        {
            string encoded = arguments.Value<string>("kmb_payload_base64");
            string path = arguments.Value<string>("kmb_path");
            bool hasEncoded = !string.IsNullOrWhiteSpace(encoded);
            bool hasPath = !string.IsNullOrWhiteSpace(path);
            if (hasEncoded == hasPath)
                throw new InvalidOperationException(
                    "Provide exactly one of kmb_payload_base64 or kmb_path.");

            byte[] payload;
            if (hasEncoded)
            {
                try
                {
                    payload = Convert.FromBase64String(encoded);
                }
                catch (FormatException exception)
                {
                    throw new InvalidOperationException(
                        $"kmb_payload_base64 is not valid base64: {exception.Message}");
                }
            }
            else
            {
                string absolute = ProjectRelativePathToAbsolute(path);
                if (!File.Exists(absolute))
                    throw new InvalidOperationException($"kmb_path does not exist: {absolute}");
                payload = File.ReadAllBytes(absolute);
            }

            if (payload.Length == 0)
                throw new InvalidOperationException("KMB payload is empty.");
            if (payload.Length > MaxKmbPayloadBytes)
                throw new InvalidOperationException(
                    $"KMB payload exceeds the {MaxKmbPayloadBytes} byte limit.");
            return payload;
        }

        private static JObject DescribeKmbPayload(
            byte[] payload, KimodoRawMotionData motion, string outputPath)
        {
            var result = new JObject
            {
                ["format"] = "kmb_v1",
                ["model_name"] = ResolveKmbModelName(motion),
                ["frame_count"] = motion.FrameCount,
                ["fps"] = motion.FrameRate,
                ["duration_seconds"] = motion.DurationSeconds,
                ["byte_length"] = payload?.Length ?? 0,
                ["has_camera_track"] = motion.HasCameraTrack,
                ["has_global_time_track"] = motion.HasGlobalTimeTrack,
                ["has_human_detection_track"] = motion.HasHumanDetectionTrack,
                ["kmb_payload_base64"] = Convert.ToBase64String(payload ?? Array.Empty<byte>())
            };
            if (!string.IsNullOrWhiteSpace(outputPath))
                result["output_path"] = outputPath;
            return result;
        }

        private static string ResolveKmbModelName(KimodoRawMotionData motion)
        {
            return motion?.ModelName?.Trim() ?? string.Empty;
        }

        private static bool TryFindKmbRecord(
            TimelineSessionRecord session,
            AnimationClip clip,
            out TimelineCharacterRecord character,
            out TimelineAnimationRecord animation)
        {
            character = null;
            animation = null;
            if (session == null || clip == null)
                return false;

            foreach (TimelineCharacterRecord candidate in session.Characters)
            {
                if (candidate == null)
                    continue;
                TimelineAnimationRecord match = candidate.Animations.FirstOrDefault(item =>
                    item != null &&
                    (item.Clip == clip ||
                     item.TimelineSegments.Any(segment => segment != null && segment.Clip == clip)));
                if (match == null)
                    continue;
                character = candidate;
                animation = match;
                return true;
            }
            return false;
        }
    }
}
