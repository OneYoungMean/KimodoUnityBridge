using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KimodoUnityBridge;
using KimodoBridge;
using KimodoBridge.Editor;
using TimelineInject;
using UnityEditor;
using UnityEngine;
using UnityEngine.Playables;

namespace KimodoUnityBridge.Command

{
    internal static partial class command_context
    {
        private static CommandCatalog BuildCommandCatalog()
        {
            JObject document = JObject.Parse(GetCommandDefinitionsJson());
            var handlers = new Dictionary<string, Func<JObject, string>>(StringComparer.Ordinal)
            {
                [HelpCommand] = GetCommandHelp,
                [SessionContextCommand] = SessionContextGet,
                [SessionHistoryCommand] = SessionHistoryGet,
                [InstallServerCommand] = InstallServer,
                [PoseFromMediaCommand] = StartMocapAnalysis,
                [AnimationAnalysisCommand] = AnimationAnalysis,
                [ClipInspectCommand] = ClipInspect,
                [ClipSettingsSetCommand] = ClipSettingsSet,
                [ClipFromKmbCommand] = ClipFromKmb,
                [ClipToKmbCommand] = ClipToKmb,
                [PoseAnalysisCommand] = PoseAnalysis,
                [RetargetAnimationCommand] = RetargetAnimation,
                [GenerateAnimationCommand] = GenerateAnimationAsset,
                [GenerateRawCommand] = GenerateRaw,
                [PoseGetCommand] = PoseGet,
                [PoseSetCommand] = PoseSet,
                [GetGenerationCommand] = GetGeneration,
                [CancelGenerationCommand] = CancelGeneration,
                [SessionClearCommand] = ClearSession,
            };

            var registrations = new List<CommandRegistration>();
            foreach (JObject definition in document["tools"]?.Values<JObject>() ?? Enumerable.Empty<JObject>())
            {
                string name = definition.Value<string>("name");
                if (string.IsNullOrWhiteSpace(name) || !handlers.TryGetValue(name, out Func<JObject, string> handler))
                {
                    throw new InvalidOperationException($"Command definition '{name ?? string.Empty}' has no handler.");
                }
                registrations.Add(new CommandRegistration(definition, handler));
            }

            if (registrations.Count != handlers.Count)
            {
                throw new InvalidOperationException("Command definitions and handlers are out of sync.");
            }
            return new CommandCatalog(registrations);
        }

        [MenuItem("Kimodo/Command/Export Help JSON")]
        public static void ExportCommandDefinitionsJson()
        {
            UnityEditor.PackageManager.PackageInfo package =
                UnityEditor.PackageManager.PackageInfo.FindForAssetPath(HelpAssetPath);
            if (package == null || string.IsNullOrWhiteSpace(package.resolvedPath))
            {
                throw new InvalidOperationException($"Kimodo package was not found for '{HelpAssetPath}'.");
            }

            File.WriteAllText(
                Path.Combine(package.resolvedPath, "Command", "help.json"),
                JObject.Parse(BuildCommandDefinitionsJson()).ToString(Formatting.Indented));
            AssetDatabase.Refresh();
        }

        private static JObject CommandDefinition(string name, string description, JObject inputSchema)
        {
            return new JObject
            {
                ["name"] = name,
                ["description"] = description,
                ["documentation"] = BuildCommandDocumentation(name),
                ["inputSchema"] = inputSchema,
                ["outputSchema"] = BuildCommandOutputSchema(name),
                ["examples"] = BuildCommandExamples(name)
            };
        }

