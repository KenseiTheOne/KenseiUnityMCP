using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace Kensei.UnityMcp.Tools
{
    /// <summary>Turns whatever a tool (or run_csharp code) returned or threw into what the model sees.</summary>
    internal static class ResultFormatter
    {
        public const int MaxDepth = 8;
        public const int MaxItems = 200;
        public const int MaxMembers = 64;

        /// <summary>Values converted per result: shared references are expanded once per path, so a wide graph grows fast.</summary>
        public const int MaxNodes = 10_000;

        static readonly DefaultContractResolver Resolver = new DefaultContractResolver();

        public static ToolResult ToResult(object value)
        {
            switch (value)
            {
                case null: return ToolResult.Text("OK");
                case ToolResult result: return result;
                case string text: return ToolResult.Text(text);
                default: return ToolResult.Text(ToText(value));
            }
        }

        /// <summary>Strings and chars verbatim, everything else as indented JSON.</summary>
        public static string ToText(object value) =>
            value is string || value is char ? value.ToString() : ToJson(value).ToString(Formatting.Indented);

        /// <summary>
        /// Never throws and always terminates: cycles, anything deeper than <see cref="MaxDepth"/> and everything past
        /// <see cref="MaxNodes"/> become placeholder strings; a throwing getter or sequence becomes its error message.
        /// Members are chosen like Newtonsoft does ([JsonIgnore], [JsonProperty] apply), except that a struct with
        /// public fields is described by its fields only (Vector3, float3: their derived properties would recurse).
        /// </summary>
        public static JToken ToJson(object value) => new Walk().Convert(value, 0);

        /// <summary>The value of a finished task (null for a non-generic one); call only once it has completed.</summary>
        public static object TaskResult(Task task)
        {
            var type = task.GetType();
            while (type != null && !(type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))) type = type.BaseType;
            // An 'async Task' method returns a Task<VoidTaskResult> at run time.
            if (type == null || type.GetGenericArguments()[0].Name == "VoidTaskResult") return null;
            return type.GetProperty("Result").GetValue(task);
        }

        /// <summary>ValueTask and ValueTask&lt;T&gt; as a Task; null for anything else.</summary>
        public static Task AsTask(object value)
        {
            if (value is Task task) return task;
            if (value is ValueTask valueTask) return valueTask.AsTask();
            var type = value?.GetType();
            if (type != null && type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
                return (Task)type.GetMethod("AsTask").Invoke(value, null);
            return null;
        }

        sealed class Walk
        {
            readonly HashSet<object> _path = new HashSet<object>(ReferenceEqualityComparer.Instance);
            int _nodes;

            public JToken Convert(object value, int depth)
            {
                if (value == null) return JValue.CreateNull();
                if (value is UnityEngine.Object unityObject) return Describe(unityObject);
                if (value is JToken token) return token.DeepClone();

                var type = value.GetType();
                if (value is bool b) return new JValue(b);
                if (value is string || value is char || value is Guid || value is Uri) return new JValue(value.ToString());
                if (type.IsPrimitive || value is decimal) return Number(value);
                if (value is Enum) return new JValue(value.ToString());
                if (value is DateTime || value is DateTimeOffset || value is TimeSpan)
                    return new JValue(((IFormattable)value).ToString(value is TimeSpan ? "c" : "o", CultureInfo.InvariantCulture));
                if (value is Type t) return new JValue(t.FullName);
                if (value is Delegate || value is MemberInfo || value is Assembly) return new JValue(value.ToString());
                // Reading Result of an unfinished task blocks; on the main thread that is a deadlock.
                if (value is Task task)
                    return task.Status == TaskStatus.RanToCompletion ? Convert(TaskResult(task), depth) : new JValue($"<Task: {task.Status}>");
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
                    return Convert(AsTask(value), depth);
                if (value is ValueTask) return new JValue("<ValueTask>");

                if (++_nodes > MaxNodes) return new JValue($"<truncated: more than {MaxNodes} values>");
                if (depth >= MaxDepth) return new JValue($"<{FriendlyName(type)}: max depth {MaxDepth}>");
                if (!type.IsValueType && !_path.Add(value)) return new JValue($"<{FriendlyName(type)}: cycle>");
                try
                {
                    if (value is IDictionary dictionary) return ConvertDictionary(dictionary, depth);
                    if (value is Array array && array.Rank > 1) return MultiDimensional(array, 0, new int[array.Rank], depth);
                    if (value is IEnumerable enumerable) return Sequence(enumerable, depth);
                    return Members(value, type, depth);
                }
                finally
                {
                    if (!type.IsValueType) _path.Remove(value);
                }
            }

            JObject ConvertDictionary(IDictionary dictionary, int depth)
            {
                var obj = new JObject();
                var count = 0;
                try
                {
                    foreach (DictionaryEntry e in dictionary)
                    {
                        if (count++ == MaxItems)
                        {
                            obj["…"] = $"{dictionary.Count - MaxItems} more";
                            break;
                        }
                        var key = System.Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? "null";
                        // Keys 1 and "1" print the same; keep both entries.
                        for (var n = 2; obj.ContainsKey(key); n++) key = $"{System.Convert.ToString(e.Key, CultureInfo.InvariantCulture)} ({n})";
                        obj[key] = Convert(e.Value, depth + 1);
                    }
                }
                catch (Exception e)
                {
                    obj["<error>"] = Failure(e);
                }
                return obj;
            }

            JArray Sequence(IEnumerable enumerable, int depth)
            {
                var array = new JArray();
                try
                {
                    foreach (var item in enumerable)
                    {
                        // Stop early: the sequence may be lazy and endless.
                        if (array.Count == MaxItems)
                        {
                            array.Add(enumerable is ICollection c ? $"… {c.Count - MaxItems} more" : "… more");
                            break;
                        }
                        array.Add(Convert(item, depth + 1));
                    }
                }
                catch (Exception e)
                {
                    // A lazy sequence runs the caller's code while it is enumerated here.
                    array.Add(Failure(e));
                }
                return array;
            }

            JArray MultiDimensional(Array array, int dimension, int[] index, int depth)
            {
                var result = new JArray();
                var length = array.GetLength(dimension);
                for (var i = 0; i < length; i++)
                {
                    if (i == MaxItems)
                    {
                        result.Add($"… {length - MaxItems} more");
                        break;
                    }
                    index[dimension] = array.GetLowerBound(dimension) + i;
                    result.Add(dimension == array.Rank - 1
                        ? Convert(array.GetValue(index), depth + 1)
                        : MultiDimensional(array, dimension + 1, index, depth + 1));
                }
                return result;
            }

            JObject Members(object value, Type type, int depth)
            {
                var obj = new JObject();
                var fieldsOnly = type.IsValueType && type.GetFields(BindingFlags.Public | BindingFlags.Instance).Length > 0;
                foreach (var (name, getter) in Readable(type, fieldsOnly))
                {
                    if (obj.Count == MaxMembers)
                    {
                        obj["…"] = "more members";
                        break;
                    }
                    if (obj.ContainsKey(name)) continue;
                    obj[name] = Get(() => getter(value), depth);
                }
                return obj;
            }

            JToken Get(Func<object> getter, int depth)
            {
                object value;
                try
                {
                    value = getter();
                }
                catch (Exception e)
                {
                    return Failure(e);
                }
                return Convert(value, depth + 1);
            }
        }

        /// <summary>The members Newtonsoft would write; plain reflection if it has no object contract for the type.</summary>
        static IEnumerable<(string name, Func<object, object> getter)> Readable(Type type, bool fieldsOnly)
        {
            JsonObjectContract contract;
            try { contract = Resolver.ResolveContract(type) as JsonObjectContract; }
            catch (Exception) { contract = null; }

            if (contract != null)
            {
                return contract.Properties
                    .Where(p => !p.Ignored && p.Readable && p.ValueProvider != null)
                    .Where(p => !fieldsOnly || IsField(type, p.UnderlyingName) || p.AttributeProvider?.GetAttributes(typeof(JsonPropertyAttribute), true).Count > 0)
                    .Select(p => (p.PropertyName, (Func<object, object>)p.ValueProvider.GetValue))
                    .ToList();
            }

            var members = new List<(string, Func<object, object>)>();
            foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Instance)) members.Add((f.Name, f.GetValue));
            if (fieldsOnly) return members;
            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                         .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && p.GetMethod.IsPublic))
                members.Add((p.Name, p.GetValue));
            return members;
        }

        static bool IsField(Type type, string name) =>
            name != null && type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) != null;

        static JValue Failure(Exception e)
        {
            var inner = e;
            while ((inner is TargetInvocationException || inner is JsonSerializationException) && inner.InnerException != null)
                inner = inner.InnerException;
            return new JValue($"<{inner.GetType().Name}: {inner.Message}>");
        }

        static JToken Describe(UnityEngine.Object obj)
        {
            // A destroyed object is not null in C# but == null in Unity, and its name throws.
            if (obj == null) return JValue.CreateNull();
            return new JObject
            {
                ["name"] = obj.name,
                ["type"] = obj.GetType().FullName,
                ["instanceId"] = obj.GetInstanceID(),
            };
        }

        static JToken Number(object value)
        {
            switch (value)
            {
                case float f when float.IsNaN(f) || float.IsInfinity(f): return new JValue(f.ToString(CultureInfo.InvariantCulture));
                case double d when double.IsNaN(d) || double.IsInfinity(d): return new JValue(d.ToString(CultureInfo.InvariantCulture));
                case IntPtr p: return new JValue(p.ToInt64());
                case UIntPtr u: return new JValue(u.ToUInt64());
                default: return new JValue(value);
            }
        }

        static string FriendlyName(Type type) => type.IsGenericType ? type.Name.Substring(0, type.Name.IndexOf('`')) : type.Name;

        /// <summary>"Type: message" plus up to <paramref name="maxStackLines"/> stack lines of the thrower's own code.</summary>
        public static string DescribeException(Exception e, int maxStackLines)
        {
            e = Unwrap(e);
            var lines = new List<string> { $"{e.GetType().FullName}: {e.Message}" };
            lines.AddRange(StackLines(e.StackTrace).Take(maxStackLines));
            if (e.InnerException != null) lines.Add($"Inner exception: {Unwrap(e.InnerException).GetType().FullName}: {Unwrap(e.InnerException).Message}");
            return string.Join("\n", lines);
        }

        public static Exception Unwrap(Exception e)
        {
            while (true)
            {
                if (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
                else if (e is AggregateException a && a.InnerExceptions.Count == 1) e = a.InnerExceptions[0];
                else return e;
            }
        }

        /// <summary>Stack frames without the invocation machinery (reflection, async plumbing, this plugin's dispatcher).</summary>
        internal static IEnumerable<string> StackLines(string stackTrace)
        {
            if (string.IsNullOrEmpty(stackTrace)) yield break;
            foreach (var raw in stackTrace.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || IsPlumbing(line)) continue;
                // Mono's IL offset ("[0x00001]") and, without symbols, "in <module-guid>:0" only add noise.
                yield return NoSymbols.Replace(IlOffset.Replace(line, ""), "");
            }
        }

        static readonly Regex IlOffset = new Regex(@" \[0x[0-9a-f]+\]", RegexOptions.CultureInvariant);
        static readonly Regex NoSymbols = new Regex(@" in <[0-9a-f]+>:0$", RegexOptions.CultureInvariant);

        static bool IsPlumbing(string line) =>
            line.StartsWith("at System.Reflection.", StringComparison.Ordinal)
            || line.StartsWith("at (wrapper ", StringComparison.Ordinal)
            || line.StartsWith("at System.RuntimeMethodHandle", StringComparison.Ordinal)
            || line.StartsWith("at System.Runtime.ExceptionServices.", StringComparison.Ordinal)
            || line.StartsWith("at System.Runtime.CompilerServices.", StringComparison.Ordinal)
            || line.StartsWith("at System.Threading.", StringComparison.Ordinal)
            || line.StartsWith("--- End of", StringComparison.Ordinal)
            || line.StartsWith("at Kensei.UnityMcp.Tools.ToolDescriptor", StringComparison.Ordinal)
            || line.StartsWith("at Kensei.UnityMcp.Dispatcher", StringComparison.Ordinal)
            || line.StartsWith("at Kensei.UnityMcp.Tools.BuiltIn.CSharpRunner", StringComparison.Ordinal)
            || line.StartsWith("at Kensei.UnityMcp.Tools.ResultFormatter", StringComparison.Ordinal)
            || line.StartsWith("at Kensei.UnityMcp.MainThread", StringComparison.Ordinal);

        sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();

            public new bool Equals(object x, object y) => ReferenceEquals(x, y);

            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
