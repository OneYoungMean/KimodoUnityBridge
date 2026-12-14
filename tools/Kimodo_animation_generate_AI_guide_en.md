# Kimodo `animation.generate` Guide

[简体中文](Kimodo_animation_generate_AI_guide_zh.md)

This is a progressive guide for AI agents. It teaches an agent to turn an animation request into executable Kimodo commands and to use evidence to decide whether the result meets the requirements.

This guide follows the current public CLI contract for `animation.generate`. After connecting to the Unity Editor, query the live `kimodo.help` schema first.

```json
{"command":"animation.generate"}
```

The checked-in reference is [Command/help.json](../Command/help.json). Use public command names such as `animation.generate`, `animation.analysis`, and `generation.get`, and do not call internal C# handler names. Project conditions and examples for the Unity CLI forwarding entry are described in [QuickServer runtime notes](../archive/docs/development/quickserver.md).

---

## 1. Build a mental model first

An animation generation request has five parts.

| Part | Question it answers | Main fields or commands |
| --- | --- | --- |
| Action semantics | What does the character do, in which direction, and how does it end? | `prompt` |
| Time and locomotion | How long does it last, and is it in place or moving along a path? | `duration_seconds`, `locomotion_mode`, speed or distance |
| Pose and hard targets | Which poses, root positions, or hand and foot positions must be satisfied? | `pose_targets`, `root_targets`, `effector_targets` |
| Source-motion relationship | Should an existing Clip be referenced, and how should neighboring Clips connect? | `inside_source_clip`, `in_source_clip`, `out_source_clip` |
| Acceptance | Does the generated result actually meet the requirements? | `clip.inspect`, `animation.analysis`, playback checks |

Proceed in this order.

```text
User intent
  → resolve the character, source Clip, Timeline, and acceptance criteria
  → choose the smallest set of structured fields
  → submit one animation.generate request
  → save request_id and poll it
  → inspect the Clip, analysis, and playback
  → change inputs only for failed criteria
```

`animation.generate` produces candidates. Request accepted, task completed, Clip accepted, and Timeline integration accepted are four different states.

Complete this loop with a simple in-place motion first.

```json
{
  "character": "<character returned by session.context>",
  "prompt": "Walk in place slowly with relaxed shoulders alternating foot contacts and a stable upright finish",
  "duration_seconds": 3.0,
  "locomotion_mode": "in_place"
}
```

Save the returned `request_id`, poll with `generation.get` until `completed`, then inspect the result with `clip.inspect` and `animation.analysis`. Add Poses, foot targets, or source Clip references only after this loop works.

---

## 2. Basic concepts

### 2.1 Character, Clip, Timeline, and Session

- **Character** is a character in the current Unity scene with a valid Humanoid Avatar. `character` should be the name or `object_ref` returned by `session.context`.
- **Animation Clip** is an animation asset or a Clip instance on a Timeline. When generation completes, Kimodo appends the new Clip to the current character's Kimodo Timeline and preserves completed Clips already there.
- **Timeline** determines Clip order, frame ranges, and character bindings. Generation uses the Timeline context of the current Session.
- **Session** is Kimodo's operation history for the current Timeline. `session.history` can locate existing candidates, analyses, and request IDs.

Do not guess character names, Clip paths, Timeline paths, or Pose references. Read the context first and pass returned values unchanged into later commands.

### 2.2 Prompt is action semantics

`prompt` describes the action's essential meaning. Use one short natural-language sentence without commas, aiming for about 14 English words and never exceeding 25. Order information by importance.

Required core fields are:

1. **Actor and action**, such as a person walking.
2. **Direction or path**, when it matters to the requested result.
3. **Pace or timing**, when it matters to the requested result.

Add an ending state when it changes the action's meaning and is not already represented by structured constraints. Details such as foot contacts, stride, posture, arm motion, and style are optional. Include them only when the user requests them or they are acceptance criteria. Do not add unrelated details or make the prompt longer for its own sake. Put exact values, loop settings, and seam channels in structured fields.

Compact example prompt

```text
A person walks forward at a steady pace
```

Add optional qualities only when they are part of the user's intent. Put world coordinates, exact frame numbers, target distances, and loop channels in structured fields.

“Feminine” is not a Boolean. When the user specifically requests that style, translate it into a small number of observable movement features such as relaxed shoulders or a soft arm swing. Preserve other contacts or balance details only when they are also requested or required for acceptance.

### 2.3 Pose, Root, and Effector

- **Pose** is a full-body snapshot at one moment. `pose.get` returns a real Pose slot reference `{track,index}`. Use a reference from the current Session only.
- **Root target** constrains the character root position or rotation. It is suitable for route, heading, and whole-body placement.
- **Effector target** constrains the world position or rotation of `left_hand`, `right_hand`, `left_foot`, or `right_foot`. It is suitable for foot contacts, hand touches, and local end-effector targets.
- **Pose target** uses a sampled full-body pose as a reference. It carries more body information than locking one foot alone.

