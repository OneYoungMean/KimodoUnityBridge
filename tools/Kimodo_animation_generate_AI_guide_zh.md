# Kimodo `animation.generate` 使用指南

[English](Kimodo_animation_generate_AI_guide_en.md)

这是一份写给 AI Agent 的渐进式说明书。它教 Agent 如何把“做一段动画”拆成可执行的 Kimodo 命令，并用证据判断结果是否合格。

文档以当前 `animation.generate` 的公开 CLI 契约为准。连接到 Unity Editor 后，应优先读取实时的 `kimodo.help`。

```json
{"command":"animation.generate"}
```

仓库内的参考文件是 [Command/help.json](../Command/help.json)。命令名使用公开名称，例如 `animation.generate`、`animation.analysis` 和 `generation.get`，不要调用内部 C# 处理函数名。Unity CLI 转发入口的项目条件和命令样例见 [QuickServer 运行时说明](../archive/docs/development/quickserver_zh.md)。

---

## 1. 先建立一张心智地图

一次动画生成请求包含五部分，分别回答以下问题。

| 部分 | 回答的问题 | 主要字段或命令 |
| --- | --- | --- |
| 动作语义 | 角色要做什么，朝哪走，动作怎样结束 | `prompt` |
| 时间和位移 | 动作持续多久，原地还是沿路径移动 | `duration_seconds`、`locomotion_mode`、速度或距离 |
| 姿势与硬目标 | 哪些姿势、根节点或手脚位置必须满足 | `pose_targets`、`root_targets`、`effector_targets` |
| 源动作关系 | 是否参考已有 Clip，如何与前后 Clip 衔接 | `inside_source_clip`、`in_source_clip`、`out_source_clip` |
| 验收 | 生成结果是否真的满足要求 | `clip.inspect`、`animation.analysis`、播放检查 |

Agent 按以下顺序推进。

```text
用户意图
  → 明确角色、源 Clip、Timeline 和验收标准
  → 选择最少的结构化字段
  → 提交一次 animation.generate
  → 保存 request_id 并轮询
  → 检查 Clip、分析结果和播放
  → 只针对失败标准修改输入
```

`animation.generate` 是候选生成器。请求被接受、任务完成、Clip 合格和 Timeline 集成合格是四个不同状态。

先用一个原地动作完成下面的闭环。

```json
{
  "character": "<来自 session.context 的角色>",
  "prompt": "Walk in place slowly with relaxed shoulders alternating foot contacts and a stable upright finish",
  "duration_seconds": 3.0,
  "locomotion_mode": "in_place"
}
```

提交后保存 `request_id`，用 `generation.get` 查询到 `completed`，再用 `clip.inspect` 和 `animation.analysis` 检查结果。先完成这条闭环，再增加 Pose、脚部目标或源 Clip 参考。

---

## 2. 基础概念

### 2.1 Character、Clip、Timeline 和 Session

- **Character** 是当前 Unity 场景中带有效 Humanoid Avatar 的角色。`character` 应使用 `session.context` 返回的角色名或 `object_ref`。
- **Animation Clip** 是动画资产或 Timeline 上的一个 Clip 实例。生成完成后，Kimodo 会把新 Clip 追加到当前角色的 Kimodo Timeline，并保留已有完成 Clip。
- **Timeline** 决定 Clip 的排列、起止帧和角色绑定。生成命令使用当前 Session 的 Timeline 上下文。
- **Session** 是 Kimodo 对当前 Timeline 的操作记录。`session.history` 可用于查找已有候选、分析和请求 ID。

不要猜角色名、Clip 路径、Timeline 路径或 Pose 引用。先读取上下文，再把返回值原样带入后续命令。

### 2.2 Prompt 是动作语义

`prompt` 描述动作的核心含义。使用一个简短、无逗号的自然语言句子，目标约 14 个英文单词，最多不超过 25 个。按重要性排列信息。

必选核心内容包括：

1. **动作主体和动作**，例如人物行走。
2. **方向或路径**，仅当它影响目标结果时加入。
3. **速度或节奏**，仅当它影响目标结果时加入。

当结束状态会改变动作含义，且结构化约束尚未表达时，再加入结束状态。脚步接触、步幅、姿势、手臂动作和风格属于可选内容，只有用户提出或它们属于验收标准时才写入。不要添加无关语义，也不要为了变长而扩充提示词。具体数值、循环设置和接缝通道写入结构化字段。

精简提示词示例

```text
A person walks forward at a steady pace
```

只有用户意图确实包含额外动作特质时才加入。世界坐标、精确帧号、目标距离和循环通道写入结构化字段。

“有女人味”不是一个布尔值。只有用户明确要求这种风格时，才将它翻译成少量可观察特征，例如肩部放松或手臂摆动柔和。其他接触或平衡细节也只有在用户提出或属于验收标准时才添加。

### 2.3 Pose、Root 和 Effector