        private static JObject BuildCommandDocumentation(string command)
        {
            JObject documentation = command switch
            {
                HelpCommand => CommandDocumentation(
                    "Discover command schemas and shared rules, inspect one command, list viable models, or review generation constraints.",
                    new[] { "Set command for its full definition; otherwise section selects the command overview, model list, or constraint reference." },
                    new[] { "Command details include input/output schemas, examples, and applicable shared rules." },
                    new[] { "Overview and command details are read-only; section=models queries the configured generation service." },
                    new[] { "The models section reports current availability and may change with runtime configuration." },
                    SessionContextCommand, SessionHistoryCommand, GenerateAnimationCommand, GenerateRawCommand),
                SessionContextCommand => CommandDocumentation(
                    "Read the compact current Session summary directly from the active scene and Timeline; optionally request tagged details or open a Timeline asset.",
                    new[] { "Use returned object references in later commands.", "Set timeline_path to open an Assets/... or Packages/... Timeline. Request characters, clips, timeline, or tasks in details when needed." },
                    new[] { "With no timeline_path, returns current Session, Scene, and Timeline identity and creates a Session root when needed.", "Only requested detail groups are built and returned." },
                    new[] { "Context is a live projection of the active scene and Timeline. It does not read or write a context snapshot file." },
                    new[] { "Clip counts are Timeline Clip instances on character animation tracks; each segment of a composite is counted separately." },
                    GenerateAnimationCommand, AnimationAnalysisCommand, PoseGetCommand),
                SessionHistoryCommand => CommandDocumentation(
                    "Read append-only animation command history for the current Session, a specified Session, or the global Session directory.",
                    new[] { "Omit session_id to use or create the current Session; set scope='global' to list all created Sessions.", "historybegin and historyend are an inclusive operation-sequence range and must be provided together." },
                    new[] { "Without a range, returns the 20 newest operations. Operations include the original command input and response; asynchronous generation aggregates accepted and terminal events." },
                    new[] { "Reads the Session's append-only history.jsonl and checks history-format and package MAJOR.MINOR compatibility." },
                    new[] { "Global scope lists Sessions even when they have no operations. Patch-level package version differences within one MAJOR.MINOR are compatible." },
                    SessionContextCommand, GetGenerationCommand, AnimationAnalysisCommand),
                InstallServerCommand => CommandDocumentation(
                    "Install or refresh the project-local QuickServer runtime before generation when it is unavailable or needs updating.",
                    new[] { "Starts an asynchronous install task." },
                    new[] { "Returns the request handle and status; generation.get reports progress and completion details." },
                    new[] { "Updates project-local runtime files while retaining existing model files and the Python environment." },
                    new[] { "Use this command when the local QuickServer runtime is unavailable or needs updating." },
                    GetGenerationCommand),
                AnimationAnalysisCommand => CommandDocumentation(
                    "Analyze one loaded animation Clip and produce structured motion data with a 20-tile SceneView image when graphics are available. In -nographics mode, structured analysis still runs and pictures.status is nographic.",
                    new[] { "Select a scene character and one Clip reference; use a loaded name, an Assets/Packages path, an AssetDatabase GUID, or a Unity GlobalObjectId. Use one call per Clip.", "Inspect returned pictures for visual observations and structured fields for measurements." },
                    new[] { "Returns one structured Clip analysis and one pictures object. Image capture uses the SceneView when graphics are available; otherwise pictures.status is nographic and structured analysis still completes. Frame positions use absolute Timeline coordinates.", "Phase and foot-contact durations use duration_frames_60; foot contacts expose timeline_frame_60. These frame values use the 60 FPS command/session basis.", "Root trajectory uses duration_frames_60 and sample_span_frames_60 on the 60 FPS command/session basis.", "Accepts the same camera object as pose.analysis. Unspecified camera settings retain their current values." },
                    new[] { "An external Clip asset is added to the character's Kimodo Timeline for analysis; the original asset remains unchanged." },
                    new[] { "Use temporal analysis fields for continuity, velocity, foot contact, and other time-based properties." },
                    SessionContextCommand, PoseGetCommand, PoseAnalysisCommand),
                ClipInspectCommand => CommandDocumentation(
                    "Inspect one AnimationClip using the shared Inspector mapping used by the Unity panel.",
                    new[] { "Pass a unique Clip name, an Assets/Packages asset path, an AssetDatabase GUID, or a Unity GlobalObjectId." },
                    new[] { "Returns Clip settings, root-motion curves, measured XZ displacement, derived speed, rig type, curve count, and static AnimatorController consumers." },
                    new[] { "Reports Clip data while leaving the selected assets and scene unchanged." },
                    new[] { "Consumers list static AnimatorController asset references." },
                    ClipSettingsSetCommand, AnimationAnalysisCommand),
                ClipSettingsSetCommand => CommandDocumentation(
                    "Write supported AnimationClip settings and return Unity's values after the write.",
                    new[] { "Pass settings.loop_time, settings.keep_original_position_xz, or settings.root_motion_enabled." },
                    new[] { "Returns the same shared inspection payload used by clip.inspect and the Inspector panel." },
                    new[] { "Writes the selected AnimationClip asset settings and saves the serialized values." },
                    new[] { "Provide one or more supported settings; root_motion_enabled is the inverse of keep_original_position_xz." },
                    ClipInspectCommand),
                ClipFromKmbCommand => CommandDocumentation(
                    "Decode a KMB1 payload into a low-level Transform bone AnimationClip without invoking Humanoid retargeting.",
                    new[] { "Provide exactly one KMB source: kmb_payload_base64 or kmb_path.", "Joint names and parent indices in the KMB define its Transform paths; model_name is optional metadata and does not select an Avatar or profile." },
                    new[] { "Returns a bone Clip asset and KMB metadata. The Clip writes root translation and joint rotation curves; child bind positions remain unkeyed." },
                    new[] { "Creates a generated bone AnimationClip. Any Humanoid muscle conversion remains an explicit separate retarget operation." },
                    new[] { "This command does not run FlowHMR, solve HumanPose, or import a camera Timeline track; camera data remains in the KMB payload for server-side exchange." },
                    SessionContextCommand, ClipInspectCommand, ClipToKmbCommand),
                ClipToKmbCommand => CommandDocumentation(
                    "Export the KMB1 payload retained by a Session animation for cloud or server transfer.",
                    new[] { "Pass a Clip reference for a Session animation that retained its source KMB, such as a completed KMB-backed generation result.", "Set output_path only when a local .kmb file is also needed; the response always includes base64." },
                    new[] { "Returns KMB1 base64, byte length, frame count, FPS, duration, and track-presence metadata." },
                    new[] { "Reads the retained payload and optionally writes one .kmb file; it does not modify the Clip or Timeline." },
                    new[] { "A standalone bone Clip created by clip.fromkmb is not a Session record; this command only exports KMB bytes retained by a Session animation." },
                    SessionContextCommand, ClipFromKmbCommand),
                PoseAnalysisCommand => CommandDocumentation(
                    "Preview point constraints for one scene character when pose inspection is useful; capture sampled Humanoid poses when graphics are available and measure world-space joints and effector target distances.",
                    new[] { "Pass the same point constraints array that will be sent to animation.generate when previewing those constraints. Every entry is previewed in isolation by default; combine=true renders all opaque pose previews together.", "Use transforms when additional scene objects should be framed with each pose." },
                    new[] { "Returns one image per constraint by default, or one shared image with per-constraint measured joint positions when combine=true. In -nographics mode, image_status is nographic and structured measurements are still returned.", "Effector target distances use a 0.05 m default tolerance; the call is synchronous and returns no request_id.", "SceneView lighting, skybox, gizmos, and grid keep their current state unless explicitly set." },
                    new[] { "SceneView camera position, projection and settings remain available for inspection. Renderer visibility is restored after capture." },
                    new[] { "Requires a valid Humanoid character. If no Scene View is active, the command opens one before capture when graphics are available. This command previews point constraints; use animation.generate for inout and root_path constraints." },
                    PoseGetCommand, AnimationAnalysisCommand, GenerateAnimationCommand),
                RetargetAnimationCommand => CommandDocumentation(
                    "Retarget one loaded source Clip to another character in the current scene context.",
                    new[] { "Resolve both characters and the source Clip from current scene context before submission." },
                    new[] { "Returns the source character, target character, and the newly retargeted animation reference." },
                    new[] { "Appends a derived animation to the target character; the source Clip remains available." },
                    new[] { "Source and target resolve to supported scene characters from session.context." },
                    SessionContextCommand, AnimationAnalysisCommand),
                GenerateAnimationCommand => CommandDocumentation(
                    "Submit one flat UI-oriented animation generation request for a character in the current scene context.",
                    new[] { "Provide character, prompt, duration_seconds, and locomotion_mode. Both locomotion modes generate a root trajectory. In Place bakes planar XZ displacement into the pose through AnimationClip settings while preserving root curves; Travel leaves Unity root-motion extraction enabled.", "speed_mps and distance_m are optional and mutually exclusive. Path angles are optional as a pair. When omitted, the model infers the route from the prompt.", "Use in_source_clip/out_source_clip/inside_source_clip for source Clip context, or the corresponding *_source_state object for an AnimatorController State whose Motion is an AnimationClip (BlendTrees require motion_path).", "Use wait_seconds for cooperative Editor waiting; raw backend replay is provided by genrate_raw." },
                    new[] { "The accepted response contains request_id, status, preflight check results, and warnings. Command generation blocks root speed above 7 m/s or root acceleration above 10 m/s² because the model may otherwise change the requested timing. UI generation keeps these values as non-blocking diagnostics. Use the returned preflight diagnostics to assess pose/effector constraints; use pose.analysis when measured sampled joint positions are needed.", "On completion, generation.get returns Clip metadata, asset path, animation_id, generation diagnostics, and post_analysis.analysis_path when analysis is enabled. In -nographics mode, the default post-analysis still returns structured measurements and marks skipped images as nographic. Set analyze=false to omit the post-generation analysis pass." },
                    new[] { "A completed result is appended as a Timeline Clip; existing completed Clips are retained." },
                    new[] { "Map explicit path and direction requirements to supported trajectory fields; use confirmed scene/analysis evidence to resolve details the prompt leaves unspecified. Leave other optional fields at their schema defaults.", "analyze controls the post-generation structured analysis pass and defaults to true. With -nographics, screenshots are skipped while structured measurements remain available.", "Command checks validate supported request boundaries. Evaluate semantic and artistic quality with the task's acceptance criteria and analysis evidence." },
                    SessionContextCommand, PoseGetCommand, GetGenerationCommand, CancelGenerationCommand, AnimationAnalysisCommand, GenerateRawCommand),
                GenerateRawCommand => CommandDocumentation(
                    "Replay a captured backend generation request without mixing it with the public generation fields.",
                    new[] { "Pass character and the exact request_json returned by generation.get(include_request_json=true).", "Use this only for deterministic backend payload replay; ordinary generation options belong to animation.generate." },
                    new[] { "Returns the same request_id and lifecycle shape as animation.generate." },
                    new[] { "Appends the replayed result as a Timeline Clip." },
                    new[] { "The captured request is sent as-is after validating that it is a generate payload." },
                    SessionContextCommand, GetGenerationCommand, GenerateAnimationCommand),
                PoseGetCommand => CommandDocumentation(
                    "Materialize an External Pose from a Timeline frame, the current scene Animator pose, or the Avatar skeleton rest pose.",
                    new[] { "For an animation frame, pass its absolute Timeline-global frame at 60 FPS.", "Inspect the returned Pose and confirm its role before using its {track,index} reference as a generation constraint." },
                    new[] { "Returns an External Pose reference, source details, character_root world Transform, and sampled Pose data.", "character_root is the bound scene GameObject root; data.root is the sampled Pose root channel." },
                    new[] { "Each call creates an External Pose slot in the current scene context." },
                    new[] { "Choose one source form: Timeline frame, scene_pose, or skeleton_rest_pose.", "Set full_data=true to include all muscle and TQ channels." },
                    SessionContextCommand, AnimationAnalysisCommand, PoseAnalysisCommand, PoseSetCommand),
                PoseSetCommand => CommandDocumentation(
                    "Update the root transform, muscle channels, or effector targets of an existing External Pose slot.",
                    new[] { "Use a {track,index} reference returned by pose.get or another Pose editing command.", "Supply one or more of root, muscles, or effector; multiple supplied channels are updated together." },
                    new[] { "Returns the Pose reference and the updated Pose data." },
                    new[] { "Mutates the referenced External Pose slot in the current scene context." },
                    new[] { "The command edits Pose data; animation generation is handled by animation.generate." },
                    PoseGetCommand, PoseSetCommand),
                GetGenerationCommand => CommandDocumentation(
                    "Read progress, terminal status, and results for an installation or generation request.",
                    new[] { "Pass the request_id returned by a task submission." },
                    new[] { "Returns lifecycle status, stage, progress, and error details; completed generation includes Clip metadata and available diagnostics.", "Set include_request_json=true to read the exact submitted backend payload." },
                    new[] { "The command reads task state and results." },
                    new[] { "Recent task records are retained up to the configured job limit." },
                    InstallServerCommand, GenerateAnimationCommand, CancelGenerationCommand),
                PoseFromMediaCommand => CommandDocumentation(
                    "Import an existing KMB1 file directly as a bone Clip, or submit video/image media to FlowHMR and import the retargeted result.",
                    new[] { "Use exactly one input branch: media_path with character for FlowHMR, or kmb_path for direct KMB import.", "For media_path, supported video formats are MP4, MOV, M4V, AVI, MKV, and WEBM; supported image formats are PNG, JPG, and JPEG; maximum file size is 2 GiB. A still image produces a one-frame pose; a video produces a full motion sequence.", "Set enable_camera=true for video media only; this requires exactly one enabled scene Camera tagged MainCamera. simulate_free_vram_gb may be used to select a conservative FlowHMR sampling profile.", "The kmb_path branch imports immediately as a standalone source-hierarchy bone Clip; omit character, wait_seconds, and FlowHMR-only options. It does not retarget to muscle curves.", "The media_path branch requires a Timeline character and returns status=accepted plus a request_id for generation.get polling." },
                    new[] { "The KMB branch returns a completed Clip and KMB summary. The media branch returns a new-format KMB after FlowHMR; its global_time_seconds track supplies non-uniform sample times and full source-duration playback. Video KMBs may also contain human_detection and an optional CameraTrack." },
                    new[] { "The existing KMB file is parsed locally. Only media_path invokes FlowHMR; its generated motion is retargeted to the Timeline binding Avatar as before." },
                    new[] { "The KMB branch does not run FlowHMR or import a camera Timeline track. Retargeting its bone Clip to Humanoid muscle curves remains a separate explicit operation." },
                    ClipFromKmbCommand, GenerateAnimationCommand, GetGenerationCommand),
                CancelGenerationCommand => CommandDocumentation(
                    "Request cancellation of an active animation generation.",
                    new[] { "Pass the exact generation request_id, then poll with generation.get to confirm its terminal state." },
                    new[] { "Returns the compact cancellation/lifecycle result and any completed Clip metadata." },
                    new[] { "May stop active generation work; completed Clips remain available." },
                    new[] { "Use generation.get for installation task status.", "Read the returned status to confirm the cancellation state." },
                    GetGenerationCommand, GenerateAnimationCommand),
                SessionClearCommand => CommandDocumentation(
                    "Clear transient Kimodo context objects from the active scene Session.",
                    new[] { "Use when the current transient Session context must be reset." },
                    new[] { "Returns whether the context was cleared, how many context objects were destroyed, and lazy recreation information." },
                    new[] { "Destroys scene-bound context GameObjects; persisted Timeline, History, and animation assets are retained." },
                    new[] { "Call session.context after clearing to obtain fresh scene references." },
                    SessionContextCommand),
                _ => throw new InvalidOperationException($"Unknown command '{command}'.")
            };
            documentation["shared_rule_refs"] = new JArray(SharedRuleRefs(command));
            return documentation;
        }

        private static string[] SharedRuleRefs(string command)
        {
            return command switch
            {
                HelpCommand => new[] { "scene_references", "job_lifecycle", "frame_coordinates", "evidence", "operation_scope" },
                SessionContextCommand or SessionHistoryCommand => new[] { "scene_references", "operation_scope" },
                InstallServerCommand or GetGenerationCommand or CancelGenerationCommand => new[] { "job_lifecycle" },
                AnimationAnalysisCommand or PoseAnalysisCommand => new[] { "scene_references", "frame_coordinates", "evidence", "operation_scope" },
                ClipInspectCommand or ClipSettingsSetCommand or SessionClearCommand => new[] { "operation_scope" },
                ClipFromKmbCommand or ClipToKmbCommand => new[] { "scene_references", "operation_scope" },
                RetargetAnimationCommand or PoseSetCommand => new[] { "scene_references", "operation_scope" },
                GenerateAnimationCommand or GenerateRawCommand => new[] { "scene_references", "job_lifecycle", "frame_coordinates", "evidence", "operation_scope" },
                PoseGetCommand => new[] { "scene_references", "frame_coordinates", "operation_scope" },
                PoseFromMediaCommand => new[] { "job_lifecycle", "operation_scope" },
                _ => Array.Empty<string>()
            };
        }

        private static JArray BuildSharedHelpRules(IEnumerable<string> ruleIds = null)
        {
            var selected = ruleIds == null ? null : new HashSet<string>(ruleIds, StringComparer.Ordinal);
            var rules = new[]
            {
                new JObject { ["id"] = "scene_references", ["guidance"] = "Use session.context as the source for active-scene character, Clip, Timeline, and object references. Pass returned handles to later commands." },
                new JObject { ["id"] = "job_lifecycle", ["guidance"] = "Submission commands return request_id and status. Pass request_id to generation.get for progress and results; submission calls support cooperative Editor waiting, and generation.get waits at most 10 seconds per call." },
                new JObject { ["id"] = "frame_coordinates", ["guidance"] = "Frame positions use absolute Timeline coordinates at 60 FPS. duration_frames_60 values express 60 FPS durations; animation.generate accepts duration_seconds and converts it at the command boundary." },
                new JObject { ["id"] = "evidence", ["guidance"] = "Use structured result fields for measurements and returned images for visual observations. Use temporal analysis results for motion properties across time." },
                new JObject { ["id"] = "operation_scope", ["guidance"] = "Use each command's named target and scene_effects as its operation scope; the result describes changes made by that call." }
            };
            return new JArray(rules.Where(rule => selected == null || selected.Contains(rule.Value<string>("id"))));
        }