The public `animation.generate` input uses the top-level arrays `pose_targets`, `root_targets`, and `effector_targets`. Entries on the same frame are merged. Conflicting values for the same channel are rejected before submission.

### 2.4 Constraint is a timed combination of targets

Think of a Constraint as a condition that a particular local frame of the new Clip must satisfy. The public CLI does not require the agent to write a `type`; the target fields on a frame determine the internal composition.

- Only `root_targets` produces Root2D, suitable for root position and heading.
- `pose_targets` produces FullBody and can be combined with root or hand and foot targets.
- Root and end-effector targets without a Pose produce Effector.

Targets from different arrays on the same frame are merged. Two different values for one channel produce an error. Array order does not silently override a value. `root_path` is a separate path constraint. It does not merge with ordinary point targets and cannot occupy the same frame.

The basic Pose-editing loop is:

```text
pose.get      → obtain a real Pose
  → pose.set  → change a small number of muscle, root, or effector channels
  → pose.analysis → preview whether the target is feasible
  → animation.generate → reference it at keyframes through pose_targets
```

The `pose` in `pose.set` must use an existing `{track,index}`. Its `muscles` values use Humanoid muscle channel names. `root.rotation` and end-effector `rotation` use quaternions `[x,y,z,w]`. Rotations in generation targets use Euler degrees `[x,y,z]`. Do not interchange these formats.

`pose.set` edits an External Pose slot in the Session. To edit AnimationClip curves, use a verified `AnimationClip` or `AnimationCurve` API and create a derived Clip. During generation, reference an edited Pose through `pose_targets`.

The field shape of an edit request is:

```json
{
  "pose": {"track": "<track returned by pose.get>", "index": 0},
  "muscles": {
    "Spine Front-Back": -0.08,
    "Left Upper Leg In-Out": 0.06
  }
}
```

The `0` above is a placeholder. A real request must copy both `track` and `index` from `pose.get`; never assume a newly created Pose is in slot 0.

Obtain actual muscle channel names from current Pose data or the live schema. Do not invent spellings. If the task only needs generation and does not need a reusable Pose, use the Avatar rest pose or Prompt instead of creating an unnecessary Pose slot.

### 2.5 Source Clip and its three relationships

- `inside_source_clip` provides body-pose references inside the generated Clip.
- `in_source_clip` provides boundary context before the generated Clip.
- `out_source_clip` provides boundary context after the generated Clip.

Their roles differ. `inside` preserves or references internal action phase. `in` and `out` handle the two seams. Before generation, decide whether the user wants to preserve internal style, boundary poses, or both.

Each `*_source_clip` can use an AnimationClip name, an `Assets/` or `Packages/` path, a GUID, or a GlobalObjectId. If the source is an AnimatorController State, use the corresponding `*_source_state` object with `controller`, `layer`, and `state_path`. If the State Motion is a BlendTree, also provide `motion_path` to select a leaf AnimationClip. This selection does not calculate the BlendTree blend result.

For loop generation with an Inside AnimationClip whose Unity `loopTime` setting is enabled, the editor first expands the working generation horizon to an integer number of source cycles. The working duration reaches at least the larger of three seconds and the target Clip duration, then the generated result is cropped back to the target Timeline Clip length. This virtual window does not change the source asset. Leave non-looping sources on their available range. During locomotion, the generated Stage 2 root trajectory remains the continuous travel path while Inside supplies the sampled body motion. Recommend a target duration that is an integer multiple of the source cycle when seamless final playback is required.

---

## 3. Three coordinate and reference rules to remember

### 3.1 60 FPS and frame origins

Kimodo command time uses 60 FPS. `duration_seconds` is converted internally to 60 FPS command frames.

- Time frames in `pose.get` and `animation.analysis` are **Timeline-global frames**, usually named `timeline_frame_60`.
- `frame` in `animation.generate` `pose_targets`, `root_targets`, and `effector_targets` is a **local frame of the newly generated Clip**.
- A source Clip local frame cannot be copied directly into the new Clip after its duration changes.

Use these relationships.

```text
source Clip local frame = analyzed Timeline-global frame - source Clip Timeline start frame
new Clip local frame = remapped from the target duration and action phase
```

### 3.2 Spaces and rotation formats

- Root and effector **positions** in public commands use Unity World space.
- Root and effector **rotations** in `animation.generate` use Euler degrees `[x,y,z]`.
- If you later use Unity `pose.set`, its rotation fields use quaternions `[x,y,z,w]`. These formats are not interchangeable.
- `animation.analysis.root_trajectory` returns a World-space root trajectory.
- One meter corresponds to one Unity World unit.

### 3.3 Handles must come from evidence

The following values must come from command results.