- **Pose** 是某一时刻的全身姿势快照。`pose.get` 会返回一个真实的 Pose 槽位引用 `{track,index}`。这个引用只应来自当前 Session 的返回结果。
- **Root target** 约束角色根节点的位置或旋转。它适合路线、朝向和身体整体位置。
- **Effector target** 约束 `left_hand`、`right_hand`、`left_foot` 或 `right_foot` 的世界位置或旋转。它适合脚底接触、手部触碰和局部末端目标。
- **Pose target** 把某个已采样的全身姿势作为参考。它比单独锁一只脚包含更多身体信息。

`animation.generate` 的公开输入使用顶层数组 `pose_targets`、`root_targets` 和 `effector_targets`。这些数组在同一帧会被合并。相互冲突的同一通道目标会在提交前报错。

### 2.4 Constraint 是一个带时间的目标组合

Constraint 可以理解为“新 Clip 的某个局部帧必须满足的条件”。公开 CLI 不要求 Agent 手写 `type`，同一帧的目标字段组合决定内部约束形式。

- 只有 `root_targets` 时，得到 Root2D，适合根节点位置和朝向。
- 有 `pose_targets` 时，得到 FullBody，可再叠加根节点或手脚目标。
- 没有 Pose、但有根节点和末端目标时，得到 Effector。

同一帧的不同数组会先合并。同一通道若出现两个不同值会直接报错，数组顺序不会产生隐式覆盖。`root_path` 是独立的路径约束，不与普通点目标合并，也不能占用同一个帧。

基础的姿势编辑闭环按以下步骤进行。

```text
pose.get 取得真实 Pose
  → pose.set 修改少量 muscles、root 或 effector 通道
  → pose.analysis 预览目标是否可行
  → animation.generate 用 pose_targets 在关键帧引用它
```

`pose.set` 的 `pose` 必须使用已有的 `{track,index}`。它的 `muscles` 是 Humanoid 肌肉通道名和值，`root.rotation` 和末端 `rotation` 使用四元数 `[x,y,z,w]`。生成目标中的旋转使用欧拉角 `[x,y,z]`，两种格式不能互换。

`pose.set` 的作用对象是 Session 中的 External Pose 槽位。AnimationClip 曲线修改应走已验证的 `AnimationClip`／`AnimationCurve` API 并创建派生 Clip；生成时可用 `pose_targets` 引用调整后的 Pose。

下面展示编辑请求的字段形态。

```json
{
  "pose": {"track": "<pose.get 返回的 track>", "index": 0},
  "muscles": {
    "Spine Front-Back": -0.08,
    "Left Upper Leg In-Out": 0.06
  }
}
```

上例中的 `0` 只是占位。真实请求必须同时复制 `pose.get` 返回的 `track` 和 `index`，不能假设新建的 Pose 一定位于槽位 0。

实际肌肉通道名必须从当前 Pose 数据或实时 schema 中取得。不要凭感觉拼写通道名。若只需生成而不需要保存一个可复用的 Pose，直接使用 Avatar rest pose 或 Prompt，避免无意义地创建姿势槽位。

### 2.5 Source Clip 和三种关系

- `inside_source_clip` 提供生成 Clip 内部的身体姿势参考。
- `in_source_clip` 提供生成 Clip 前方的边界上下文。
- `out_source_clip` 提供生成 Clip 后方的边界上下文。

它们的职责不同。`inside` 用于保持或参考动作内部的身体相位，`in` 和 `out` 用于前后接缝。生成前先判断用户要保持的是内部动作风格、边界姿势，还是两者都要。

每个 `*_source_clip` 都可以使用 AnimationClip 名称、`Assets/` 或 `Packages/` 路径、GUID 或 GlobalObjectId。若源动作来自 AnimatorController State，使用对应的 `*_source_state` 对象，提供 `controller`、`layer` 和 `state_path`。State 的 Motion 是 BlendTree 时，还要用 `motion_path` 选择一个叶子 AnimationClip。这个选择不会计算 BlendTree 的混合结果。

循环生成使用已启用 Unity `loopTime` 的 Inside AnimationClip 时，编辑器会先按源 Clip 周期的整数倍扩展工作生成时长。扩展后的时长至少达到 3 秒和目标 Clip 时长中的较大值，生成完成后再裁剪回目标 Timeline Clip 长度。该窗口只用于采样，不修改源资产。非循环源保持原有可用范围。带位移动作中，生成的阶段 2 Root 轨迹继续提供连续路线，Inside 提供采样后的身体动作。若要求最终播放接缝无跳变，建议把目标时长设为源周期的整数倍。

---

## 3. 三条必须先记住的坐标和引用规则

### 3.1 60 FPS 与帧原点

Kimodo 的命令时间基准是 60 FPS。`duration_seconds` 会在内部转换成 60 FPS 的命令帧。

- `pose.get` 和 `animation.analysis` 的时间帧是 **Timeline 全局帧**，字段名通常带 `timeline_frame_60`。
- `animation.generate` 的 `pose_targets`、`root_targets` 和 `effector_targets` 中的 `frame` 是 **新生成 Clip 的局部帧**。
- 改变新 Clip 时长后，源 Clip 的局部帧不能直接当作新 Clip 的目标帧。

