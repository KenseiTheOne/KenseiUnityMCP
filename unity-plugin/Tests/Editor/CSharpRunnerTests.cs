using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Kensei.UnityMcp.Tools;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Kensei.UnityMcp.Tests
{
    public class CSharpRunnerTests
    {
        [Test]
        public void ErrorsUseSnippetLinesAndAreCapped()
        {
            var source = CSharpSource.Build("var a = 1;\nint b = \"x\";");
            var generated = source.Text.Split('\n');
            var line = System.Array.FindIndex(generated, l => l.Contains("int b"));
            var errors = new List<CompilerDiagnostic>();
            for (var i = 0; i < 25; i++)
                errors.Add(new CompilerDiagnostic { Line = line, Column = 8, Id = "CS0029", Message = "Cannot convert" });

            var text = CSharpRunner.FormatErrors(source, errors);
            var lines = text.Split('\n');
            Assert.That(lines[0], Is.EqualTo("Compilation failed: 25 errors (first 20 shown)"));
            Assert.That(lines[1], Is.EqualTo("2:9: error CS0029: Cannot convert"));
            Assert.That(lines.Length, Is.EqualTo(21));
        }

        [Test]
        public void LogStacksKeepOnlyTheSnippetFrames()
        {
            const string stack = "UnityEngine.Debug:LogError (object)\nKenseiSnippet:<Run>g__Inner|0_0 ()\nKenseiSnippet:Run ()\n" +
                                 "System.Reflection.MethodBase:Invoke (object,object[])\n" +
                                 "Kensei.UnityMcp.Tools.BuiltIn.CSharpRunner/<RunCSharp>d__8:MoveNext () (at /abs/CSharpRunner.cs:59)\n";
            Assert.That(CSharpRunner.SnippetStack(stack), Is.EqualTo("KenseiSnippet:<Run>g__Inner|0_0 ()\nKenseiSnippet:Run ()"));
            Assert.That(CSharpRunner.SnippetStack("UnityEngine.Debug:Log (object)\nFoo:Bar ()\nSystem.Threading.ExecutionContext:Run ()"),
                Is.EqualTo("Foo:Bar ()"));
            Assert.That(CSharpRunner.SnippetStack(null), Is.EqualTo(""));
        }

        static IEnumerator Run(string code, System.Action<ToolResult> check)
        {
            ToolRegistry.Discover(_ => { }).TryGet("run_csharp", out var tool);
            var call = new ToolCall("test", false, System.DateTime.UtcNow);
            Task<ToolResult> task;
            // The tool waits for MainThread ticks, so keep the Editor ticking while the test yields.
            using (MainThread.KeepAwake())
            {
                task = tool.Invoke(tool.BindArguments(new JObject { ["code"] = code }, call));
                var clock = Stopwatch.StartNew();
                while (!task.IsCompleted && clock.ElapsedMilliseconds < 60000) yield return null;
            }
            Assert.That(task.IsCompleted, Is.True, "run_csharp did not finish");
            check(task.Result);
        }

        static string Text(ToolResult r) => (string)r.ToJson()["content"][0]["text"];

        [UnityTest]
        public IEnumerator CompilesAndRunsAnExpression() =>
            Run("using System.Text;\nnew StringBuilder().Append(20 + 22).ToString()", r =>
            {
                Assert.That(r.IsError, Is.False, Text(r));
                Assert.That(Text(r), Does.StartWith("Result: 42\n"));
                Assert.That(Text(r), Does.Contain("Compile:"));
            });

        [UnityTest]
        public IEnumerator ReportsCompileErrorsAtSnippetLines() =>
            Run("var a = 1;\n\nint b = \"x\";\nreturn a;", r =>
            {
                Assert.That(r.IsError, Is.True);
                Assert.That(Text(r), Does.Contain("\n3:9: error CS0029:"));
            });

        [UnityTest]
        public IEnumerator VoidExpressionRunsAsAStatement() =>
            Run("UnityEngine.Debug.Log(\"kensei-runner-test\")", r =>
            {
                Assert.That(r.IsError, Is.False, Text(r));
                Assert.That(Text(r), Does.StartWith("Result: null"));
                Assert.That(Text(r), Does.Contain("[Log] kensei-runner-test"));
            });

        [UnityTest]
        public IEnumerator AwaitsAReturnedTaskOfAnyType() =>
            Run("System.Threading.Tasks.Task.Run(() => 41 + 1)", r =>
            {
                Assert.That(r.IsError, Is.False, Text(r));
                Assert.That(Text(r), Does.StartWith("Result: 42\n"));
            });

        [UnityTest]
        public IEnumerator AwaitingATaskLeavesNoFailingWait()
        {
            var failuresBefore = MainThread.FailedWaits;
            // The task finishes on the main thread, so the tool moves on before its own wait is checked again.
            yield return Run(
                "((System.Func<System.Threading.Tasks.Task<int>>)(async () => " +
                "{ await System.Threading.Tasks.Task.Delay(100); return 7; }))()",
                r => Assert.That(Text(r), Does.StartWith("Result: 7\n")));
            // The wait the tool left behind is checked on the next ticks.
            using (MainThread.KeepAwake())
                for (var i = 0; i < 10; i++) yield return null;
            Assert.That(MainThread.FailedWaits, Is.EqualTo(failuresBefore));
        }

        [UnityTest]
        public IEnumerator SeesTheProjectDefines() =>
            Run("#if UNITY_EDITOR\nreturn \"editor\";\n#else\nreturn \"no\";\n#endif", r =>
            {
                Assert.That(Text(r), Does.StartWith("Result: editor\n"));
            });

        [UnityTest]
        public IEnumerator ReportsRuntimeExceptions() =>
            Run("throw new System.ArgumentException(\"bad\");", r =>
            {
                Assert.That(r.IsError, Is.True);
                Assert.That(Text(r), Does.StartWith("System.ArgumentException: bad\n"));
                Assert.That(Text(r), Does.Contain("KenseiSnippet.Run"));
            });
    }
}