- Character name or `object_ref` comes from `session.context`.
- Clip name, asset path, GUID, or GlobalObjectId comes from context, history, or a user-specified file.
- Pose `{track,index}` comes from `pose.get`.
- `root_path` `{track,index}` comes from an analyzed `root_trajectory.path` or a valid External Pose slot specified by the live schema.

Do not write a plausible-looking `{track,index}` by hand. Handles belong to the current Session. Expired handles or handles reused across characters make constraints invalid.

---

## 4. Prepare with read-only checks

Kimodo work has Prepare, Execute, and Verify stages. Do not enter generation without a target character, source Clip, required criteria, and valid references.

### 4.1 Read the current context

```text
session.context
```

Common arguments

```json
{
  "details": ["characters", "clips", "timeline", "tasks"]
}
```

Read at least:

- `details.characters[].name` or `object_ref`
- `avatar_valid_humanoid`
- `details.clips[].name`, `asset_path`, `start_timeline_frame_60`, and `duration_frames`
- Timeline frame rate, duration, and tracks
- Existing requests and statuses in `details.tasks`

To switch to an explicit Timeline, pass:

```json
{
  "timeline_path": "Assets/Timelines/WalkHistory.playable",
  "details": ["characters", "clips", "timeline"]
}
```

### 4.2 Read history to avoid duplicate generation

```text
session.history
```

Inspect operations already recorded in the current Session. When a completed candidate or analysis exists, prefer its real asset path and evidence. Submit a new generation only when the requirement or input has actually changed.

### 4.3 Inspect Clip structure

```text
clip.inspect
```

Example

```json
{"clip":"Assets/Walk_N.anim"}
```

Read frame rate, duration, curve count, Loop settings, root-motion settings, asset path, and static consumers. This answers what the Clip is in Unity. It does not answer whether the motion has the desired style.

### 4.4 Analyze motion and phases

```text
animation.analysis
```

Each call's `clips` array must contain exactly one character and one Clip.

```json
{
  "clips": [
    {
      "character": "<character from session.context>",
      "clip": "Assets/Walk_N.anim"
    }
  ],
  "camera": {
    "resolution": [1280, 720]
  }
}
```

Common evidence in the result:

- `clip.phase_track` gives action phases and their global frame ranges.
- `clip.foot_contacts` gives left and right foot contact events and global frames.
- `clip.keyframes` provides observations for selecting representative poses.
- `clip.root_trajectory` provides path, length, net displacement, average speed, and a `path` reference.
- `clip.motion_profile` provides structured movement indicators such as arm swing.
- `pictures.image_path` and `pictures.images` provide images that must be opened and checked against their source.

Analysis is not a generation constraint. It tells the agent what the current motion does, then the agent decides which facts become targets or acceptance criteria.

### 4.5 `kimodo.help` is the final parameter entry point

When the connected Editor is available, query the live schema first.

```json
{"command":"animation.generate"}
```

When the Editor is unavailable, read `Command/help.json`. If the runtime schema differs from the checked-in file, follow the runtime schema and record the structured error actually returned.

---

## 5. Execute with the smallest generation request

### 5.1 Minimal in-place motion

The four required `animation.generate` fields are:

- `character`
- `prompt`
- `duration_seconds`
- `locomotion_mode`

Minimal in-place request:

```json
{
  "character": "<character returned by session.context>",
  "prompt": "Walk in place slowly with relaxed shoulders alternating foot contacts and a stable upright finish",
  "duration_seconds": 3.0,
  "locomotion_mode": "in_place"
}
```

Both `in_place` and `travel` generate a root trajectory for physically plausible locomotion. `in_place` only changes the final AnimationClip XZ root-motion extraction setting, keeping the character in place during playback while retaining the generated root curves. `travel` leaves Unity's XZ root-motion extraction enabled. Do not assume that a source Clip that appears to walk in place means Kimodo can generate a plausible stationary gait directly.

`duration_seconds` is the final Clip duration. Looping Inside generation may expand the working duration to whole source cycles before cropping back to this target duration. Recommend an integer multiple of the source cycle when seamless final playback is required. Mention stride, cadence, arm swing, posture, or contacts only when requested or required for acceptance. Use `foot_contacts`, `phase_track`, and playback checks when those properties are acceptance criteria.

### 5.2 Motion with travel

When `locomotion_mode` is `travel`, trajectory magnitude and direction can be specified explicitly or inferred from the prompt.

1. Provide at most one of `speed_mps` and `distance_m`.
2. If either path angle is supplied, provide both.

Example:

```json
{
  "character": "<character>",
  "prompt": "Walk forward slowly with relaxed shoulders alternating foot contacts and a stable upright finish",
  "duration_seconds": 3.0,
  "locomotion_mode": "travel",
  "distance_m": 1.2,
  "path_start_angle_degrees": 0,
  "path_end_angle_degrees": 0,
  "heading_degrees": 0
}
```

