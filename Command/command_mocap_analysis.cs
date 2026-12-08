using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using KimodoBridge;
using KimodoBridge.Editor;
using UnityEngine;
using UnityEngine.Timeline;

namespace KimodoUnityBridge.Command
{
    internal static partial class command_context
    {
        public static string AnalyzeMocapMedia(string argumentsJson) => Execute(argumentsJson, StartMocapAnalysis);

        private static string StartMocapAnalysis(JObject arguments)
        {
                string kmbPath = arguments.Value<string>("kmb_path")?.Trim();
                if (!string.IsNullOrWhiteSpace(kmbPath))
                {
                    if (!string.IsNullOrWhiteSpace(arguments.Value<string>("media_path")) ||
                        !string.IsNullOrWhiteSpace(arguments.Value<string>("character")) ||
                        arguments["enable_camera"] != null || arguments["simulate_free_vram_gb"] != null ||
                        arguments["wait_seconds"] != null)
                    {
                        throw new InvalidOperationException(
                            "kmb_path is an exclusive direct-import input; omit media_path, character, enable_camera, simulate_free_vram_gb, and wait_seconds.");
                    }
                    return ImportExistingKmbForPoseFromMedia(kmbPath, arguments.Value<string>("clip_name"));
                }

                string mediaPath = RequiredStringValue(arguments, "media_path");
                string character = RequiredStringValue(arguments, "character");
                TimelineSessionRecord session = RequireCurrentTimelineSession();
                TimelineCharacterRecord target = ResolveSessionCharacterByReference(session, character, addIfMissing: true);
                if (target?.Animator == null || target.Track == null)
                    throw new InvalidOperationException($"Timeline character '{character}' has no bound Humanoid Animator track.");
                if (!KimodoRetargetCoreUtility.IsValidHumanoid(target.Animator.avatar))
                    throw new InvalidOperationException("The Timeline character binding Animator does not have a valid Humanoid Avatar.");
                string person = arguments.Value<string>("person")?.Trim();
                if (!string.IsNullOrWhiteSpace(person))
                {
                    throw new InvalidOperationException("FlowHMR selects the tracked performer automatically; the person argument is not supported.");
                }
                bool enableCamera = arguments.Value<bool?>("enable_camera") ?? false;
                double? simulateFreeVramGb = arguments.Value<double?>("simulate_free_vram_gb");
                if (simulateFreeVramGb.HasValue && (!double.IsFinite(simulateFreeVramGb.Value) || simulateFreeVramGb.Value < 0.0))
                    throw new InvalidOperationException("simulate_free_vram_gb must be a finite value greater than or equal to 0.");
                string extension = System.IO.Path.GetExtension(mediaPath ?? string.Empty).ToLowerInvariant();
                bool isVideo = new[] { ".mp4", ".mov", ".m4v", ".avi", ".mkv", ".webm" }.Contains(extension);
                bool isPicture = new[] { ".png", ".jpg", ".jpeg" }.Contains(extension);
                if (!isVideo && !isPicture)
                    throw new InvalidOperationException("media_path must use a supported video or image extension.");
                if (enableCamera && !isVideo)
                    throw new InvalidOperationException("enable_camera is supported only for video media.");
                Camera mainCamera = null;
                if (enableCamera)
                {
                    mainCamera = ResolveSingleMainCamera();
                }

                string requestId = "mocap:" + Guid.NewGuid().ToString("N");
                lock (JobsLock)
                {
                    MocapAnalysisTasks[requestId] = new JObject
                    {
                        ["request_id"] = requestId,
                        ["status"] = "accepted",
                        ["stage"] = "queued",
                        ["message"] = "Mocap analysis accepted.",
                        ["source_type"] = isVideo ? "video" : "picture",
                        ["media_path"] = mediaPath,
                        ["character"] = target.CharacterRef,
                        ["enable_camera"] = enableCamera,
                        ["session_id"] = session.Id.ToString("D"),
                        ["flowhmr_status"] = "pending",
                        ["recognition_status"] = "pending",
                        ["kmb_status"] = "pending",
                        ["unity_import_status"] = "pending",
                        ["started_at_utc"] = DateTime.UtcNow.ToString("O")
                    };
                    TrimTerminalTasksLocked(MocapAnalysisTasks, MaxRememberedJobs, "completed", "failed");
                }

                // Force the dispatcher type to initialize on the editor thread
                // before the worker continuation can enqueue its import.
                KimodoEditorMainThreadDispatcher.EnsureInitialized();
                // The command handler already runs on the Editor main thread
                // (including the Unity CLI adapter). Start the async backend
                // task immediately so acceptance never waits for a one-shot
                // delayCall callback that may not be pumped by the host.
                _ = RunMocapAnalysisTaskAsync(requestId, isVideo ? "video" : "picture", mediaPath, person, target.CharacterRef, session.Id, enableCamera, simulateFreeVramGb, mainCamera);
                return Ok(new JObject
                {
                    ["request_id"] = requestId,
                    ["status"] = "accepted"
                });
        }

