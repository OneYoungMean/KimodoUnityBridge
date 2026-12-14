using System;
using Newtonsoft.Json.Linq;

namespace KimodoUnityBridge.Command
{
    internal static partial class command_context
    {
        // Examples are part of the generated catalog, not a second hand-written
        // help file. Angle-bracket names must be replaced by returned handles.
        private static JArray BuildCommandExamples(string command)
        {
            switch (command)
            {
                case HelpCommand: return Examples("Inspect generation parameters and examples.",
                    @"{'command':'animation.generate'}");
                case SessionContextCommand: return new JArray(
                    Example("Read the compact current Session summary.", @"{}"),
                    Example("Request only the character and Clip details.", @"{'details':['characters','clips']}"),
                    Example("Open a Timeline asset and make it current.", @"{'timeline_path':'Assets/Timelines/WalkHistory.playable'}"));
                case SessionHistoryCommand: return new JArray(
                    Example("Read the 20 newest operations for the current Session.", @"{}"),
                    Example("Read operations 10 through 20, inclusive.", @"{'historybegin':10,'historyend':20}"),
                    Example("List all created Sessions, including empty histories.", @"{'scope':'global'}"));
                case InstallServerCommand: return Examples("Install the local server, then poll the returned request_id.", @"{}");
                case PoseFromMediaCommand: return new JArray(
                    Example("Estimate FlowHMR SMPL-H motion from a video and poll for its KMB attachment.",
                        @"{'media_path':'C:/data/mocap.mp4','character':'<character>','enable_camera':true}"),
                    Example("Estimate one FlowHMR SMPL-H pose from a still image and poll for its KMB attachment.",
                        @"{'media_path':'C:/data/pose.jpg','character':'<character>'}"),
                    Example("Import an existing KMB directly as a bone Clip without running FlowHMR or retargeting.",
                        @"{'kmb_path':'C:/data/motion.kmb','clip_name':'ImportedBoneMotion'}"));
                case AnimationAnalysisCommand: return new JArray(
                    Example("Analyze one Clip and open its returned image to inspect it.",
                        @"{'clips':[{'character':'<character>','clip':'<clip>'}],'resolution':1920,'camera':{'resolution':[1280,720]}}"),
                    Example("Analyze another Clip separately, then map each result to its source for comparison.",
                        @"{'clips':[{'character':'<character>','clip':'<another clip>'}],'resolution':1920,'camera':{'resolution':[1280,720]}}"));
                case ClipInspectCommand: return Examples("Inspect Clip settings, root motion, and static AnimatorController consumers.",
                    @"{'clip':'<clip>'}");
                case ClipSettingsSetCommand: return Examples("Set Loop Time or horizontal root motion behavior, then read back the applied values.",
                    @"{'clip':'<clip>','settings':{'loop_time':true,'root_motion_enabled':true}}");
                case ClipFromKmbCommand: return Examples("Decode a KMB1 motion payload into a hierarchy-driven bone Clip.",
                    @"{'kmb_path':'C:/data/motion.kmb','clip_name':'ImportedBoneMotion'}");
                case ClipToKmbCommand: return Examples("Export the retained KMB1 payload from an imported or KMB-backed Clip.",
                    @"{'clip':'<clip>','output_path':'C:/data/motion.kmb'}");
                case PoseAnalysisCommand: return new JArray(
                    Example("Preview a point constraint when pose inspection will help assess the requested result.",
                        @"{'character':'<character>','pose_targets':[{'frame':90,'track':'<track>','index':0}],'root_targets':[{'frame':90,'position':[1.1,0,2.4]}],'effector_targets':[{'frame':90,'joint':'right_hand','position':[1.2,0.9,2.4]}],'combine':false,'camera':{'resolution':[1280,720]}}"),
                    Example("Preview a Root2D point constraint and inspect the returned measurements.",
                        @"{'character':'<character>','root_targets':[{'frame':60,'position':[2.4,0.95,5.0],'rotation':[0,0,0]}]}"));
                case RetargetAnimationCommand: return Examples("Retarget a loaded Clip to another scene character.",
                    @"{'source_character':'<source character>','animation':'<clip>','target_character':'<target character>','output':{'name':'RetargetedMotion'}}");
                case GenerateAnimationCommand: return new JArray(
                    Example("Submit one Clip request; use the returned request_id with generation.get.",
                        @"{'character':'<character>','prompt':'<short action for one Clip>','duration_seconds':2.0,'locomotion_mode':'travel','speed_mps':1.2,'path_start_angle_degrees':0,'path_end_angle_degrees':0}"),
                    Example("Generate an in-place Clip with body pose continuity and a root-yaw seam lock.",
                        @"{'character':'<character>','prompt':'<short action for one Clip>','duration_seconds':2.0,'locomotion_mode':'in_place','loop_enabled':true,'loop_seam':['RotationY']}") );
                case GenerateRawCommand: return Examples("Replay the exact backend request returned by generation.get(include_request_json=true).",
                    @"{'character':'<character>','request_json':{'cmd':'generate','prompt':'walk forward','duration':2.0,'output_format':'kmb_v1'}}");
                case PoseGetCommand: return new JArray(
                    Example("Capture a pose at an absolute Timeline-global frame resolved from session.context or existing analysis.",
                        @"{'source':{'character':'<character>','timeline_frame_60':90}}"),
                    Example("Capture the original scene Animator's currently evaluated pose, independent of Timeline preview time.",
                        @"{'source':{'character':'<character>','mode':'scene_pose'},'full_data':true}"),
                    Example("Capture the Humanoid Avatar's stored skeleton rest pose.",
                        @"{'source':{'character':'<character>','mode':'skeleton_rest_pose'},'full_data':true}"));
                case PoseSetCommand: return Examples("Edit the root of the Pose slot returned by pose.get; position is in Character world space.",
                    @"{'pose':{'track':'<returned pose track>','index':0},'root':{'position':[0,1,0],'rotation':[0,0,0,1]}}");
                case GetGenerationCommand: return Examples("Poll using the exact request_id returned by generation or installation.",
                    @"{'request_id':'11111111-1111-1111-1111-111111111111'}");
                case CancelGenerationCommand: return Examples("Cancel using the exact active generation request_id.",
                    @"{'request_id':'11111111-1111-1111-1111-111111111111','reason':'User requested cancellation'}");
                case SessionClearCommand: return Examples("Clear the current runtime session while retaining persisted assets.", @"{}");
                default: throw new InvalidOperationException($"Command '{command}' is missing a help example.");
            }
        }

        private static JArray Examples(string description, string arguments) => new JArray(Example(description, arguments));
        private static JObject Example(string description, string arguments) => new JObject
        {
            ["description"] = description,
            ["arguments"] = JObject.Parse(arguments)
        };
    }
}