With `speed_mps`, the generator derives distance from duration. With `distance_m`, it derives average speed from duration. To slow a traveling motion, prefer a lower `speed_mps`. If route length must stay fixed, use a longer duration with `distance_m`.

“Walk slowly” concerns both the animation cycle and average root speed. For an in-place Clip, inspect the cycle. For a traveling Clip, also inspect `root_trajectory.average_speed_xz`, path length, and playback.

### 5.3 Call Unity CLI from PowerShell

Use this forwarding entry only when the project has the Pipeline forwarding package installed and `unity list` shows `kimodo_command`. Pass the JSON as one argument through PowerShell.

```powershell
$json = @{
  character = '<character from session.context>'
  prompt = 'Walk in place slowly with relaxed shoulders alternating foot contacts and a stable upright finish'
  duration_seconds = 3.0
  locomotion_mode = 'in_place'
} | ConvertTo-Json -Depth 100 -Compress

unity command kimodo_command `
  --name animation.generate `
  --arguments-json $json `
  --project-path 'C:\path\to\UnityProject'
```

Confirm the forwarding entry with:

```powershell
unity list --project-path 'C:\path\to\UnityProject'
```

`--arguments-json` must be one complete JSON object string. Run Unity CLI commands through PowerShell. If `kimodo_command` is not registered, inspect the project's Pipeline package and Editor compile state, run `unity command recompile --project-path 'C:\path\to\UnityProject'`, and query `unity list` again. If it is still absent, use the project's actual registered Pipeline entry or the Unity Editor dispatcher/API. Do not assume that the command exists. Do not pass a backend TCP payload as the public CLI input.

The default `unity command` CLI wait limit is 30 seconds and can be changed with `--timeout <seconds>`. This is separate from Kimodo `wait_seconds` and from the total generation time. A generation submission should return a `request_id` quickly, followed by separate `generation.get` polling. If the CLI reaches its timeout, inspect the Session task and history before deciding whether to continue polling. Do not submit the same request again just because the waiting window ended.

Inside the Unity process, the API can also be called directly.

```csharp
string result = KimodoUnityBridge.Api.Animation.Generate(argumentsJson);
```

This uses the same JSON contract as the public dispatcher.

### 5.4 Unity CLI forwarding and QuickServer

Two layers are easy to confuse. Unity CLI is the external call entry. When the project enables the `com.unity.pipeline` forwarding package, `unity command kimodo_command` calls the public Kimodo dispatcher on the Unity Editor main thread. QuickServer is the project's local motion-generation runtime on the runtime side of the dispatcher call chain. The dispatcher and its schema define public command names and JSON fields.

The call chain is:

```text
PowerShell
  → Unity CLI
  → kimodo_command
  → Kimodo dispatcher
  → required runtime services
