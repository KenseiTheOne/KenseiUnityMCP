using System;

namespace Kensei.UnityMcp
{
    /// <summary>
    /// Marks a static method (in any assembly, public or not) as an MCP tool. The name must match
    /// <c>^[a-z][a-z0-9_]{0,63}$</c> and be unique, built-in tools included; a rejected method is reported in the
    /// Unity Console and counted in the bridge's <c>status</c>.
    /// The input schema is built from the method's parameters: primitives, strings, enums (camelCase names),
    /// nullable types, arrays/lists of those, JObject and JToken (any JSON value). A parameter with a default value is optional;
    /// <see cref="System.ComponentModel.DescriptionAttribute"/> on a parameter becomes its description; a
    /// <see cref="ToolCall"/> parameter is injected and not part of the schema.
    /// Return types: void ("OK"), string, <see cref="ToolResult"/>, any other object (serialized to JSON;
    /// UnityEngine.Object as {name, type, instanceId}), or a Task of one of them (awaited on the main thread).
    /// Exceptions become <c>isError</c> results with the type, message and stack; <see cref="ToolException"/>
    /// with the message only. The method runs on the Editor main thread.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class UnityToolAttribute : Attribute
    {
        public UnityToolAttribute(string name, string description)
        {
            Name = name;
            Description = description;
        }

        public string Name { get; }
        public string Description { get; }

        /// <summary>The call only reads state: the bridge may retry it once after an unexpected disconnect.</summary>
        public bool ReadOnly { get; set; }

        /// <summary>How long the bridge waits for the result.</summary>
        public int TimeoutMs { get; set; } = 30000;

        /// <summary>
        /// If a domain reload starts while the call is in flight, the call is persisted and the method is invoked
        /// again in the new domain with <see cref="ToolCall.Resumed"/> set, to finish it.
        /// </summary>
        public bool CarryOverReload { get; set; }
    }
}
