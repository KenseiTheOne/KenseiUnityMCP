using System.ComponentModel;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal static class LogTools
    {
        [UnityTool("get_logs",
            "Read the Unity console messages captured by the plugin (last 2000; the last 500 survive domain reloads). " +
            "Errors and exceptions include the first 8 stack lines. The reply states the last seq: pass it as 'since' " +
            "to get only newer messages.",
            ReadOnly = true, TimeoutMs = 10000)]
        static string GetLogs(
            [Description("Minimum severity: \"error\" (errors, exceptions, asserts), \"warning\" or \"log\" (everything).")]
            LogLevel level = LogLevel.Log,
            [Description("Only messages with seq greater than this, oldest first.")]
            long? since = null,
            [Description("Case-insensitive substring the message must contain.")]
            string filter = null,
            [Description("Maximum number of messages to return (the newest ones unless 'since' is given).")]
            int limit = 100)
        {
            if (limit < 1) throw new InvalidParamsException("limit must be at least 1");
            return LogBuffer.Format(Plugin.Logs.Query(level, since, filter, limit));
        }

        [UnityTool("clear_logs", "Clear the plugin's log buffer (the Unity Console is not touched). Seq numbers keep growing.",
            TimeoutMs = 10000)]
        static string ClearLogs()
        {
            Plugin.Logs.Clear();
            return $"Log buffer cleared; last seq: {Plugin.Logs.LastSeq}";
        }
    }
}