        private static string ImportExistingKmbForPoseFromMedia(string kmbPath, string requestedClipName)
        {
            string absolutePath = ProjectRelativePathToAbsolute(kmbPath);
            if (!System.IO.File.Exists(absolutePath))
                throw new InvalidOperationException($"kmb_path does not exist: {absolutePath}");
            var fileInfo = new System.IO.FileInfo(absolutePath);
            if (fileInfo.Length <= 0 || fileInfo.Length > 256L * 1024L * 1024L)
                throw new InvalidOperationException("kmb_path must reference a non-empty KMB file no larger than 256 MiB.");

            byte[] payload = System.IO.File.ReadAllBytes(absolutePath);
            if (!KimodoRawMotionUtility.TryParseFlatBuffer(payload, out KimodoRawMotionData motion, out string parseError))
                throw new InvalidOperationException($"KMB payload is invalid: {parseError}");

            string clipName = string.IsNullOrWhiteSpace(requestedClipName)
                ? System.IO.Path.GetFileNameWithoutExtension(absolutePath)
                : requestedClipName.Trim();
            if (!KimodoKmbBoneClipImporter.TryCreateBoneClip(
                    payload, clipName, out AnimationClip transientClip, out string modelName, out string importError))
                throw new InvalidOperationException(importError);

            AnimationClip clip = null;
            try
            {
                clip = KimodoEditorClipWritebackService.CreateGeneratedAnimationClipAsset(clipName);
                KimodoEditorClipUtility.CopyClipData(transientClip, clip);
                clip.legacy = false;
                EditorUtility.SetDirty(clip);
                KimodoEditorClipWritebackService.FlushWritebackAssets();
            }
            catch
            {
                if (clip != null && string.IsNullOrWhiteSpace(AssetDatabase.GetAssetPath(clip)))
                    UnityEngine.Object.DestroyImmediate(clip);
                throw;
            }
            finally
            {
                if (transientClip != null)
                    UnityEngine.Object.DestroyImmediate(transientClip);
            }

            string assetPath = AssetDatabase.GetAssetPath(clip);
            JObject result = new JObject
            {
                ["status"] = "completed",
                ["source_type"] = "kmb",
                ["flowhmr_status"] = "not_run",
                ["kmb_status"] = "completed",
                ["unity_import_status"] = "completed",
                ["clip"] = new JObject
                {
                    ["name"] = clip.name,
                    ["asset_path"] = assetPath,
                    ["kind"] = "bone",
                    ["rig_model"] = modelName,
                    ["frame_rate"] = clip.frameRate,
                    ["duration_seconds"] = clip.length,
                    ["frame_count"] = motion.FrameCount
                },
                ["kmb"] = new JObject
                {
                    ["format"] = "kmb_v1",
                    ["model_name"] = modelName,
                    ["frame_count"] = motion.FrameCount,
                    ["fps"] = motion.FrameRate,
                    ["duration_seconds"] = motion.DurationSeconds,
                    ["byte_length"] = payload.Length,
                    ["has_camera_track"] = motion.HasCameraTrack,
                    ["has_global_time_track"] = motion.HasGlobalTimeTrack,
                    ["has_human_detection_track"] = motion.HasHumanDetectionTrack
                }
            };
            return Ok(result);
        }

