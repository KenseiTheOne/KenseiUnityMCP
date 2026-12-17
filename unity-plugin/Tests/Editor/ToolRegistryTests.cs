using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Kensei.UnityMcp.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Kensei.UnityMcp.Tests
{
    public class ToolRegistryTests
    {
        internal enum Mode
        {
            Fast,
            VerySlow,
        }

        static class SampleTools
        {
            [UnityTool("sample", "A sample tool", ReadOnly = true, TimeoutMs = 1234)]
            public static string Sample(
                ToolCall call,
                [System.ComponentModel.Description("The name")] string name,
                int count = 3,
                bool flag = false,
                double ratio = 0.5,
                Mode mode = Mode.VerySlow,
                int? since = null,
                string[] tags = null,
                JObject extra = null)
            {
                return $"{call?.Id}|{name}|{count}|{flag}|{ratio.ToString(CultureInfo.InvariantCulture)}|{mode}|{since}|{(tags == null ? "-" : string.Join(",", tags))}|{extra?["k"]}";
            }

            [UnityTool("async_sample", "Async")]
            public static Task<ToolResult> AsyncSample(int value) => Task.FromResult(ToolResult.Text($"value={value}"));

            [UnityTool("returns_object", "Object result")]
            public static object ReturnsObject() => new { answer = 42 };

            [UnityTool("void_tool", "No result")]
            public static void VoidTool() { }

            [UnityTool("twin", "Same name as the next one")]
            public static string Twin1() => "";

            [UnityTool("twin", "Same name as the previous one")]
            public static string Twin2() => "";

            [UnityTool("bad_param", "Unsupported parameter type")]
            public static string BadParam(System.DateTime when) => "";
        }

        static class NamedTools
        {
            [UnityTool("good_name_2", "Valid")]
            public static string Good() => "";

            [UnityTool("Bad-Name", "Upper case and a dash")]
            public static string BadName() => "";

            [UnityTool("2fast", "Starts with a digit")]
            public static string Digit() => "";

            [UnityTool("", "Empty")]
            public static string Empty() => "";

            [UnityTool("status", "The bridge's own tool")]
            public static string Status() => "";

            [UnityTool("answer_dialog", "The bridge's own tool")]
            public static string AnswerDialog() => "";

            [UnityTool("twin_name", "Duplicate")]
            public static string Again() => "";

            [UnityTool("twin_name", "Duplicate")]
            public static string AgainToo() => "";

            [UnityTool("no_description", " ")]
            public static string NoDescription() => "";
        }

        sealed class InstanceTools
        {
            [UnityTool("instance_method", "Not static")]
            public string NotStatic() => "";
        }

        static ToolRegistry Build(List<string> warnings = null)
        {
            var methods = typeof(SampleTools).GetMethods(BindingFlags.Static | BindingFlags.Public);
            return ToolRegistry.Build(methods, w => warnings?.Add(w));
        }

        static ToolDescriptor Sample()
        {
            Assert.That(Build().TryGet("sample", out var tool), Is.True);
            return tool;
        }

        [Test]
        public void BuildsSchemaFromSignature()
        {
            var schema = Sample().InputSchema;
            var props = (JObject)schema["properties"];

            Assert.That((string)schema["type"], Is.EqualTo("object"));
            Assert.That((bool)schema["additionalProperties"], Is.False);
            Assert.That(props.Properties().Select(p => p.Name),
                Is.EqualTo(new[] { "name", "count", "flag", "ratio", "mode", "since", "tags", "extra" }));
            Assert.That(schema["required"].ToObject<string[]>(), Is.EqualTo(new[] { "name" }));

            Assert.That((string)props["name"]["type"], Is.EqualTo("string"));
            Assert.That((string)props["name"]["description"], Is.EqualTo("The name"));
            Assert.That((string)props["count"]["type"], Is.EqualTo("integer"));
            Assert.That((int)props["count"]["default"], Is.EqualTo(3));
            Assert.That((string)props["flag"]["type"], Is.EqualTo("boolean"));
            Assert.That((string)props["ratio"]["type"], Is.EqualTo("number"));
            Assert.That(props["mode"]["enum"].ToObject<string[]>(), Is.EqualTo(new[] { "fast", "verySlow" }));
            Assert.That((string)props["mode"]["default"], Is.EqualTo("verySlow"));
            Assert.That((string)props["since"]["type"], Is.EqualTo("integer"));
            Assert.That(props["since"]["default"], Is.Null);
            Assert.That((string)props["tags"]["type"], Is.EqualTo("array"));
            Assert.That((string)props["tags"]["items"]["type"], Is.EqualTo("string"));
            Assert.That((string)props["extra"]["type"], Is.EqualTo("object"));
        }

        [Test]
        public void ListEntryCarriesMetadata()
        {
            var entry = Sample().ToListEntry();
            Assert.That((string)entry["name"], Is.EqualTo("sample"));
            Assert.That((string)entry["description"], Is.EqualTo("A sample tool"));
            Assert.That((bool)entry["readOnly"], Is.True);
            Assert.That((int)entry["timeoutMs"], Is.EqualTo(1234));
            Assert.That(entry["inputSchema"], Is.Not.Null);
        }

        [Test]
        public void SkipsDuplicatesAndUnsupportedSignatures()
        {
            var warnings = new List<string>();
            var registry = Build(warnings);
            Assert.That(registry.Tools.Select(t => t.Name).OrderBy(n => n),
                Is.EqualTo(new[] { "async_sample", "returns_object", "sample", "void_tool" }));
            Assert.That(warnings.Count, Is.EqualTo(3));
            Assert.That(registry.Rejected, Is.EqualTo(warnings));
            Assert.That(warnings, Has.Some.Contains("Twin1 is not registered: 2 tools are named 'twin'"));
            Assert.That(warnings, Has.Some.Contains("Twin2 is not registered: 2 tools are named 'twin'"));
            Assert.That(warnings, Has.Some.Contains("BadParam is not registered").And.Some.Contains("DateTime"));
        }

        [TestCase("a", true)]
        [TestCase("run_csharp", true)]
        [TestCase("x9_", true)]
        [TestCase("Upper", false)]
        [TestCase("with-dash", false)]
        [TestCase("_lead", false)]
        [TestCase("9lead", false)]
        [TestCase("sp ace", false)]
        [TestCase("my_tool\n", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        public void ValidatesToolNames(string name, bool valid) => Assert.That(ToolRegistry.IsValidName(name), Is.EqualTo(valid));

        [Test]
        public void NameLengthLimitIs64()
        {
            Assert.That(ToolRegistry.IsValidName("a" + new string('b', 63)), Is.True);
            Assert.That(ToolRegistry.IsValidName("a" + new string('b', 64)), Is.False);
        }

        [Test]
        public void DetectsTypesInsideTestFixtures()
        {
            Assert.That(ToolRegistry.IsInTestFixture(typeof(SampleTools)), Is.True, "nested in this fixture");
            Assert.That(ToolRegistry.IsInTestFixture(typeof(ToolRegistryTests)), Is.True);
            Assert.That(ToolRegistry.IsInTestFixture(typeof(string)), Is.False);
            Assert.That(ToolRegistry.IsInTestFixture(typeof(ToolRegistry)), Is.False);
        }

        [Test]
        public void RejectsBadNamesReservedNamesDuplicatesAndInstanceMethods()
        {
            var rejected = new List<string>();
            var methods = typeof(NamedTools).GetMethods(BindingFlags.Static | BindingFlags.Public)
                .Concat(typeof(InstanceTools).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly));
            var registry = ToolRegistry.Build(methods, rejected.Add);

            Assert.That(registry.Tools.Select(t => t.Name), Is.EqualTo(new[] { "good_name_2" }));
            Assert.That(registry.Rejected.Count, Is.EqualTo(9));
            Assert.That(rejected, Has.Some.Contains("NamedTools.BadName").And.Some.Contains("^[a-z][a-z0-9_]{0,63}$"));
            Assert.That(rejected, Has.Some.Contains("NamedTools.Digit"));
            Assert.That(rejected, Has.Some.Contains("NamedTools.Empty"));
            Assert.That(rejected, Has.Some.Contains("NamedTools.Status").And.Some.Contains("tool of the bridge itself"));
            Assert.That(rejected, Has.Some.Contains("NamedTools.AnswerDialog is not registered: 'answer_dialog' is a tool of the bridge itself"));            Assert.That(rejected, Has.Some.Contains("NamedTools.Again is not registered: 2 tools are named 'twin_name'"));
            Assert.That(rejected, Has.Some.Contains("NamedTools.AgainToo is not registered: 2 tools are named 'twin_name'"));
            Assert.That(rejected, Has.Some.Contains("NamedTools.NoDescription").And.Some.Contains("description"));
            Assert.That(rejected, Has.Some.Contains("InstanceTools.NotStatic").And.Some.Contains("static"));
        }

        [Test]
        public void ProjectToolCannotTakeABuiltInName()
        {
            var builtIn = typeof(Kensei.UnityMcp.Tools.BuiltIn.LogTools).GetMethod("GetLogs", BindingFlags.Static | BindingFlags.NonPublic);
            var impostor = typeof(Impostor).GetMethod(nameof(Impostor.GetLogs));
            var rejected = new List<string>();
            var registry = ToolRegistry.Build(new[] { impostor, builtIn }, rejected.Add);
            Assert.That(registry.TryGet("get_logs", out var tool), Is.True);
            Assert.That(tool.Method, Is.SameAs(builtIn));
            Assert.That(rejected, Has.Count.EqualTo(1).And.Some.Contains("Impostor.GetLogs is not registered: 'get_logs' is a built-in tool"));
        }

        static class Impostor
        {
            [UnityTool("get_logs", "Same name as a built-in")]
            public static string GetLogs() => "";
        }

        [Test]
        public void ListJsonAndHashAreStable()
        {
            var a = Build();
            var b = Build();
            Assert.That(a.Hash, Is.EqualTo(b.Hash));
            Assert.That(a.Hash, Has.Length.EqualTo(40));
            var list = JObject.Parse(a.ListJson);
            Assert.That((string)list["toolsHash"], Is.EqualTo(a.Hash));
            Assert.That(list["tools"].Select(t => (string)t["name"]),
                Is.EqualTo(new[] { "async_sample", "returns_object", "sample", "void_tool" }));
        }

        [Test]
        public void BindsArgumentsAndDefaults()
        {
            var tool = Sample();
            var call = new ToolCall("42", false, System.DateTime.UtcNow);
            var args = JObject.Parse("{\"name\":\"n\",\"mode\":\"FAST\",\"since\":7,\"tags\":[\"a\",\"b\"],\"extra\":{\"k\":\"v\"},\"ratio\":2}");
            var result = tool.Invoke(tool.BindArguments(args, call)).Result;
            Assert.That(Text(result), Is.EqualTo("42|n|3|False|2|Fast|7|a,b|v"));
        }

        [Test]
        public void RejectsMissingUnknownAndMistypedArguments()
        {
            var tool = Sample();
            var call = new ToolCall("1", false, System.DateTime.UtcNow);
            Assert.Throws<InvalidParamsException>(() => tool.BindArguments(new JObject(), call));
            Assert.Throws<InvalidParamsException>(() => tool.BindArguments(JObject.Parse("{\"name\":\"n\",\"nope\":1}"), call));
            Assert.Throws<InvalidParamsException>(() => tool.BindArguments(JObject.Parse("{\"name\":5}"), call));
            Assert.Throws<InvalidParamsException>(() => tool.BindArguments(JObject.Parse("{\"name\":\"n\",\"count\":\"3\"}"), call));
            Assert.Throws<InvalidParamsException>(() => tool.BindArguments(JObject.Parse("{\"name\":\"n\",\"mode\":\"medium\"}"), call));
            Assert.Throws<InvalidParamsException>(() => tool.BindArguments(JObject.Parse("{\"name\":\"n\",\"count\":null}"), call));
            Assert.Throws<InvalidParamsException>(() => tool.BindArguments(JObject.Parse("{\"name\":\"n\",\"tags\":[1]}"), call));
        }

        [Test]
        public void AcceptsNullForOptionalReferenceAndNullableArguments()
        {
            var tool = Sample();
            var call = new ToolCall("1", false, System.DateTime.UtcNow);
            var bound = tool.BindArguments(JObject.Parse("{\"name\":\"n\",\"since\":null,\"tags\":null}"), call);
            Assert.That(Text(tool.Invoke(bound).Result), Is.EqualTo("1|n|3|False|0.5|VerySlow||-|"));
        }

        [Test]
        public void NormalizesReturnValues()
        {
            var registry = Build();
            var call = new ToolCall("1", false, System.DateTime.UtcNow);

            registry.TryGet("async_sample", out var asyncTool);
            Assert.That(Text(asyncTool.Invoke(asyncTool.BindArguments(JObject.Parse("{\"value\":5}"), call)).Result), Is.EqualTo("value=5"));

            registry.TryGet("returns_object", out var objectTool);
            var json = JObject.Parse(Text(objectTool.Invoke(objectTool.BindArguments(null, call)).Result));
            Assert.That((int)json["answer"], Is.EqualTo(42));

            registry.TryGet("void_tool", out var voidTool);
            Assert.That(Text(voidTool.Invoke(voidTool.BindArguments(null, call)).Result), Is.EqualTo("OK"));
        }

        [Test]
        public void ExceptionsReportTypeMessageAndUserStack()
        {
            var tool = ToolRegistry.Build(typeof(Throwing).GetMethods(BindingFlags.Static | BindingFlags.Public), _ => { }).Tools.Single();
            var error = Assert.Throws<System.InvalidOperationException>(() => tool.Invoke(new object[0]).GetAwaiter().GetResult());
            var text = ResultFormatter.DescribeException(error, 10);
            var lines = text.Split('\n');
            Assert.That(lines[0], Is.EqualTo("System.InvalidOperationException: thrown on purpose"));
            Assert.That(lines.Skip(1), Has.Some.Contains("Throwing.Inner"));
            Assert.That(lines.Skip(1), Has.None.Contains("System.Reflection").And.None.Contains("ToolDescriptor"));
            Assert.That(lines.Length, Is.LessThanOrEqualTo(11));
        }

        static class Throwing
        {
            [UnityTool("throwing", "Throws")]
            public static string Throw() => Inner();

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            static string Inner() => throw new System.InvalidOperationException("thrown on purpose");
        }

        [Test]
        public void ToolResultImageDetectsMimeType()
        {
            var png = ToolResult.Image(new byte[] { 0x89, 0x50, 0x4E, 0x47 }).ToJson();
            Assert.That((string)png["content"][0]["mimeType"], Is.EqualTo("image/png"));
            var jpg = ToolResult.Image(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }).ToJson();
            Assert.That((string)jpg["content"][0]["mimeType"], Is.EqualTo("image/jpeg"));
        }

        [Test]
        public void ToolResultSerializesAsCallToolResult()
        {
            var ok = ToolResult.Text("hi").AddImage(new byte[] { 1, 2, 3 }, "image/png").ToJson();
            Assert.That(ok["isError"], Is.Null);
            Assert.That((string)ok["content"][0]["type"], Is.EqualTo("text"));
            Assert.That((string)ok["content"][1]["type"], Is.EqualTo("image"));
            Assert.That((string)ok["content"][1]["data"], Is.EqualTo("AQID"));
            Assert.That((string)ok["content"][1]["mimeType"], Is.EqualTo("image/png"));
            Assert.That((bool)ToolResult.Error("bad").ToJson()["isError"], Is.True);
        }

        static string Text(ToolResult result) => (string)result.ToJson()["content"][0]["text"];
    }
}
