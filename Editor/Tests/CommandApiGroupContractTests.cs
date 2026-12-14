using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using KimodoBridge.Editor;
using KimodoUnityBridge.Command;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace KimodoUnityBridge.Command.Tests
{
    /// <summary>
    /// Keeps the public command surface grouped by the three useful API workflows.
    /// These tests validate handle and schema composition without creating a strong
    /// runtime session dependency between otherwise independent commands.
    /// </summary>
    public sealed class CommandApiGroupContractTests
    {
        [Test]
        public void AnimatorStateSource_ResolvesNestedStateAndBlendTreeLeafByPath()
        {
            AnimatorStateMachine root = new AnimatorStateMachine { name = "Root" };
            AnimationClip walk = new AnimationClip { name = "Walk" };
            AnimationClip run = new AnimationClip { name = "Run" };
            BlendTree tree = null;
            try
            {
                AnimatorStateMachine locomotion = root.AddStateMachine("Locomotion");
                AnimatorState direct = locomotion.AddState("Walk");
                direct.motion = walk;

                MethodInfo findState = typeof(command_context).GetMethod(
                    "FindAnimatorState",
                    BindingFlags.Static | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(AnimatorStateMachine), typeof(string) },
                    null);
                Assert.That(findState, Is.Not.Null);
                AnimatorState resolved = (AnimatorState)findState.Invoke(null, new object[] { root, "Locomotion/Walk" });
                Assert.That(resolved, Is.SameAs(direct));
                Assert.That(resolved.motion, Is.SameAs(walk));

                tree = new BlendTree { name = "MoveTree" };
                tree.AddChild(walk);
                tree.AddChild(run);
                MethodInfo findMotion = typeof(command_context).GetMethod(
                    "FindBlendTreeMotion",
                    BindingFlags.Static | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(BlendTree), typeof(string) },
                    null);
                Assert.That(findMotion, Is.Not.Null);
                Assert.That(findMotion.Invoke(null, new object[] { tree, "1" }), Is.SameAs(run));
                Assert.That(findMotion.Invoke(null, new object[] { tree, "Walk" }), Is.SameAs(walk));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(tree);
                UnityEngine.Object.DestroyImmediate(walk);
                UnityEngine.Object.DestroyImmediate(run);
            }
        }

        [Test]
        public void AnimationClipInspectorApi_UsesOneTypedFactSourceAndReadsBackSettings()
        {
            Assert.That(typeof(AnimationClipInspector).IsAbstract && typeof(AnimationClipInspector).IsSealed, Is.True);
            Assert.That(typeof(AnimationClipInspector).GetFields(
                BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic), Is.Empty);
            Assert.That(typeof(AnimationClipInspection).IsSerializable, Is.False,
                "Inspector results must remain transient and must not become Unity asset data.");
            AnimationClip clip = new AnimationClip { frameRate = 30f };
            try
            {
                AnimationUtility.SetEditorCurve(
                    clip,
                    new EditorCurveBinding { path = string.Empty, type = typeof(Transform), propertyName = "RootT.x" },
                    AnimationCurve.Linear(0f, 0f, 1f, 2f));

                AnimationClipInspection before = AnimationClipInspector.Read(clip, includeConsumers: false);
                Assert.That(before.FrameRate, Is.EqualTo(30f));
                Assert.That(before.Curves.Count, Is.EqualTo(1));
                Assert.That(before.RootMotionCurves.Count, Is.EqualTo(1));
                Assert.That(before.RootDisplacementXZMeters, Is.EqualTo(2f).Within(0.001f));

                AnimationClipSettingsSnapshot written = AnimationClipInspector.WriteSettings(
                    clip,
                    loopTime: true,
                    rootMotionEnabled: true);
                AnimationClipInspection after = AnimationClipInspector.Read(clip, includeConsumers: false);
                Assert.That(written.LoopTime, Is.True);
                Assert.That(after.Settings.LoopTime, Is.True);
                Assert.That(after.Settings.RootMotionEnabled, Is.True);

                Assert.Throws<InvalidOperationException>(() => AnimationClipInspector.WriteSettings(
                    clip,
                    keepOriginalPositionXZ: false,
                    rootMotionEnabled: true));

                JObject commandShape = AnimationClipInspector.InspectJson(clip, includeConsumers: false);
                Assert.That(commandShape.Value<bool>("loop_time"), Is.True);
                Assert.That(commandShape.Value<bool>("root_motion_enabled"), Is.True);
                Assert.That(commandShape["consumers"], Is.Not.Null);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void Invoke_ValidatesInputSchemaAndPreservesDateFormattedStrings()
        {
            JObject malformedJson = JObject.Parse(command_dispatcher.Invoke("session.context", "{"));
            Assert.That(malformedJson.Value<bool>("ok"), Is.False);
            Assert.That(malformedJson["error"]?.Value<string>("code"), Is.EqualTo("invalid_argument"));

            JObject directMalformedJson = JObject.Parse(command_context.PoseGet("{"));
            Assert.That(directMalformedJson.Value<bool>("ok"), Is.False);
            Assert.That(directMalformedJson["error"]?.Value<string>("code"), Is.EqualTo("invalid_argument"));

            JObject unknownProperty = JObject.Parse(command_dispatcher.Invoke(
                "session.context",
                new JObject { ["unexpected"] = true }.ToString()));
            Assert.That(unknownProperty.Value<bool>("ok"), Is.False);
            Assert.That(unknownProperty["error"]?.Value<string>("code"), Is.EqualTo("invalid_argument"));
            Assert.That(unknownProperty["error"]?.Value<string>("message"), Does.Contain("unexpected"));

            JObject oldHistoryOption = JObject.Parse(command_dispatcher.Invoke(
                "session.context",
                new JObject { ["include_history"] = true }.ToString()));
            Assert.That(oldHistoryOption.Value<bool>("ok"), Is.False);
            Assert.That(oldHistoryOption["error"]?.Value<string>("code"), Is.EqualTo("invalid_argument"));

            JObject unknownInOutProperty = JObject.Parse(command_dispatcher.Invoke(
                "animation.generate",
                new JObject
                {
                    ["character"] = "test-character",
                    ["prompt"] = "walk",
                    ["duration_seconds"] = 1.0,
                    ["locomotion_mode"] = "in_place",
                    ["inside_source_clip"] = "completed",
                    ["inside_legacy_option"] = true
                }.ToString()));
            Assert.That(unknownInOutProperty.Value<bool>("ok"), Is.False);
            Assert.That(unknownInOutProperty["error"]?.Value<string>("code"), Is.EqualTo("invalid_argument"));
            Assert.That(unknownInOutProperty["error"]?.Value<string>("message"), Does.Contain("inside_legacy_option"));

            JObject unknownInOutSourceProperty = JObject.Parse(command_dispatcher.Invoke(
                "animation.generate",
                new JObject
                {
                    ["character"] = "test-character",
                    ["prompt"] = "walk",
                    ["duration_seconds"] = 1.0,
                    ["locomotion_mode"] = "in_place",
                    ["in_source_clip"] = "completed",
                    ["in_legacy_frame"] = 3
                }.ToString()));
            Assert.That(unknownInOutSourceProperty.Value<bool>("ok"), Is.False);
            Assert.That(unknownInOutSourceProperty["error"]?.Value<string>("code"), Is.EqualTo("invalid_argument"));
            Assert.That(unknownInOutSourceProperty["error"]?.Value<string>("message"), Does.Contain("in_legacy_frame"));

            JObject legacyGenerate = JObject.Parse(command_dispatcher.Invoke(
                "animation.generate",
                new JObject
                {
                    ["character"] = "test-character",
                    ["prompt"] = "walk",
                    ["duration_frames"] = 60,
                    ["duration_seconds"] = 1.0,
                    ["locomotion_mode"] = "in_place"
                }.ToString()));
            Assert.That(legacyGenerate.Value<bool>("ok"), Is.False);
            Assert.That(legacyGenerate["error"]?.Value<string>("code"), Is.EqualTo("invalid_argument"));
            Assert.That(legacyGenerate["error"]?.Value<string>("message"), Does.Contain("duration_frames"));

            JObject dateText = JObject.Parse(command_dispatcher.Invoke(
                "kimodo.help",
                new JObject { ["command"] = "2026-10-20T12:34:56Z" }.ToString()));
            Assert.That(dateText.Value<bool>("ok"), Is.False);
            Assert.That(dateText["error"]?.Value<string>("message"), Does.Contain("Unknown Kimodo command"));
        }

        [Test]
        public void TaskRetention_RemovesOldestTerminalTaskAndKeepsActiveTasks()
        {
            Type context = typeof(command_dispatcher).Assembly.GetType("KimodoUnityBridge.Command.command_context");
            MethodInfo trimOldest = context.GetMethod("TryRemoveOldestTerminalTaskLocked", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(trimOldest, Is.Not.Null);

            var tasks = new Dictionary<string, JObject>
            {
                ["active"] = new JObject { ["status"] = "running", ["started_at_utc"] = "2026-10-01T00:00:00Z" },
                ["newest"] = new JObject { ["status"] = "completed", ["started_at_utc"] = "2026-10-03T00:00:00Z" },
                ["oldest"] = new JObject { ["status"] = "failed", ["started_at_utc"] = "2026-10-02T00:00:00Z" }
            };

            bool removed = (bool)trimOldest.Invoke(null, new object[] { tasks, "completed", "failed" });

            Assert.That(removed, Is.True);
            Assert.That(tasks.ContainsKey("oldest"), Is.False);
            Assert.That(tasks.ContainsKey("newest"), Is.True);
            Assert.That(tasks.ContainsKey("active"), Is.True);
        }

        [Test]
        [Category("Pose")]
        public void PoseCommands_ShareThePoseReferenceContract()
        {
            JObject document = Definitions();
            JObject poseGet = Tool(document, "pose.get");
            JObject poseSet = Tool(document, "pose.set");
            JObject poseAnalysis = Tool(document, "pose.analysis");
            JObject animationAnalysis = Tool(document, "animation.analysis");
            JObject generation = Tool(document, "animation.generate");

            JObject poseReference = (JObject)poseGet["inputSchema"]["properties"]["source"];
            Assert.That(poseReference["properties"], Is.Not.Null);
            Assert.That(poseReference["required"], Is.Not.Null);
            CollectionAssert.Contains(((JArray)poseReference["required"]).Values<string>(), "character");
            CollectionAssert.AreEquivalent(new[] { "scene_pose", "skeleton_rest_pose" },
                ((JArray)poseReference["properties"]?["mode"]?["enum"]).Values<string>());
            Assert.That(poseReference["oneOf"]?.Values<JObject>().Count(), Is.EqualTo(3));
            Assert.That(poseReference["properties"]?["timeline_frame_60"]?.Value<string>("type"), Is.EqualTo("integer"));
            Assert.That(poseReference["properties"]?["timeline_time_seconds"], Is.Null);
            Assert.That(poseReference["properties"]?["clip_time_seconds"], Is.Null);

            AssertPosePropertyUsesTrackIndex(poseSet["inputSchema"]["properties"]["pose"]);
            Assert.That(((JArray)poseAnalysis["inputSchema"]?["required"]).Values<string>(), Does.Contain("character"));
            Assert.That(poseAnalysis["inputSchema"]?["anyOf"]?.Values<JObject>().Count(), Is.EqualTo(3));
            Assert.That(poseAnalysis["inputSchema"]?["properties"]?["constraints"], Is.Null);
            Assert.That(poseAnalysis["inputSchema"]?["properties"]?["source"], Is.Null);
            Assert.That(poseAnalysis["inputSchema"]?["properties"]?["character"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(poseAnalysis["inputSchema"]?["properties"]?["combine"]?["default"]?.Value<bool>(), Is.False);
            foreach (string targetName in new[] { "pose_targets", "root_targets", "effector_targets" })
            {
                Assert.That(generation["inputSchema"]?["properties"]?[targetName], Is.Not.Null, targetName);
                Assert.That(JToken.DeepEquals(
                    generation["inputSchema"]?["properties"]?[targetName],
                    poseAnalysis["inputSchema"]?["properties"]?[targetName]), Is.True, targetName);
            }
            JObject camera = (JObject)poseAnalysis["inputSchema"]?["properties"]?["camera"];
            Assert.That(camera, Is.Not.Null);
            Assert.That(JToken.DeepEquals(camera, animationAnalysis["inputSchema"]?["properties"]?["camera"]), Is.True);
            CollectionAssert.AreEquivalent(new[] { "targets", "scene" }, camera["properties"]?["scope"]?["enum"]?.Values<string>());
            Assert.That(camera["properties"]?["auto_frame"], Is.Null);
            Assert.That(camera["properties"]?["padding"]?.Value<string>("type"), Is.EqualTo("number"));
            foreach (string property in new[] { "scene_lighting", "show_skybox", "show_gizmos", "show_grid" })
            {
                Assert.That(camera["properties"]?[property]?.Value<string>("type"), Is.EqualTo("boolean"));
                Assert.That(camera["properties"]?[property]?["default"], Is.Null,
                    property + " must preserve the current SceneView state when omitted.");
            }
            Assert.That(camera["properties"]?["resolution"]?["minItems"]?.Value<int>(), Is.EqualTo(2));
            Assert.That(camera["properties"]?["resolution"]?["maxItems"]?.Value<int>(), Is.EqualTo(2));
            Assert.That(poseAnalysis["outputSchema"]?["properties"]?["image_path"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(poseAnalysis["outputSchema"]?["properties"]?["combine"]?.Value<string>("type"), Is.EqualTo("boolean"));
            Assert.That(poseAnalysis["outputSchema"]?["properties"]?["constraints"]?.Value<string>("type"), Is.EqualTo("array"));
            Assert.That(((JObject)poseAnalysis["outputSchema"]["properties"]).Property("request_id"), Is.Null);

            AssertPosePropertyUsesTrackIndex(generation["inputSchema"]?["properties"]?["pose_targets"]?["items"]);
            Assert.That(generation["inputSchema"]?["properties"]?["root_targets"]?["items"], Is.Not.Null);
            Assert.That(generation["inputSchema"]?["properties"]?["effector_targets"]?["items"], Is.Not.Null);
            Assert.That(generation["inputSchema"]?["properties"]?["effector_targets"]?["items"]?["properties"]?["joint"]?["enum"], Is.Not.Null);
            Assert.That(generation["inputSchema"]?["properties"]?["constraints"], Is.Null);
        }

        [Test]
        [Category("Capture")]
        public void AnimationAnalysis_IsSynchronousAndUsesSharedCameraContract()
        {
            JObject document = Definitions();
            JObject analyze = Tool(document, "animation.analysis");
            JObject poseAnalysis = Tool(document, "pose.analysis");

            JObject clips = (JObject)analyze["inputSchema"]?["properties"]?["clips"];
            Assert.That(clips?["minItems"]?.Value<int>(), Is.EqualTo(1));
            Assert.That(clips?["maxItems"]?.Value<int>(), Is.EqualTo(1));
            Assert.That(analyze["inputSchema"]?["properties"]?["resolution"]?["default"]?.Value<int>(), Is.EqualTo(1920));
            Assert.That(analyze["inputSchema"]?["properties"]?["picture"], Is.Null);
            Assert.That(analyze["inputSchema"]?["properties"]?["analysis_option"], Is.Null);
            Assert.That(JToken.DeepEquals(analyze["inputSchema"]?["properties"]?["camera"],
                poseAnalysis["inputSchema"]?["properties"]?["camera"]), Is.True);
            Assert.That(analyze["inputSchema"]?["properties"]?["camera"]?["properties"]?["auto_frame"], Is.Null);
            Assert.That(analyze["outputSchema"]?["properties"]?["request_id"], Is.Null);
            Assert.That(poseAnalysis["outputSchema"]?["properties"]?["request_id"], Is.Null);
            Assert.That(poseAnalysis["outputSchema"]?["properties"]?["image_path"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(poseAnalysis["outputSchema"]?["properties"]?["constraints"]?.Value<string>("type"), Is.EqualTo("array"));
            Assert.That(analyze["outputSchema"]?["properties"]?["pictures"]?["properties"]?["image_path"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(analyze["outputSchema"]?["properties"]?["pictures"]?["properties"]?["tile_count"]?.Value<string>("type"), Is.EqualTo("integer"));
            Assert.That(analyze["outputSchema"]?["properties"]?["clip"]?["properties"]?["motion_profile"]?["properties"]?["force_line"]?["properties"]?["phases"]?.Value<string>("type"), Is.EqualTo("array"));
        }

        [Test]
        [Category("Generation")]
        public void GenerationCommands_ShareRequestIdLifecycleContract()
        {
            JObject document = Definitions();
            JObject generate = Tool(document, "animation.generate");
            JObject get = Tool(document, "generation.get");
            JObject cancel = Tool(document, "generation.cancel");
            JObject rawCommand = Tool(document, "genrate_raw");
            JObject analyze = Tool(document, "animation.analysis");
            JObject mediaAnalysis = Tool(document, "pose.frommedia");
            JObject mediaInputSchema = (JObject)mediaAnalysis["inputSchema"];
            JObject retarget = Tool(document, "animation.retarget");

            Assert.That(generate["description"]?.Value<string>(), Does.Contain("genrate_raw"));
            AssertRequiredProperty(get, "request_id");
            AssertRequiredProperty(cancel, "request_id");
            Assert.That(get["inputSchema"]?["properties"]?["include_request_json"]?.Value<string>("type"), Is.EqualTo("boolean"));
            Assert.That(rawCommand["inputSchema"]?["properties"]?["request_json"], Is.Not.Null);
            Assert.That(rawCommand["inputSchema"]?["properties"]?["attachments_base64"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(rawCommand["inputSchema"]?["required"]?.Values<string>(), Does.Contain("request_json"));
            JObject analyzeClips = (JObject)analyze["inputSchema"]?["properties"]?["clips"];
            Assert.That(analyzeClips?.Value<int>("minItems"), Is.EqualTo(1));
            Assert.That(analyzeClips?.Value<int>("maxItems"), Is.EqualTo(1));
            Assert.That(analyzeClips?["items"]?["properties"]?["character"], Is.Not.Null);
            Assert.That(analyzeClips?["items"]?["properties"]?["clip"], Is.Not.Null);
            Assert.That(analyze["description"]?.Value<string>(), Does.Contain("one scene character"));
            Assert.That(document["tools"]?.Values<JObject>().Any(item => item.Value<string>("name") == "analysis.new"), Is.False);
            Assert.That(mediaAnalysis["inputSchema"]?["properties"]?["media_path"], Is.Not.Null);
            Assert.That(mediaAnalysis["inputSchema"]?["properties"]?["kmb_path"], Is.Not.Null);
            Assert.That(mediaAnalysis["inputSchema"]?["properties"]?["enable_camera"]?.Value<string>("type"), Is.EqualTo("boolean"));
            Assert.That(mediaAnalysis["inputSchema"]?["oneOf"]?.Children<JObject>().Count(), Is.EqualTo(2));
            Assert.That(mediaAnalysis["inputSchema"]?["oneOf"]?.Children<JObject>()
                .Any(branch => branch["required"]?.Values<string>().Contains("media_path") == true &&
                               branch["required"]?.Values<string>().Contains("character") == true), Is.True);
            Assert.That(mediaAnalysis["inputSchema"]?["oneOf"]?.Children<JObject>()
                .Any(branch => branch["required"]?.Values<string>().Contains("kmb_path") == true), Is.True);
            Assert.That(mediaAnalysis["inputSchema"]?["required"]?.Values<string>(), Is.Empty);
            Assert.That(CommandInputSchemaValidator.TryValidate(
                mediaInputSchema,
                JObject.Parse("{'kmb_path':'C:/data/motion.kmb'}"), out string kmbInputError), Is.True, kmbInputError);
            Assert.That(CommandInputSchemaValidator.TryValidate(
                mediaInputSchema,
                JObject.Parse("{'media_path':'C:/data/mocap.mp4','character':'hero'}"), out string mediaInputError), Is.True, mediaInputError);
            Assert.That(CommandInputSchemaValidator.TryValidate(
                mediaInputSchema,
                JObject.Parse("{'kmb_path':'C:/data/motion.kmb','media_path':'C:/data/mocap.mp4','character':'hero'}"), out _), Is.False);
            Assert.That(CommandInputSchemaValidator.TryValidate(
                mediaInputSchema,
                JObject.Parse("{'kmb_path':'C:/data/motion.kmb','wait_seconds':1}"), out _), Is.False);
            Assert.That(mediaAnalysis["outputSchema"]?["properties"]?["request_id"], Is.Not.Null);
            Assert.That(get["outputSchema"]?["properties"]?["poses"], Is.Null);
            Assert.That(get["outputSchema"]?["properties"]?["kmb_payload_base64"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(get["outputSchema"]?["properties"]?["backend_request_attachments_base64"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(get["outputSchema"]?["properties"]?["clip"]?.Value<string>("type"), Is.EqualTo("object"));
            Assert.That(get["outputSchema"]?["properties"]?["post_analysis"]?.Value<string>("type"), Is.EqualTo("object"));
            Assert.That(get["outputSchema"]?["properties"]?["analysis_schema_version"], Is.Null);
            Assert.That(get["outputSchema"]?["properties"]?["post_analysis"]?["properties"]?["analysis_path"]?.Value<string>("type"), Is.EqualTo("string"));
            JObject inputSchema = (JObject)generate["inputSchema"];
            JObject duration = (JObject)inputSchema["properties"]?["duration_seconds"];
            Assert.That(duration?.Value<double>("minimum"), Is.EqualTo(0.0166667).Within(1e-7));
            Assert.That(CommandInputSchemaValidator.TryValidate(duration, new JValue(0), out _), Is.False);
            Assert.That(inputSchema["properties"]?["duration_frames"], Is.Null);
            Assert.That(inputSchema["properties"]?["path"], Is.Null);
            Assert.That(inputSchema["properties"]?["loop"], Is.Null);
            Assert.That(inputSchema["properties"]?["generation"], Is.Null);
            Assert.That(inputSchema["properties"]?["output"], Is.Null);
            Assert.That(inputSchema["properties"]?["constraints"], Is.Null);
            Assert.That(inputSchema["properties"]?["loop_enabled"]?.Value<bool>("default"), Is.False);
            Assert.That(inputSchema["properties"]?["loop_window_frames"]?.Value<int>("default"), Is.EqualTo(30));
            Assert.That(inputSchema["properties"]?["loop_sample_count"]?.Value<int>("default"), Is.EqualTo(2));
            JObject seam = (JObject)inputSchema["properties"]?["loop_seam"];
            CollectionAssert.AreEquivalent(new[] { "positionX", "positionY", "positionZ", "RotationY" },
                seam?["items"]?["enum"]?.Values<string>());
            Assert.That(CommandInputSchemaValidator.TryValidate(seam, new JArray("pose"), out _), Is.False,
                "Loop pose continuity is intrinsic and must not be exposed as an optional channel.");
            Assert.That(inputSchema["properties"]?["speed_mps"]?["minimum"]?.Value<int>(), Is.EqualTo(0));
            Assert.That(inputSchema["properties"]?["distance_m"]?["minimum"]?.Value<int>(), Is.EqualTo(0));
            Assert.That(generate["inputSchema"]?["properties"]?["analyze"]?.Value<string>("type"), Is.EqualTo("boolean"));
            Assert.That(generate["inputSchema"]?["properties"]?["analyze"]?.Value<bool>("default"), Is.True);
            Assert.That(generate["inputSchema"]?["properties"]?["analysis_option"], Is.Null);
            Assert.That(retarget["inputSchema"]?["properties"]?["source_character"], Is.Not.Null);
            Assert.That(retarget["inputSchema"]?["properties"]?["animation"], Is.Not.Null);

            // The returned generation handle is the only required composition point;
            // polling and cancellation both consume exactly that handle.
            Assert.That(get["inputSchema"]["properties"]["request_id"].Value<string>("type"), Is.EqualTo("string"));
            Assert.That(cancel["inputSchema"]["properties"]["request_id"].Value<string>("type"), Is.EqualTo("string"));

            JObject travelExample = ((JArray)generate["examples"]).Values<JObject>()
                .Select(example => example["arguments"] as JObject)
                .Single(arguments => arguments.Value<string>("locomotion_mode") == "travel");
            Assert.That(travelExample["duration_seconds"], Is.Not.Null);
            Assert.That(travelExample["path_start_angle_degrees"], Is.Not.Null);
            Assert.That(travelExample["path_end_angle_degrees"], Is.Not.Null);

            JObject raw = Tool(document, "genrate_raw");
            AssertRequiredProperty(raw, "character");
            AssertRequiredProperty(raw, "request_json");
            Assert.That(raw["inputSchema"]?["properties"]?["request_json"]?["oneOf"], Is.Not.Null);
        }

        [Test]
        [Category("Generation")]
        public void FlatGeneration_NormalizationDerivesTravelDistanceAndMergesTargets()
        {
            Type context = typeof(command_dispatcher).Assembly.GetType("KimodoUnityBridge.Command.command_context");
            MethodInfo normalize = context.GetMethod("NormalizeFlatGenerateArguments", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo merge = context.GetMethod("MergeFlatTargets", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(normalize, Is.Not.Null);
            Assert.That(merge, Is.Not.Null);

            JObject arguments = FlatGenerationArguments();
            arguments["locomotion_mode"] = "travel";
            arguments["speed_mps"] = 1.2;
            arguments["path_start_angle_degrees"] = 0;
            arguments["path_end_angle_degrees"] = 15;
            arguments["pose_targets"] = new JArray(new JObject
            {
                ["frame"] = 30, ["track"] = "PlayerCharacter.Poses", ["index"] = 1
            });
            arguments["root_targets"] = new JArray(new JObject
            {
                ["frame"] = 30, ["position"] = new JArray(1, 0, 2), ["rotation"] = new JArray(0, 10, 0)
            });
            arguments["effector_targets"] = new JArray(new JObject
            {
                ["frame"] = 30, ["joint"] = "right_hand", ["position"] = new JArray(1, 1, 2)
            });

            JObject normalized = (JObject)InvokePrivate(normalize, arguments);
            Assert.That(normalized.Value<int>("duration_frames"), Is.EqualTo(120));
            Assert.That(normalized.Value<double>("distance_m_public"), Is.EqualTo(2.4).Within(1e-6));
            Assert.That(normalized["path"]?.Value<double>("distance"), Is.EqualTo(2.4).Within(1e-6));
            Assert.That(normalized["path"]?.Value<double>("start_angle"), Is.EqualTo(0).Within(1e-6));
            Assert.That(normalized["path"]?.Value<double>("end_angle"), Is.EqualTo(15).Within(1e-6));

            JArray merged = (JArray)InvokePrivate(merge, arguments);
            Assert.That(merged, Has.Count.EqualTo(1));
            Assert.That(merged[0]["pose"]?["track"]?.Value<string>(), Is.EqualTo("PlayerCharacter.Poses"));
            Assert.That(merged[0]["root"]?["position"]?.Count(), Is.EqualTo(3));
            Assert.That(merged[0]["root"]?["rotation"]?[1]?.Value<int>(), Is.EqualTo(10));
            Assert.That(merged[0]["effector"]?[0]?["joint"]?.Value<string>(), Is.EqualTo("right_hand"));
        }

        [Test]
        [Category("Generation")]
        public void FlatGeneration_CrossFieldRulesFailBeforeQueueing()
        {
            Type context = typeof(command_dispatcher).Assembly.GetType("KimodoUnityBridge.Command.command_context");
            MethodInfo normalize = context.GetMethod("NormalizeFlatGenerateArguments", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(normalize, Is.Not.Null);

            JObject inferredPath = FlatGenerationArguments();
            inferredPath["locomotion_mode"] = "travel";
            Assert.DoesNotThrow(() => normalize.Invoke(null, new object[] { inferredPath }));

            JObject mutuallyExclusive = FlatGenerationArguments();
            mutuallyExclusive["locomotion_mode"] = "travel";
            mutuallyExclusive["speed_mps"] = 1.2;
            mutuallyExclusive["distance_m"] = 2.4;
            mutuallyExclusive["path_start_angle_degrees"] = 0;
            mutuallyExclusive["path_end_angle_degrees"] = 0;
            Assert.That(InvokePrivateError(normalize, mutuallyExclusive).Message, Does.Contain("mutually exclusive"));

            JObject seamWithoutLoop = FlatGenerationArguments();
            seamWithoutLoop["loop_seam"] = new JArray("RotationY");
            Assert.That(InvokePrivateError(normalize, seamWithoutLoop).Message, Does.Contain("loop_enabled"));

            JObject travelPositionSeam = FlatGenerationArguments();
            travelPositionSeam["locomotion_mode"] = "travel";
            travelPositionSeam["loop_enabled"] = true;
            travelPositionSeam["loop_seam"] = new JArray("positionX", "RotationY");
            JObject normalized = (JObject)normalize.Invoke(null, new object[] { travelPositionSeam });
            CollectionAssert.AreEqual(new[] { "positionX", "RotationY" },
                normalized["loop"]?["seam_channels"]?.Values<string>());
            Assert.That(normalized["loop"]?["lock_pos"]?["x"]?.Value<bool>(), Is.True);
            Assert.That(normalized["loop"]?["lock_pos"]?["y"]?.Value<bool>(), Is.False);
            Assert.That(normalized["loop"]?["lock_pos"]?["z"]?.Value<bool>(), Is.False);

            JObject optionalPose = FlatGenerationArguments();
            optionalPose["loop_enabled"] = true;
            optionalPose["loop_seam"] = new JArray("pose");
            Assert.That(InvokePrivateError(normalize, optionalPose).Message, Does.Contain("Body pose continuity is always enabled"));

            JObject loopWithOut = FlatGenerationArguments();
            loopWithOut["loop_enabled"] = true;
            loopWithOut["out_source_clip"] = "WalkOut";
            Assert.That(InvokePrivateError(normalize, loopWithOut).Message, Does.Contain("out_source_clip"));
        }

        [Test]
        [Category("Generation")]
        public void FlatGeneration_ConflictingSameFrameChannelsAreRejected()
        {
            Type context = typeof(command_dispatcher).Assembly.GetType("KimodoUnityBridge.Command.command_context");
            MethodInfo merge = context.GetMethod("MergeFlatTargets", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(merge, Is.Not.Null);
            JObject arguments = FlatGenerationArguments();
            arguments["root_targets"] = new JArray(
                new JObject { ["frame"] = 12, ["position"] = new JArray(1, 0, 0) },
                new JObject { ["frame"] = 12, ["position"] = new JArray(2, 0, 0) });
            InvalidOperationException error = InvokePrivateError(merge, arguments);
            Assert.That(error.Message, Does.Contain("conflicts").And.Contain("frame 12"));
        }

        private static JObject FlatGenerationArguments()
        {
            return new JObject
            {
                ["character"] = "PlayerCharacter",
                ["prompt"] = "walk forward",
                ["duration_seconds"] = 2.0,
                ["locomotion_mode"] = "in_place"
            };
        }

        private static object InvokePrivate(MethodInfo method, params object[] arguments)
        {
            try
            {
                return method.Invoke(null, arguments);
            }
            catch (TargetInvocationException error) when (error.InnerException != null)
            {
                throw error.InnerException;
            }
        }

        private static InvalidOperationException InvokePrivateError(MethodInfo method, params object[] arguments)
        {
            return Assert.Throws<InvalidOperationException>(() => { InvokePrivate(method, arguments); });
        }

        [Test]
        [Category("Generation")]
        public void PlayableClip_ExposesFullAnalysisToggleEnabledByDefault()
        {
            KimodoBridge.KimodoPlayableClip clip = ScriptableObject.CreateInstance<KimodoBridge.KimodoPlayableClip>();
            try
            {
                Assert.That(clip.analyzeAfterGeneration, Is.True);
                var serialized = new SerializedObject(clip);
                Assert.That(serialized.FindProperty("analyzeAfterGeneration"), Is.Not.Null,
                    "The Inspector needs a serialized setting so command and UI generation can share the same choice.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        [Category("Generation")]
        public void PointConstraintShape_UsesOptionalDataToSelectChannels()
        {
            AssertPointShapeValid(new JObject { ["frame"] = 0, ["pose"] = new JObject { ["track"] = "P", ["index"] = 0 } });
            AssertPointShapeValid(new JObject { ["frame"] = 0, ["root"] = Position() });
            InvalidOperationException effectOnly = Assert.Throws<InvalidOperationException>(() =>
                ValidatePointShape(new JObject { ["frame"] = 0, ["effector"] = new JArray(new JObject { ["joint"] = "right_hand", ["position"] = new JArray(1, 2, 3) }) }));
            Assert.That(effectOnly.Message, Does.Contain("explicit root context"));
            AssertPointShapeValid(new JObject { ["frame"] = 0, ["root"] = Position(), ["effector"] = new JArray(new JObject { ["joint"] = "right_hand", ["position"] = new JArray(1, 2, 3) }) });
            AssertPointShapeValid(new JObject { ["frame"] = 0, ["pose"] = new JObject(), ["effector"] = new JArray(new JObject { ["joint"] = "right_hand", ["position"] = new JArray(1, 2, 3) }) });
            InvalidOperationException jointOnly = Assert.Throws<InvalidOperationException>(() =>
                ValidatePointShape(new JObject
                {
                    ["frame"] = 0,
                    ["root"] = Position(),
                    ["effector"] = new JArray(new JObject { ["joint"] = "right_hand" })
                }));
            Assert.That(jointOnly.Message, Does.Contain("requires position or rotation"));
            AssertPointShapeValid(new JObject
            {
                ["frame"] = 0,
                ["pose"] = new JObject { ["track"] = "P", ["index"] = 0 },
                ["root"] = Position(),
                ["effector"] = new JArray(new JObject { ["joint"] = "right_hand", ["position"] = new JArray(1, 2, 3) })
            });

            InvalidOperationException empty = Assert.Throws<InvalidOperationException>(
                () => ValidatePointShape(new JObject { ["frame"] = 0 }));
            Assert.That(empty.Message, Does.Contain("pose or root"));
            InvalidOperationException typeTag = Assert.Throws<InvalidOperationException>(
                () => ValidatePointShape(new JObject { ["frame"] = 0, ["type"] = "root2d", ["root"] = Position() }));
            Assert.That(typeTag.Message, Does.Contain("type is not used"));
        }

        [Test]
        [Category("Other")]
        public void OtherCommands_AreDiscoverableAsIndependentContracts()
        {
            JObject document = Definitions();
            Assert.That(((JArray)document["tools"]).Values<JObject>()
                .Any(tool => tool.Value<string>("name") == "scene.context"), Is.False,
                "The destructive API rename must not retain scene.context as an alias.");
            JObject oldContextCommand = JObject.Parse(command_dispatcher.Invoke("scene.context", "{}"));
            Assert.That(oldContextCommand["error"]?["code"]?.Value<string>(), Is.EqualTo("unknown_command"));
            Assert.That(typeof(KimodoUnityBridge.Api.Session).GetMethod("Context"), Is.Not.Null,
                "C# callers use Api.Session.Context for the renamed command.");

            string[] names =
            {
                "kimodo.help",
                "server.install",
                "session.context",
                "session.history",
                "session.clear",
                "animation.analysis"
            };

            foreach (string name in names)
            {
                JObject command = Tool(document, name);
                Assert.That(command["inputSchema"], Is.Not.Null, name);
                Assert.That(command["examples"], Is.TypeOf<JArray>(), name);
                foreach (JObject example in ((JArray)command["examples"]).Values<JObject>())
                    Assert.That(example["arguments"], Is.TypeOf<JObject>(), name);
            }

            JObject sessionContext = Tool(document, "session.context");
            Assert.That(sessionContext["inputSchema"]?["additionalProperties"]?.Value<bool>(), Is.False);
            Assert.That(sessionContext["inputSchema"]?["properties"]?["timeline_path"]?["type"]?.Value<string>(), Is.EqualTo("string"));
            CollectionAssert.AreEquivalent(
                new[] { "characters", "clips", "timeline", "tasks" },
                sessionContext["inputSchema"]?["properties"]?["details"]?["items"]?["enum"]?.Values<string>());
            Assert.That(sessionContext["description"]?.Value<string>(), Does.Contain("active scene and Timeline"));
            Assert.That(sessionContext["documentation"]?["result_notes"]?.Values<string>()
                .Any(note => note.Contains("Only requested detail groups are built and returned")), Is.True);
            Assert.That(sessionContext["outputSchema"]?["properties"]?["session"]?["properties"]?["session_id"]?["type"]?.Value<string>(), Is.EqualTo("string"));
            Assert.That(sessionContext["outputSchema"]?["properties"]?["session"]?["properties"]?["status"]?["enum"]?.Values<string>(),
                Is.EquivalentTo(new[] { "ready", "running", "invalid" }));
            Assert.That(sessionContext["outputSchema"]?["properties"]?["details"]?["properties"]?["tasks"], Is.Not.Null);
            Assert.That(sessionContext["outputSchema"]?["properties"]?["opened_timeline"], Is.Not.Null);
            JObject sessionHistory = Tool(document, "session.history");
            Assert.That(sessionHistory["inputSchema"]?["properties"]?["scope"]?["enum"]?.Values<string>(),
                Is.EquivalentTo(new[] { "session", "global" }));
            Assert.That(sessionHistory["inputSchema"]?["properties"]?["historybegin"]?["type"]?.Value<string>(), Is.EqualTo("integer"));
            Assert.That(sessionHistory["inputSchema"]?["properties"]?["historyend"]?["type"]?.Value<string>(), Is.EqualTo("integer"));
            Assert.That(sessionHistory["outputSchema"]?["properties"]?["history"]?["properties"]?["operations"]?["items"]?["properties"]?["input"], Is.Not.Null);
            Assert.That(sessionHistory["outputSchema"]?["properties"]?["history"]?["properties"]?["sessions"]?["items"]?["properties"]?["operation_count"], Is.Not.Null);
            Assert.That(Tool(document, "session.clear")["inputSchema"]["required"], Is.Null.Or.Empty);

            JObject poseGet = Tool(document, "pose.get");
            Assert.That(poseGet["outputSchema"]?["properties"]?["character_root"]?["properties"]?["position"]?["type"]?.Value<string>(), Is.EqualTo("array"));
            Assert.That(poseGet["outputSchema"]?["properties"]?["character_root"]?["properties"]?["rotation"]?["maxItems"]?.Value<int>(), Is.EqualTo(4));
            Assert.That(poseGet["description"]?.Value<string>(), Does.Contain("data.root is the sampled Pose root channel"));
        }

        [Test]
        [Category("Generation")]
        public void DirectApi_ExposesNamespaceOperationsWithoutCommandLookup()
        {
            Assert.That(typeof(KimodoUnityBridge.Api.Animation).GetMethod("Generate"), Is.Not.Null);
            Assert.That(typeof(KimodoUnityBridge.Api.Animation).GetMethod("GenerateAsync"), Is.Not.Null);
            Assert.That(typeof(KimodoUnityBridge.Api.Generation).GetMethod("Get"), Is.Not.Null);
            Assert.That(typeof(KimodoUnityBridge.Api.Pose).GetMethod("FromMedia"), Is.Not.Null);
            Assert.That(typeof(KimodoUnityBridge.Api.Pose).GetMethod("FromMediaAsync"), Is.Not.Null);
            Assert.That(typeof(KimodoUnityBridge.Api.Pose).GetMethod("Set"), Is.Not.Null);
            Assert.That(typeof(KimodoUnityBridge.Api.Clip).GetMethod("Inspect"), Is.Not.Null);
        }

        [Test]
        [Category("Other")]
        public void EveryCommand_PublishesItsTopLevelOutputContract()
        {
            JObject document = Definitions();
            foreach (JObject command in ((JArray)document["tools"]).Values<JObject>())
            {
                JObject output = command["outputSchema"] as JObject;
                Assert.That(output, Is.Not.Null, command.Value<string>("name"));
                Assert.That(output["properties"]?["ok"]?.Value<string>("type"), Is.EqualTo("boolean"));
                Assert.That(output["properties"]?["error"], Is.Not.Null);
                CollectionAssert.Contains(output["required"].Values<string>(), "ok");
            }

            JObject generate = Tool(document, "animation.generate");
            Assert.That(generate["outputSchema"]?["properties"]?["request_id"], Is.Not.Null);
            Assert.That(generate["outputSchema"]?["properties"]?["check"], Is.Not.Null);
            Assert.That(generate["outputSchema"]?["properties"]?["warnings"]?["type"]?.Value<string>(), Is.EqualTo("array"));
            Assert.That(Tool(document, "generation.get")["outputSchema"]?["properties"]?["post_analysis"], Is.Not.Null);
            Assert.That(generate["outputSchema"]?["properties"]?["model"], Is.Null);
            Assert.That(generate["outputSchema"]?["properties"]?["constraints"], Is.Null);

            JObject install = Tool(document, "server.install");
            CollectionAssert.AreEquivalent(
                new[] { "ok", "error", "request_id", "status" },
                ((JObject)install["outputSchema"]["properties"]).Properties().Select(property => property.Name));

            JObject poll = Tool(document, "generation.get");
            Assert.That(poll["outputSchema"]?["properties"]?["clip"], Is.Not.Null);
            Assert.That(poll["outputSchema"]?["properties"]?["asset_path"], Is.Null);
            Assert.That(poll["outputSchema"]?["properties"]?["clip"]?["properties"]?["asset_path"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(poll["outputSchema"]?["properties"]?["clip"]?["properties"]?["end_timeline_frame_60_exclusive"]?.Value<string>("type"), Is.EqualTo("integer"));
            Assert.That(poll["outputSchema"]?["properties"]?["clip"]?["properties"]?["duration_frames"], Is.Null);

            JObject cancel = Tool(document, "generation.cancel");
            CollectionAssert.AreEquivalent(
                new[] { "ok", "error", "request_id", "status", "stage", "message", "canceled", "clip" },
                ((JObject)cancel["outputSchema"]["properties"]).Properties().Select(property => property.Name));

            JObject analyze = Tool(document, "animation.analysis");
            Assert.That(analyze["outputSchema"]?["properties"]?["analysis_schema_version"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(analyze["outputSchema"]?["properties"]?["picture"], Is.Null);
            Assert.That(analyze["outputSchema"]?["properties"]?["clip"]?["properties"]?["analysis_id"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(analyze["outputSchema"]?["properties"]?["clip"]?["properties"]?["session_id"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(analyze["outputSchema"]?["properties"]?["clip"]?["properties"]?["analysis_schema_version"], Is.Null);
            JObject rootTrajectorySchema = analyze["outputSchema"]?["properties"]?["clip"]?["properties"]?["root_trajectory"] as JObject;
            Assert.That(rootTrajectorySchema?["properties"]?["duration_frames_60"]?.Value<string>("type"), Is.EqualTo("integer"));
            Assert.That(rootTrajectorySchema?["properties"]?["sample_span_frames_60"]?.Value<string>("type"), Is.EqualTo("integer"));
            Assert.That(rootTrajectorySchema?["properties"]?["duration_frames"], Is.Null);
            Assert.That(rootTrajectorySchema?["properties"]?["sample_span_frames"], Is.Null);
            JObject phaseProperties = analyze["outputSchema"]?["properties"]?["clip"]?["properties"]?["phase_track"]?["items"]?["properties"] as JObject;
            Assert.That(phaseProperties?["duration_frames_60"]?.Value<string>("type"), Is.EqualTo("integer"));
            Assert.That(phaseProperties?["duration_frames"], Is.Null);
            JObject footContactProperties = analyze["outputSchema"]?["properties"]?["clip"]?["properties"]?["foot_contacts"]?["items"]?["properties"] as JObject;
            Assert.That(footContactProperties?["timeline_frame_60"], Is.Not.Null);
            Assert.That(footContactProperties?["duration_frames_60"], Is.Not.Null);
            Assert.That(footContactProperties?["frame"], Is.Null);
            Assert.That(footContactProperties?["duration_frames"], Is.Null);
            Assert.That(analyze["outputSchema"]?["properties"]?["pictures"]?["properties"]?["title"], Is.Not.Null);
            Assert.That(analyze["outputSchema"]?["properties"]?["pictures"]?["properties"]?["header_height"], Is.Not.Null);

            JObject poll2 = Tool(document, "generation.get");
            Assert.That(poll2["outputSchema"]?["properties"]?["animation_id"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(analyze["outputSchema"]?["properties"]?["pictures"]?["properties"]?["images"], Is.Not.Null);

            JObject error = (JObject)poll2["outputSchema"]["properties"]["error"];
            Assert.That(error.Value<string>("type"), Is.EqualTo("object"));
            Assert.That(error["oneOf"], Is.Null);

            JObject poseSet = Tool(document, "pose.set");
            Assert.That(poseSet.Value<string>("description"), Does.Not.Contain("Compatibility alias"));
            Assert.That(poseSet["documentation"]?.Value<string>("when_to_use"), Does.Contain("Update the root transform"));
        }

        [Test]
        [Category("Other")]
        public void LegacyCommandSignatures_AreNotRegisteredOrDispatched()
        {
            JObject document = Definitions();
            string[] names = ((JArray)document["tools"]).Values<JObject>()
                .Select(command => command.Value<string>("name")).ToArray();
            string[] legacyNames =
            {
                "kimodo_help", "scene_context", "kimodo_install_server", "kimodo_generate_animation",
                "animation_analyze", "analysis_video", "analysis_picture", "transform_capture",
                "animation.analyze", "analysis.new", "analysis.video", "analysis.picture", "capture.scene", "capture.clip",
                "capture.transform", "capture.animclip", "pose.test", "transform.capture.get",
                "capture.scene.get", "capture.transform.get", "capture.clip.get",
                "kimodo_retarget_animation", "pose_get", "pose_test", "pose_set",
                "pose_set_root_transform", "pose_set_muscle", "kimodo_get_generation",
                "kimodo_cancel_generation", "session_clear"
            };

            foreach (string legacyName in legacyNames)
            {
                CollectionAssert.DoesNotContain(names, legacyName, legacyName);
                JObject response = JObject.Parse(command_dispatcher.Invoke(legacyName, "{}"));
                Assert.That(response["error"]?.Value<string>("code"), Is.EqualTo("unknown_command"), legacyName);
            }
        }

        [Test]
        [Category("Other")]
        public void PackagedHelpJson_MatchesLiveOutputSchemas()
        {
            const string helpPath = "Packages/com.unity.kimodo_unity_motion_tools/Command/help.json";
            TextAsset help = AssetDatabase.LoadAssetAtPath<TextAsset>(helpPath);
            Assert.That(help, Is.Not.Null, helpPath);
            JObject packaged = JObject.Parse(help.text);
            JObject live = Definitions();

            foreach (JObject command in ((JArray)live["tools"]).Values<JObject>())
            {
                JObject packagedCommand = Tool(packaged, command.Value<string>("name"));
                Assert.That(
                    JToken.DeepEquals(command["outputSchema"], packagedCommand["outputSchema"]),
                    Is.True,
                    command.Value<string>("name"));
            }

            JObject liveGeneration = Tool(live, "animation.generate");
            JObject packagedGeneration = Tool(packaged, "animation.generate");
            Assert.That(JToken.DeepEquals(
                liveGeneration["inputSchema"]?["properties"]?["analyze"],
                packagedGeneration["inputSchema"]?["properties"]?["analyze"]), Is.True,
                "The packaged help must expose the same analyze switch and default as the live schema.");
            foreach (string property in new[]
            {
                "duration_seconds", "locomotion_mode", "speed_mps", "distance_m", "path_start_angle_degrees",
                "path_end_angle_degrees", "loop_enabled", "loop_seam", "pose_targets", "root_targets",
                "effector_targets", "in_source_clip", "in_source_state", "out_source_clip", "out_source_state",
                "inside_source_clip", "inside_source_state", "output_mode",
                "output_folder", "output_name"
            })
            {
                Assert.That(JToken.DeepEquals(
                    liveGeneration["inputSchema"]?["properties"]?[property],
                    packagedGeneration["inputSchema"]?["properties"]?[property]), Is.True, property);
            }
            foreach (string property in new[] { "duration_frames", "loop", "path", "generation", "output", "constraints", "raw_instruction", "variants" })
            {
                Assert.That(liveGeneration["inputSchema"]?["properties"]?[property], Is.Null, property);
                Assert.That(packagedGeneration["inputSchema"]?["properties"]?[property], Is.Null, property);
            }
            JObject postAnalysis = (JObject)Tool(live, "generation.get")["outputSchema"]?["properties"]?["post_analysis"]?["properties"];
            Assert.That(postAnalysis["analysis_path"]?.Value<string>("type"), Is.EqualTo("string"));
            Assert.That(postAnalysis["result"], Is.Null,
                "The full animation.analysis payload is persisted separately instead of being embedded in generation.get.");
            Assert.That(JToken.DeepEquals(postAnalysis,
                Tool(packaged, "generation.get")["outputSchema"]?["properties"]?["post_analysis"]?["properties"]), Is.True);
        }

        [Test]
        [Category("Other")]
        public void HelpCompactModels_RetainsSelectionFieldsAndOmitsRuntimeDetails()
        {
            JObject help = Tool(Definitions(), "kimodo.help");
            Assert.That(help["inputSchema"]?["properties"]?["compact"]?.Value<string>("type"), Is.EqualTo("boolean"));
            Assert.That(help["inputSchema"]?["properties"]?["compact"]?.Value<bool>("default"), Is.False);
            TextAsset helpAsset = AssetDatabase.LoadAssetAtPath<TextAsset>("Packages/com.unity.kimodo_unity_motion_tools/Command/help.json");
            Assert.That(helpAsset, Is.Not.Null);
            JObject packagedHelp = Tool(JObject.Parse(helpAsset.text), "kimodo.help");
            Assert.That(JToken.DeepEquals(help["inputSchema"]?["properties"]?["compact"],
                packagedHelp["inputSchema"]?["properties"]?["compact"]), Is.True);

            Type context = typeof(command_dispatcher).Assembly.GetType("KimodoUnityBridge.Command.command_context");
            MethodInfo compactModels = context.GetMethod("CompactModelConfigurations", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(compactModels, Is.Not.Null);

            var source = new JObject
            {
                ["status"] = "done",
                ["models_root"] = "C:/models",
                ["default"] = new JObject { ["model"] = "walk", ["text_encoder_model"] = "high_precision" },
                ["configs"] = new JArray
                {
                    new JObject
                    {
                        ["model"] = "walk",
                        ["text_encoder_model"] = "high_precision",
                        ["default"] = true,
                        ["backend"] = "cuda",
                        ["source_fps"] = 30
                    },
                    new JObject
                    {
                        ["model"] = "walk",
                        ["text_encoder_model"] = "high_performance",
                        ["default"] = false,
                        ["backend"] = "cuda",
                        ["source_fps"] = 30
                    }
                }
            };

            JObject compact = (JObject)compactModels.Invoke(null, new object[] { source });
            Assert.That(compact.Properties().Select(property => property.Name), Is.EquivalentTo(new[] { "default", "count", "configs" }));
            Assert.That(compact["count"]?.Value<int>(), Is.EqualTo(2));
            Assert.That(JToken.DeepEquals(compact["default"], source["default"]), Is.True);
            JArray configs = (JArray)compact["configs"];
            Assert.That(configs.Count, Is.EqualTo(2));
            Assert.That(configs[0].Children<JProperty>().Select(property => property.Name),
                Is.EquivalentTo(new[] { "model", "text_encoder_model", "default" }));
            Assert.That(configs[0]["model"]?.Value<string>(), Is.EqualTo("walk"));
            Assert.That(configs[0]["text_encoder_model"]?.Value<string>(), Is.EqualTo("high_precision"));
            Assert.That(configs[0]["default"]?.Value<bool>(), Is.True);
            Assert.That(configs[0]["backend"], Is.Null);
            Assert.That(source["configs"][0]["backend"]?.Value<string>(), Is.EqualTo("cuda"));
        }

        [Test]
        [Category("Generation")]
        public void AsyncResponseNormalization_RemovesEchoAndUsesOneLifecycleShape()
        {
            Type context = typeof(command_dispatcher).Assembly.GetType("KimodoUnityBridge.Command.command_context");
            MethodInfo installNormalizer = context.GetMethod("NormalizeInstallStatus", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo generationNormalizer = context.GetMethod("NormalizeGenerationStatus", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo cancellationNormalizer = context.GetMethod("BuildCancellationStatus", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(installNormalizer, Is.Not.Null);
            Assert.That(generationNormalizer, Is.Not.Null);
            Assert.That(cancellationNormalizer, Is.Not.Null);

            var installSource = new JObject
            {
                ["task_id"] = "install:123",
                ["status"] = "loading",
                ["progress"] = "0/0",
                ["eta_seconds"] = 30
            };
            JObject install = (JObject)installNormalizer.Invoke(null, new object[] { installSource, "install:123" });
            Assert.That(install.Value<string>("request_id"), Is.EqualTo("install:123"));
            Assert.That(install.Value<string>("status"), Is.EqualTo("running"));
            Assert.That(install["task_id"], Is.Null);
            Assert.That(install["progress"], Is.Null);

            var completedSource = new JObject
            {
                ["status"] = "completed",
                ["backend_request_json"] = new JObject { ["cmd"] = "generate" },
                ["backend_request_attachments_base64"] = "AQIDBA==",
                ["error"] = string.Empty,
                ["prompt"] = "walk",
                ["seed"] = 123,
                ["path"] = "Assets/Walk.anim",
                ["animation"] = "Walk",
                ["character"] = "Ada",
                ["start_timeline_frame_60"] = 240,
                ["duration_frames"] = 120,
                ["inout_sampling"] = new JObject { ["mode"] = "outside" }
            };
            JObject completed = (JObject)generationNormalizer.Invoke(null, new object[] { completedSource, "request-123", false });
            Assert.That(completed.Value<string>("request_id"), Is.EqualTo("request-123"));
            Assert.That(completed["prompt"], Is.Null);
            Assert.That(completed.Value<int>("seed"), Is.EqualTo(123));
            Assert.That(completed["path"], Is.Null);
            Assert.That(completed["animation"], Is.Null);
            Assert.That(completed["error"], Is.Null);
            Assert.That(completed["clip"]?.Value<string>("name"), Is.EqualTo("Walk"));
            Assert.That(completed["clip"]?.Value<string>("asset_path"), Is.EqualTo("Assets/Walk.anim"));
            Assert.That(completed["clip"]?.Value<int>("end_timeline_frame_60_exclusive"), Is.EqualTo(360));
            Assert.That(completed["clip"]?["duration_frames"], Is.Null);
            Assert.That(completed["inout_sampling"]?["mode"]?.Value<string>(), Is.EqualTo("outside"));
            Assert.That(completed["backend_request_json"], Is.Null);
            Assert.That(completed["backend_request_attachments_base64"], Is.Null);

            JObject replayable = (JObject)generationNormalizer.Invoke(null, new object[] { completedSource, "request-123", true });
            Assert.That(replayable["backend_request_json"]?["cmd"]?.Value<string>(), Is.EqualTo("generate"));
            Assert.That(replayable.Value<string>("backend_request_attachments_base64"), Is.EqualTo("AQIDBA=="));

            var canonicalSource = new JObject
            {
                ["status"] = "completed",
                ["clip"] = new JObject
                {
                    ["name"] = "Walk",
                    ["character"] = "Ada",
                    ["asset_path"] = "Assets/Walk.anim",
                    ["start_timeline_frame_60"] = 240,
                    ["end_timeline_frame_60_exclusive"] = 360
                },
                ["inout_sampling"] = new JObject { ["mode"] = "outside" }
            };
            JObject canonical = (JObject)generationNormalizer.Invoke(null, new object[] { canonicalSource, "request-789", false });
            Assert.That(JToken.DeepEquals(canonical["clip"], canonicalSource["clip"]), Is.True);
            Assert.That(canonical["path"], Is.Null);
            Assert.That(canonical["animation"], Is.Null);
            Assert.That(canonical["inout_sampling"]?["mode"]?.Value<string>(), Is.EqualTo("outside"));

            JObject canceled = (JObject)cancellationNormalizer.Invoke(null, new object[]
            {
                completed,
                "request-123",
                true
            });
            CollectionAssert.AreEquivalent(
                new[] { "request_id", "status", "stage", "message", "canceled", "clip" },
                canceled.Properties().Select(property => property.Name));
            Assert.That(canceled.Value<bool>("canceled"), Is.True);
            Assert.That(canceled["clip"]?["end_timeline_frame_60_exclusive"]?.Value<int>(), Is.EqualTo(360));

            JObject failed = (JObject)generationNormalizer.Invoke(null, new object[]
            {
                new JObject { ["status"] = "failed", ["error"] = "backend unavailable" },
                "request-456",
                false
            });
            Assert.That(failed["error"]?.Value<string>("code"), Is.EqualTo("generation_failed"));
            Assert.That(failed["error"]?.Value<string>("message"), Is.EqualTo("backend unavailable"));
        }

        [Test]
        [Category("Generation")]
        public void PostGenerationAnalysisStatus_KeepsAnalysisOutcomeSeparate()
        {
            Type context = typeof(command_dispatcher).Assembly.GetType("KimodoUnityBridge.Command.command_context");
            MethodInfo builder = context.GetMethod("BuildPostAnalysisStatus", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(builder, Is.Not.Null);

            var completedPayload = new KimodoEditorGenerationResult
            {
                PostAnalysisJson = "{\"analysis_schema_version\":1,\"clip\":{\"name\":\"PickUp\"}}"
            };
            JObject completed = (JObject)builder.Invoke(null, new object[]
            {
                completedPayload, KimodoEditorGenerationJobStatus.Completed, null, Guid.Empty
            });
            Assert.That(completed.Value<string>("status"), Is.EqualTo("failed"));
            Assert.That(completed["analysis_path"], Is.Null,
                "A full post-analysis result must be written to a session file before it is exposed.");
            Assert.That(completed["error"]?.Value<string>("code"), Is.EqualTo("post_analysis_path_unavailable"));

            var failedPayload = new KimodoEditorGenerationResult { PostAnalysisError = "picture render failed" };
            JObject failed = (JObject)builder.Invoke(null, new object[]
            {
                failedPayload, KimodoEditorGenerationJobStatus.Completed, null, Guid.Empty
            });
            Assert.That(failed.Value<string>("status"), Is.EqualTo("failed"));
            Assert.That(failed["error"]?.Value<string>("code"), Is.EqualTo("post_analysis_failed"));

            JObject skipped = (JObject)builder.Invoke(null, new object[]
            {
                new KimodoEditorGenerationResult(), KimodoEditorGenerationJobStatus.Canceled, null, Guid.Empty
            });
            Assert.That(skipped.Value<string>("status"), Is.EqualTo("skipped"));

            JObject explicitlySkipped = (JObject)builder.Invoke(null, new object[]
            {
                new KimodoEditorGenerationResult { PostAnalysisSkipped = true },
                KimodoEditorGenerationJobStatus.Completed,
                null,
                Guid.Empty
            });
            Assert.That(explicitlySkipped.Value<string>("status"), Is.EqualTo("skipped"));
        }

        private static JObject Definitions()
        {
            return JObject.Parse(command_dispatcher.GetCommandDefinitionsJson());
        }

        private static JObject Tool(JObject document, string name)
        {
            JObject tool = ((JArray)document["tools"]).Values<JObject>()
                .SingleOrDefault(item => string.Equals(item.Value<string>("name"), name, StringComparison.Ordinal));
            Assert.That(tool, Is.Not.Null, $"Missing command definition: {name}");
            return tool;
        }

        private static void AssertRequiredProperty(JObject command, string name)
        {
            CollectionAssert.Contains(
                ((JArray)command["inputSchema"]["required"]).Values<string>(), name,
                $"{command.Value<string>("name")} must require {name}");
        }

        private static void AssertPosePropertyUsesTrackIndex(JToken property)
        {
            Assert.That(property, Is.Not.Null);
            Assert.That(property["properties"]?["track"]?["type"]?.Value<string>(), Is.EqualTo("string"));
            Assert.That(property["properties"]?["index"]?["type"]?.Value<string>(), Is.EqualTo("integer"));
            CollectionAssert.Contains(((JArray)property["required"]).Values<string>(), "track");
            CollectionAssert.Contains(((JArray)property["required"]).Values<string>(), "index");
        }

        private static JObject Position() => new JObject { ["position"] = new JArray(1f, 2f, 3f) };

        private static void AssertPointShapeValid(JObject value) => Assert.DoesNotThrow(() => ValidatePointShape(value));

        private static void ValidatePointShape(JObject value)
        {
            Type context = typeof(command_dispatcher).Assembly.GetType("KimodoUnityBridge.Command.command_context");
            MethodInfo validator = context?.GetMethod("ValidatePointConstraintShape", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(validator, Is.Not.Null);
            try
            {
                validator.Invoke(null, new object[] { value, 0 });
            }
            catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException validationError)
            {
                throw validationError;
            }
        }
    }
}