```

Before execution, use `unity list --project-path ...` to confirm that `kimodo_command` is registered. For a public Kimodo generation command, submit the request according to live `kimodo.help` or the dispatcher schema and poll the returned `request_id` with `generation.get`. Pass the complete JSON object required by the public Unity CLI in `--arguments-json`. Use the archived QuickServer notes when debugging the TCP interface.

If the QuickServer runtime is unavailable or needs an update, use the public `server.install` command to start an install or refresh task. Save its `request_id` and use `generation.get` until it reaches a terminal state before submitting generation. The install request and the animation request have different IDs.

Consult the [archived QuickServer runtime notes](../archive/docs/development/quickserver.md) only when the task explicitly tests the backend TCP interface or needs runtime installation, model, or environment-variable troubleshooting. Download timeouts, MP4 output, FlowHMR, and media pose analysis are extended runtime topics, not part of the main `animation.generate` flow.

---

## 6. Async lifecycle: accepted is not complete

A generation submission usually returns `accepted` with a `request_id` first.

```json
{
  "ok": true,
  "request_id": "<complete request id>",
  "status": "accepted"
}
```

Save the complete `request_id`, submitted prompt, seed, constraints, and output name.

Poll with `generation.get`.

```json
{
  "request_id": "<copy the original request id>",
  "wait_seconds": 10
}
```

| Status | Next action |
| --- | --- |
| `accepted`, `running` | Keep the ID and continue polling. |
| `completed` | Read Clip metadata, asset path, `animation_id`, and `post_analysis`. |
| `failed` | Record `error` and failure stage, then fix the input or report the limitation. |
| `canceled` | Record the cancellation reason. |

A polling timeout means the task is still waiting. It does not mean failure. Do not resubmit the same request because one waiting window ended. Use `generation.cancel` only when the task should stop.

`wait_seconds` is the Editor cooperative wait window, not the total generation timeout. The public `generation.get` wait limit comes from the live schema.

---

## 7. Looping, output, and root-motion settings

### 7.1 Loop fields

Looping uses flat fields.

```json
{
  "loop_enabled": true,
  "loop_window_frames": 36,
  "loop_sample_count": 4,
  "loop_seam": ["RotationY"]
}
```

`loop_window_frames` and `loop_sample_count` use 60 FPS frames. Loop generation always constrains full-body pose continuity. `loop_seam` only selects root closure channels:

- `positionX`, `positionY`, and `positionZ` for closing the corresponding root position axes independently. They can be combined as needed.
- `RotationY` for closing horizontal root heading.

For a straight walk along Unity +Z, `['positionX', 'RotationY']` closes lateral position and heading while loop generation maintains full-body pose continuity and preserves per-cycle Z displacement. Add `positionY` to hold root height. Leave the actual travel axis unlocked or the tail window will be pulled back toward the starting position.

Declare only channels that really need to close. After generation, use `clip.inspect` to check Unity Clip `loop_time`, and use playback to check for an endpoint jump.

### 7.2 Output asset

You can also set:

```json
{
  "output_mode": "auto",
  "output_folder": "Assets/KimodoGeneratedClips",
  "output_name": "Walk_Slow_Feminine",
  "seed": 1234,
  "diffusion_steps": 30,
  "analyze": true
}
```

`output_mode` can be `auto`, `humanoid_muscle`, `character_bone`, or `model_bone`. `auto` chooses a representation from the character Animator, Avatar, and skeleton information. Keep the output folder under the project's `Assets` folder and confirm that it exists before submission.

`analyze` defaults to `true`. Turning it off omits post-generation analysis. Complete acceptance should still call `animation.analysis` separately.

`genrate_raw` is a separate command for replaying the backend request returned by `generation.get` with `include_request_json=true`. For ordinary requests, do not construct backend JSON by hand and do not use `genrate_raw` instead of `animation.generate`. For deterministic replay, pass `backend_request_attachments_base64` together with the captured request.

### 7.3 Post-process Clip settings

When a completed asset needs different Loop or root-motion settings, use `clip.settings.set`, then run `clip.inspect` again.

```json
{
  "clip": "Assets/KimodoGeneratedClips/Walk_Slow_Feminine.anim",
  "settings": {
    "loop_time": true,
    "root_motion_enabled": true
  }
}
```

This changes Unity Clip settings. It does not replace duration, path, or pose constraints in the generation request.
Clip settings control whether Unity extracts XZ displacement. They do not guarantee that the scene character Transform will move. The playback Animator/Playable must consume root motion. If ALS moves through its CharacterController and ignores Animator root motion, its movement logic must consume the trajectory.

### 7.4 Mutual exclusions before submission

Schema or preflight checks reject these combinations.

- `speed_mps` and `distance_m` are mutually exclusive. Path angles must be supplied together, and may be omitted when the prompt should determine the route.
- `root_path` cannot be combined with speed, distance, path angles, or `heading_degrees`. Choose one trajectory source.
- `loop_seam` can be provided only when `loop_enabled` is `true`.
- `loop_seam` position axes are selected independently. For traveling loops, leave the actual travel axis unlocked to avoid pulling the tail window back toward the starting position. A straight +Z walk can close `positionX` and `RotationY`, with `positionY` as needed.
- `loop_enabled` cannot be combined with `out_source_clip` or `out_source_state`. Use the Out source window for an exit seam.
- A reusable `root_path` cannot be combined with speed, distance, path angles, or `heading_degrees`.

Perform these checks before submission so a static request error does not consume an asynchronous generation attempt.

---

## 8. Three layers of hard targets, from whole body to local end effectors

Start with Prompt and duration for the overall action. Add hard targets only when acceptance criteria require explicit spatial or pose conditions.

The coordinates below show field shape only. Do not copy them into a real request. Actual World coordinates must come from explicit user targets, sampled poses, or scene measurements. If the task does not specify a root position, do not add `root_targets`.

### 8.1 `root_targets` for the root

```json
{
  "root_targets": [
    {
      "frame": 0,
      "position": [0, 0, 0],
      "rotation": [0, 0, 0]
    },
    {
      "frame": 180,
      "position": [0, 0, 0],
      "rotation": [0, 0, 0]
    }
  ]
}
```

Every entry needs `frame` and at least `position` or `rotation`. `frame` is a local frame of the new Clip. Position is World space. Rotation is Euler degrees.

### 8.2 `pose_targets` for full-body Pose references

First sample a real Pose with `pose.get`.

```json
{
  "source": {
    "character": "<character>",
    "timeline_frame_60": 120
  }
}
```

Then use the returned `{track,index}` in `pose_targets`.

```json
{
  "pose_targets": [
    {
      "frame": 0,
      "track": "<track returned by pose.get>",
      "index": 0,
      "anchor": "body"
    }
  ]
}
```

`track` and `index` above are placeholders. A real request must use the complete reference returned by the same `pose.get` call.

`timeline_frame_60` is an absolute frame on the source Timeline. The generation target `frame` remains local to the new Clip. If the new Clip duration changes, remap by action phase before writing target frames.

### 8.3 `effector_targets` for hand and foot end effectors

```json
{
  "effector_targets": [
    {
      "frame": 60,
      "joint": "left_foot",
      "position": [0.12, 0.02, 0.35]
    },
    {
      "frame": 120,
      "joint": "right_foot",
      "position": [0.18, 0.02, 0.72]
    }
  ]
}
```

Allowed `joint` values are `left_hand`, `right_hand`, `left_foot`, and `right_foot`. Each target must contain at least `position` or `rotation`.

Foot positions help express contact points, but a few foot targets do not define a complete gait. Preserve phase coverage and inspect the middle of the motion when natural gait matters.

### 8.4 Combine and preview targets

A frame can combine Pose, Root, and Effector targets. Kimodo chooses Root2D, FullBody, or Effector composition from the combination. Before submission, preview the same targets with `pose.analysis`.

```json
{
  "character": "<character>",
  "pose_targets": [
    {"frame": 60, "track": "<track>", "index": 0}
  ],
  "effector_targets": [
    {"frame": 60, "joint": "right_hand", "position": [1.2, 0.9, 2.4]}
  ],
  "camera": {"resolution": [1280, 720]}
}
```

Inspect the returned images, World-space joint positions, target distances, and warnings. A preview can show that a target pose is feasible. It cannot prove that the complete animation is smooth.

---

## 9. Three advanced ways to reference existing animation

### 9.1 `inside_source_clip` for internal pose references

```json
{
  "inside_source_clip": "Assets/Walk_N.anim",
  "inside_sampling_mode": "mixed",
  "inside_sample_count": 4,
  "inside_post_apply": true
}
```

`inside_sampling_mode` can be:

- `uniform` for uniform samples.
- `foot_exchange` for samples around foot-exchange phases.
- `mixed` for uniform samples combined with foot-exchange samples.

`inside` is a body-pose reference. It does not copy every source keyframe into the new Clip and does not automatically place every foot contact on an exact frame. With `inside_post_apply=true`, generated root XZ and Yaw are combined with source poses while source height, Pitch, Roll, and body pose are retained.

Use `inside` when source phase is worth preserving and the target style needs only a light change. When source poses conflict with the target style, generate candidates with and without `inside` and compare them with the same criteria.

An external `.anim` must be compatible with the target character's bone paths. A Generic humanoid source may need the bridge layer to prepare a Humanoid Avatar first. If the source rig cannot be confirmed, inspect the compatibility error and use the original character or a Clip from the original model.

### 9.2 `in_source_clip` and `out_source_clip` for boundary context

```json
{
  "in_source_clip": "Assets/Previous.anim",
  "in_window_frames": 30,
  "in_sample_count": 5,
  "in_post_apply": true,
  "out_source_clip": "Assets/Next.anim",
  "out_window_frames": 12,
  "out_sample_count": 3,
  "out_post_apply": true
}
```

Provide only the relevant group when only an entrance or exit is needed. The window is limited by available source frames. After completion, inspect `inout_sampling` and view the generated Clip together with the source-window evidence Clips on the Timeline.

`in` and `out` solve neighboring Clip seams. They do not replace `inside` as a reference for body poses inside the generated range.

### 9.3 `root_path` for reusing an analyzed trajectory

Run `animation.analysis` first and read:

```text
clip.root_trajectory.path
```

It should contain a valid `{track,index}` for the current Session. Put that object directly into the generation request.

```json
{
  "root_path": {
    "track": "<track from root_trajectory.path>",
    "index": 0
  },
  "root_path_frame": 0
}
```

The `track` and `index` above are placeholders. A real request must copy the returned `clip.root_trajectory.path` object unchanged.

`root_path` is an External Pose slot reference with top-level `{track,index}` input. Its value must come from `animation.analysis` `clip.root_trajectory.path`. Do not guess it from another character, an old Session, or an unanalyzed Clip. Before use, confirm `coordinate_space`, path length, and heading match the current task.

`root_path` converts the analyzed path into root start and end constraints for generation. It does not guarantee that every intermediate frame follows the source path point by point. If intermediate positions are mandatory, add evidence-backed `root_targets` at selected local frames.

---

## 10. Compile a natural-language request into commands

### 10.1 Split the request into four kinds of information

First organize the request as follows.

| Category | Typical question | Example |
| --- | --- | --- |
| Action semantics | What happens, in which direction, and how does it end? | Walk forward and finish standing steadily. |
| Must preserve | Which evidence must remain? | Alternating feet and a closed loop seam. |
| Must change | Which qualities should change? | Longer cycle, softer upper body, slightly clearer hip sway. |
| Unknown choices | Which choice would change the result? | In place or traveling? Preserve source poses? |

Map each target as “target → evidence → field”.

| Target | Acceptance evidence | Preferred expression |
| --- | --- | --- |
| Slower walking | Clip cycle, average root speed, playback rhythm | `duration_seconds`, with `speed_mps` or `distance_m` for travel |
| Preserve alternating feet | `foot_contacts` order and `phase_track` | Alternating-foot semantics in Prompt, with a few `effector_targets` when needed |
| Change upper-body style | Multi-frame images and full playback | Prompt, with a few `pose_targets` when needed |
| Preserve route | `root_trajectory.path_length_xz`, heading, and samples | `root_path` or travel fields |
| Connect neighboring motion | Boundary poses and Timeline seam | `in_source_clip`, `out_source_clip` |

### 10.2 Make the walk slower and more feminine

The request “make Walk_N slower and more feminine” is not sufficient for direct submission. Split it into these targets:

```text
- Preserve alternating left and right contacts, gait phase, and loop structure.
- Change cycle length, shoulder relaxation, arm swing, and lateral hip transfer.
- Confirm whether the action is in place or traveling, and whether the source Clip is compatible with the target character.
```

For an in-place loop, use a request like this.

```json
{
  "character": "<character from context>",
  "prompt": "Walk in place slowly with a soft feminine gait relaxed shoulders gentle hip sway alternating foot contacts and a stable upright finish",
  "duration_seconds": 3.0,
  "locomotion_mode": "in_place",
  "inside_source_clip": "Assets/Walk_N.anim",
  "inside_sampling_mode": "mixed",
  "inside_sample_count": 4,
  "inside_post_apply": true,
  "loop_enabled": true,
  "loop_window_frames": 36,
  "loop_sample_count": 4,
  "loop_seam": ["RotationY"],
  "output_mode": "auto",
  "output_folder": "Assets/KimodoGeneratedClips",
  "output_name": "Walk_Slow_Feminine",
  "analyze": true,
  "wait_seconds": 10
}
```

If the source Clip travels, first read its route from `clip.inspect` and `animation.analysis`, then use `travel`. `inside_source_clip` supplies pose references only. It does not replace route fields.

### 10.3 Separate foot contacts from footstep audio

“Extract left and right foot contact sounds” can mean footfall timing or actual audio.

1. Read left and right events from `animation.analysis.clip.foot_contacts` and `phase_track` to extract the footfall rhythm and define acceptance criteria.
2. `animation.generate` does not generate audio. After the animation is fixed, use Unity AudioSource, a Timeline audio track, or project audio tools to place sounds on contact frames.

`foot_contacts` is analysis evidence. It does not automatically become a hard generation constraint. If contacts must occur on specified new Clip frames, map source events to the target cycle, then use a few `pose_targets` or `effector_targets` for key contacts and inspect foot height and middle phases.

### 10.4 Do not lock every keyframe mechanically

When a user says “edit every keyframe,” first identify the actual goal. For a common gait, hard-locking every frame compresses interpolation space and can make the motion stiff.

A more stable process is:

1. Analyze the source Clip for foot events, phases, and key poses.
2. Select a few representative frames, such as left contact, left passing, right contact, and right passing.
3. Use `pose.get` on those Timeline-global frames to obtain real Pose slots.
4. Use `pose.analysis` to preview whether those poses are feasible.
5. Add targets only where phase, contact, or ending state truly requires them. Let the generator interpolate the rest.
6. Analyze and compare after generation, then make targeted revisions if criteria fail.

Keyframes can preserve the overall appearance of an action, but they work best as selected phase anchors. Prompt controls the flowing details. A small number of Poses or end-effector targets control critical evidence.

Compile “slower and more feminine” in this dependency order:

```text
animation.analysis
  → read foot_contacts, phase_track, and representative keyframes
