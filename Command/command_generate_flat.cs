using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using KimodoBridge;

namespace KimodoUnityBridge.Command
{
    internal static partial class command_context
    {
        /// <summary>
        /// Converts the public UI-oriented generation contract to the legacy
        /// internal request shape consumed by the existing generation pipeline.
        /// The legacy shape is deliberately kept private to the command boundary.
        /// </summary>
        private static JObject NormalizeFlatGenerateArguments(JObject arguments)
        {
            if (arguments == null) throw new InvalidOperationException("Generation arguments are required.");
            string[] removedFields = { "duration_frames", "loop", "path", "generation", "output", "constraints", "raw_instruction", "variants" };
            string removed = removedFields.FirstOrDefault(name => arguments.Property(name) != null);
            if (removed != null)
                throw new InvalidOperationException($"{removed} is no longer accepted by animation.generate; use the flattened UI field names.");
            string character = RequiredStringValue(arguments, "character");
            string prompt = RequiredStringValue(arguments, "prompt");
            if (string.IsNullOrWhiteSpace(prompt)) throw new InvalidOperationException("prompt must not be empty.");

            double durationSeconds = ReadFiniteDouble(arguments["duration_seconds"], "duration_seconds");
            int durationFrames = KimodoFrameTimeUtility.SecondsToFrameCount(
                (float)durationSeconds, (float)SessionFrameRate);
            if (durationFrames < 1) throw new InvalidOperationException("duration_seconds must produce at least one 60 FPS frame.");

            string locomotionMode = arguments.Value<string>("locomotion_mode")?.Trim();
            if (locomotionMode != "in_place" && locomotionMode != "travel")
                throw new InvalidOperationException("locomotion_mode must be in_place or travel.");

            bool hasSpeed = arguments.Property("speed_mps") != null;
            bool hasDistance = arguments.Property("distance_m") != null;
            double speed = hasSpeed ? ReadFiniteDouble(arguments["speed_mps"], "speed_mps") : 0d;
            double distance = hasDistance ? ReadFiniteDouble(arguments["distance_m"], "distance_m") : 0d;
            bool hasStartAngle = arguments.Property("path_start_angle_degrees") != null;
            bool hasEndAngle = arguments.Property("path_end_angle_degrees") != null;
            bool hasAnyAngle = hasStartAngle || hasEndAngle;
            double startAngle = hasStartAngle ? ReadFiniteDouble(arguments["path_start_angle_degrees"], "path_start_angle_degrees") : 0d;
            double endAngle = hasEndAngle ? ReadFiniteDouble(arguments["path_end_angle_degrees"], "path_end_angle_degrees") : 0d;
            if (hasAnyAngle && (!hasStartAngle || !hasEndAngle))
                throw new InvalidOperationException("path_start_angle_degrees and path_end_angle_degrees must be supplied together.");

            if (locomotionMode == "travel")
            {
                if (hasSpeed == hasDistance)
                    throw new InvalidOperationException("travel requires exactly one of speed_mps or distance_m; they are mutually exclusive.");
                if (!hasStartAngle || !hasEndAngle)
                    throw new InvalidOperationException("Travel distance cannot be inferred without path_start_angle_degrees and path_end_angle_degrees.");
                distance = hasSpeed ? speed * durationSeconds : distance;
            }
            else
            {
                if ((hasSpeed && Math.Abs(speed) > 1e-7) || (hasDistance && Math.Abs(distance) > 1e-7))
                    throw new InvalidOperationException("locomotion_mode=in_place cannot use a non-zero speed_mps or distance_m.");
                if (hasSpeed && hasDistance)
                    throw new InvalidOperationException("speed_mps and distance_m are mutually exclusive.");
                if (hasSpeed || hasDistance)
                    distance = hasSpeed ? speed * durationSeconds : distance;
            }

            if (distance < -1e-7) throw new InvalidOperationException("locomotion distance must be non-negative.");
            JObject rootPath = arguments["root_path"] as JObject;
            bool hasRootPath = rootPath != null;
            bool hasHeading = arguments.Property("heading_degrees") != null;
            if (hasRootPath && (hasSpeed || hasDistance || hasAnyAngle || hasHeading))
                throw new InvalidOperationException("root_path cannot be combined with locomotion path fields until their composition semantics are defined.");

            bool loopEnabled = arguments.Value<bool?>("loop_enabled") ?? false;
            JArray seam = arguments["loop_seam"] as JArray;
            if (seam != null && !loopEnabled)
                throw new InvalidOperationException("loop_seam can only be supplied when loop_enabled is true.");
            if (loopEnabled && (arguments.Property("out_source_clip") != null || arguments.Property("out_source_state") != null))
                throw new InvalidOperationException("loop_enabled cannot be combined with an Out source; choose loop closure or an outside Out source.");
            HashSet<string> seamValues = new HashSet<string>(StringComparer.Ordinal);
            foreach (JToken token in seam ?? new JArray("pose"))
            {
                string value = token?.Value<string>();
                if (value != "pose" && value != "positionXYZ" && value != "RotationY")
                    throw new InvalidOperationException("loop_seam values must be pose, positionXYZ, or RotationY.");
                seamValues.Add(value);
            }
            if (locomotionMode == "travel" && seamValues.Contains("positionXYZ"))
                throw new InvalidOperationException("loop_seam=positionXYZ conflicts with travel because travel has net displacement.");

            JObject normalized = new JObject
            {
                ["character"] = character,
                ["prompt"] = prompt,
                ["duration_frames"] = durationFrames,
                ["duration_seconds_public"] = durationSeconds,
                ["locomotion_mode_public"] = locomotionMode,
                ["distance_m_public"] = Math.Max(0d, distance),
                ["analyze"] = arguments.Value<bool?>("analyze") ?? true,
                ["wait_seconds"] = arguments["wait_seconds"]?.DeepClone()
            };
            if (normalized["wait_seconds"] == null) normalized.Remove("wait_seconds");

            JObject path = new JObject();
            if (hasAnyAngle)
            {
                path["start_angle"] = startAngle;
                path["end_angle"] = endAngle;
            }
            bool hasPathDistance = hasSpeed || hasDistance;
            if (hasPathDistance)
            {
                path["distance"] = Math.Max(0d, distance);
            }
            if (arguments.Property("heading_degrees") != null)
                path["heading"] = ReadFiniteDouble(arguments["heading_degrees"], "heading_degrees");
            if (path.HasValues) normalized["path"] = path;

            if (loopEnabled || arguments.Property("loop_enabled") != null || arguments.Property("loop_window_frames") != null ||
                arguments.Property("loop_sample_count") != null || seam != null)
            {
                JObject loop = new JObject
                {
                    ["enabled"] = loopEnabled,
                    ["window_frames"] = arguments.Value<int?>("loop_window_frames") ?? 30,
                    ["sample_count"] = arguments.Value<int?>("loop_sample_count") ?? 2,
                    ["seam_channels"] = new JArray(new[] { "pose", "positionXYZ", "RotationY" }.Where(seamValues.Contains)),
                    ["lock_pos"] = new JObject
                    {
                        ["x"] = seamValues.Contains("positionXYZ"),
                        ["y"] = seamValues.Contains("positionXYZ"),
                        ["z"] = seamValues.Contains("positionXYZ")
                    },
                    ["lock_rot"] = new JObject
                    {
                        ["x"] = false,
                        ["y"] = seamValues.Contains("RotationY"),
                        ["z"] = false
                    }
                };
                normalized["loop"] = loop;
            }

            JObject generation = new JObject();
            CopyIfPresent(arguments, generation, "model");
            CopyIfPresent(arguments, generation, "text_encoder");
            CopyIfPresent(arguments, generation, "seed");
            CopyIfPresent(arguments, generation, "diffusion_steps");
            if (generation.HasValues) normalized["generation"] = generation;

            JObject output = new JObject();
            CopyIfPresent(arguments, output, "output_mode", "mode");
            CopyIfPresent(arguments, output, "output_folder", "folder");
            CopyIfPresent(arguments, output, "output_name", "name");
            if (output.HasValues) normalized["output"] = output;

            JArray constraints = MergeFlatTargets(arguments);
            JObject inout = BuildFlatInOut(arguments);
            if (inout != null) constraints.Add(new JObject { ["inout"] = inout });
            JObject inside = BuildFlatInside(arguments);
            if (inside != null) constraints.Add(new JObject { ["inside"] = inside });
            if (hasRootPath)
            {
                JObject pathReference = (JObject)rootPath.DeepClone();
                constraints.Add(new JObject
                {
                    ["frame"] = arguments.Value<int?>("root_path_frame") ?? 0,
                    ["root_path"] = new JObject { ["path"] = pathReference }
                });
            }
            if (constraints.Count > 0) normalized["constraints"] = constraints;
            return normalized;
        }