        private static JObject CommandDocumentation(
            string whenToUse,
            string[] behavior,
            string[] resultNotes,
            string[] sceneEffects,
            string[] limits,
            params string[] relatedCommands)
        {
            return new JObject
            {
                ["when_to_use"] = whenToUse,
                ["behavior"] = new JArray(behavior),
                ["result_notes"] = new JArray(resultNotes),
                ["scene_effects"] = new JArray(sceneEffects),
                ["limits"] = new JArray(limits),
                ["shared_rule_refs"] = new JArray(),
                ["related_commands"] = new JArray(relatedCommands)
            };
        }

        private static JObject BuildCommandOutputSchema(string command)
        {
            var properties = new JObject
            {
                ["ok"] = new JObject { ["type"] = "boolean" },
                ["error"] = new JObject
                {
                    ["description"] = "Optional command error. Command errors use {code, message, details?}; asynchronous job failures include this object while the poll command itself succeeds.",
                    ["type"] = "object",
                    ["properties"] = new JObject
                    {
                        ["code"] = new JObject { ["type"] = "string" },
                        ["message"] = new JObject { ["type"] = "string" },
                        ["details"] = new JObject { ["type"] = "object" }
                    },
                    ["required"] = new JArray("code", "message"),
                    ["additionalProperties"] = true
                }
            };

            string[] fields = command switch
            {
                HelpCommand => new[] { "manual", "usage", "execution_model", "shared_rules", "routing", "handles", "workflow", "commands", "constraints", "constraint_rules", "configs", "count" },
                SessionContextCommand => new[] { "session", "scene", "timeline", "details", "opened_timeline" },
                SessionHistoryCommand => new[] { "session", "history" },
                InstallServerCommand => new[] { "request_id", "status" },
                PoseFromMediaCommand => new[] { "request_id", "status", "source_type", "flowhmr_status", "kmb_status", "unity_import_status", "clip", "kmb" },
                AnimationAnalysisCommand => new[] { "analysis_schema_version", "clip", "pictures" },
                ClipInspectCommand or ClipSettingsSetCommand => new[] { "clip", "path", "duration_seconds", "clip_frame_rate", "loop_time", "keep_original_position_xz", "keep_original_position_y", "keep_original_orientation", "root_motion_enabled", "root_motion_curves", "root_displacement_xz_m", "root_displacement_xz", "derived_speed_mps", "rig_type", "curve_count", "consumers" },
                ClipFromKmbCommand => new[] { "clip", "asset_path", "source", "bone_clip", "kmb" },
                ClipToKmbCommand => new[] { "clip", "source", "format", "model_name", "frame_count", "fps", "duration_seconds", "byte_length", "kmb_payload_base64", "output_path", "has_camera_track", "has_global_time_track", "has_human_detection_track" },
                PoseAnalysisCommand => new[] { "image_status", "image_path", "width", "height", "combine", "constraints" },
                RetargetAnimationCommand => new[] { "retargeted", "source_character", "character", "animation" },
                GenerateAnimationCommand or GenerateRawCommand => new[] { "request_id", "status", "check", "warnings", "wait_seconds", "duration_seconds", "duration_frames_60", "locomotion" },
                PoseGetCommand => new[] { "pose", "source", "character_root", "data" },
                PoseSetCommand => new[] { "pose", "data" },
                GetGenerationCommand => new[] { "request_id", "status", "stage", "message", "started_at_utc", "estimated_completion_utc", "eta_seconds", "progress_current", "progress_total", "progress_rate", "backend_progress", "waited_seconds", "poll_after_seconds", "runtime_root", "runtime_version", "install_mode", "server_connected", "clip", "clip_settings", "animation_id", "seed", "analysis", "post_analysis", "source_type", "skeleton", "fps", "source_fps", "source_frame_count", "frame_count", "source_duration_seconds", "frame_timestamps_seconds", "global_time_seconds_length", "tracking_frame_range", "flowhmr_status", "recognition_status", "kmb_status", "unity_import_status", "human_detection_count", "human_detection_length", "human_detection_track_id", "human_detection_frame_range", "output_format", "kmb", "kmb_attachments", "kmb_payload_base64", "kmb_frame_count", "byte_length", "constraint_loss", "inout_sampling", "target_alive", "backend_request_json", "backend_request_attachments_base64" },
                CancelGenerationCommand => new[] { "request_id", "status", "stage", "message", "canceled", "clip" },
                SessionClearCommand => new[] { "cleared", "name", "destroyed_context_count", "recreated_on_next_command" },
                _ => Array.Empty<string>()
            };

            foreach (string field in fields)
            {
                if (properties.Property(field) != null) continue;
                properties[field] = BuildCommandOutputFieldSchema(command, field);
            }

            return new JObject
            {
                ["type"] = "object",
                ["description"] = "Command responses keep domain fields at the top level. Success uses ok=true; command errors use ok=false and an error object. Async job failures are reported by status with an error object.",
                ["properties"] = properties,
                ["required"] = new JArray("ok"),
                ["additionalProperties"] = true
            };
        }

