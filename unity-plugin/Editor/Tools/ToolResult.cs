using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp
{
    /// <summary>
    /// The result of a tool call as the model sees it: text and image blocks plus an error flag.
    /// Return it from a <see cref="UnityToolAttribute"/> method when a plain string or object is not enough.
    /// </summary>
    public sealed class ToolResult
    {
        readonly List<JObject> _content = new List<JObject>();

        public bool IsError { get; private set; }

        public static ToolResult Text(string text) => new ToolResult().AddText(text);

        /// <summary>A failed call: the model sees <paramref name="text"/> with <c>isError</c> set.</summary>
        public static ToolResult Error(string text)
        {
            var result = Text(text);
            result.IsError = true;
            return result;
        }

        /// <param name="data">PNG or JPEG bytes.</param>
        /// <param name="mimeType">"image/png" or "image/jpeg"; detected from the bytes when null.</param>
        public static ToolResult Image(byte[] data, string mimeType = null) => new ToolResult().AddImage(data, mimeType);

        public ToolResult AddText(string text)
        {
            _content.Add(new JObject { ["type"] = "text", ["text"] = text ?? "" });
            return this;
        }

        /// <param name="data">PNG or JPEG bytes.</param>
        /// <param name="mimeType">"image/png" or "image/jpeg"; detected from the bytes when null.</param>
        public ToolResult AddImage(byte[] data, string mimeType = null)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            _content.Add(new JObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(data),
                ["mimeType"] = mimeType ?? DetectMimeType(data),
            });
            return this;
        }

        internal JObject ToJson()
        {
            var json = new JObject { ["content"] = new JArray(_content) };
            if (IsError) json["isError"] = true;
            return json;
        }

        static string DetectMimeType(byte[] data) =>
            data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF ? "image/jpeg" : "image/png";
    }

    /// <summary>Context of the current call; declare a parameter of this type to receive it (it is not part of the schema).</summary>
    public sealed class ToolCall
    {
        internal ToolCall(string id, bool resumed, DateTime startedAtUtc)
        {
            Id = id;
            Resumed = resumed;
            StartedAtUtc = startedAtUtc;
        }

        public string Id { get; }

        /// <summary>The call started in a previous domain and is being finished after a domain reload.</summary>
        public bool Resumed { get; }

        public DateTime StartedAtUtc { get; }
    }

    /// <summary>An expected failure: reported to the model as <c>isError</c> with just the message (no stack).</summary>
    public class ToolException : Exception
    {
        public ToolException(string message) : base(message) { }
    }

    /// <summary>Bad arguments; reported as the protocol error <c>invalid_params</c>.</summary>
    public sealed class InvalidParamsException : Exception
    {
        public InvalidParamsException(string message) : base(message) { }
    }

    /// <summary>The Editor cannot take the call right now; reported as the protocol error <c>busy</c>.</summary>
    internal sealed class ToolBusyException : Exception
    {
        public ToolBusyException(string message) : base(message) { }
    }
}
