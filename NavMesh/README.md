# Optional NavMesh bridge

This directory is an optional runtime extension for KimodoUnityBridge.

`KimodoTool.NavMesh.asmdef` references the Kimodo runtime assembly and Unity's
`Unity.AI.Navigation` assembly. Its `versionDefines` entry defines
`KIMODO_HAS_AI_NAVIGATION` when `com.unity.ai.navigation` version `1.0.0` or
newer is installed. The assembly also requires that symbol through
`defineConstraints`, and the source is wrapped in the same preprocessor symbol.

When the NavMesh package is absent, this directory contributes no compiled
runtime code and the main Kimodo assembly remains independent. When it is
present, add `KimodoNavMeshRouteBridge` beside a `NavMeshAgent`,
`KimodoRuntimeMotionDriver`, and `KimodoCliMotionRoutePlanner`. Call
`SetDestination` from gameplay code; the component keeps NavMesh in charge of
pathfinding and forwards path corners to Kimodo as world-space waypoints.
