using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp.Tools
{
    /// <summary>Builds JSON Schema for tool parameters and converts JSON arguments back to CLR values.</summary>
    internal static class SchemaBuilder
    {
        public static bool IsInjected(ParameterInfo parameter) => parameter.ParameterType == typeof(ToolCall);

        public static JObject ForParameters(IEnumerable<ParameterInfo> parameters)
        {
            var properties = new JObject();
            var required = new JArray();
            foreach (var p in parameters.Where(p => !IsInjected(p)))
            {
                var custom = p.GetCustomAttribute<JsonSchemaAttribute>()?.Schema;
                var schema = custom != null ? JObject.Parse(custom) : ForType(p.ParameterType);
                var types = p.GetCustomAttribute<JsonTypesAttribute>()?.Types;
                if (types != null) (schema["items"] as JObject ?? schema)["type"] = types.Length == 1 ? (JToken)types[0] : new JArray(types);
                var description = p.GetCustomAttribute<DescriptionAttribute>()?.Description;
                if (!string.IsNullOrEmpty(description)) schema["description"] = description;
                if (p.HasDefaultValue)
                {
                    var value = DefaultValue(p);
                    if (value != null) schema["default"] = ToJson(value);
                }
                else
                {
                    required.Add(p.Name);
                }
                properties[p.Name] = schema;
            }

            var result = new JObject { ["type"] = "object", ["properties"] = properties };
            if (required.Count > 0) result["required"] = required;
            result["additionalProperties"] = false;
            return result;
        }

        /// <exception cref="NotSupportedException">The type has no JSON Schema mapping.</exception>
        public static JObject ForType(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type.IsEnum)
                return new JObject { ["type"] = "string", ["enum"] = new JArray(Enum.GetNames(type).Select(CamelCase)) };
            var elementType = ElementType(type);
            if (elementType != null) return new JObject { ["type"] = "array", ["items"] = ForType(elementType) };
            if (type == typeof(JToken)) return new JObject(); // any JSON value
            var jsonType = JsonType(type) ?? throw new NotSupportedException($"parameter type {type.Name} is not supported");
            return new JObject { ["type"] = jsonType };
        }

        /// <exception cref="InvalidParamsException">The value does not fit the parameter type.</exception>
        public static object ConvertArgument(JToken token, Type type, string name)
        {
            var nullable = !type.IsValueType || Nullable.GetUnderlyingType(type) != null;
            if (type == typeof(JToken)) return token.Type == JTokenType.Null ? null : token.DeepClone();
            if (token.Type == JTokenType.Null)
            {
                if (nullable) return null;
                throw new InvalidParamsException($"argument '{name}' must not be null");
            }

            var target = Nullable.GetUnderlyingType(type) ?? type;
            if (target.IsEnum) return ParseEnum(token, target, name);

            var elementType = ElementType(target);
            if (elementType != null)
            {
                if (token.Type != JTokenType.Array) throw TypeMismatch(name, "array");
                var items = ((JArray)token).Select((item, i) => ConvertArgument(item, elementType, $"{name}[{i}]")).ToArray();
                if (target.IsArray)
                {
                    var array = Array.CreateInstance(elementType, items.Length);
                    for (var i = 0; i < items.Length; i++) array.SetValue(items[i], i);
                    return array;
                }
                var list = (System.Collections.IList)Activator.CreateInstance(target);
                foreach (var item in items) list.Add(item);
                return list;
            }

            var expected = JsonType(target);
            if (!Matches(token.Type, expected)) throw TypeMismatch(name, expected);
            if (target == typeof(JObject)) return token.DeepClone();
            try
            {
                return token.ToObject(target);
            }
            catch (Exception e) when (e is OverflowException || e is FormatException || e is ArgumentException)
            {
                throw new InvalidParamsException($"argument '{name}': {e.Message}");
            }
        }

        public static string CamelCase(string name) =>
            string.IsNullOrEmpty(name) ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);

        public static object DefaultValue(ParameterInfo p)
        {
            var value = p.DefaultValue is DBNull ? null : p.DefaultValue;
            var target = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
            // Some runtimes report an enum default as its underlying integer.
            if (value != null && target.IsEnum && !(value is Enum)) value = Enum.ToObject(target, value);
            return value;
        }

        static JToken ToJson(object value) => value is Enum e ? new JValue(CamelCase(e.ToString())) : JToken.FromObject(value);

        static object ParseEnum(JToken token, Type type, string name)
        {
            if (token.Type == JTokenType.String)
            {
                var text = (string)token;
                foreach (var member in Enum.GetNames(type))
                    if (string.Equals(member, text, StringComparison.OrdinalIgnoreCase))
                        return Enum.Parse(type, member);
            }
            var allowed = string.Join(", ", Enum.GetNames(type).Select(n => $"\"{CamelCase(n)}\""));
            throw new InvalidParamsException($"argument '{name}' must be one of {allowed}");
        }

        static Type ElementType(Type type)
        {
            if (type.IsArray) return type.GetElementType();
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)) return type.GetGenericArguments()[0];
            return null;
        }

        static string JsonType(Type type)
        {
            if (type == typeof(string)) return "string";
            if (type == typeof(bool)) return "boolean";
            if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
                || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte))
                return "integer";
            if (type == typeof(float) || type == typeof(double) || type == typeof(decimal)) return "number";
            if (type == typeof(JObject)) return "object";
            return null;
        }

        static bool Matches(JTokenType actual, string expected)
        {
            switch (expected)
            {
                case "string": return actual == JTokenType.String;
                case "boolean": return actual == JTokenType.Boolean;
                case "integer": return actual == JTokenType.Integer;
                case "number": return actual == JTokenType.Integer || actual == JTokenType.Float;
                case "object": return actual == JTokenType.Object;
                default: return false;
            }
        }

        static InvalidParamsException TypeMismatch(string name, string expected) =>
            new InvalidParamsException($"argument '{name}' must be of type {expected}");
    }
}

namespace Kensei.UnityMcp.Tools
{
    /// <summary>
    /// Narrows the JSON Schema "type" of a <see cref="JToken"/> parameter (or of the items of a JToken array), e.g.
    /// a target that is a string or an integer. The tool still checks the value itself.
    /// </summary>
    [AttributeUsage(AttributeTargets.Parameter)]
    internal sealed class JsonTypesAttribute : Attribute
    {
        public JsonTypesAttribute(params string[] types) => Types = types;

        public string[] Types { get; }
    }
}

namespace Kensei.UnityMcp.Tools
{
    /// <summary>
    /// Replaces the JSON Schema generated for a parameter (description and default are still added), for structured
    /// values such as an array of {component, property, value}. The tool still checks the value itself.
    /// </summary>
    [AttributeUsage(AttributeTargets.Parameter)]
    internal sealed class JsonSchemaAttribute : Attribute
    {
        public JsonSchemaAttribute(string schema) => Schema = schema;

        public string Schema { get; }
    }
}