pose.get
  → materialize left-contact, right-contact, and passing poses as real Pose slots
pose.set
  → change only the muscle channels or end-effector targets that define the style change
pose.analysis
  → preview whether those Poses and foot targets are feasible
animation.generate
  → synthesize a candidate with prompt, duration_seconds, loop_enabled, and a few pose_targets
generation.get
  → poll until completed
animation.analysis
  → inspect new contact order, phases, root trajectory, and visual evidence
```

If the task only needs the internal pose phase of the source action, add `inside_source_clip` instead of converting every source keyframe into `pose_targets`. If it also needs neighboring Clips to connect, add `in_source_clip` or `out_source_clip`.

---

## 11. Verify with evidence

### 11.1 Three kinds of evidence

Each criterion must point to matching evidence.

- **Visual evidence** comes from opened and checked `animation.analysis` images.
- **Structured evidence** comes from `phase_track`, `foot_contacts`, `root_trajectory`, `motion_profile`, and related fields under `clip`.
- **Playback evidence** comes from checking rhythm, foot sliding, loop seams, and continuity in Unity Timeline or a supported runtime.

Static images can support pose and composition claims. They cannot prove playback smoothness alone. Mark a criterion `unknown` when matching evidence is missing.

### 11.2 Minimal acceptance checklist

After a candidate completes:

1. Use `clip.inspect` to check frame rate, duration, Loop, root motion, and asset path.
2. Analyze the Clip alone with `animation.analysis`, using the same camera and resolution as the baseline.
3. Open every relevant image and verify that it maps to the correct candidate asset.
4. Read `foot_contacts` and `phase_track` to check left and right order and cycle.
5. Read `root_trajectory` to check path, net displacement, and average speed.
6. Play the result and check foot sliding, body jumps, speed continuity, and loop seams.
7. Mark each required criterion `verified`, `failed`, or `unknown`.

Example report

```text
Cycle is `verified`. Clip duration changed from the 2.0 s baseline to 3.0 s, and playback is slower.
Alternating feet are `verified`. `foot_contacts` shows the left → right alternating order.
Root speed is `unknown`. The candidate is in-place, so there is no comparable travel speed.
Feminine style is `verified`. Multi-frame images show relaxed shoulders and moderate hip sway, with no visible jump in playback.
Loop seam is `failed`. The first and last RotationY have a visible jump. Adjust `loop_seam` or regenerate.
```

### 11.3 Compare candidates

When deciding whether `inside` suppresses the target style, generate two comparable candidates.

- Candidate A uses the same Prompt, duration, and loop settings without `inside_source_clip`.
- Candidate B uses the same settings with `inside_source_clip` and its sampling fields.

Run `animation.analysis` on both with the same image settings and acceptance criteria. Report each criterion as `candidate_1`, `candidate_2`, `tie`, or `unknown`. Do not compress several dimensions into a vague “better.”

### 11.4 Revise only failed criteria

Record revisions as:

```text
failed criterion → evidence → changed fields → new candidate → new result
```

For example:

```text
Foot sliding → abnormal foot height and horizontal speed in the left-contact interval
→ reselect foot-phase Poses and add a small number of left_foot/right_foot targets
→ Walk_Slow_Feminine_r1
→ analyze and compare again
```

A new seed or a new `completed` status is not evidence of improvement. Keep the derived candidate that satisfies hard criteria with the least overall regression, and always preserve the original Clip.

---

## 12. Common errors and fixes

| Error | Fix |
| --- | --- |
| Use `duration_frames` as generation input | Use required `duration_seconds`. |
| Use nested `path`, `loop`, or `constraints` | Use current flat fields such as `distance_m`, `loop_enabled`, and `pose_targets`. |
| Submit speed and distance together | Choose one. Supply both path angles together, or let the prompt determine the route. |
| Write `inside` as `constraints[].inside` | Use `inside_source_clip` and its `inside_*` fields. |
| Write `root_path` as `{path:{track,index}}` | Use top-level `{track,index}` from a valid analyzed path Pose. |
| Put Timeline-global frames directly in generation targets | Convert source frames to new Clip local frames. |
| Guess `{track,index}` | Use the return value of `pose.get` or `animation.analysis`. |
| Treat `foot_contacts` as hard constraints | Map critical contacts to a few targets and inspect events after generation. |
| Treat `accepted` as success | Poll to `completed`, then complete Clip and playback acceptance. |
| Judge smoothness from one static image | Use playback or time-series evidence. |
| Overwrite the source Clip | Set a new `output_name` and output asset path. |
| Change only animation duration and ignore root motion | For traveling motion, also check path length and average speed. |
| Treat foot-contact sounds as a generation feature | Fix the animation first, then add audio on contact frames with Unity audio tools. |

---

## 13. Minimal decision tree for an agent

```text
Is this only an inspection of an existing action?
  Yes → session.context → clip.inspect → animation.analysis
  No ↓

Must the internal poses of the source action be preserved?
  Yes → inside_source_clip + inside_* fields
  No → use only Prompt and necessary targets

Are front or back seams required?
  Yes → in_source_clip / out_source_clip
  No → omit boundary source fields

Are exact poses or hand and foot positions required?
  Yes → pose.get → pose.analysis → pose_targets/root_targets/effector_targets
  No → let the generator interpolate from Prompt

Should a route be reused?
  Yes → animation.analysis → root_trajectory.path → root_path
  No → describe the route in the prompt and use locomotion_mode to choose root-motion extraction during playback

After generation
  → save request_id
  → generation.get until terminal
  → clip.inspect
  → animation.analysis
  → open images and play
  → report verified / failed / unknown for each criterion
```

The method is to establish evidence and constraints first, then choose fields. Prompt expresses overall action semantics. Structured fields express measurable hard targets. `inside`, `in/out`, and `root_path` express source-motion relationships. Analysis and playback determine whether the candidate passes.