        private static async Task RunMocapAnalysisTaskAsync(
            string requestId,
            string kind,
            string mediaPath,
            string person,
            string characterReference,
            Guid sessionId,
            bool enableCamera,
            double? simulateFreeVramGb,
            Camera mainCamera)
        {
            UpdateMocapAnalysisTask(requestId, "running", "estimating", "Running FlowHMR pose estimation...", new JObject
            {
                ["flowhmr_status"] = "running"
            });
            try
            {
                JObject analysis = await KimodoBridgeService.Shared.AnalyzeMocapAsync(
                    mediaPath, person, enableCamera, simulateFreeVramGb, CancellationToken.None);
                if (analysis["flowhmr_status"] == null) analysis["flowhmr_status"] = "completed";
                if (analysis["kmb_status"] == null) analysis["kmb_status"] = "completed";
                analysis["unity_import_status"] = "pending";
                UpdateMocapAnalysisTask(
                    requestId,
                    "running",
                    "import_pending",
                    "FlowHMR finished; waiting for the Editor main thread to import the KMB motion.",
                    analysis);
                await RunOnEditorThreadAsync(() =>
                    CompleteFlowHmrTimelineImport(requestId, analysis, characterReference, sessionId, enableCamera, mainCamera));
            }
            catch (Exception exception)
            {
                UpdateMocapAnalysisTask(requestId, "failed", "failed", exception.Message, new JObject
                {
                    ["flowhmr_status"] = "failed"
                });
            }
        }

        private static Task RunOnEditorThreadAsync(Action action) =>
            KimodoEditorMainThreadDispatcher.RunAsync(action);

