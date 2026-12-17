using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp
{
    /// <summary>Wire-format builders for server → client messages (see docs/protocol.md).</summary>
    internal static class Messages
    {
        public static class ErrorCodes
        {
            public const string UnknownMethod = "unknown_method";
            public const string UnknownTool = "unknown_tool";
            public const string InvalidParams = "invalid_params";
            public const string Busy = "busy";
            public const string ToolError = "tool_error";
            public const string Timeout = "timeout";
            public const string Internal = "internal";
            // dialog/answer
            public const string DialogUnsupported = "dialog_unsupported";
            public const string NoDialog = "no_dialog";
            public const string DialogChanged = "dialog_changed";
            public const string ButtonNotFound = "button_not_found";
            public const string DialogFailed = "dialog_failed";
        }

        public static JObject Ok(JToken id, JToken result) => new JObject
        {
            ["type"] = "response",
            ["id"] = id?.DeepClone(),
            ["ok"] = true,
            ["result"] = result,
        };

        public static JObject Error(JToken id, string code, string message) => new JObject
        {
            ["type"] = "response",
            ["id"] = id?.DeepClone(),
            ["ok"] = false,
            ["error"] = new JObject { ["code"] = code, ["message"] = message },
        };

        public static JObject HelloRejected(string error) => new JObject
        {
            ["type"] = "hello",
            ["ok"] = false,
            ["error"] = error,
        };

        public static JObject Reloading(int epoch, JArray carriedIds) => new JObject
        {
            ["type"] = "event",
            ["event"] = "reloading",
            ["epoch"] = epoch,
            ["carried"] = carriedIds,
        };

        public static JObject PlayModeChanged(string state) => new JObject
        {
            ["type"] = "event",
            ["event"] = "playModeChanged",
            ["state"] = state,
        };
    }
}