按下面两条关系换算。

```text
源 Clip 局部帧 = 分析返回的 Timeline 全局帧 - 源 Clip 的 Timeline 起始帧
新 Clip 局部帧 = 按目标时长和相位重新映射后的帧
```

### 3.2 空间和旋转格式

- 公开命令中的 root 和 effector **位置**使用 Unity 世界空间。
- `animation.generate` 的 root 和 effector **旋转**使用欧拉角 `[x,y,z]`，单位是度。
- 如果后续使用 Unity 的 `pose.set`，其旋转字段使用四元数 `[x,y,z,w]`。这两个命令的旋转格式不能互换。
- `animation.analysis.root_trajectory` 返回世界空间的根轨迹。
- 一米对应一个 Unity 世界单位。

### 3.3 句柄必须来自证据

以下值必须取自命令返回结果。

- 角色名或 `object_ref` 来自 `session.context`。
- Clip 名称、资产路径、GUID 或 GlobalObjectId 来自上下文、历史或用户指定文件。
- Pose 的 `{track,index}` 来自 `pose.get`。
- `root_path` 的 `{track,index}` 来自已分析的 `root_trajectory.path` 或实时 schema 指定的有效 External Pose 槽位。

不要手写一个看起来合理的 `{track,index}`。句柄属于当前 Session，过期或跨角色复用都会使约束失效。

---

## 4. 准备阶段，先做只读检查

Kimodo 的任务分为 Prepare、Execute、Verify 三个阶段。没有目标角色、源 Clip、必要标准或有效引用时，不进入生成阶段。

### 4.1 读取当前上下文

```text
session.context
```

常用参数

```json
{
  "details": ["characters", "clips", "timeline", "tasks"]
}
```

重点读取

- `details.characters[].name` 或 `object_ref`
- `avatar_valid_humanoid`
- `details.clips[].name`、`asset_path`、`start_timeline_frame_60`、`duration_frames`
- 当前 Timeline 的帧率、时长和轨道
- `details.tasks` 中已经存在的请求及状态

如果需要切换到一个明确的 Timeline，可以传入下面的参数

```json
{
  "timeline_path": "Assets/Timelines/WalkHistory.playable",
  "details": ["characters", "clips", "timeline"]
}
```

### 4.2 查历史，避免重复生成

```text
session.history
```

先查看当前 Session 的已有操作。找到已完成的候选或分析后，优先复用其真实资产路径和证据。只有需求或输入确实改变时才提交新的生成。

### 4.3 检查 Clip 的结构设置

```text
clip.inspect
```

Clip 检查示例

```json
{"clip":"Assets/Walk_N.anim"}
```

读取帧率、时长、曲线数量、Loop 设置、根运动设置、资产路径和静态消费者。它回答“这个 Clip 在 Unity 中是什么”，不回答“它看起来是否具有目标风格”。

### 4.4 分析动作和相位

```text
animation.analysis
```

每次调用的 `clips` 必须恰好包含一个角色和一个 Clip。

```json
{
  "clips": [
    {
      "character": "<来自 session.context>",
      "clip": "Assets/Walk_N.anim"
    }
  ],
  "camera": {
    "resolution": [1280, 720]
  }
}
```

分析结果中的常用证据

- `clip.phase_track` 提供动作阶段及其全局帧范围。
- `clip.foot_contacts` 提供左右脚接触事件及其全局帧。
- `clip.keyframes` 提供可用于选取代表性姿势的观察数据。
- `clip.root_trajectory` 提供路径、长度、净位移、平均速度和 `path` 引用。
- `clip.motion_profile` 提供手臂摆动等结构化运动指标。
- `pictures.image_path` 和 `pictures.images` 提供需要打开并核对来源的图像证据。

分析不是生成约束。它告诉 Agent 当前动作发生了什么，Agent 再决定哪些事实要变成目标或验收标准。

### 4.5 `kimodo.help` 是参数的最终入口

连接的 Editor 可用时先查询实时 schema

```json
{"command":"animation.generate"}
```

如果 Editor 暂不可用，读取项目中的 `Command/help.json`。运行时 schema 与仓库文件不一致时，按运行时 schema 调整请求，并记录实际返回的结构化错误。

---

## 5. 执行阶段，提交最小生成请求

### 5.1 最简单的原地动作

`animation.generate` 的四个必填字段如下

- `character`
- `prompt`
- `duration_seconds`
- `locomotion_mode`

最小的原地请求如下

```json
{
  "character": "<session.context 返回的角色>",
  "prompt": "Walk in place slowly with relaxed shoulders alternating foot contacts and a stable upright finish",
  "duration_seconds": 3.0,
  "locomotion_mode": "in_place"
}
```

`in_place` 和 `travel` 都会生成带根轨迹、符合人体动力学的动作。`in_place` 只控制最终 AnimationClip 的 XZ 根运动提取设置，让角色播放时留在原地，同时保留生成的根曲线数据。`travel` 保留 Unity 的 XZ 根运动提取。不要把“原动画看起来原地走”当作 Kimodo 能直接生成原地步态的依据。

