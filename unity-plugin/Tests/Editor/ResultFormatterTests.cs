using System;
using System.Collections.Generic;
using System.Linq;
using Kensei.UnityMcp.Tools;
using System.Diagnostics;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace Kensei.UnityMcp.Tests
{
    public class ResultFormatterTests
    {
        class Node
        {
            public string Name;
            public Node Next;
        }

        class Throws
        {
            public int Ok => 1;
            public int Bad => throw new InvalidOperationException("nope");
        }

        // Like Unity.Mathematics.float3: public fields plus swizzle properties returning new structs.
        struct Swizzled
        {
            public float x, y;
            public Swizzled xx => new Swizzled { x = x, y = x };
            public Swizzled yx => new Swizzled { x = y, y = x };
        }

        // No fields: every property is walked, and each returns another one of these.
        struct Wide
        {
            public Wide A => default;
            public Wide B => default;
            public Wide C => default;
            public Wide D => default;
            public Wide E => default;
            public Wide F => default;
            public Wide G => default;
            public Wide H => default;
        }

        class Dto
        {
            [JsonIgnore] public string Secret => throw new InvalidOperationException("getter must not run");
            [JsonProperty] int id = 7;
            [JsonProperty("renamed")] public string Name = "n";
            public int Doubled => id * 2;
        }

        static string Text(ToolResult r) => (string)r.ToJson()["content"][0]["text"];

        [Test]
        public void StringsAreVerbatimAndNullIsOk()
        {
            Assert.That(Text(ResultFormatter.ToResult("plain\ntext")), Is.EqualTo("plain\ntext"));
            Assert.That(Text(ResultFormatter.ToResult(null)), Is.EqualTo("OK"));
            Assert.That(ResultFormatter.ToText(null), Is.EqualTo("null"));
            var result = ToolResult.Error("x");
            Assert.That(ResultFormatter.ToResult(result), Is.SameAs(result));
        }

        [Test]
        public void ObjectsBecomeJson()
        {
            var json = ResultFormatter.ToJson(new
            {
                n = 42,
                f = 1.5f,
                s = "x",
                e = LogType.Warning,
                list = new List<int> { 1, 2 },
                map = new Dictionary<string, object> { ["k"] = true },
                nested = new { inner = (string)null },
            });
            Assert.That((int)json["n"], Is.EqualTo(42));
            Assert.That((float)json["f"], Is.EqualTo(1.5f));
            Assert.That((string)json["e"], Is.EqualTo("Warning"));
            Assert.That(json["list"].ToObject<int[]>(), Is.EqualTo(new[] { 1, 2 }));
            Assert.That((bool)json["map"]["k"], Is.True);
            Assert.That(json["nested"]["inner"].Type, Is.EqualTo(JTokenType.Null));
        }

        [Test]
        public void UnityStructsUseTheirFields()
        {
            var json = (JObject)ResultFormatter.ToJson(new Vector3(1, 2, 3));
            Assert.That(json.Properties().Select(p => p.Name), Is.EqualTo(new[] { "x", "y", "z" }));
            Assert.That((float)ResultFormatter.ToJson(Color.red)["r"], Is.EqualTo(1f));
        }

        [Test]
        public void UnityObjectsAreDescribedByNameTypeAndInstanceId()
        {
            // Not a scene object: creating one would leave the open scene dirty.
            var texture = new Texture2D(1, 1) { name = "KenseiFormatterProbe" };
            var mesh = new Mesh { name = "KenseiMesh" };
            try
            {
                var json = ResultFormatter.ToJson(new UnityEngine.Object[] { texture, mesh });
                Assert.That((string)json[0]["name"], Is.EqualTo("KenseiFormatterProbe"));
                Assert.That((string)json[0]["type"], Is.EqualTo("UnityEngine.Texture2D"));
                Assert.That((int)json[0]["instanceId"], Is.EqualTo(texture.GetInstanceID()));
                Assert.That((string)json[1]["type"], Is.EqualTo("UnityEngine.Mesh"));
                Assert.That(((JObject)json[0]).Count, Is.EqualTo(3));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
                UnityEngine.Object.DestroyImmediate(mesh);
            }
            Assert.That(ResultFormatter.ToJson(texture).Type, Is.EqualTo(JTokenType.Null), "destroyed object");
        }

        [Test]
        public void CyclesAndDepthAreCut()
        {
            var a = new Node { Name = "a" };
            a.Next = new Node { Name = "b", Next = a };
            var json = ResultFormatter.ToJson(a);
            Assert.That((string)json["Next"]["Name"], Is.EqualTo("b"));
            Assert.That((string)json["Next"]["Next"], Does.Contain("cycle"));

            var deep = new Node { Name = "0" };
            var tail = deep;
            for (var i = 1; i < 50; i++) tail = tail.Next = new Node { Name = i.ToString() };
            var text = ResultFormatter.ToText(deep);
            Assert.That(text, Does.Contain("max depth"));
            Assert.That(text, Does.Not.Contain("\"49\""));
        }

        [Test]
        public void SharedReferencesAreNotCycles()
        {
            var shared = new Node { Name = "s" };
            var json = ResultFormatter.ToJson(new[] { shared, shared });
            Assert.That((string)json[1]["Name"], Is.EqualTo("s"));
        }

        [Test]
        public void ThrowingGettersAndEndlessSequencesDoNotBreakIt()
        {
            var json = ResultFormatter.ToJson(new Throws());
            Assert.That((int)json["Ok"], Is.EqualTo(1));
            Assert.That((string)json["Bad"], Does.Contain("InvalidOperationException").And.Contain("nope"));

            var endless = ResultFormatter.ToJson(Endless());
            Assert.That(((JArray)endless).Count, Is.EqualTo(ResultFormatter.MaxItems + 1));
            Assert.That((string)endless.Last, Is.EqualTo("… more"));
        }

        static IEnumerable<int> Endless()
        {
            for (var i = 0; ; i++) yield return i;
        }

        [Test]
        public void NonFiniteNumbersBecomeStrings()
        {
            Assert.That((string)ResultFormatter.ToJson(float.NaN), Is.EqualTo("NaN"));
            Assert.That(ResultFormatter.ToText(double.PositiveInfinity), Does.Contain("Infinity"));
        }

        [Test]
        public void BoolsAreJsonAndCharsAreText()
        {
            Assert.That(ResultFormatter.ToJson(true).Type, Is.EqualTo(JTokenType.Boolean));
            Assert.That(ResultFormatter.ToText(false), Is.EqualTo("false"));
            Assert.That((bool)ResultFormatter.ToJson(new { flag = false })["flag"], Is.False);
            Assert.That(ResultFormatter.ToText('x'), Is.EqualTo("x"));
        }

        [Test]
        public void ALazySequenceThatThrowsBecomesAPlaceholder()
        {
            var json = (JArray)ResultFormatter.ToJson(Enumerable.Range(0, 3).Select(i => 1 / (i - 1)));
            Assert.That((int)json[0], Is.EqualTo(-1));
            Assert.That((string)json.Last, Does.Contain("DivideByZeroException"));
        }

        [Test]
        public void MultiDimensionalArraysNestAndCollidingKeysAreKept()
        {
            Assert.That(ResultFormatter.ToJson(new[,] { { 1, 2 }, { 3, 4 } }).ToString(Formatting.None), Is.EqualTo("[[1,2],[3,4]]"));
            var json = (JObject)ResultFormatter.ToJson(new Dictionary<object, string> { [1] = "a", ["1"] = "b" });
            Assert.That(json.Properties().Select(p => (string)p.Value), Is.EqualTo(new[] { "a", "b" }));
        }

        [Test]
        public void StructsWithFieldsAreDescribedByTheirFields()
        {
            var json = (JObject)ResultFormatter.ToJson(new Swizzled { x = 1, y = 2 });
            Assert.That(json.Properties().Select(p => p.Name), Is.EqualTo(new[] { "x", "y" }));
        }

        [Test]
        public void AWideGraphStaysWithinTheValueBudget()
        {
            var clock = Stopwatch.StartNew();
            var text = ResultFormatter.ToText(new Wide());
            Assert.That(clock.ElapsedMilliseconds, Is.LessThan(5000));
            Assert.That(text, Does.Contain("truncated"));
            Assert.That(text.Length, Is.LessThan(2_000_000));
        }

        [Test]
        public void NewtonsoftMemberAttributesApply()
        {
            var json = (JObject)ResultFormatter.ToJson(new Dto());
            Assert.That(json.ContainsKey("Secret"), Is.False);
            Assert.That((int)json["id"], Is.EqualTo(7));
            Assert.That((string)json["renamed"], Is.EqualTo("n"));
            Assert.That((int)json["Doubled"], Is.EqualTo(14));
        }

        [Test]
        public void UnfinishedTasksAreNotWaitedFor()
        {
            var pending = new TaskCompletionSource<int>().Task;
            Assert.That((string)ResultFormatter.ToJson(pending), Does.Contain("WaitingForActivation"));
            Assert.That((int)ResultFormatter.ToJson(Task.FromResult(3)), Is.EqualTo(3));
            Assert.That(ResultFormatter.TaskResult(Done()), Is.Null, "an 'async Task' is a Task<VoidTaskResult> at run time");
        }

        static async Task Done() => await Task.CompletedTask;
    }
}