        private static JObject BuildCommandOutputFieldSchema(string command, string field)
        {
            switch (field)
            {
                case "status":
                    string[] statuses = command == InstallServerCommand || command == GenerateAnimationCommand
                        ? new[] { "accepted" }
                        : command == CancelGenerationCommand
                            ? new[] { "running", "completed", "failed", "canceled" }
                            : command == PoseFromMediaCommand || command == GetGenerationCommand
                                ? new[] { "accepted", "running", "completed", "completed_with_detection_failure", "failed", "canceled" }
                                : new[] { "accepted", "running", "completed", "failed", "canceled" };
                    return new JObject { ["type"] = "string", ["enum"] = new JArray(statuses) };
                case "request_id": case "message": case "usage": case "scene_name": case "director": case "animation_id":
                case "command_context_director": case "playable_asset": case "playable_asset_path": case "runtime_root":
                case "runtime_version": case "install_mode": case "image_path": case "source_character": case "character":
                case "name": case "asset_path": case "stage": case "started_at_utc": case "estimated_completion_utc":
                case "backend_progress": case "analysis_schema_version":
                case "source_type": case "skeleton": case "person": case "path": case "rig_type": case "output_format": case "kmb_payload_base64":
                case "format": case "model_name": case "output_path":
                    return new JObject { ["type"] = "string" };
                case "flowhmr_status":
                    return new JObject { ["type"] = "string", ["enum"] = new JArray("not_run", "pending", "running", "completed", "failed") };
                case "unity_import_status":
                    return new JObject { ["type"] = "string", ["enum"] = new JArray("pending", "running", "completed", "failed") };
                case "kmb_status":
                    return new JObject { ["type"] = "string", ["enum"] = new JArray("pending", "completed", "failed") };
                case "recognition_status":
                    return new JObject { ["type"] = "string", ["enum"] = new JArray("pending", "verified", "failed", "not_available") };
                case "width": case "height": case "tile_count": case "completed_tiles": case "duration_frames_60": case "current_frame_60":
                case "destroyed_context_count": case "duration_frames": case "progress_current": case "progress_total": case "count": case "seed":
                case "source_frame_count": case "frame_count": case "source_frame": case "kmb_frame_count": case "byte_length":
                case "global_time_seconds_length": case "human_detection_length":
                    return new JObject { ["type"] = "integer" };
                case "frame_rate": case "fps": case "source_fps":
                    return new JObject { ["type"] = "number" };
                case "duration_seconds": case "source_duration_seconds": case "clip_frame_rate": case "root_displacement_xz_m": case "derived_speed_mps":
                    return new JObject { ["type"] = "number" };
                case "loop_time": case "keep_original_position_xz": case "keep_original_position_y": case "keep_original_orientation": case "root_motion_enabled":
                    return new JObject { ["type"] = "boolean" };
                case "eta_seconds": case "progress_rate": case "waited_seconds": case "poll_after_seconds":
                    return NullableSchema(new JObject { ["type"] = "number" });
                case "image_status":
                    return new JObject { ["type"] = "string", ["enum"] = new JArray("captured", "nographic") };
                case "human_detection_count": case "human_detection_track_id":
                    return NullableSchema(new JObject { ["type"] = "integer" });
                case "wait_seconds":
                    return new JObject { ["type"] = "number" };
                case "kmb":
                    return ObjectSchema("format", "model_name", "frame_count", "fps", "duration_seconds", "byte_length", "kmb_payload_base64", "output_path", "has_camera_track", "has_global_time_track", "has_human_detection_track");
                case "kmb_attachments":
                    return ArraySchema("object");
                case "frame_timestamps_seconds":
                    return ArraySchema("number");
                case "tracking_frame_range":
                    return ArraySchema("integer");
                case "human_detection_frame_range":
                    return NullableSchema(ArraySchema("integer"));
                case "ok": case "retargeted": case "cleared": case "server_connected": case "canceled": case "target_alive": case "bone_clip":
                case "has_camera_track": case "has_global_time_track": case "has_human_detection_track":
                case "recreated_on_next_command": case "scene_lighting": case "show_skybox": case "show_gizmos":
                    return new JObject { ["type"] = "boolean" };
                case "manual":
                    return new JObject { ["oneOf"] = new JArray(new JObject { ["type"] = "string" }, new JObject { ["type"] = "object" }) };
                case "shared_rules":
                {
                    JObject schema = ArraySchema("object", "id", "guidance");
                    schema["items"]["properties"]["id"] = new JObject { ["type"] = "string" };
                    schema["items"]["properties"]["guidance"] = new JObject { ["type"] = "string" };
                    return schema;
                }
                case "session":
                {
                    if (command == SessionContextCommand)
                    {
                        JObject schema = ObjectSchema("session_id", "name", "created_at_utc", "status", "clip_count", "active_task_count");
                        schema["properties"]["status"] = new JObject { ["type"] = "string", ["enum"] = new JArray("ready", "running", "invalid") };
                        schema["properties"]["clip_count"] = new JObject { ["type"] = "integer" };
                        schema["properties"]["active_task_count"] = new JObject { ["type"] = "integer" };
                        return schema;
                    }
                    if (command == SessionHistoryCommand) return ObjectSchema("session_id", "name", "created_at_utc");
                    return ObjectSchema("session_id", "session_revision", "schema_version");
                }
                case "timeline":
                    if (command == SessionContextCommand) return ObjectSchema("name", "path");
                    return new JObject { ["type"] = "object" };
                case "details":
                {
                    JObject details = new JObject { ["type"] = "object", ["properties"] = new JObject(), ["additionalProperties"] = false };
                    details["properties"]["characters"] = ArraySchema("object", "name", "object_ref", "scene_object", "animator", "avatar", "avatar_valid_humanoid");
                    details["properties"]["clips"] = ArraySchema("object", "character", "track", "animation_id", "name", "kind", "asset_type", "start_timeline_frame_60", "duration_frames", "asset_path");
                    details["properties"]["timeline"] = ObjectSchema("duration_frames_60", "frame_rate", "current_frame_60", "tracks");
                    details["properties"]["tasks"] = ArraySchema("object", "request_id", "status", "character", "animation");
                    details["properties"]["timeline"]["properties"]["tracks"] = ArraySchema("object", "name", "type", "clip_count");
                    return details;
                }
                case "scene":
                    if (command == SessionContextCommand) return ObjectSchema("name", "path");
                    return new JObject { ["type"] = "string" };
                case "opened_timeline":
                {
                    JObject schema = ObjectSchema("timeline_asset", "timeline_asset_path", "director", "bound_characters", "warnings");
                    schema["properties"]["timeline_asset"] = new JObject { ["type"] = "string" };
                    schema["properties"]["timeline_asset_path"] = new JObject { ["type"] = "string" };
                    schema["properties"]["director"] = new JObject { ["type"] = "string" };
                    schema["properties"]["bound_characters"] = ArraySchema("object", "track", "character", "scene_object", "animator");
                    schema["properties"]["warnings"] = ArraySchema("string");
                    return schema;
                }
                case "history":
                {
                    JObject schema = ObjectSchema("scope", "operations", "sessions");
                    schema["properties"]["scope"] = new JObject { ["type"] = "string", ["enum"] = new JArray("session", "global") };
                    schema["properties"]["operations"] = ArraySchema("object", "operation_seq", "operation_id", "command", "created_at_utc", "updated_at_utc", "status", "input", "accepted", "response");
                    schema["properties"]["sessions"] = ArraySchema("object", "session_id", "name", "created_at_utc", "operation_count");
                    schema["properties"]["operations"]["items"]["properties"]["input"] = new JObject { ["type"] = "object" };
                    schema["properties"]["operations"]["items"]["properties"]["accepted"] = new JObject { ["type"] = "object" };
                    schema["properties"]["operations"]["items"]["properties"]["response"] = new JObject { ["type"] = "object" };
                    return schema;
                }
                case "animation":
                    return ObjectSchema("animation_id", "name", "character", "source", "kind", "start_timeline_frame_60", "duration_frames", "segments", "transition");
                case "clip":
                {
                    if (command == ClipInspectCommand || command == ClipSettingsSetCommand)
                        return new JObject { ["type"] = "string" };
                    JObject schema = command == AnimationAnalysisCommand
                        ? ObjectSchema("analysis_id", "session_id", "character", "name", "start_timeline_frame_60", "end_timeline_frame_60_exclusive", "analysis_mode", "phase_track_version", "phase_track", "keyframes", "foot_contacts", "root_trajectory", "endpoint_pose_comparison", "motion_profile")
                        : ObjectSchema("name", "character", "asset_path", "start_timeline_frame_60", "end_timeline_frame_60_exclusive");
                    if (command == AnimationAnalysisCommand)
                    {
                        JObject footContacts = ArraySchema(
                            "object",
                            "clip_index",
                            "foot",
                            "timeline_frame_60",
                            "contact",
                            "transition",
                            "duration_frames_60");
                        schema["properties"]["foot_contacts"] = footContacts;
                        schema["properties"]["phase_track"] = PhaseTrackSchema();
                        JObject motionProfile = schema["properties"]?["motion_profile"] as JObject;
                        if (motionProfile != null)
                        {
                            motionProfile["properties"] = new JObject
                            {
                                ["force_line"] = ForceLineSchema()
                            };
                            motionProfile["additionalProperties"] = true;
                        }
                        schema["properties"]["root_trajectory"] = RootTrajectorySchema();
                    }
                    return schema;
                }
                case "clip_settings":
                    return ObjectSchema("clip", "path", "duration_seconds", "clip_frame_rate", "loop_time", "keep_original_position_xz", "keep_original_position_y", "keep_original_orientation", "root_motion_enabled", "root_motion_curves", "root_displacement_xz_m", "root_displacement_xz", "derived_speed_mps", "rig_type", "curve_count", "consumers");
                case "pictures":
                {
                    JObject schema = ObjectSchema(
                        "status", "message", "aspect", "tile_count", "render_version", "image_path", "width", "height",
                        "images", "title", "screenshot_generated_at", "header_height");
                    schema["properties"]["status"] = new JObject { ["type"] = "string", ["enum"] = new JArray("captured", "nographic") };
                    schema["properties"]["message"] = new JObject { ["type"] = "string" };
                    schema["properties"]["title"] = new JObject { ["type"] = "string" };
                    schema["properties"]["screenshot_generated_at"] = new JObject { ["type"] = "string", ["format"] = "date-time" };
                    schema["properties"]["header_height"] = new JObject { ["type"] = "integer" };
                    schema["properties"]["images"] = ArraySchema("object", "id", "tile", "rect", "description", "header");
                    schema["properties"]["images"]["items"]["properties"]["header"] = ObjectSchema("text", "color", "height", "character_count");
                    return schema;
                }
                case "root_motion_curves": return ArraySchema("string");
                case "root_displacement_xz": return NumberArraySchema();
                case "consumers": return ArraySchema("object", "controller", "controller_path", "layer", "state", "blend_slot", "threshold");
                case "animations": return ArraySchema("object", "animation_id", "name", "character", "source", "kind", "start_timeline_frame_60", "duration_frames", "segments", "transition");
                case "generations": return ArraySchema("object", "request_id", "animation_id", "character", "animation", "status", "stage", "message", "error", "started_at_utc", "updated_at_utc");
                case "analyses": return ArraySchema("object", "analysis_id", "session_id", "character", "animation_id", "animation_name", "input_signature", "created_at_utc", "analysis_path", "picture_paths");
                case "picture_paths": return ArraySchema("string");
                case "directors": return ArraySchema("object", "object_ref", "hierarchy_path", "name", "enabled", "playable_asset", "timeline_frame_60", "duration_frames_60", "frame_rate");
                case "characters":
                {
                    JObject schema = ArraySchema("object", "name", "role", "scene_object", "object_ref", "animator", "timeline_preview", "avatar", "avatar_valid_humanoid", "animations");
                    schema["items"]["properties"]["animations"] = ArraySchema("object", "animation_id", "name", "source", "kind", "start_timeline_frame_60", "duration_frames", "segments", "transition");
                    return schema;
                }
                case "tiles": return ArraySchema("object", "tile", "view", "projection", "transforms", "bounds");
                case "transforms" when command == PoseAnalysisCommand:
                {
                    JObject schema = ArraySchema("object", "path", "world_position");
                    schema["items"]["properties"]["world_position"] = NumberArraySchema();
                    return schema;
                }
                case "pose_analysis":
                {
                    JObject schema = ObjectSchema("overall", "joints");
                    schema["properties"]["overall"] = new JObject
                    {
                        ["type"] = "string", ["enum"] = new JArray("passed", "failed", "not_tested")
                    };
                    JObject joints = ArraySchema("object", "joint", "world_position", "target_position", "distance_m", "tolerance_m", "status");
                    joints["items"]["properties"]["world_position"] = NumberArraySchema();
                    joints["items"]["properties"]["target_position"] = NullableSchema(NumberArraySchema());
                    joints["items"]["properties"]["distance_m"] = NullableSchema(new JObject { ["type"] = "number" });
                    joints["items"]["properties"]["tolerance_m"] = NullableSchema(new JObject { ["type"] = "number" });
                    joints["items"]["properties"]["status"] = new JObject
                    {
                        ["type"] = "string", ["enum"] = new JArray("passed", "failed", "not_tested")
                    };
                    schema["properties"]["joints"] = joints;
                    return schema;
                }
                case "joints":
                {
                    JObject schema = ArraySchema("object", "joint", "world_position", "target_position", "distance_m", "tolerance_m", "status");
                    schema["items"]["properties"]["joint"] = new JObject { ["type"] = "string" };
                    schema["items"]["properties"]["world_position"] = NumberArraySchema();
                    schema["items"]["properties"]["target_position"] = NullableSchema(NumberArraySchema());
                    schema["items"]["properties"]["distance_m"] = NullableSchema(new JObject { ["type"] = "number" });
                    schema["items"]["properties"]["tolerance_m"] = NullableSchema(new JObject { ["type"] = "number" });
                    schema["items"]["properties"]["status"] = new JObject { ["type"] = "string", ["enum"] = new JArray("passed", "failed", "not_tested") };
                    return schema;
                }
                case "constraints" when command == PoseAnalysisCommand:
                {
                    JObject schema = ArraySchema("object", "index", "frame", "source", "transforms", "pose_analysis", "image_status", "image_path", "width", "height");
                    schema["items"]["properties"]["frame"] = new JObject { ["type"] = "integer" };
                    schema["items"]["properties"]["image_status"] = new JObject { ["type"] = "string", ["enum"] = new JArray("captured", "nographic") };
                    schema["items"]["properties"]["transforms"] = ArraySchema("object", "path", "world_position");
                    schema["items"]["properties"]["pose_analysis"] = ObjectSchema("overall", "joints");
                    schema["items"]["properties"]["source"] = ObjectSchema("type", "character", "frame", "constraint");
                    schema["items"]["properties"]["source"]["properties"]["frame"] = new JObject { ["type"] = "integer" };
                    schema["items"]["properties"]["source"]["properties"]["constraint"] = ObjectSchema("frame", "pose", "root", "effector");
                    return schema;
                }
                case "constraints" when command == GetGenerationCommand:
                    return new JObject { ["type"] = "array", ["items"] = RawConstraintSchema() };
                case "warnings": return ArraySchema("string");
                case "execution_model": case "routing": case "workflow": case "constraints": case "constraint_rules":
                    return new JObject { ["type"] = "array" };
                case "world_position": return NumberArraySchema();
                case "poses":
                {
                    JObject schema = ArraySchema("object", "frame", "source_frame", "timestamp_seconds", "global_orient_axis_angle", "body_pose_axis_angle", "translation_m", "incam_global_orient_axis_angle", "incam_body_pose_axis_angle", "incam_translation_m", "static_confidence");
                    return schema;
                }
                case "joint_names": return new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" } };
                case "betas": case "rest_joints_m": return new JObject { ["type"] = "array" };
                case "configs": return ArraySchema("object");
                case "commands":
                {
                    JObject commands = ArraySchema("object", "name", "description", "documentation", "required", "outputSchema", "examples");
                    commands["items"]["properties"]["documentation"] = CommandDocumentationSchema();
                    return commands;
                }
                case "backend_request_json":
                    return new JObject { ["oneOf"] = new JArray(ObjectSchema(), new JObject { ["type"] = "string" }) };
                case "backend_request_attachments_base64":
                    return new JObject { ["type"] = "string", ["description"] = "Base64-encoded binary request attachments paired with backend_request_json for exact genrate_raw replay." };
                case "pose_parameterization": case "coordinate_spaces":
                    return ObjectSchema();
                case "pose": return ObjectSchema("track", "index");
                case "character_root":
                    return new JObject
                    {
                        ["type"] = "object",
                        ["description"] = "The bound scene character GameObject root Transform in Unity world space. This is distinct from data.root, which is the sampled Pose root channel (Hips).",
                        ["properties"] = new JObject
                        {
                            ["position"] = NumberArraySchema(),
                            ["rotation"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "number" }, ["minItems"] = 4, ["maxItems"] = 4, ["description"] = "World-space quaternion [x,y,z,w]." },
                            ["space"] = new JObject { ["type"] = "string", ["enum"] = new JArray("world") }
                        },
                        ["required"] = new JArray("position", "rotation", "space"),
                        ["additionalProperties"] = false
                    };
                case "source": return ObjectSchema("character", "frame", "constraint");
                case "combine": return new JObject { ["type"] = "boolean" };
                case "overall": return new JObject { ["type"] = "string", ["enum"] = new JArray("passed", "failed", "not_tested") };
                case "data": case "check": case "analysis": case "constraint_loss": case "inout_sampling": case "evaluated_joints_world":
                    return ObjectSchema();
                case "post_analysis":
                    return new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["status"] = new JObject { ["type"] = "string", ["enum"] = new JArray("pending", "completed", "failed", "skipped") },
                            ["analysis_path"] = new JObject
                            {
                                ["type"] = "string",
                                ["description"] = "Project-relative JSON path containing the complete post-generation animation.analysis result."
                            },
                            ["error"] = new JObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JObject
                                {
                                    ["code"] = new JObject { ["type"] = "string" },
                                    ["message"] = new JObject { ["type"] = "string" }
                                },
                                ["required"] = new JArray("code", "message"),
                                ["additionalProperties"] = true
                            }
                        },
                        ["additionalProperties"] = true
                    };
                default:
                    return new JObject { ["type"] = "object" };
            }
        }

        private static JObject ObjectSchema(params string[] propertyNames)
        {
            var properties = new JObject();
            foreach (string name in propertyNames)
            {
                properties[name] = name switch
                {
                    "name" or "character" or "source" or "kind" or "asset_type" or "asset_path" or "analysis_schema_version" or "track" or
                    "analysis_mode" or "phase_track_version" or "tile" or "view" or "projection" or "key" or "role" or
                    "scene_object" or "object_ref" or "animator" or "avatar" or "hierarchy_path" or "playable_asset" or
                    "render_version" or "level" or "aspect" or "image_path" or "output" or "mode" or "path" or "type" or "clip" or "screenshot_generated_at" => new JObject { ["type"] = "string" },
                    "session_id" or "schema_version" or "animation_id" or "analysis_id" or "animation_name" or "input_signature" or "created_at_utc" or "analysis_path" or "request_id" or "status" or "stage" or "message" or "error" or "started_at_utc" or "updated_at_utc" or "source_type" or "skeleton" or "person" or "pose_parameterization" => new JObject { ["type"] = "string" },
                    "session_revision" or "start_timeline_frame_60" or "end_timeline_frame_60_exclusive" or "duration_frames" or "timeline_frame_60" or
                    "duration_frames_60" or "tile_count" or "width" or "height" or "resolution" or "supersample" or "header_height" or "index" or "frame" or "source_frame" or "source_frame_count" or "frame_count" => new JObject { ["type"] = "integer" },
                    "tile_border_px" => NullableSchema(new JObject { ["type"] = "integer" }),
                    "enabled" or "avatar_valid_humanoid" or "cached" => new JObject { ["type"] = "boolean" },
                    "frame_rate" or "fps" or "timestamp_seconds" => new JObject { ["type"] = "number" },
                    "segments" or "phase_track" or "keyframes" or "foot_contacts" or "images" or "tile_paths" or "picture_paths" or "transforms" or "animations" or "generations" or "analyses" or "tiles" or "headers" or "global_orient_axis_angle" or "body_pose_axis_angle" or "translation_m" or "incam_global_orient_axis_angle" or "incam_body_pose_axis_angle" or "incam_translation_m" or "static_confidence" or "joint_names" or "coordinate_spaces" or "betas" or "rest_joints_m" or "poses" => new JObject { ["type"] = "array" },
                    "session" or "history" or "root_trajectory" or "endpoint_pose_comparison" or "motion_profile" or "environment" or "bounds" or "timeline_preview" or "outputSchema" or "title" or "header" or "root" or "hands" or "feet" => new JObject { ["type"] = "object" },
                    "world_position" => NumberArraySchema(),
                    "required" or "examples" => new JObject { ["type"] = "array" },
                    "description" => new JObject { ["type"] = "string" },
                    _ => new JObject { ["type"] = "object" }
                };
            }
            return new JObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["additionalProperties"] = true
            };
        }

        private static JObject ForceLineSchema()
        {
            JObject phase = ObjectSchema(
                "phase_index", "kind", "status", "reason", "start_timeline_frame_60",
                "end_timeline_frame_60_exclusive", "left_delta_angle_sum_degrees",
                "right_delta_angle_sum_degrees", "absolute_difference_degrees",
                "imbalance_ratio", "symmetry_score", "balanced", "delta_sample_count");
            JObject phaseProperties = phase["properties"] as JObject;
            phaseProperties["phase_index"] = new JObject { ["type"] = "integer" };
            phaseProperties["kind"] = new JObject { ["type"] = "string" };
            phaseProperties["status"] = new JObject { ["type"] = "string" };
            phaseProperties["reason"] = new JObject { ["type"] = "string" };
            phaseProperties["left_delta_angle_sum_degrees"] = new JObject { ["type"] = "number" };
            phaseProperties["right_delta_angle_sum_degrees"] = new JObject { ["type"] = "number" };
            phaseProperties["absolute_difference_degrees"] = new JObject { ["type"] = "number" };
            phaseProperties["imbalance_ratio"] = NullableSchema(new JObject { ["type"] = "number" });
            phaseProperties["symmetry_score"] = NullableSchema(new JObject { ["type"] = "number" });
            phaseProperties["balanced"] = NullableSchema(new JObject { ["type"] = "boolean" });
            phaseProperties["delta_sample_count"] = new JObject { ["type"] = "integer" };
            phase["additionalProperties"] = true;

            JObject result = ObjectSchema(
                "status", "reason", "method", "coordinate_space", "angle_unit",
                "balance_threshold_ratio", "start_timeline_frame_60",
                "end_timeline_frame_60_exclusive", "left_delta_angle_sum_degrees",
                "right_delta_angle_sum_degrees", "absolute_difference_degrees",
                "imbalance_ratio", "symmetry_score", "balanced", "delta_sample_count",
                "phases");
            JObject resultProperties = result["properties"] as JObject;
            resultProperties["status"] = new JObject
            {
                ["type"] = "string",
                ["enum"] = new JArray("ok", "insufficient_evidence")
            };
            resultProperties["reason"] = new JObject { ["type"] = "string" };
            resultProperties["method"] = new JObject { ["type"] = "string" };
            resultProperties["coordinate_space"] = new JObject { ["type"] = "string" };
            resultProperties["angle_unit"] = new JObject { ["type"] = "string" };
            resultProperties["balance_threshold_ratio"] = new JObject { ["type"] = "number" };
            resultProperties["left_delta_angle_sum_degrees"] = new JObject { ["type"] = "number" };
            resultProperties["right_delta_angle_sum_degrees"] = new JObject { ["type"] = "number" };
            resultProperties["absolute_difference_degrees"] = new JObject { ["type"] = "number" };
            resultProperties["imbalance_ratio"] = NullableSchema(new JObject { ["type"] = "number" });
            resultProperties["symmetry_score"] = NullableSchema(new JObject { ["type"] = "number" });
            resultProperties["balanced"] = NullableSchema(new JObject { ["type"] = "boolean" });
            resultProperties["delta_sample_count"] = new JObject { ["type"] = "integer" };
            resultProperties["start_timeline_frame_60"] = new JObject { ["type"] = "integer" };
            resultProperties["end_timeline_frame_60_exclusive"] = new JObject { ["type"] = "integer" };
            resultProperties["phases"] = new JObject
            {
                ["type"] = "array",
                ["items"] = phase
            };
            result["additionalProperties"] = true;
            return result;
        }

        private static JObject RootTrajectorySchema()
        {
            JObject schema = ObjectSchema(
                "path", "coordinate_space", "frame_rate", "frame_count", "duration_frames_60",
                "sample_span_frames_60", "path_length_xz", "net_displacement_xz", "net_distance_xz",
                "average_speed_xz", "heading_change_degrees", "root_pitch_delta_range_degrees",
                "root_roll_delta_range_degrees", "source_human_scale", "samples");
            schema["properties"]["path"] = ObjectSchema("track", "index");
            schema["properties"]["coordinate_space"] = new JObject { ["type"] = "string" };
            schema["properties"]["frame_rate"] = new JObject { ["type"] = "number" };
            schema["properties"]["duration_frames_60"] = new JObject { ["type"] = "integer" };
            schema["properties"]["sample_span_frames_60"] = new JObject { ["type"] = "integer" };
            foreach (string name in new[] { "path_length_xz", "net_distance_xz", "average_speed_xz", "heading_change_degrees", "source_human_scale" })
                schema["properties"][name] = new JObject { ["type"] = "number" };
            schema["properties"]["net_displacement_xz"] = NumberArraySchema();
            schema["properties"]["root_pitch_delta_range_degrees"] = NumberArraySchema();
            schema["properties"]["root_roll_delta_range_degrees"] = NumberArraySchema();
            schema["properties"]["samples"] = ArraySchema("object", "timeline_frame_60", "position_xz", "heading_xz", "root_rotation_delta_euler_degrees");
            JObject sampleProperties = schema["properties"]["samples"]?["items"]?["properties"] as JObject;
            sampleProperties["position_xz"] = NumberArraySchema();
            sampleProperties["heading_xz"] = NumberArraySchema();
            sampleProperties["root_rotation_delta_euler_degrees"] = NumberArraySchema();
            return schema;
        }

        private static JObject PhaseTrackSchema()
        {
            JObject schema = ArraySchema(
                "object", "phase_index", "start_timeline_frame_60", "end_timeline_frame_60_exclusive",
                "duration_frames_60", "anchor_timeline_frame_60", "kind", "confidence",
                "mean_feature_change", "mean_root_speed", "upper_body_activity", "foot_event_count");
            JObject properties = schema["items"]?["properties"] as JObject;
            foreach (string name in new[] { "phase_index", "foot_event_count", "start_timeline_frame_60", "end_timeline_frame_60_exclusive", "duration_frames_60", "anchor_timeline_frame_60" })
                properties[name] = new JObject { ["type"] = "integer" };
            properties["kind"] = new JObject { ["type"] = "string" };
            properties["confidence"] = new JObject { ["type"] = "string" };
            foreach (string name in new[] { "mean_feature_change", "mean_root_speed", "upper_body_activity" })
                properties[name] = new JObject { ["type"] = "number" };
            return schema;
        }

        private static JObject CommandDocumentationSchema()
        {
            return new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["when_to_use"] = new JObject { ["type"] = "string" },
                    ["behavior"] = ArraySchema("string"),
                    ["result_notes"] = ArraySchema("string"),
                    ["scene_effects"] = ArraySchema("string"),
                    ["limits"] = ArraySchema("string"),
                    ["shared_rule_refs"] = ArraySchema("string"),
                    ["related_commands"] = ArraySchema("string")
                },
                ["required"] = new JArray("when_to_use", "behavior", "result_notes", "scene_effects", "limits", "shared_rule_refs", "related_commands"),
                ["additionalProperties"] = false
            };
        }

        private static JObject ArraySchema(string itemType, params string[] itemProperties)
        {
            JObject items = itemType == "object" ? ObjectSchema(itemProperties) : new JObject { ["type"] = itemType };
            return new JObject { ["type"] = "array", ["items"] = items };
        }

        private static JObject NumberArraySchema()
        {
            return new JObject
            {
                ["type"] = "array",
                ["items"] = new JObject { ["type"] = "number" }
            };
        }

        private static JObject RawConstraintSchema()
        {
            JObject schema = ObjectSchema("type", "frame_indices", "smooth_root_2d", "global_root_heading", "local_joints_rot", "root_positions", "target_positions", "joint_names", "dense_path");
            schema["properties"]["frame_indices"] = new JObject { ["type"] = "array" };
            schema["properties"]["smooth_root_2d"] = new JObject { ["type"] = "array" };
            schema["properties"]["global_root_heading"] = new JObject { ["type"] = "array" };
            schema["properties"]["local_joints_rot"] = new JObject { ["type"] = "array" };
            schema["properties"]["root_positions"] = new JObject { ["type"] = "array" };
            schema["properties"]["target_positions"] = new JObject { ["type"] = "array" };
            schema["properties"]["joint_names"] = new JObject { ["type"] = "array" };
            schema["properties"]["dense_path"] = new JObject { ["type"] = "boolean" };
            return schema;
        }

        private static JObject NullableSchema(JObject schema)
        {
            return new JObject
            {
                ["oneOf"] = new JArray(schema, new JObject { ["type"] = "null" })
            };
        }

        private static JObject Properties(params PropertyDefinition[] definitions)
        {
            var properties = new JObject();
            var required = new JArray();
            foreach (PropertyDefinition definition in definitions)
            {
                properties[definition.Name] = definition.Schema;
                if (definition.IsRequired)
                {
                    required.Add(definition.Name);
                }
            }
            return new JObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = required,
                ["additionalProperties"] = false
            };
        }

        private static JObject PoseFromMediaInputSchema()
        {
            var properties = new JObject
            {
                ["media_path"] = new JObject { ["type"] = "string", ["description"] = "Absolute path to a local video or PNG/JPG/JPEG image readable by QuickServer." },
                ["kmb_path"] = new JObject { ["type"] = "string", ["description"] = "Existing KMB1 file path. This branch parses the file directly into a bone Clip and does not run FlowHMR." },
                ["clip_name"] = new JObject { ["type"] = "string", ["description"] = "Optional generated bone Clip name for kmb_path." },
                ["character"] = new JObject { ["type"] = "string", ["description"] = "Timeline character name or object_ref required for media_path FlowHMR import." },
                ["enable_camera"] = new JObject { ["type"] = "boolean", ["description"] = "For video media only, estimate and import the dynamic camera track." },
                ["simulate_free_vram_gb"] = new JObject { ["type"] = "number", ["description"] = "Override detected free VRAM for FlowHMR scheduling." },
                ["wait_seconds"] = WaitSecondsProperty(10.0, allowAboveLimit: true).Schema
            };
            return new JObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["additionalProperties"] = false,
                ["oneOf"] = new JArray(
                    new JObject
                    {
                        ["required"] = new JArray("media_path", "character"),
                        ["not"] = new JObject { ["required"] = new JArray("kmb_path") }
                    },
                    new JObject
                    {
                        ["required"] = new JArray("kmb_path"),
                        ["not"] = new JObject
                        {
                            ["anyOf"] = new JArray(
                                new JObject { ["required"] = new JArray("media_path") },
                                new JObject { ["required"] = new JArray("character") },
                                new JObject { ["required"] = new JArray("enable_camera") },
                                new JObject { ["required"] = new JArray("simulate_free_vram_gb") },
                                new JObject { ["required"] = new JArray("wait_seconds") })
                        }
                    })
            };
        }

        private static PropertyDefinition Required(string name, string type, string description)
        {
            return new PropertyDefinition(name, type, description, true);
        }

        private static PropertyDefinition Optional(string name, string type, string description)
        {
            return new PropertyDefinition(name, type, description, false);
        }

        private static PropertyDefinition WaitSecondsProperty(double defaultSeconds, bool allowAboveLimit)
        {
            var schema = new JObject
            {
                ["type"] = "number",
                ["minimum"] = 0,
                ["default"] = defaultSeconds,
                ["description"] = allowAboveLimit
                    ? "Editor-side cooperative wait window in seconds. Values above 10 seconds are allowed; if the task is still running, return its request_id."
                    : "Editor-side cooperative wait window in seconds. The maximum is 10 seconds; if the task is still running, return its request_id."
            };
            if (!allowAboveLimit) schema["maximum"] = 10.0;
            return new PropertyDefinition("wait_seconds", schema, false);
        }

        private static JObject AnimationGenerateSchema()
        {
            JObject poseTarget = AnimationPoseTargetSchema();
            JObject rootTarget = AnimationRootTargetSchema();
            JObject effector = AnimationEffectorTargetSchema();
            JObject sourceClip = new JObject { ["type"] = "string", ["description"] = "Source AnimationClip name, path, GUID, or GlobalObjectId." };
            JObject sourceState = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["controller"] = new JObject { ["type"] = "string", ["description"] = "AnimatorController name, Assets/Packages path, GUID, or GlobalObjectId." },
                    ["layer"] = new JObject { ["type"] = "string", ["description"] = "Animator layer name." },
                    ["state_path"] = new JObject { ["type"] = "string", ["description"] = "Nested state-machine path followed by the State name, using '/' or '.' separators." },
                    ["motion_path"] = new JObject { ["type"] = "string", ["description"] = "Dot- or slash-separated BlendTree child indices/names selecting one leaf AnimationClip; required for BlendTree states. This selects one child, it does not evaluate a blended pose." }
                },
                ["required"] = new JArray("controller", "layer", "state_path"),
                ["additionalProperties"] = false
            };
            JObject seam = new JObject
            {
                ["type"] = "array", ["minItems"] = 1, ["uniqueItems"] = true,
                ["items"] = new JObject { ["type"] = "string", ["enum"] = new JArray("positionX", "positionY", "positionZ", "RotationY") },
                ["description"] = "Optional root closure channels. Body pose continuity is always enabled for loops. positionX/Y/Z close the selected root position axes independently; RotationY closes root yaw."
            };
            return Properties(
                Required("character", "string", "Scene character name or object_ref from session.context."),
                Required("prompt", "string", "Short semantic description of one action."),
                new PropertyDefinition("duration_seconds", new JObject
                {
                    ["type"] = "number", ["minimum"] = 0.0166667,
                    ["description"] = "Requested Clip duration in seconds; converted to 60 FPS command frames."
                }, true),
                new PropertyDefinition("locomotion_mode", new JObject
                {
                    ["type"] = "string", ["enum"] = new JArray("in_place", "travel"),
                    ["description"] = "Whether the generated root stays in place or travels along a path."
                }, true),
                new PropertyDefinition("speed_mps", new JObject { ["type"] = "number", ["minimum"] = 0 }, false),
                new PropertyDefinition("distance_m", new JObject { ["type"] = "number", ["minimum"] = 0 }, false),
                new PropertyDefinition("path_start_angle_degrees", new JObject { ["type"] = "number" }, false),
                new PropertyDefinition("path_end_angle_degrees", new JObject { ["type"] = "number" }, false),
                new PropertyDefinition("heading_degrees", new JObject { ["type"] = "number" }, false),
                new PropertyDefinition("loop_enabled", new JObject { ["type"] = "boolean", ["default"] = false }, false),
                new PropertyDefinition("loop_window_frames", new JObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 30 }, false),
                new PropertyDefinition("loop_sample_count", new JObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 2 }, false),
                new PropertyDefinition("loop_seam", seam, false),
                new PropertyDefinition("pose_targets", new JObject { ["type"] = "array", ["items"] = poseTarget }, false),
                new PropertyDefinition("root_targets", new JObject { ["type"] = "array", ["items"] = rootTarget }, false),
                new PropertyDefinition("effector_targets", new JObject { ["type"] = "array", ["items"] = effector }, false),
                new PropertyDefinition("in_source_clip", sourceClip.DeepClone() as JObject, false),
                new PropertyDefinition("in_source_state", sourceState.DeepClone() as JObject, false),
                new PropertyDefinition("in_window_frames", new JObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 1 }, false),
                new PropertyDefinition("in_sample_count", new JObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 1 }, false),
                new PropertyDefinition("in_post_apply", new JObject { ["type"] = "boolean", ["default"] = false }, false),
                new PropertyDefinition("out_source_clip", sourceClip.DeepClone() as JObject, false),
                new PropertyDefinition("out_source_state", sourceState.DeepClone() as JObject, false),
                new PropertyDefinition("out_window_frames", new JObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 1 }, false),
                new PropertyDefinition("out_sample_count", new JObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 1 }, false),
                new PropertyDefinition("out_post_apply", new JObject { ["type"] = "boolean", ["default"] = false }, false),
                new PropertyDefinition("inside_source_clip", sourceClip.DeepClone() as JObject, false),
                new PropertyDefinition("inside_source_state", sourceState.DeepClone() as JObject, false),
                new PropertyDefinition("inside_sampling_mode", new JObject { ["type"] = "string", ["enum"] = new JArray("uniform", "foot_exchange", "mixed"), ["default"] = "uniform" }, false),
                new PropertyDefinition("inside_sample_count", new JObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 2 }, false),
                new PropertyDefinition("inside_post_apply", new JObject { ["type"] = "boolean", ["default"] = false }, false),
                new PropertyDefinition("root_path", PoseReferenceSchema(), false),
                new PropertyDefinition("root_path_frame", new JObject { ["type"] = "integer", ["minimum"] = 0, ["default"] = 0 }, false),
                new PropertyDefinition("model", new JObject { ["type"] = "string" }, false),
                new PropertyDefinition("text_encoder", new JObject { ["type"] = "string", ["enum"] = new JArray("high_performance", "high_precision") }, false),
                new PropertyDefinition("seed", new JObject { ["type"] = "integer" }, false),
                new PropertyDefinition("diffusion_steps", new JObject { ["type"] = "integer", ["minimum"] = 1 }, false),
                new PropertyDefinition("output_mode", new JObject { ["type"] = "string", ["enum"] = new JArray("auto", "humanoid_muscle", "character_bone", "model_bone"), ["default"] = "auto" }, false),
                Optional("output_folder", "string", "Project-relative output folder under Assets."),
                Optional("output_name", "string", "Generated AnimationClip asset name without extension."),
                new PropertyDefinition("analyze", new JObject { ["type"] = "boolean", ["default"] = true }, false),
                WaitSecondsProperty(10.0, allowAboveLimit: true));
        }

        private static JObject AnimationPoseTargetSchema()
        {
            return new JObject
            {
                ["type"] = "object", ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["frame"] = new JObject { ["type"] = "integer", ["minimum"] = 0 },
                    ["track"] = new JObject { ["type"] = "string" },
                    ["index"] = new JObject { ["type"] = "integer", ["minimum"] = 0 },
                    ["anchor"] = new JObject { ["type"] = "string", ["enum"] = new JArray("body") }
                },
                ["required"] = new JArray("frame", "track", "index")
            };
        }

        private static JObject PoseAnalysisInputSchema(params PropertyDefinition[] definitions)
        {
            JObject schema = Properties(definitions);
            schema["anyOf"] = new JArray(
                new JObject { ["required"] = new JArray("pose_targets") },
                new JObject { ["required"] = new JArray("root_targets") },
                new JObject { ["required"] = new JArray("effector_targets") });
            return schema;
        }

        private static JObject AnimationRootTargetSchema()
        {
            return new JObject
            {
                ["type"] = "object", ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["frame"] = new JObject { ["type"] = "integer", ["minimum"] = 0 },
                    ["position"] = new JObject { ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3, ["items"] = new JObject { ["type"] = "number" } },
                    ["rotation"] = new JObject { ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3, ["items"] = new JObject { ["type"] = "number" } }
                },
                ["required"] = new JArray("frame"),
                ["anyOf"] = new JArray(new JObject { ["required"] = new JArray("position") }, new JObject { ["required"] = new JArray("rotation") })
            };
        }

        private static JObject AnimationEffectorTargetSchema()
        {
            return new JObject
            {
                ["type"] = "object", ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["frame"] = new JObject { ["type"] = "integer", ["minimum"] = 0 },
                    ["joint"] = new JObject { ["type"] = "string", ["enum"] = new JArray("left_hand", "right_hand", "left_foot", "right_foot") },
                    ["position"] = new JObject { ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3, ["items"] = new JObject { ["type"] = "number" } },
                    ["rotation"] = new JObject { ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3, ["items"] = new JObject { ["type"] = "number" } }
                },
                ["required"] = new JArray("frame", "joint"),
                ["anyOf"] = new JArray(new JObject { ["required"] = new JArray("position") }, new JObject { ["required"] = new JArray("rotation") })
            };
        }

        private static PropertyDefinition OptionalLoop()
        {
            JObject axis = new JObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["x"] = new JObject { ["type"] = "boolean" },
                    ["y"] = new JObject { ["type"] = "boolean" },
                    ["z"] = new JObject { ["type"] = "boolean" }
                }
            };
            JObject structured = new JObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["enabled"] = new JObject
                    {
                        ["type"] = "boolean",
                        ["default"] = true,
                        ["description"] = "Enable bounded loop preprocessing; defaults to true when the loop object is supplied."
                    },
                    ["window_frames"] = new JObject
                    {
                        ["type"] = "integer",
                        ["minimum"] = 1,
                        ["default"] = 30,
                        ["description"] = "Loop window duration in 60 FPS command frames; converted to model frames when building the loop window. The copied tail starts on the core content's terminal frame, so the total extension is the window width minus one model frame."
                    },
                    ["sample_count"] = new JObject
                    {
                        ["type"] = "integer",
                        ["minimum"] = 1,
                        ["default"] = 2,
                        ["description"] = "Number of FullBody samples in the loop window, including its endpoints when more than one sample is requested."
                    },
                    ["lock_pos"] = axis.DeepClone(),
                    ["lock_rot"] = axis.DeepClone()
                }
            };
            return new PropertyDefinition("loop", new JObject
            {
                ["description"] = "Configure loop preprocessing with {enabled, window_frames, sample_count, lock_pos:{x,y,z}, lock_rot:{x,y,z}}. The copied tail starts on the core content's terminal frame.",
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = structured["properties"].DeepClone()
            }, false);
        }

        private static PropertyDefinition OptionalObject(string name, JObject properties, string description)
        {
            return new PropertyDefinition(name, new JObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = properties,
                ["description"] = description
            }, false);
        }

        private static PropertyDefinition OptionalPath()
        {
            return OptionalObject("path", new JObject
            {
                ["start_angle"] = new JObject { ["type"] = "number" },
                ["end_angle"] = new JObject { ["type"] = "number" },
                ["distance"] = new JObject { ["type"] = "number", ["minimum"] = 0 },
                ["heading"] = new JObject { ["type"] = "number" },
            }, "Optional Root2D path settings. Any angle enables path override; distance replaces the measured path length; heading is applied after path composition.");
        }

        private static PropertyDefinition OptionalGeneration()
        {
            return OptionalObject("generation", new JObject
            {
                ["model"] = new JObject { ["type"] = "string" },
                ["text_encoder"] = new JObject { ["type"] = "string", ["enum"] = new JArray("high_performance", "high_precision") },
                ["seed"] = new JObject { ["type"] = "integer" },
                ["diffusion_steps"] = new JObject { ["type"] = "integer" }
            }, "Optional model and deterministic generation settings.");
        }

        private static PropertyDefinition OptionalOutput(bool includeAuto = false)
        {
            string[] modes = includeAuto
                ? new[] { "auto", "humanoid_muscle", "character_bone", "model_bone" }
                : new[] { "humanoid_muscle", "character_bone", "model_bone" };
            var modeSchema = new JObject { ["type"] = "string", ["enum"] = new JArray(modes) };
            if (includeAuto)
            {
                modeSchema["default"] = "auto";
                modeSchema["description"] = "Auto chooses the output mode from the bound character Animator.";
            }
            return OptionalObject("output", new JObject
            {
                ["mode"] = modeSchema,
                ["folder"] = new JObject { ["type"] = "string" },
                ["name"] = new JObject { ["type"] = "string" }
            }, "Optional animation output settings.");
        }






        private static PropertyDefinition OptionalConstraints(string name, string description)
        {
            JObject poseReference = PoseReferenceSchema();
            JObject effectTarget = new JObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["position"] = new JObject
                    {
                        ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3,
                        ["items"] = new JObject { ["type"] = "number" },
                        ["description"] = "World-space target position [x,y,z]. Omitted channels retain sampled values."
                    },
                    ["rotation"] = new JObject
                    {
                        ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3,
                        ["items"] = new JObject { ["type"] = "number" },
                        ["description"] = "Rotation in Euler degrees [x,y,z], converted with Unity Quaternion.Euler. Omitted channels retain sampled values."
                    }
                },
                ["anyOf"] = new JArray(
                    new JObject { ["required"] = new JArray("position") },
                    new JObject { ["required"] = new JArray("rotation") })
            };
            JObject effectors = new JObject
            {
                ["type"] = "array",
                ["minItems"] = 1,
                ["items"] = new JObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = new JObject
                    {
                        ["joint"] = new JObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JArray("left_hand", "right_hand", "left_foot", "right_foot")
                        },
                        ["position"] = effectTarget["properties"]["position"].DeepClone(),
                        ["rotation"] = effectTarget["properties"]["rotation"].DeepClone()
                    },
                    ["required"] = new JArray("joint"),
                    ["anyOf"] = new JArray(
                        new JObject { ["required"] = new JArray("position") },
                        new JObject { ["required"] = new JArray("rotation") })
                },
                ["description"] = "World-space targets for one or more hands or feet. Each item names a joint and supplies position and/or Euler rotation."
            };
            var pointItem = new JObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["frame"] = new JObject { ["type"] = "integer", ["minimum"] = 0 },
                    ["pose"] = poseReference.DeepClone(),
                    ["root"] = effectTarget.DeepClone(),
                    ["effector"] = effectors.DeepClone()
                },
                ["required"] = new JArray("frame"),
                ["description"] = "Internal point constraints are built by merging the public pose_targets, root_targets, and effector_targets arrays by frame. Conflicting same-frame channels are rejected before sampling.",
                ["oneOf"] = new JArray(
                    new JObject { ["required"] = new JArray("pose") },
                    new JObject { ["required"] = new JArray("root", "effector"),
                        ["not"] = new JObject { ["required"] = new JArray("pose") } },
                    new JObject { ["required"] = new JArray("root"),
                        ["not"] = new JObject { ["anyOf"] = new JArray(
                            new JObject { ["required"] = new JArray("pose") },
                            new JObject { ["required"] = new JArray("effector") }) } })
            };
            var rootPathItem = new JObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["frame"] = new JObject
                    {
                        ["type"] = "integer",
                        ["minimum"] = 0,
                        ["default"] = 0,
                        ["description"] = "First path frame; defaults to the clip start. animation.analysis returns this path in World coordinates because the analyzed Clip begins at frame zero; generation resolves it once against the target character's rest-pose World anchor. root_path constrains the start and end; add point constraints for intermediate route locations that must be followed."
                    },
                    ["root_path"] = new JObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["properties"] = new JObject
                        {
                            ["path"] = poseReference.DeepClone()
                        },
                        ["required"] = new JArray("path")
                    }
                },
                ["required"] = new JArray("root_path")
            };
            ((JObject)rootPathItem["properties"]?["root_path"]?["properties"]?["path"])["description"] =
                "Confirmed analyzed Root Path slot for the intended character and motion, returned by animation.analysis at clip.root_trajectory.path.";
            return new PropertyDefinition(name, new JObject
            {
                ["type"] = "array",
                ["description"] = description,
                ["items"] = new JObject { ["oneOf"] = new JArray(pointItem, rootPathItem, InOutConstraintSchema(), InsideConstraintSchema()) }
            }, false);
        }

        private static JObject InOutConstraintSchema()
        {
            JObject source = Properties(
                  Required("clip", "string", "Source AnimationClip reference: a loaded name, an Assets/Packages path, an AssetDatabase GUID, or a Unity GlobalObjectId."),
                Optional("character", "string", "Source character; defaults to the generation character. Use the generation character for source Clip sampling."),
                new PropertyDefinition("frame", new JObject { ["type"] = "integer", ["minimum"] = 0,
                    ["description"] = "Optional boundary frame at 60 FPS, local to the Clip's played Timeline range. Outside In defaults to the source Clip's last frame; Outside Out defaults to its first frame." }, false));
            JObject side = Properties(
                new PropertyDefinition("source", source, true),
                new PropertyDefinition("window_frames", new JObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 1,
                    ["description"] = "Coverage at 60 FPS. Converted to model frames by ceil(window_frames * model_fps / 60), minimum 1; the requested coverage is preserved." }, false),
                new PropertyDefinition("sample_count", new JObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 1,
                    ["description"] = "Distinct samples within the converted window. One preserves the seam; multiple samples include both endpoints." }, false),
                new PropertyDefinition("post_apply", new JObject { ["type"] = "boolean",
                    ["description"] = "Generate a trajectory first, align this boundary against it in SOMA Root2D space, then include the boundary in the final raw constraints." }, false));
            JObject inSide = (JObject)side.DeepClone();
            inSide["properties"]["post_apply"]["default"] = true;
            JObject outSide = (JObject)side.DeepClone();
            outSide["properties"]["post_apply"]["default"] = true;
            JObject config = Properties(
                new PropertyDefinition("mode", new JObject { ["type"] = "string", ["enum"] = new JArray("outside"), ["default"] = "outside",
                    ["description"] = "Outside constrains the returned clip from source motion before or after it; the generated output duration is preserved." }, false),
                new PropertyDefinition("in", inSide, false),
                new PropertyDefinition("out", outSide, false));
            config["anyOf"] = new JArray(new JObject { ["required"] = new JArray("in") }, new JObject { ["required"] = new JArray("out") });
            return Properties(new PropertyDefinition("inout", config, true));
        }

        private static JObject InsideConstraintSchema()
        {
            JObject source = Properties(
                Required("clip", "string", "Completed source Clip used for the Inside body-pose constraint."),
                Optional("character", "string", "Source character; defaults to the generation character."));
            JObject config = Properties(
                new PropertyDefinition("source", source, true),
                new PropertyDefinition("sampling_mode", new JObject
                {
                    ["type"] = "string", ["enum"] = new JArray("uniform", "foot_exchange", "mixed"),
                    ["default"] = "uniform", ["description"] = "Reference keyframes: uniform, foot-exchange midpoints, or both."
                }, false),
                new PropertyDefinition("sample_count", new JObject
                {
                    ["type"] = "integer", ["minimum"] = 1, ["default"] = 2,
                    ["description"] = "Uniform keyframe count; mixed also retains foot-exchange midpoints."
                }, false),
                new PropertyDefinition("post_apply", new JObject
                {
                    ["type"] = "boolean",
                    ["default"] = true,
                    ["description"] = "Before Stage 3, use Stage 2 root XZ and Yaw over the sampled Inside range; retain the source Clip's height, Pitch/Roll, and body poses. LoopTime-enabled sources cover the full target duration in looped generation."
                }, false));
            return Properties(new PropertyDefinition("inside", config, true));
        }

        private static PropertyDefinition RequiredPoseSource(string name)
        {
            JObject schema = new JObject
            {
                ["type"] = "object",
                ["description"] = "Select one source form: a Timeline-global frame, the current scene Animator pose, or the Avatar skeleton rest pose.",
                ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["character"] = new JObject { ["type"] = "string", ["description"] = "Current scene character name or object_ref." },
                    ["mode"] = new JObject { ["type"] = "string", ["enum"] = new JArray("scene_pose", "skeleton_rest_pose"), ["description"] = "Sample the original scene Animator's currently evaluated pose, or the Avatar's stored skeleton rest pose." },
                    ["timeline_frame_60"] = new JObject
                    {
                        ["type"] = "integer",
                        ["minimum"] = 0,
                        ["description"] = "Absolute Timeline-global frame at 60 FPS. Use animation.analysis to find the selected Clip's start frame, then add the clip-local frame offset."
                    }
                },
                ["required"] = new JArray("character"),
                ["oneOf"] = new JArray(
                    new JObject
                    {
                        ["required"] = new JArray("character", "timeline_frame_60"),
                        ["not"] = new JObject { ["required"] = new JArray("mode") }
                    },
                    new JObject
                    {
                        ["required"] = new JArray("character", "mode"),
                        ["properties"] = new JObject { ["mode"] = new JObject { ["enum"] = new JArray("scene_pose") } },
                        ["not"] = new JObject { ["required"] = new JArray("timeline_frame_60") }
                    },
                    new JObject
                    {
                        ["required"] = new JArray("character", "mode"),
                        ["properties"] = new JObject { ["mode"] = new JObject { ["enum"] = new JArray("skeleton_rest_pose") } },
                        ["not"] = new JObject { ["required"] = new JArray("timeline_frame_60") }
                    })
            };
            return new PropertyDefinition(name, schema, true);
        }


        private static JObject PoseSetSchema()
        {
            JObject transform = new JObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["position"] = new JObject { ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3, ["items"] = new JObject { ["type"] = "number" } },
                    ["rotation"] = new JObject { ["type"] = "array", ["minItems"] = 4, ["maxItems"] = 4, ["items"] = new JObject { ["type"] = "number" } }
                },
                ["anyOf"] = new JArray(
                    new JObject { ["required"] = new JArray("position") },
                    new JObject { ["required"] = new JArray("rotation") })
            };
            JObject effectors = new JObject
            {
                ["type"] = "array",
                ["minItems"] = 1,
                ["items"] = new JObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = new JObject
                    {
                        ["joint"] = new JObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JArray("left_hand", "right_hand", "left_foot", "right_foot")
                        },
                        ["position"] = transform["properties"]["position"].DeepClone(),
                        ["rotation"] = transform["properties"]["rotation"].DeepClone()
                    },
                    ["required"] = new JArray("joint"),
                    ["anyOf"] = new JArray(
                        new JObject { ["required"] = new JArray("position") },
                        new JObject { ["required"] = new JArray("rotation") })
                }
            };
            effectors["description"] = "World-space targets for one or more hands or feet. Each item names a joint and supplies position and/or rotation.";
            return new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["pose"] = PoseReferenceSchema(),
                    ["root"] = new JObject
                    {
                        ["type"] = "object",
                        ["description"] = "Root position [x,y,z] and/or rotation quaternion [x,y,z,w]. A rotation update requires an existing or supplied root position.",
                        ["properties"] = new JObject
                        {
                            ["position"] = new JObject { ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3, ["items"] = new JObject { ["type"] = "number" } },
                            ["rotation"] = new JObject { ["type"] = "array", ["minItems"] = 4, ["maxItems"] = 4, ["items"] = new JObject { ["type"] = "number" } }
                        },
                        ["additionalProperties"] = false,
                        ["minProperties"] = 1
                    },
                    ["muscles"] = new JObject
                    {
                        ["type"] = "object",
                        ["description"] = "Non-empty map of canonical Humanoid muscle channel names to finite numeric values.",
                        ["additionalProperties"] = new JObject { ["type"] = "number" },
                        ["minProperties"] = 1
                    },
                    ["effector"] = effectors
                },
                ["required"] = new JArray("pose"),
                ["anyOf"] = new JArray(
                    new JObject { ["required"] = new JArray("root") },
                    new JObject { ["required"] = new JArray("muscles") },
                    new JObject { ["required"] = new JArray("effector") }),
                ["additionalProperties"] = false
            };
        }

        private static JObject PoseReferenceSchema()
        {
            return new JObject
            {
                ["type"] = "object",
                ["description"] = "External Pose slot in the current scene context.",
                ["additionalProperties"] = false,
                ["properties"] = new JObject
                {
                    ["track"] = new JObject { ["type"] = "string" },
                    ["index"] = new JObject { ["type"] = "integer", ["minimum"] = 0 }
                },
                ["required"] = new JArray("track", "index")
            };
        }


        private static PropertyDefinition RequiredAnalysisClips(bool required = true)
        {
            return new PropertyDefinition("clips", new JObject
            {
                ["type"] = "array",
                ["description"] = "One animation Clip reference per call. Use a loaded Clip name, an Assets/Packages path, an AssetDatabase GUID, or a Unity GlobalObjectId. An external asset is appended to the character's Kimodo Timeline before analysis; the source asset remains unchanged.",
                ["minItems"] = 1,
                ["maxItems"] = 1,
                ["items"] = new JObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = new JObject
                    {
                        ["character"] = new JObject { ["type"] = "string" },
                        ["clip"] = new JObject { ["type"] = "string" }
                    },
                    ["required"] = new JArray("character", "clip")
                }
            }, required);
        }




        private sealed class CommandCatalog
        {
            private readonly IReadOnlyList<CommandRegistration> registrations;
            private readonly Dictionary<string, CommandRegistration> byName;

            public CommandCatalog(IEnumerable<CommandRegistration> registrations)
            {
                this.registrations = registrations.ToList();
                byName = new Dictionary<string, CommandRegistration>(StringComparer.Ordinal);
                foreach (CommandRegistration registration in this.registrations)
                {
                    if (byName.ContainsKey(registration.Name))
                    {
                        throw new InvalidOperationException($"Duplicate Kimodo command '{registration.Name}'.");
                    }
                    byName.Add(registration.Name, registration);
                }
            }

            public bool TryGet(string name, out CommandRegistration registration)
            {
                registration = null;
                return name != null && byName.TryGetValue(name, out registration);
            }

            public string ToJson()
            {
                var tools = new JArray();
                foreach (CommandRegistration registration in registrations)
                {
                    tools.Add(registration.ToJson());
                }
                return new JObject { ["tools"] = tools }.ToString(Formatting.None);
            }
        }

        private sealed class CommandRegistration
        {
            private readonly JObject definition;

            public CommandRegistration(JObject definition, Func<JObject, string> handler)
            {
                this.definition = (JObject)definition.DeepClone();
                Name = this.definition.Value<string>("name");
                JObject inputSchema = this.definition["inputSchema"] as JObject
                    ?? throw new InvalidOperationException($"Command '{Name ?? string.Empty}' has no input schema.");
                if (handler == null) throw new ArgumentNullException(nameof(handler));
                Handler = argumentsJson => Execute(argumentsJson, arguments =>
                {
                    if (!CommandInputSchemaValidator.TryValidate(inputSchema, arguments, out string validationError))
                    {
                        throw new CommandException("invalid_argument", validationError);
                    }
                    return handler(arguments);
                });
            }

            public string Name { get; }
            public Func<string, string> Handler { get; }

            public JObject ToJson()
            {
                return (JObject)definition.DeepClone();
            }
        }

        private sealed class JobRecord
        {
            public JobRecord(
                UnityEngine.Object target,
                KimodoEditorGenerationJobSession session,
                TimelineGenerationTrace timelineGenerationTrace,
                string command)
            {
                Target = target;
                Session = session;
                TimelineGenerationTrace = timelineGenerationTrace;
                Command = string.IsNullOrWhiteSpace(command) ? GenerateAnimationCommand : command;
            }

            public UnityEngine.Object Target { get; }
            public KimodoEditorGenerationJobSession Session { get; }
            public TimelineGenerationTrace TimelineGenerationTrace { get; }
            public string Command { get; }
        }

        private sealed class CommandException : InvalidOperationException
        {
            public CommandException(string code, string message) : base(message)
            {
                Code = string.IsNullOrWhiteSpace(code) ? "invalid_argument" : code;
            }

            public string Code { get; }
        }

        private sealed class GenerationRangeLockedException : InvalidOperationException
        {
            public GenerationRangeLockedException(
                string command,
                Guid requestId,
                string character,
                string track,
                int lockedStartFrame,
                int lockedEndFrame,
                int requestedStartFrame,
                int requestedEndFrame)
                : base($"{command} cannot access [{requestedStartFrame},{requestedEndFrame}) on '{track}' while generation {requestId:D} locks [{lockedStartFrame},{lockedEndFrame}).")
            {
                Command = command;
                RequestId = requestId;
                Character = character;
                Track = track;
                LockedStartFrame = lockedStartFrame;
                LockedEndFrame = lockedEndFrame;
                RequestedStartFrame = requestedStartFrame;
                RequestedEndFrame = requestedEndFrame;
            }

            public string Command { get; }
            public Guid RequestId { get; }
            public string Character { get; }
            public string Track { get; }
            public int LockedStartFrame { get; }
            public int LockedEndFrame { get; }
            public int RequestedStartFrame { get; }
            public int RequestedEndFrame { get; }
        }

        private readonly struct PropertyDefinition
        {
            public PropertyDefinition(string name, string type, string description, bool required)
                : this(name, new JObject { ["type"] = type, ["description"] = description }, required)
            {
            }

            public PropertyDefinition(string name, JObject schema, bool required)
            {
                Name = name;
                Schema = schema;
                IsRequired = required;
            }

            public string Name { get; }
            public JObject Schema { get; }
            public bool IsRequired { get; }
        }
    }
}