`duration_seconds` 指最终 Clip 总时长。带 Loop 的 Inside 生成会把工作时长扩展为源周期的整数倍，最终输出仍使用这个目标时长。若要求最终播放接缝无跳变，推荐直接把 `duration_seconds` 设为源周期的整数倍。仅当用户提出或验收需要时，才在提示词中描述步幅、节奏、摆臂、姿势或脚步接触。若这些属性属于验收标准，则使用 `foot_contacts`、`phase_track` 和播放进行检查。

### 5.2 带位移的动作

`locomotion_mode` 为 `travel` 时，可以显式提供轨迹大小和方向。也可以省略，让模型从提示词推断轨迹。

1. `speed_mps` 和 `distance_m` 最多提供一个。
2. 如果提供起止路径角度，两个字段都要提供。

带位移示例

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

使用 `speed_mps` 时，生成器会根据时长推导距离。使用 `distance_m` 时，生成器会根据时长推导平均速度。若目标是降低带位移动作的速度，优先设定更低的 `speed_mps`；若路线长度必须固定，可用较长时长和 `distance_m`。

“走得慢”既涉及动画周期，也涉及根节点平均速度。原地动作主要检查周期。带位移动作还要检查 `root_trajectory.average_speed_xz`、路径长度和播放观感。

### 5.3 PowerShell 中调用 Unity CLI

只有项目安装并启用了 Pipeline 转发包，且 `unity list` 能看到 `kimodo_command` 时，才能使用下面的转发入口。通过 PowerShell 将 JSON 作为一个参数传给 Unity CLI。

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

使用下面的命令确认转发入口。

```powershell
unity list --project-path 'C:\path\to\UnityProject'
```

`--arguments-json` 必须是完整的 JSON 对象字符串。Unity 命令行指令统一通过 PowerShell 执行。若 `kimodo_command` 尚未注册，先检查项目的 Pipeline 包和 Editor 编译状态，执行 `unity command recompile --project-path 'C:\path\to\UnityProject'`，再重新查询 `unity list`。如果仍看不到该命令，改用项目实际注册的 Pipeline 入口或 Unity Editor 内的 dispatcher/API，不要假设命令已经存在。不要把后端 TCP payload 当作公共 CLI 输入。

`unity command` 的 CLI 等待上限默认是 30 秒，可通过 `--timeout <秒数>` 调整。它与 Kimodo 的 `wait_seconds` 都不是生成任务总时长。生成命令应尽快返回 `request_id`，再分开调用 `generation.get` 轮询。若 CLI 调用先达到超时，先检查 Session 的任务和历史，再决定是否继续轮询，避免重复提交。

在 Unity 进程内，也可以调用下面的 API。

```csharp
string result = KimodoUnityBridge.Api.Animation.Generate(argumentsJson);
```

这与公开 dispatcher 使用同一份 JSON 契约。

### 5.4 Unity CLI 转发和 QuickServer 的关系

这里有两层容易混淆的东西。Unity CLI 是外部调用入口。项目启用 `com.unity.pipeline` 转发包后，`unity command kimodo_command` 会在 Unity Editor 主线程调用 Kimodo 的公开 dispatcher。QuickServer 是项目提供的本地运动生成运行时服务，位于 dispatcher 调用链的运行时一侧。公共命令名和 JSON 字段由 Kimodo dispatcher 及其 schema 定义。

可以把调用链理解为：

```text
PowerShell
  → Unity CLI
  → kimodo_command
  → Kimodo dispatcher
  → 所需运行时服务
```

执行前先用 `unity list --project-path ...` 确认 `kimodo_command` 已注册。通过 Kimodo 公共命令生成动画时，按实时 `kimodo.help` 或 dispatcher schema 提交请求，并根据返回的 `request_id` 使用 `generation.get` 轮询。`--arguments-json` 始终传入 Unity CLI 公共命令所需的完整 JSON 对象，TCP 接口调试使用归档 QuickServer 文档中的协议说明。

如果 QuickServer 运行时不可用或需要更新，使用公开命令 `server.install` 启动安装或刷新任务，保存它返回的 `request_id`，并用 `generation.get` 查询到终态后再提交生成请求。安装请求和动画生成请求使用各自的 ID。

只有任务明确要求直接测试后端 TCP 接口，或需要排查运行时安装、模型和环境变量时，才查阅[归档的 QuickServer 运行时说明](../archive/docs/development/quickserver_zh.md)。其中的下载超时、MP4 输出、FlowHMR 和媒体姿态分析属于扩展运行时内容，不是 `animation.generate` 的主流程。

---

## 6. 异步生命周期，接受不等于完成

生成命令通常先返回一个带 `request_id` 的 `accepted` 状态。

```json
{
  "ok": true,
  "request_id": "<完整 request id>",
  "status": "accepted"
}
```