        private static string GenerateRaw(JObject arguments)
        {
            string character = RequiredStringValue(arguments, "character");
            JToken request = arguments["request_json"];
            if (request == null || request.Type == JTokenType.Null)
                throw new InvalidOperationException("request_json is required.");
            string text = request.Type == JTokenType.String
                ? request.Value<string>()
                : request.ToString(Newtonsoft.Json.Formatting.None);
            byte[] attachmentPayload = null;
            string attachmentBase64 = arguments.Value<string>("attachments_base64");
            if (!string.IsNullOrWhiteSpace(attachmentBase64))
            {
                try { attachmentPayload = Convert.FromBase64String(attachmentBase64); }
                catch (FormatException ex) { throw new InvalidOperationException($"attachments_base64 must be valid Base64: {ex.Message}"); }
            }
            JObject parsed = KimodoRawGenerateInstruction.Parse(text, attachmentPayload);
            string role = parsed.Value<string>("role") ?? "generate";
            if (!string.Equals(role, "generate", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(parsed.Value<string>("cmd"), "generate", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("request_json must contain a generate backend request.");
            return GenerateAnimationAssetInternal(new JObject
            {
                ["character"] = character,
                ["raw_instruction"] = new JObject { ["role"] = "generate", ["text"] = text }
            }, attachmentPayload);
        }

        private static JArray MergeFlatTargets(JObject arguments)
        {
            var rows = new SortedDictionary<int, JObject>();
            void Ensure(int frame)
            {
                if (frame < 0) throw new InvalidOperationException("Target frame must be non-negative.");
                if (!rows.ContainsKey(frame)) rows[frame] = new JObject { ["frame"] = frame };
            }
            void SetValue(JObject target, string property, JToken value, string path)
            {
                if (target[property] != null && !JToken.DeepEquals(target[property], value))
                    throw new InvalidOperationException($"{path} conflicts with another target at the same frame.");
                target[property] = value.DeepClone();
            }

            foreach (JObject item in (arguments["pose_targets"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                int frame = RequiredNonNegativeFrame(item, "frame"); Ensure(frame);
                var pose = new JObject { ["track"] = RequiredStringValue(item, "track"), ["index"] = item.Value<int>("index") };
                SetValue(rows[frame], "pose", pose, $"pose_targets frame {frame}");
            }
            foreach (JObject item in (arguments["root_targets"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                int frame = RequiredNonNegativeFrame(item, "frame"); Ensure(frame);
                JObject root = rows[frame]["root"] as JObject ?? new JObject();
                if (item["position"] != null) SetValue(root, "position", item["position"], $"root_targets frame {frame}.position");
                if (item["rotation"] != null) SetValue(root, "rotation", item["rotation"], $"root_targets frame {frame}.rotation");
                rows[frame]["root"] = root;
            }
            foreach (JObject item in (arguments["effector_targets"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                int frame = RequiredNonNegativeFrame(item, "frame"); Ensure(frame);
                string joint = RequiredStringValue(item, "joint");
                JArray effectors = rows[frame]["effector"] as JArray ?? new JArray();
                JObject existing = effectors.OfType<JObject>().FirstOrDefault(value => value.Value<string>("joint") == joint);
                if (existing == null)
                {
                    existing = new JObject { ["joint"] = joint };
                    effectors.Add(existing);
                }
                if (item["position"] != null) SetValue(existing, "position", item["position"], $"effector_targets frame {frame} {joint}.position");
                if (item["rotation"] != null) SetValue(existing, "rotation", item["rotation"], $"effector_targets frame {frame} {joint}.rotation");
                rows[frame]["effector"] = effectors;
            }
            return new JArray(rows.Values.Where(row => row.Property("pose") != null || row.Property("root") != null || row.Property("effector") != null));
        }

        private static JObject BuildFlatInOut(JObject arguments)
        {
            string inSource = ResolveFlatConstraintSource(arguments, "in");
            string outSource = ResolveFlatConstraintSource(arguments, "out");
            bool hasIn = inSource != null;
            bool hasOut = outSource != null;
            if (!hasIn && !hasOut) return null;
            JObject result = new JObject { ["mode"] = "outside" };
            if (hasIn) result["in"] = BuildFlatInOutSide(arguments, "in", inSource);
            if (hasOut) result["out"] = BuildFlatInOutSide(arguments, "out", outSource);
            return result;
        }

        private static string ResolveFlatConstraintSource(JObject arguments, string side)
        {
            string clipKey = side + "_source_clip";
            string stateKey = side + "_source_state";
            bool hasClip = arguments.Property(clipKey) != null;
            bool hasState = arguments.Property(stateKey) != null;
            if (hasClip && hasState)
                throw new InvalidOperationException($"{clipKey} and {stateKey} are mutually exclusive.");
            if (hasClip) return RequiredStringValue(arguments, clipKey);
            if (!hasState) return null;
            JObject state = arguments[stateKey] as JObject
                ?? throw new InvalidOperationException($"{stateKey} must be an object.");
            return GetAnimatorStateClipReference(state, stateKey);
        }

        private static JObject BuildFlatInOutSide(JObject arguments, string side, string resolvedSource)
        {
            string prefix = side + "_";
            return new JObject
            {
                ["source"] = new JObject { ["clip"] = resolvedSource },
                ["window_frames"] = arguments.Value<int?>(prefix + "window_frames") ?? 1,
                ["sample_count"] = arguments.Value<int?>(prefix + "sample_count") ?? 1,
                ["post_apply"] = arguments.Value<bool?>(prefix + "post_apply") ?? false
            };
        }

        private static string GetAnimatorStateClipReference(JObject state, string fieldName)
        {
            string controller = RequiredStringValue(state, "controller");
            string layer = RequiredStringValue(state, "layer");
            string statePath = RequiredStringValue(state, "state_path");
            string motionPath = state.Value<string>("motion_path");
            AnimationClip clip = ResolveAnimatorStateClip(controller, layer, statePath, motionPath, fieldName);
            return GetObjectReference(clip);
        }

        private static JObject BuildFlatInside(JObject arguments)
        {
            string source = ResolveFlatConstraintSource(arguments, "inside");
            if (source == null) return null;
            return new JObject
            {
                ["source"] = new JObject { ["clip"] = source },
                ["sampling_mode"] = arguments.Value<string>("inside_sampling_mode") ?? "uniform",
                ["sample_count"] = arguments.Value<int?>("inside_sample_count") ?? 2,
                ["post_apply"] = arguments.Value<bool?>("inside_post_apply") ?? false
            };
        }

        private static void CopyIfPresent(JObject source, JObject target, string sourceName, string targetName = null)
        {
            if (source.Property(sourceName) != null) target[targetName ?? sourceName] = source[sourceName].DeepClone();
        }

        private static double ReadFiniteDouble(JToken value, string path)
        {
            if (value == null || value.Type == JTokenType.Null)
                throw new InvalidOperationException(path + " is required.");
            double number;
            try { number = value.Value<double>(); }
            catch { throw new InvalidOperationException(path + " must be a number."); }
            if (double.IsNaN(number) || double.IsInfinity(number))
                throw new InvalidOperationException(path + " must be finite.");
            return number;
        }
    }
}
