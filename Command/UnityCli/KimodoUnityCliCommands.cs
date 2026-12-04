#if KIMODO_UNITY_CLI
using Unity.Pipeline.Commands;

namespace KimodoUnityBridge.Command.UnityCli
{
    /// <summary>
    /// Optional Unity CLI surface. The assembly is enabled only when the
    /// project's com.unity.pipeline package is installed. Unity CLI uses the
    /// graphics Editor by default; callers may explicitly start Unity with
    /// -nographics for commands whose structured work does not need images.
    /// The flag only disables Unity rendering; external Python/CUDA work is
    /// unaffected.
    /// </summary>
    public static class KimodoUnityCliCommands
    {
        [CliCommand(
            "kimodo_command",
            "Invoke a KimodoUnityBridge command through its public dispatcher. Start Unity with graphics by default; set -nographics at Editor launch only when image capture is not needed.",
            MainThreadRequired = true)]
        public static string Invoke(
            [CliArg("name", "Public Kimodo command name, for example animation.analysis.")]
            string name,
            [CliArg("arguments-json", "JSON object containing the command arguments; defaults to {}.")]
            string argumentsJson = "{}")
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new System.ArgumentException("A Kimodo command name is required.", nameof(name));
            }

            return KimodoUnityBridge.Command.command_dispatcher.Invoke(
                name,
                string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        }
    }
}
#endif