Agent 必须保存完整的 `request_id`、提交的 prompt、seed、约束和输出名。

使用 `generation.get` 轮询请求。

```json
{
  "request_id": "<原样复制的 request id>",
  "wait_seconds": 10
}
```

状态对应的操作如下。

| 状态 | 下一步 |
| --- | --- |
| `accepted`、`running` | 保留 ID，继续轮询 |
| `completed` | 读取 Clip 元数据、资产路径、`animation_id` 和 `post_analysis` |
| `failed` | 记录 `error` 和失败阶段，修正输入或报告限制 |
| `canceled` | 记录取消原因 |

轮询超时表示任务仍在等待，不表示失败。不要因为一次等待窗口结束就重新提交同一个请求。需要停止任务时才使用 `generation.cancel`。

`wait_seconds` 是 Editor 的协作等待窗口，不是整个生成任务的总超时。`generation.get` 的公共等待上限以实时 schema 为准。

---

## 7. 循环、输出和根运动设置

### 7.1 循环字段

循环使用扁平字段。

```json
{
  "loop_enabled": true,
  "loop_window_frames": 36,
  "loop_sample_count": 4,
  "loop_seam": ["RotationY"]
}
```

`loop_window_frames` 和 `loop_sample_count` 使用 60 FPS 帧。循环始终约束全身姿势连续。`loop_seam` 只用于选择以下根节点闭合通道。

- `positionX`、`positionY`、`positionZ` 分别闭合根节点对应的位置轴，可任意组合。
- `RotationY` 用于闭合根节点水平朝向。

例如，角色沿 Unity +Z 方向直线向前走时，可用 `['positionX', 'RotationY']` 闭合横向位置和朝向，同时循环自动保持全身姿势连续，并保留 Z 轴每周期位移。若要固定根节点高度，可额外加入 `positionY`。不要锁住实际前进轴，否则末尾窗口会被拉回起点位置。

只声明需求中确实需要闭合的通道。生成完成后使用 `clip.inspect` 检查 Unity Clip 的 `loop_time`，并用播放检查首尾是否出现跳变。

### 7.2 输出资产

还可以设置以下字段。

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

`output_mode` 可选 `auto`、`humanoid_muscle`、`character_bone` 和 `model_bone`。`auto` 会根据角色 Animator、Avatar 和骨架信息选择表示。输出文件夹应位于项目的 `Assets` 下，并在提交前确认存在。

`analyze` 默认为 `true`。关闭它会省略生成后的分析步骤，最终验收仍应单独调用 `animation.analysis`。

`genrate_raw` 是另一个命令，专门回放 `generation.get` 在 `include_request_json=true` 时返回的后端请求。普通需求不要直接拼接后端 JSON，也不要用 `genrate_raw` 代替 `animation.generate`。需要精确重放时，连同返回的 `backend_request_attachments_base64` 一起传回。

### 7.3 Clip 设置的后处理

如果已完成的资产需要改变 Loop 或根运动设置，使用 `clip.settings.set`，然后重新 `clip.inspect`。

```json
{
  "clip": "Assets/KimodoGeneratedClips/Walk_Slow_Feminine.anim",
  "settings": {
    "loop_time": true,
    "root_motion_enabled": true
  }
}
```

这一步修改的是 Unity Clip 设置。它不替代生成请求中的时长、路径和姿势约束。
Clip 设置决定 Unity 是否从动画提取 XZ 位移，不保证场景角色的 Transform 一定随之移动。播放端 Animator/Playable 必须消费根运动；若 ALS 通过 CharacterController 自行移动且忽略 Animator 根运动，就要由 ALS 移动逻辑处理轨迹。

### 7.4 提交前检查互斥关系

schema 或命令前置检查会拒绝以下组合。

- `speed_mps` 和 `distance_m` 不能同时提供。路径角度必须成对提供，省略后由提示词推断轨迹。
- `root_path` 不能与速度、距离、路径角度或 `heading_degrees` 同时使用。先选一条轨迹来源。
- `loop_seam` 只能在 `loop_enabled` 为 `true` 时提供。
- `loop_seam` 的位置轴独立选择。带位移循环应保留实际前进轴，避免末尾窗口被拉回起点；直线 +Z 步行可闭合 `positionX` 和 `RotationY`，并按需闭合 `positionY`。
- `loop_enabled` 不能与 `out_source_clip` 或 `out_source_state` 同时使用。需要出场接缝时使用 Out 源窗口。
- 复用已分析的 `root_path` 时，不能同时提供速度、距离、路径角度或 `heading_degrees`。

把这些检查放在提交前，可以避免用一次异步生成来发现本来可以静态判断的请求错误。

---

## 8. 三层硬目标，从整体到局部

先用 Prompt 和时长表达整体动作。只有验收标准要求明确空间或姿势时，才增加硬目标。

下面的坐标只展示字段结构，不能直接复制到实际请求。实际世界坐标应来自用户明确目标、已采样姿势或场景测量；如果任务没有指定根节点位置，不要添加 `root_targets`。

