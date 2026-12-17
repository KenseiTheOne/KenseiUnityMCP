using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace Kensei.UnityMcp.Tools
{
    internal sealed class ToolDescriptor
    {
        readonly ParameterInfo[] _parameters;

        public ToolDescriptor(MethodInfo method, UnityToolAttribute attribute)
        {
            Method = method;
            Name = attribute.Name;
            Description = attribute.Description;
            ReadOnly = attribute.ReadOnly;
            TimeoutMs = attribute.TimeoutMs;
            CarryOverReload = attribute.CarryOverReload;
            _parameters = method.GetParameters();
            InputSchema = SchemaBuilder.ForParameters(_parameters);
        }

        public MethodInfo Method { get; }
        public string Name { get; }
        public string Description { get; }
        public bool ReadOnly { get; }
        public int TimeoutMs { get; }
        public bool CarryOverReload { get; }
        public JObject InputSchema { get; }

        public JObject ToListEntry() => new JObject
        {
            ["name"] = Name,
            ["description"] = Description,
            ["inputSchema"] = InputSchema.DeepClone(),
            ["readOnly"] = ReadOnly,
            ["timeoutMs"] = TimeoutMs,
        };

        /// <exception cref="InvalidParamsException">Missing, unknown or mistyped arguments.</exception>
        public object[] BindArguments(JObject arguments, ToolCall call)
        {
            arguments ??= new JObject();
            var known = new HashSet<string>(_parameters.Where(p => !SchemaBuilder.IsInjected(p)).Select(p => p.Name));
            var unknown = arguments.Properties().Select(p => p.Name).Where(n => !known.Contains(n)).ToList();
            if (unknown.Count > 0)
                throw new InvalidParamsException(
                    $"unknown argument(s) {string.Join(", ", unknown)}; expected: {string.Join(", ", known)}");

            var values = new object[_parameters.Length];
            for (var i = 0; i < _parameters.Length; i++)
            {
                var p = _parameters[i];
                if (SchemaBuilder.IsInjected(p)) values[i] = call;
                else if (arguments.TryGetValue(p.Name, out var token)) values[i] = SchemaBuilder.ConvertArgument(token, p.ParameterType, p.Name);
                else if (p.HasDefaultValue) values[i] = SchemaBuilder.DefaultValue(p);
                else throw new InvalidParamsException($"missing required argument '{p.Name}'");
            }
            return values;
        }

        /// <summary>Main thread. Exceptions thrown by the tool propagate to the caller.</summary>
        public async Task<ToolResult> Invoke(object[] arguments)
        {
            object returned;
            try
            {
                returned = Method.Invoke(null, arguments);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }

            var task = ResultFormatter.AsTask(returned);
            if (task != null)
            {
                await task;
                returned = ResultFormatter.TaskResult(task);
            }
            return ResultFormatter.ToResult(returned);
        }
    }

    internal sealed class ToolRegistry
    {
        /// <summary>Names of the bridge's own tools: a plugin tool with one of them would be hidden.</summary>
        public static readonly string[] BridgeToolNames = { "status", "select_instance", "wait_ready", "answer_dialog" };

        static readonly Regex NamePattern = new Regex(@"^[a-z][a-z0-9_]{0,63}\z", RegexOptions.CultureInvariant);

        readonly Dictionary<string, ToolDescriptor> _tools;

        ToolRegistry(IEnumerable<ToolDescriptor> tools, IReadOnlyList<string> rejected)
        {
            _tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
            Rejected = rejected;
            var list = new JArray(_tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => t.ToListEntry()));
            Hash = Json.Sha1Hex(Json.Serialize(list));
            ListJson = Json.Serialize(new JObject { ["tools"] = list, ["toolsHash"] = Hash });
        }

        public IReadOnlyCollection<ToolDescriptor> Tools => _tools.Values;

        /// <summary>Why each rejected [UnityTool] method was not registered.</summary>
        public IReadOnlyList<string> Rejected { get; }

        public string Hash { get; }

        /// <summary>Pre-serialized <c>tools/list</c> result, safe to hand out from any thread.</summary>
        public string ListJson { get; }

        public bool TryGet(string name, out ToolDescriptor tool) => _tools.TryGetValue(name ?? "", out tool);

        public static bool IsValidName(string name) => name != null && NamePattern.IsMatch(name);

        /// <summary>
        /// Main thread. Every [UnityTool] method in the domain except those declared inside NUnit test fixtures (tests
        /// declare deliberately broken tools as test data), in a stable order: this package first, then by assembly,
        /// type and method.
        /// </summary>
        public static ToolRegistry Discover(Action<string> reject)
        {
            var own = typeof(ToolRegistry).Assembly;
            var methods = TypeCache.GetMethodsWithAttribute<UnityToolAttribute>()
                .Where(m => m.DeclaringType != null && !IsInTestFixture(m.DeclaringType))
                .OrderBy(m => m.DeclaringType.Assembly == own ? 0 : 1)
                .ThenBy(m => m.DeclaringType.Assembly.GetName().Name, StringComparer.Ordinal)
                .ThenBy(m => m.DeclaringType.FullName, StringComparer.Ordinal)
                .ThenBy(m => m.Name, StringComparer.Ordinal)
                .ThenBy(m => m.ToString(), StringComparer.Ordinal);
            return Build(methods, reject);
        }

        /// <summary>The type or one it is nested in is a test fixture: has an NUnit attribute or NUnit/[UnityTest] methods.</summary>
        internal static bool IsInTestFixture(Type type)
        {
            for (var t = type; t != null; t = t.DeclaringType)
            {
                if (t.CustomAttributes.Any(IsTestAttribute)) return true;
                var methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (methods.Any(m => m.CustomAttributes.Any(IsTestAttribute))) return true;
            }
            return false;
        }

        static bool IsTestAttribute(CustomAttributeData attribute)
        {
            var type = attribute.AttributeType;
            return type.Namespace == "NUnit.Framework" || type.FullName == "UnityEngine.TestTools.UnityTestAttribute";
        }

        /// <summary>
        /// Built-in tools (this assembly) keep their names; a name claimed by several project tools goes to none of
        /// them, so which one runs never depends on assembly or type order.
        /// </summary>
        public static ToolRegistry Build(IEnumerable<MethodInfo> methods, Action<string> reject)
        {
            var own = typeof(ToolRegistry).Assembly;
            var candidates = methods
                .Select(m => (method: m, attribute: m.GetCustomAttribute<UnityToolAttribute>()))
                .Where(c => c.attribute != null)
                .ToList();
            var builtInNames = new HashSet<string>(
                candidates.Where(c => c.method.DeclaringType?.Assembly == own).Select(c => c.attribute.Name), StringComparer.Ordinal);
            var contested = candidates
                .Where(c => c.method.DeclaringType?.Assembly != own && c.attribute.Name != null)
                .GroupBy(c => c.attribute.Name, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .ToDictionary(g => g.Key, g => g.Select(c => Where(c.method)).ToList(), StringComparer.Ordinal);

            var tools = new List<ToolDescriptor>();
            var rejected = new List<string>();
            var taken = new HashSet<string>(BridgeToolNames, StringComparer.Ordinal);
            foreach (var (method, attribute) in candidates)
            {
                var builtIn = method.DeclaringType?.Assembly == own;
                var problem = Validate(method, attribute, taken);
                if (problem == null && !builtIn && builtInNames.Contains(attribute.Name))
                    problem = $"'{attribute.Name}' is a built-in tool";
                if (problem == null && !builtIn && contested.TryGetValue(attribute.Name, out var claimants))
                    problem = $"{claimants.Count} tools are named '{attribute.Name}' ({string.Join(", ", claimants)}), so none of them is registered";
                if (problem == null)
                {
                    try
                    {
                        tools.Add(new ToolDescriptor(method, attribute));
                        taken.Add(attribute.Name);
                        continue;
                    }
                    catch (NotSupportedException e)
                    {
                        problem = e.Message;
                    }
                }
                var message = $"[UnityTool(\"{attribute.Name}\")] {Where(method)} is not registered: {problem}";
                rejected.Add(message);
                reject(message);
            }
            return new ToolRegistry(tools, rejected);
        }

        static string Where(MethodInfo method) => $"{method.DeclaringType?.FullName}.{method.Name}";

        static string Validate(MethodInfo method, UnityToolAttribute attribute, HashSet<string> taken)
        {
            if (!IsValidName(attribute.Name))
                return "the name must match ^[a-z][a-z0-9_]{0,63}$ (lowercase letters, digits, '_'; starts with a letter)";
            if (Array.IndexOf(BridgeToolNames, attribute.Name) >= 0) return $"'{attribute.Name}' is a tool of the bridge itself";
            if (taken.Contains(attribute.Name)) return $"another tool is already named '{attribute.Name}'";
            if (!method.IsStatic) return "the method must be static";
            if (method.ContainsGenericParameters) return "the method must not be generic";
            if (string.IsNullOrWhiteSpace(attribute.Description)) return "the description is empty";
            if (attribute.TimeoutMs <= 0) return "TimeoutMs must be positive";
            return null;
        }
    }
}