        private static void CompleteFlowHmrTimelineImport(
            string requestId,
            JObject analysis,
            string characterReference,
            Guid expectedSessionId,
            bool enableCamera,
            Camera mainCamera)
        {
            try
            {
                if (analysis["flowhmr_status"] == null) analysis["flowhmr_status"] = "completed";
                if (analysis["kmb_status"] == null) analysis["kmb_status"] = "completed";
                if (analysis["recognition_status"] == null)
                {
                    bool hasDetectionResult = analysis["human_detection_count"] != null ||
                        analysis["human_detection_length"] != null || analysis["human_detection_track_id"] != null;
                    analysis["recognition_status"] = hasDetectionResult ?
                        ((analysis.Value<int?>("human_detection_count") ?? 0) > 0 &&
                         (analysis.Value<int?>("human_detection_track_id") ?? -1) >= 0 ? "verified" : "failed") :
                        "not_available";
                }
                analysis["unity_import_status"] = "running";
                UpdateMocapAnalysisTask(requestId, "running", "importing", "Importing KMB motion into the Timeline...", analysis);
                TimelineSessionRecord session = RequireCurrentTimelineSession();
                if (session.Id != expectedSessionId)
                    throw new InvalidOperationException("The active Timeline changed while FlowHMR was running. KMB is available in the task result; re-run the import in the intended Timeline.");
                TimelineCharacterRecord character = ResolveSessionCharacterByReference(session, characterReference, addIfMissing: true);
                if (character == null || character.Animator == null)
                    throw new InvalidOperationException($"Timeline character '{characterReference}' was not found.");
                // The track's bound character Animator owns the target Avatar. Do not
                // infer it from any source AnimationClip or clip-level retarget setting.
                Avatar avatar = character.Animator.avatar;
                if (!KimodoRetargetCoreUtility.IsValidHumanoid(avatar))
                    throw new InvalidOperationException("The Timeline character binding Animator does not have a valid Humanoid Avatar.");
                if (!KimodoFlowHmrMuscleClipImporter.TryCreateMuscleClip(
                        analysis, avatar, $"FlowHMR_{Guid.NewGuid():N}", out AnimationClip clip, out string assetPath, out string error))
                    throw new InvalidOperationException(error);
                RefreshCharacterTimelineAppendPosition(character);
                TimelineAnimationRecord animation = AppendAnimationClip(session, character, clip, "flowhmr", analysis, clip.name);
                double sourceDuration = analysis.Value<double?>("source_duration_seconds") ?? clip.length;
                animation.TimelineClip.duration = Math.Max(
                    1.0 / Math.Max(1f, clip.frameRate),
                    Math.Max(sourceDuration, clip.length));
                character.NextStartSeconds = animation.TimelineClip.end + ClipSafeZoneSeconds;
                if (enableCamera)
                {
                    if (!KimodoFlowHmrCameraTrackImporter.TryCreateCameraTrack(
                        session.Director, session.TimelineAsset, mainCamera, analysis, animation.TimelineStartSeconds, out TimelineClip cameraClip, out string cameraError))
                        throw new InvalidOperationException(cameraError);
                    analysis["camera_track"] = new JObject
                    {
                        ["enabled"] = true,
                        ["main_camera"] = mainCamera.name,
                        ["timeline_start_seconds"] = cameraClip.start,
                        ["timeline_duration_seconds"] = cameraClip.duration
                    };
                }
                SaveTimelineSession(session);
                analysis["clip"] = new JObject
                {
                    ["name"] = animation.Name,
                    ["asset_path"] = assetPath,
                    ["character"] = character.Name,
                    ["avatar"] = avatar.name,
                    ["timeline_start_seconds"] = animation.TimelineStartSeconds,
                    ["timeline_duration_seconds"] = animation.TimelineDurationSeconds,
                    ["frame_count"] = analysis.Value<int?>("kmb_frame_count") ?? 0,
                    ["duration_seconds"] = animation.TimelineDurationSeconds,
                    ["avatar_source"] = "timeline_binding_animator"
                };
                bool detectionVerified = (analysis.Value<int?>("human_detection_count") ?? 0) > 0 &&
                    (analysis.Value<int?>("human_detection_track_id") ?? -1) >= 0;
                string recognitionStatus = analysis.Value<string>("recognition_status");
                bool detectionFailed = string.Equals(recognitionStatus, "failed", StringComparison.OrdinalIgnoreCase);
                if (string.Equals(recognitionStatus, "pending", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(recognitionStatus, "not_available", StringComparison.OrdinalIgnoreCase))
                    detectionFailed = false;
                analysis["recognition_status"] = detectionFailed ? "failed" : detectionVerified ? "verified" : recognitionStatus;
                analysis["unity_import_status"] = "completed";
                string terminalStatus = detectionFailed ? "completed_with_detection_failure" : "completed";
                string terminalMessage = detectionFailed
                    ? "FlowHMR motion was retargeted and imported for diagnostics, but human_detection has no valid detector hits."
                    : detectionVerified
                    ? "FlowHMR motion was retargeted to the Timeline character Avatar and appended as a muscle clip."
                    : "FlowHMR motion was retargeted and imported; no human_detection track was provided.";
                UpdateMocapAnalysisTask(requestId, terminalStatus, "completed", terminalMessage, analysis);
            }
            catch (Exception exception)
            {
                if (analysis != null) analysis["unity_import_status"] = "failed";
                UpdateMocapAnalysisTask(requestId, "failed", "failed", exception.Message, analysis);
            }
        }

        private static Camera ResolveSingleMainCamera()
        {
            UnityEngine.SceneManagement.Scene activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            Camera[] candidates = UnityEngine.Object.FindObjectsOfType<Camera>(true)
                .Where(item => item != null && item.enabled && item.gameObject.scene == activeScene && item.CompareTag("MainCamera"))
                .ToArray();
            if (candidates.Length == 0)
                throw new InvalidOperationException("enable_camera requires one enabled scene Camera tagged MainCamera.");
            if (candidates.Length > 1)
                throw new InvalidOperationException($"enable_camera requires exactly one enabled MainCamera; found {candidates.Length}.");
            return candidates[0];
        }

        private static void UpdateMocapAnalysisTask(
            string requestId,
            string status,
            string stage,
            string message,
            JObject analysis = null)
        {
            JObject historyResponse = null;
            Guid historySessionId = Guid.Empty;
            lock (JobsLock)
            {
                if (!MocapAnalysisTasks.TryGetValue(requestId, out JObject task)) return;
                task["status"] = status;
                task["stage"] = stage;
                task["message"] = message ?? string.Empty;
                if (analysis != null)
                {
                    foreach (JProperty property in analysis.Properties())
                    {
                        if (!string.Equals(property.Name, "status", StringComparison.Ordinal))
                        {
                            task[property.Name] = property.Value.DeepClone();
                        }
                    }
                }
                if (status == "failed")
                {
                    task["error"] = new JObject
                    {
                        ["code"] = "mocap_analysis_failed",
                        ["message"] = message ?? "Mocap analysis failed."
                    };
                }
                if ((status == "completed" || status == "completed_with_detection_failure" || status == "failed" || status == "canceled") &&
                    Guid.TryParse(task.Value<string>("session_id"), out historySessionId))
                    historyResponse = (JObject)task.DeepClone();
            }
            if (historyResponse != null)
                RecordMocapAnalysisTerminalHistory(historySessionId, historyResponse);
        }

        private static JObject GetMocapAnalysisTask(string requestId)
        {
            lock (JobsLock)
            {
                if (!MocapAnalysisTasks.TryGetValue(requestId, out JObject task))
                {
                    throw new InvalidOperationException($"Unknown or expired Mocap request_id '{requestId}'.");
                }
                return (JObject)task.DeepClone();
            }
        }
    }
}