### 8.1 `root_targets`，用于根节点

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

每个元素必须有 `frame`，并至少提供 `position` 或 `rotation`。`frame` 是新 Clip 局部帧，位置是世界坐标，旋转是欧拉角度数。

### 8.2 `pose_targets`，用于引用全身姿势

先调用 `pose.get` 采样一个真实 Pose。

```json
{
  "source": {
    "character": "<character>",
    "timeline_frame_60": 120
  }
}
```

之后在 `pose_targets` 中使用返回的 `{track,index}`。

```json
{
  "pose_targets": [
    {
      "frame": 0,
      "track": "<pose.get 返回的 track>",
      "index": 0,
      "anchor": "body"
    }
  ]
}
```

上例中的 `track` 和 `index` 都是占位值，实际请求必须使用同一次 `pose.get` 返回的完整引用。

`timeline_frame_60` 是源 Timeline 的绝对帧。生成目标的 `frame` 仍然是新 Clip 局部帧。若改变了新 Clip 时长，应先按动作相位重新映射，再写入目标帧。

### 8.3 `effector_targets`，用于手脚末端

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

允许的 `joint` 是 `left_hand`、`right_hand`、`left_foot` 和 `right_foot`。每个目标至少包含 `position` 或 `rotation`。

脚部位置能帮助表达接触点，但少量脚部目标并不能单独定义完整步态。需要自然步态时，还要保留相位覆盖并检查中间过程。

### 8.4 目标组合和预览

同一帧可以组合 Pose、Root 和 Effector 目标。Kimodo 会根据组合选择 Root2D、FullBody 或 Effector 约束。提交前可用 `pose.analysis` 预览同一组目标。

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

检查返回图像、关节世界位置、目标距离和警告。预览不能证明完整动画已经平滑，只能说明目标姿势本身是否可行。

---

## 9. 引用已有动画的三种进阶方式

### 9.1 `inside_source_clip`，动作内部的姿势参考

```json
{
  "inside_source_clip": "Assets/Walk_N.anim",
  "inside_sampling_mode": "mixed",
  "inside_sample_count": 4,
  "inside_post_apply": true
}
```

`inside_sampling_mode` 可选以下值。

- `uniform` 执行均匀采样。
- `foot_exchange` 围绕脚步交换阶段采样。
- `mixed` 合并均匀样本和脚步交换阶段样本。

`inside` 是身体姿势参考。它不会把源 Clip 的每个关键帧逐帧复制到新 Clip，也不会自动保证每个脚步接触发生在精确帧。`inside_post_apply=true` 时，生成阶段的根节点 XZ 和 Yaw 会与源姿势组合，同时保留源姿势的高度、Pitch 和 Roll。

当源动作的相位值得保留而目标风格只需要轻度变化时，`inside` 很合适。当源姿势与目标风格冲突时，分别生成带 `inside` 和不带 `inside` 的候选，用相同标准比较。

外部 `.anim` 必须和目标角色的骨骼路径兼容。Generic 人形源可能需要先由桥接层准备 Humanoid Avatar。无法确认源骨架时先检查兼容性错误，使用原始角色或原模型中的 Clip。

### 9.2 `in_source_clip` 和 `out_source_clip`，边界上下文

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

只需要入场或出场时，只提供对应的一组字段。窗口受源 Clip 可用帧数限制。完成后检查返回的 `inout_sampling`，并在 Timeline 上同时观察生成 Clip 和源窗口证据 Clip。

`in/out` 解决相邻 Clip 的衔接。它们不会替代 `inside` 对生成区间内部身体姿势的参考。

### 9.3 `root_path`，复用已分析轨迹

先运行 `animation.analysis`，再读取以下字段。

```text
clip.root_trajectory.path
```

它应包含当前 Session 有效的 `{track,index}`。然后把这个对象直接放入生成请求。

```json
{
  "root_path": {
    "track": "<root_trajectory.path.track>",
    "index": 0
  },
  "root_path_frame": 0
}
```

上例中的 `track` 和 `index` 都是占位值，实际请求必须原样复制 `clip.root_trajectory.path` 的返回对象。

`root_path` 是 External Pose 槽位引用，输入结构为顶层 `{track,index}`，其值来自 `animation.analysis` 的 `clip.root_trajectory.path`。不要从别的角色、旧 Session 或未经分析的 Clip 猜测它。使用前确认 `coordinate_space`、路径长度和朝向符合当前任务。

`root_path` 会把已分析路径转成生成所需的根节点起止约束。它不能保证新 Clip 的每个中间帧都逐点复现源路径。若中间路线也必须经过特定位置，应在不同局部帧增加经证据确认的 `root_targets`。

---

## 10. 把自然语言需求编译成命令

### 10.1 先拆成四类信息

Agent 先整理下表信息。

| 类别 | 典型问题 | 例子 |
| --- | --- | --- |
| 动作语义 | 做什么，方向和结束状态是什么 | 向前走，最后稳定站立 |
| 必须保持 | 哪些证据不能丢 | 左右脚交替，循环接缝闭合 |
| 必须改变 | 哪些质量需要调整 | 周期更长，上身更柔和，髋部摆动略明显 |
| 未知选择 | 哪个选择会改变结果 | 原地还是带位移，是否保留源姿势 |

再把每个目标映射为“目标 → 证据 → 字段”。

| 目标 | 验收证据 | 首选表达 |
| --- | --- | --- |
| 走得慢 | Clip 周期、根节点平均速度、播放节奏 | `duration_seconds`，带位移时配合 `speed_mps` 或 `distance_m` |
| 保留左右脚交替 | `foot_contacts` 顺序和 `phase_track` | Prompt 加交替脚语义，必要时少量 `effector_targets` |
| 改变上身风格 | 多帧图像和完整播放 | Prompt，必要时使用少量 `pose_targets` |
| 路线一致 | `root_trajectory.path_length_xz`、朝向和样本 | `root_path` 或 travel 路径字段 |
| 接上前后动作 | 边界姿势和 Timeline 接缝 | `in_source_clip`、`out_source_clip` |

### 10.2 慢一点并更有女人味

用户说“把 Walk_N 改得慢一点，有女人味”。这句话不足以直接提交，Agent 应拆成以下目标。

```text
- 保留左右脚交替、步态相位和循环结构。
- 改变周期长度、肩部松弛度、手臂摆幅和髋部侧向转移。
- 确认动作原地播放还是沿原路线移动，以及源 Clip 是否兼容目标角色。
```

原地循环可使用下面的请求。

```json
{
  "character": "<context 中的角色>",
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

如果原 Clip 是带位移的，先从 `clip.inspect` 和 `animation.analysis` 读取路线，再改用 `travel`。`inside_source_clip` 只负责姿势参考，不能代替路线字段。

### 10.3 脚步接触和脚步音频要分开

“提取左右脚接触声”可能指落脚节奏，也可能指实际音频。

1. 从 `animation.analysis.clip.foot_contacts` 和 `phase_track` 读取左右脚事件，用于提取落脚节奏并制定验收标准。
2. `animation.generate` 不生成音频。动画确定后，使用 Unity AudioSource、Timeline 音频轨或项目音频工具，在接触帧添加声音。

`foot_contacts` 是分析证据，不会自动成为生成器的硬约束。若落脚必须发生在指定新 Clip 帧，先将源事件映射到目标周期，再用少量 `pose_targets` 或 `effector_targets` 表达关键接触，并检查脚底位置和中间阶段。

### 10.4 不要机械锁定每一个关键帧

用户说“编辑每一个关键帧”时，先判断真实目标。对常见步态，逐帧硬约束会压缩插值空间，动作可能变僵。

更稳的流程包括以下步骤。

1. 分析源 Clip，得到脚步事件、阶段和关键姿势。
2. 选少量代表帧，例如左脚接触、左脚经过、右脚接触、右脚经过。
3. 用 `pose.get` 采样这些全局帧，得到真实 Pose 槽位。
4. 用 `pose.analysis` 预览姿势是否可行。
5. 只在相位、接触或结束状态确实需要时加入目标，其余帧交给生成器插值。
6. 生成后重新分析并比较，不满足标准时再做针对性修订。

关键帧可以保持动作整体样貌，但它们应当作为经过选择的相位锚点。Prompt 负责整体流动细节，少量 Pose 或末端目标负责关键证据。

把“慢一点并更有女人味”编译成命令时，可以按下面的依赖顺序执行。

```text
animation.analysis
  → 读取 foot_contacts、phase_track 和代表性 keyframes
pose.get
  → 将左脚接触、右脚接触和经过姿势物化为真实 Pose 槽位
pose.set
  → 只修改需要改变风格的肌肉通道或末端目标
pose.analysis
  → 预览这些 Pose 与脚部目标是否可行
animation.generate
  → 用 prompt、duration_seconds、loop_enabled 和少量 pose_targets 合成候选
generation.get
  → 轮询到 completed
animation.analysis
  → 检查新的接触顺序、相位、根轨迹和视觉证据
```

如果只是保留源动作的内部姿势相位，可以在生成请求中加入 `inside_source_clip`，不必把所有源关键帧都转成 `pose_targets`。如果还需要和相邻 Clip 接上，再加入 `in_source_clip` 或 `out_source_clip`。

---

## 11. 验收阶段，按证据检查

### 11.1 三种证据

每项标准都要指向相应证据。

- **视觉证据** 来自打开并核对过的 `animation.analysis` 图像。
- **结构化证据** 来自 `clip` 下的 `phase_track`、`foot_contacts`、`root_trajectory`、`motion_profile` 等字段。
- **播放证据** 来自在 Unity Timeline 或支持的运行时对节奏、脚底滑动、循环接缝和连续性的检查。

静态图片可以支持姿势和构图判断，不能单独证明播放流畅。缺少对应证据时标记 `unknown`。

### 11.2 最小验收清单

完成候选后，执行以下检查。

1. `clip.inspect` 检查帧率、时长、Loop、根运动和资产路径。
2. `animation.analysis` 单独分析该 Clip，使用与基线相同的相机和分辨率。
3. 打开所有相关图片，核对图像与候选资产的对应关系。
4. 读取 `foot_contacts` 和 `phase_track`，检查左右脚顺序和周期。
5. 读取 `root_trajectory`，检查路径、净位移和平均速度。
6. 实际播放，检查脚底滑动、身体跳变、速度连续性和循环接缝。
7. 对每个必要标准标记 `verified`、`failed` 或 `unknown`。

报告示例

```text
周期变慢已标为 `verified`。Clip 时长从基线 2.0 s 变为 3.0 s，播放节奏也变慢。
左右脚交替已标为 `verified`。`foot_contacts` 显示 left → right 的交替顺序。
根节点速度标为 `unknown`。候选为原地模式，没有可比较的位移速度。
女性化风格已标为 `verified`。多帧图像显示肩部放松和适度髋部摆动，播放未见突跳。
循环接缝标为 `failed`。首尾 RotationY 有明显跳变，需要调整 `loop_seam` 或重新生成。
```

### 11.3 候选比较

需要判断 `inside` 是否压制目标风格时，生成两个可比候选。

- 候选 A 使用相同 prompt、时长和循环设置，不加入 `inside_source_clip`。
- 候选 B 使用相同设置，并加入 `inside_source_clip` 和采样参数。

对两个候选分别运行 `animation.analysis`，使用相同图片设置和验收标准。每项标准报告 `candidate_1`、`candidate_2`、`tie` 或 `unknown`，不要把多个维度压成笼统的“更好”。

### 11.4 只针对失败标准修订

修订时记录以下关系。

```text
失败标准 → 证据 → 改动字段 → 新候选 → 新结果
```

比如出现以下问题时，按证据调整相关输入。

```text
脚底滑动 → 左脚接触区间的足部高度和水平速度异常
→ 重新选择脚步相位 Pose，并加入少量 left_foot/right_foot 目标
→ Walk_Slow_Feminine_r1
→ 重新分析并比较
```

新 seed 或新的 `completed` 状态不等于改进。保留满足硬标准且整体退化最少的派生候选，原始 Clip 始终保留。

---

## 12. 常见错误和修正

| 错误 | 修正 |
| --- | --- |
| 使用 `duration_frames` 作为生成输入 | 使用必填的 `duration_seconds` |
| 使用嵌套的 `path`、`loop` 或 `constraints` | 使用当前扁平字段，如 `distance_m`、`loop_enabled`、`pose_targets` |
| 同时提交速度和距离 | 两者只选一个。路径角度成对提供，也可以让提示词推断 |
| 把 `inside` 写成 `constraints[].inside` | 使用 `inside_source_clip` 及其 `inside_*` 字段 |
| 把 `root_path` 写成 `{path:{track,index}}` | 使用顶层 `{track,index}`，来源必须是已分析的有效路径 Pose |
| 把 Timeline 全局帧直接写进生成目标 | 将源帧转换为新 Clip 局部帧 |
| 猜测 `{track,index}` | 用 `pose.get` 或 `animation.analysis` 的返回值 |
| 把 `foot_contacts` 当作硬约束 | 将关键接触映射为少量目标，并检查生成后的事件 |
| 把 `accepted` 当作成功 | 轮询到 `completed`，再完成 Clip 和播放验收 |
| 只看一张静态图判断流畅 | 使用播放或时间序列证据 |
| 覆盖源 Clip | 指定新的 `output_name` 和输出资产路径 |
| 只改变动画时长却忽略根运动 | 对带位移动画同时检查路线长度和平均速度 |
| 把脚步接触声当作生成能力 | 先定动画，再用 Unity 音频轨按接触帧添加声音 |

---

## 13. 面向 Agent 的最小决策树

```text
是否只检查现有动作？
  是 → session.context → clip.inspect → animation.analysis
  否 ↓

是否需要保留源动作内部姿势？
  是 → inside_source_clip + inside_* 字段
  否 → 仅使用 prompt 和必要目标

是否需要前后接缝？
  是 → in_source_clip / out_source_clip
  否 → 不添加边界源字段

是否需要精确姿势或手脚位置？
  是 → pose.get → pose.analysis → pose_targets/root_targets/effector_targets
  否 → 让生成器根据 Prompt 插值

是否要复用路线？
  是 → animation.analysis → root_trajectory.path → root_path
  否 → 提示词描述路线，并用 locomotion_mode 选择播放时是否提取根运动

生成后
  → 保存 request_id
  → generation.get 直到 terminal
  → clip.inspect
  → animation.analysis
  → 打开图片并播放
  → 逐项报告 verified / failed / unknown
```

这套方法的核心是先建立证据和约束，再选择字段。Prompt 表达动作的整体语义，结构化字段表达可测量的硬目标，`inside`、`in/out` 和 `root_path` 处理源动作关系，分析与播放决定候选是否通过。
