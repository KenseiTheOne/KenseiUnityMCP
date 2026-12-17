using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Kensei.UnityMcp.Tools;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tests
{
    /// <summary>State the snippets of the frame tool tests read and change (snippets see every loaded assembly).</summary>
    public static class FrameProbe
    {
        public const string Name = "Kensei.UnityMcp.Tests.FrameProbe";

        public static int Calls, Value;
        public static string Missing;
        public static readonly List<int> SeenFrames = new List<int>();

        public static void Reset()
        {
            Calls = Value = 0;
            Missing = null;
            SeenFrames.Clear();
        }

        public static bool ThrowOnThirdCall()
        {
            if (++Calls >= 3) throw new InvalidOperationException("probe failure");
            return false;
        }

        public static int See(int frame)
        {
            SeenFrames.Add(frame);
            return SeenFrames.Count;
        }
    }

    /// <summary>Calls wait_for and record_frames the way the dispatcher does.</summary>
    internal static class FrameToolCalls
    {
        public static Task<ToolResult> Start(string name, JObject arguments, bool resumed = false)
        {
            Assert.That(ToolRegistry.Discover(_ => { }).TryGet(name, out var tool), Is.True, name);
            return tool.Invoke(tool.BindArguments(arguments, new ToolCall("test", resumed, DateTime.UtcNow)));
        }

        /// <summary>Yields until the call ends; the tools wait for MainThread ticks, so the Editor is kept ticking.</summary>
        public static IEnumerator Finish(Task<ToolResult> task, int timeoutMs = 60000)
        {
            using (MainThread.KeepAwake())
            {
                var clock = Stopwatch.StartNew();
                while (!task.IsCompleted && clock.ElapsedMilliseconds < timeoutMs) yield return null;
            }
            Assert.That(task.IsCompleted, Is.True, "the tool did not finish");
        }

        public static IEnumerator Until(Func<bool> condition, int timeoutMs = 30000)
        {
            using (MainThread.KeepAwake())
            {
                var clock = Stopwatch.StartNew();
                while (!condition() && clock.ElapsedMilliseconds < timeoutMs) yield return null;
            }
            Assert.That(condition(), Is.True, "waited in vain");
        }

        /// <summary>
        /// Like <see cref="Until"/> for something a running call is expected to do: if the call ends first, the failure
        /// shows its reply instead of a bare timeout.
        /// </summary>
        public static IEnumerator WhileRunning(Task<ToolResult> task, Func<bool> condition, int timeoutMs = 30000)
        {
            using (MainThread.KeepAwake())
            {
                var clock = Stopwatch.StartNew();
                while (!task.IsCompleted && !condition() && clock.ElapsedMilliseconds < timeoutMs) yield return null;
            }
            if (task.IsCompleted && !condition())
                Assert.Fail("the call ended before what the test waited for:\n" + (task.IsFaulted ? Failure(task).ToString() : Text(task.Result)));
            Assert.That(condition(), Is.True, "waited in vain");
        }

        public static string Text(ToolResult result) =>
            (string)result.ToJson()["content"].First(c => (string)c["type"] == "text")["text"];

        public static JToken Image(ToolResult result) =>
            result.ToJson()["content"].FirstOrDefault(c => (string)c["type"] == "image");

        public static Exception Failure(Task<ToolResult> task) => ResultFormatter.Unwrap(task.Exception);

        public static void AssertNoHookLeft()
        {
            Assert.That(FrameHook.IsInstalled, Is.False, "the frame hook is still installed");
            Assert.That(FrameHook.IsInPlayerLoop(), Is.False, "the frame hook is still in the player loop");
        }
    }

    public class WaitForTests
    {
        [SetUp]
        public void SetUp() => FrameProbe.Reset();

        [TearDown]
        public void TearDown() => FrameToolCalls.AssertNoHookLeft();

        [UnityTest]
        public IEnumerator ConditionIsCheckedOncePerFrameUntilItIsMet()
        {
            var task = FrameToolCalls.Start("wait_for", new JObject { ["condition"] = $"++{FrameProbe.Name}.Calls >= 5" });
            yield return FrameToolCalls.Finish(task);
            var text = FrameToolCalls.Text(task.Result);
            Assert.That(task.Result.IsError, Is.False, text);
            Assert.That(text, Does.StartWith("Met after 5 Editor ticks, "));
            Assert.That(text, Does.Contain("Edit Mode"));
            Assert.That(FrameProbe.Calls, Is.EqualTo(5), "met by the fifth check, and checked once per tick");
        }

        [UnityTest]
        public IEnumerator TimesOutWhenTheConditionStaysFalse()
        {
            var task = FrameToolCalls.Start("wait_for", new JObject { ["condition"] = "false", ["timeoutMs"] = 200 });
            yield return FrameToolCalls.Finish(task);
            Assert.That(task.Result.IsError, Is.True);
            Assert.That(FrameToolCalls.Text(task.Result), Does.StartWith("Timed out after 200 ms: not met within "));
        }

        [UnityTest]
        public IEnumerator StopsAtTheFirstExceptionOfTheCondition()
        {
            var task = FrameToolCalls.Start("wait_for", new JObject { ["condition"] = $"{FrameProbe.Name}.ThrowOnThirdCall()" });
            yield return FrameToolCalls.Finish(task);
            var text = FrameToolCalls.Text(task.Result);
            Assert.That(task.Result.IsError, Is.True);
            Assert.That(text, Does.StartWith("The wait stopped in frame 3 "));
            Assert.That(text, Does.Contain("System.InvalidOperationException: probe failure\nat Kensei.UnityMcp.Tests.FrameProbe.ThrowOnThirdCall"));
            Assert.That(text, Does.Not.Contain("FrameWait"), "the stack ends at the snippet");
            Assert.That(FrameProbe.Calls, Is.EqualTo(3));
        }

        [UnityTest]
        public IEnumerator AConditionThatIsNotABoolFailsTheWait()
        {
            var task = FrameToolCalls.Start("wait_for", new JObject { ["condition"] = "40 + 2" });
            yield return FrameToolCalls.Finish(task);
            Assert.That(task.Result.IsError, Is.True);
            Assert.That(FrameToolCalls.Text(task.Result), Does.Contain("must be a bool expression, but it returned 42 (Int32)"));
        }

        [UnityTest]
        public IEnumerator WaitsForANumberOfFrames()
        {
            var ticks = 0;
            Task<ToolResult> task;
            using (FrameHook.Subscribe(() => ticks++))
            {
                task = FrameToolCalls.Start("wait_for", new JObject { ["frames"] = 7 });
                var before = ticks;
                yield return FrameToolCalls.Finish(task);
                Assert.That(ticks - before, Is.GreaterThanOrEqualTo(7));
            }
            Assert.That(task.Result.IsError, Is.False, FrameToolCalls.Text(task.Result));
            Assert.That(FrameToolCalls.Text(task.Result), Does.StartWith("Waited 7 Editor ticks, "));
        }

        [UnityTest]
        public IEnumerator WaitsForSeconds()
        {
            var clock = Stopwatch.StartNew();
            var task = FrameToolCalls.Start("wait_for", new JObject { ["seconds"] = 0.2 });
            yield return FrameToolCalls.Finish(task);
            Assert.That(task.Result.IsError, Is.False, FrameToolCalls.Text(task.Result));
            Assert.That(FrameToolCalls.Text(task.Result), Does.StartWith("Waited "));
            Assert.That(clock.ElapsedMilliseconds, Is.GreaterThanOrEqualTo(190));
        }

        [UnityTest]
        public IEnumerator WatchReportsTheFramesWhereAValueChanged()
        {
            // The watches are sampled before the condition: a value the condition sets in frame 3 shows in frame 4.
            var task = FrameToolCalls.Start("wait_for", new JObject
            {
                ["condition"] = $"({FrameProbe.Name}.Value = ++{FrameProbe.Name}.Calls / 3) >= 3",
                ["watch"] = new JArray($"{FrameProbe.Name}.Value", $"{FrameProbe.Name}.Missing.Length"),
            });
            yield return FrameToolCalls.Finish(task);
            var text = FrameToolCalls.Text(task.Result);
            Assert.That(task.Result.IsError, Is.False, text);
            Assert.That(text, Does.StartWith("Met after 9 Editor ticks, "));
            Assert.That(text, Does.Contain($"\nWatch {FrameProbe.Name}.Value: 0\n  frame 4, "));
            Assert.That(text, Does.Match(@"\n  frame 4, \d+\.\d{3} s: 0 → 1\n  frame 7, \d+\.\d{3} s: 1 → 2\n  range 0 … 2"));
            Assert.That(text, Does.Contain($"\nWatch {FrameProbe.Name}.Missing.Length: <NullReferenceException: "));
            Assert.That(text, Does.Contain("(never changed)"));
        }

        [UnityTest]
        public IEnumerator ReportsTheLogsOfTheWait()
        {
            var task = FrameToolCalls.Start("wait_for", new JObject
            {
                ["condition"] = $"using UnityEngine;\nDebug.Log(\"kensei-wait-log\");\nreturn ++{FrameProbe.Name}.Calls >= 1;",
            });
            yield return FrameToolCalls.Finish(task);
            Assert.That(FrameToolCalls.Text(task.Result), Does.Contain("\nLogs:\n[Log] kensei-wait-log"));
        }

        [UnityTest]
        public IEnumerator ScreenshotOutsidePlayModeRendersTheMainCamera()
        {
            var camera = new GameObject("KenseiFrameTestCamera", typeof(Camera)) { tag = "MainCamera" };
            try
            {
                var task = FrameToolCalls.Start("wait_for", new JObject { ["frames"] = 2, ["onMet"] = "screenshot", ["maxSize"] = 64 });
                yield return FrameToolCalls.Finish(task);
                var text = FrameToolCalls.Text(task.Result);
                Assert.That(task.Result.IsError, Is.False, text);
                Assert.That(FrameToolCalls.Image(task.Result), Is.Not.Null, text);
                Assert.That(text, Does.Contain("\nScreenshot: ").And.Contain("main camera (Edit Mode"));
            }
            finally
            {
                Object.DestroyImmediate(camera);
            }
        }

        [UnityTest]
        public IEnumerator RejectsBadArguments()
        {
            foreach (var arguments in new[]
                     {
                         new JObject(),
                         new JObject { ["condition"] = "true", ["frames"] = 3 },
                         new JObject { ["frames"] = 0 },
                         new JObject { ["frames"] = 3, ["onMet"] = "explode" },
                         new JObject { ["condition"] = "await System.Threading.Tasks.Task.Yield()" },
                     })
            {
                var task = FrameToolCalls.Start("wait_for", arguments);
                yield return FrameToolCalls.Finish(task);
                Assert.That(FrameToolCalls.Failure(task), Is.TypeOf<InvalidParamsException>(), arguments.ToString());
            }

            var pause = FrameToolCalls.Start("wait_for", new JObject { ["frames"] = 3, ["onMet"] = "pause" });
            yield return FrameToolCalls.Finish(pause);
            Assert.That(FrameToolCalls.Failure(pause), Is.TypeOf<ToolException>());
            Assert.That(FrameToolCalls.Failure(pause).Message, Does.Contain("needs Play Mode"));

            var broken = FrameToolCalls.Start("wait_for", new JObject { ["condition"] = "true", ["watch"] = new JArray("1 +") });
            yield return FrameToolCalls.Finish(broken);
            Assert.That(FrameToolCalls.Failure(broken), Is.TypeOf<ToolException>());
            Assert.That(FrameToolCalls.Failure(broken).Message, Does.StartWith("watch[0]: Compilation failed"));
        }

        [UnityTest]
        public IEnumerator ACallCarriedOverADomainReloadAnswersWithAnError()
        {
            foreach (var (tool, arguments) in new[] { ("wait_for", new JObject { ["frames"] = 3 }), ("record_frames", new JObject()) })
            {
                var task = FrameToolCalls.Start(tool, arguments, resumed: true);
                yield return FrameToolCalls.Finish(task);
                Assert.That(task.Result.IsError, Is.True, tool);
                Assert.That(FrameToolCalls.Text(task.Result), Does.StartWith("A domain reload"), tool);
            }
        }

        [Test]
        public void SchemasDescribeTheTools()
        {
            var registry = ToolRegistry.Discover(_ => { });
            registry.TryGet("wait_for", out var waitFor);
            Assert.That(waitFor.TimeoutMs, Is.EqualTo(120000));
            Assert.That(waitFor.CarryOverReload, Is.True, "a reload must end in an error, not in 'result unknown'");
            Assert.That(waitFor.InputSchema["required"], Is.Null);
            Assert.That(waitFor.InputSchema["properties"]["call"], Is.Null);
            Assert.That(waitFor.InputSchema["properties"]["onMet"]["enum"].ToObject<string[]>(),
                Is.EqualTo(new[] { "none", "pause", "screenshot", "pause+screenshot" }));
            Assert.That((string)waitFor.InputSchema["properties"]["onMet"]["default"], Is.EqualTo("none"));
            Assert.That((string)waitFor.InputSchema["properties"]["watch"]["items"]["type"], Is.EqualTo("string"));
            Assert.That((string)waitFor.InputSchema["properties"]["frames"]["type"], Is.EqualTo("integer"));

            registry.TryGet("record_frames", out var record);
            Assert.That(record.TimeoutMs, Is.EqualTo(120000));
            Assert.That(record.CarryOverReload, Is.True);
            Assert.That(record.ReadOnly, Is.False);
            Assert.That(record.InputSchema["required"], Is.Null);
            Assert.That((int)record.InputSchema["properties"]["fps"]["default"], Is.EqualTo(30));
            Assert.That((int)record.InputSchema["properties"]["sheetFrames"]["default"], Is.EqualTo(12));
            Assert.That((bool)record.InputSchema["properties"]["video"]["default"], Is.False);
        }

        [Test]
        public void AWatchKeepsItsFirstChangesTheLastOneAndTheTotal()
        {
            var value = 0;
            var watch = new FrameWatch("counter", () => value);
            for (var frame = 1; frame <= 30; frame++)
            {
                value = frame * 10;
                watch.Sample(frame, frame / 10.0);
            }
            var sb = new StringBuilder();
            watch.AppendTo(sb);
            var lines = sb.ToString().Split('\n');
            Assert.That(lines[1], Is.EqualTo("Watch counter: 10"));
            Assert.That(lines[2], Is.EqualTo("  frame 2, 0.200 s: 10 → 20"));
            Assert.That(lines[FrameWatch.MaxChanges + 1], Is.EqualTo("  frame 13, 1.300 s: 120 → 130"));
            Assert.That(lines[FrameWatch.MaxChanges + 2], Is.EqualTo("  … 17 more changes; the last:"));
            Assert.That(lines[FrameWatch.MaxChanges + 3], Is.EqualTo("  frame 30, 3.000 s: 290 → 300"));
            Assert.That(lines[FrameWatch.MaxChanges + 4], Is.EqualTo("  range 10 … 300"));
            Assert.That(lines.Length, Is.EqualTo(FrameWatch.MaxChanges + 5));
        }
    }

    public class RecordFramesPureTests
    {
        static Color32 At(Color32[] sheet, SheetLayout layout, int x, int fromTop) => sheet[(layout.Height - 1 - fromTop) * layout.Width + x];

        [Test]
        public void SheetShowsEvenlySpacedFramesWithTheFirstAndTheLast()
        {
            Assert.That(ContactSheet.SampleIndices(60, 12), Is.EqualTo(new[] { 0, 5, 11, 16, 21, 27, 32, 38, 43, 48, 54, 59 }));
            Assert.That(ContactSheet.SampleIndices(6, 4), Is.EqualTo(new[] { 0, 2, 3, 5 }));
            Assert.That(ContactSheet.SampleIndices(5, 12), Is.EqualTo(new[] { 0, 1, 2, 3, 4 }));
            Assert.That(ContactSheet.SampleIndices(10, 1), Is.EqualTo(new[] { 0 }));
            Assert.That(ContactSheet.SampleIndices(0, 12), Is.Empty);
        }

        [Test]
        public void SheetLayoutFitsTheSizeLimitAndNeverEnlarges()
        {
            var landscape = ContactSheet.Arrange(12, 512, 288, 0, 1280);
            Assert.That((landscape.Columns, landscape.Rows), Is.EqualTo((4, 3)));
            Assert.That((landscape.CellWidth, landscape.CellHeight), Is.EqualTo((318, 179)));
            Assert.That((landscape.Width, landscape.Height), Is.EqualTo((4 * 318 + 3 * ContactSheet.Gap, 3 * 179 + 2 * ContactSheet.Gap)));
            Assert.That(landscape.Width, Is.LessThanOrEqualTo(1280));
            Assert.That(landscape.CellOrigin(5), Is.EqualTo(new Vector2Int(318 + ContactSheet.Gap, 179 + ContactSheet.Gap)));

            var portrait = ContactSheet.Arrange(12, 288, 512, 0, 1280);
            Assert.That((portrait.Columns, portrait.Rows), Is.EqualTo((6, 2)));
            Assert.That(portrait.Height, Is.LessThanOrEqualTo(1280));

            var small = ContactSheet.Arrange(3, 100, 50, 0, 1280);
            Assert.That((small.Columns, small.Rows, small.CellWidth, small.CellHeight), Is.EqualTo((3, 1, 100, 50)));

            var asked = ContactSheet.Arrange(5, 100, 50, 2, 1280);
            Assert.That((asked.Columns, asked.Rows), Is.EqualTo((2, 3)));
        }

        [Test]
        public void SheetPlacesCellsInReadingOrderWithLabels()
        {
            var red = new Color32(255, 0, 0, 255);
            var green = new Color32(0, 255, 0, 255);
            var blue = new Color32(0, 0, 255, 255);
            var layout = ContactSheet.Arrange(3, 150, 40, 2, 1000);
            Assert.That((layout.Width, layout.Height), Is.EqualTo((302, 82)));

            // Unity's pixel rows go bottom-up: the last row of an array is the top of the picture.
            var first = Enumerable.Repeat(red, 150 * 40).ToArray();
            for (var x = 0; x < 150; x++) first[39 * 150 + x] = green;
            var cells = new[] { first, Enumerable.Repeat(blue, 150 * 40).ToArray(), Enumerable.Repeat(green, 150 * 40).ToArray() };
            var sheet = ContactSheet.Compose(layout, cells, new[] { "#0 0.00s", "#1 0.50s", "#2 1.00s" });

            Assert.That(sheet.Length, Is.EqualTo(layout.Width * layout.Height));
            Assert.That(At(sheet, layout, 140, 0), Is.EqualTo(green), "the top row of the first cell");
            Assert.That(At(sheet, layout, 140, 20), Is.EqualTo(red));
            Assert.That(At(sheet, layout, 152 + 140, 20), Is.EqualTo(blue), "the second cell is to the right");
            Assert.That(At(sheet, layout, 140, 42 + 20), Is.EqualTo(green), "the third cell starts the second row");
            Assert.That(At(sheet, layout, 150, 20), Is.EqualTo(new Color32(24, 24, 24, 255)), "the gap between cells");
            Assert.That(At(sheet, layout, 152 + 140, 42 + 20), Is.EqualTo(new Color32(24, 24, 24, 255)), "no fourth cell");

            // The label: a black box in the cell's top-left corner with white glyph pixels in it.
            Assert.That(At(sheet, layout, 0, 0), Is.EqualTo(new Color32(0, 0, 0, 255)));
            var box = Enumerable.Range(0, ContactSheet.LabelHeight(1)).SelectMany(y => Enumerable.Range(0, ContactSheet.LabelWidth("#0 0.00s", 1)).Select(x => At(sheet, layout, x, y))).ToList();
            Assert.That(box.Count(c => c.r == 255 && c.g == 255 && c.b == 255), Is.GreaterThan(40));
            Assert.That(box.All(c => c.r == c.g && c.g == c.b), Is.True, "only black and white inside the label");
        }

        [Test]
        public void LabelsGrowWithTheCellAndAreCutToFit()
        {
            Assert.That(ContactSheet.LabelScale(100), Is.EqualTo(1));
            Assert.That(ContactSheet.LabelScale(318), Is.EqualTo(2));
            Assert.That(ContactSheet.LabelScale(2000), Is.EqualTo(3));

            // 30 px wide cells: "#0 0.00s" (51 px) does not fit, "#0" (15 px) does.
            var layout = ContactSheet.Arrange(1, 30, 30, 1, 100);
            var sheet = ContactSheet.Compose(layout, new[] { Enumerable.Repeat(new Color32(255, 0, 0, 255), 900).ToArray() }, new[] { "#0 0.00s" });
            Assert.That(At(sheet, layout, 1, 1), Is.EqualTo(new Color32(0, 0, 0, 255)));
            Assert.That(At(sheet, layout, 20, 5), Is.EqualTo(new Color32(255, 0, 0, 255)), "past the short label");
        }

        [Test]
        public void ChangeIsTheShareOfPixelsThatMovedPastTheThreshold()
        {
            var a = Enumerable.Repeat(new Color32(100, 100, 100, 255), 100).ToArray();
            var b = (Color32[])a.Clone();
            for (var i = 0; i < 25; i++) b[i] = new Color32(100, 100, 100 + FrameChange.Threshold + 1, 255);
            for (var i = 25; i < 50; i++) b[i] = new Color32(100, 100 + FrameChange.Threshold, 100, 255); // noise
            Assert.That(FrameChange.Fraction(a, b), Is.EqualTo(0.25));
            Assert.That(FrameChange.Fraction(a, a), Is.EqualTo(0));
            Assert.That(FrameChange.Fraction(a, new Color32[50]), Is.EqualTo(1), "another size: everything changed");

            var clear = new[] { new Color32(1, 2, 3, 0) };
            FrameChange.MakeOpaque(clear);
            Assert.That(clear[0], Is.EqualTo(new Color32(1, 2, 3, 255)));
        }

        static double[] Seconds(int frames, int fps) => Enumerable.Range(0, frames).Select(i => i / (double)fps).ToArray();

        [Test]
        public void ChangeLineShowsTimingStillFramesAndThePeak()
        {
            var text = FrameChange.Describe(new[] { 0, 0, 0, 0, 0.5, 0.25, 0, 0, 0, 0.004 }, Seconds(10, 10));
            Assert.That(text, Is.EqualTo(
                "Change vs the previous frame, % of pixels (#1…#9): 0×3 50 25 0×3 0.4\n" +
                "Activity: #4…#9 (0.400…0.900 s), peak 50% at #4; 6 of 9 frames show no change (longest still run #1…#3)"));

            Assert.That(FrameChange.Describe(new double[] { 0, 0, 0 }, Seconds(3, 30)), Does.EndWith("\nNothing changed: every frame equals the one before it"));
            Assert.That(FrameChange.Describe(new double[] { 0 }, Seconds(1, 30)), Does.StartWith("Change: a single frame"));

            Assert.That(FrameChange.Percent(0), Is.EqualTo("0"));
            Assert.That(FrameChange.Percent(0.0001), Is.EqualTo("<0.1"));
            Assert.That(FrameChange.Percent(0.0096), Is.EqualTo("1"));
            Assert.That(FrameChange.Percent(0.999), Is.EqualTo("100"));
        }

        [Test]
        public void ALongRecordingIsShownInGroupsByTheirLargestChange()
        {
            var changes = new double[601];
            changes[300] = 0.9; // one flash among 600 still frames
            var text = FrameChange.Describe(changes, Seconds(601, 60));
            Assert.That(text, Does.StartWith("Change vs the previous frame, % of pixels (#1…#600, each value the largest of 6 frames): 0×49 90 0×50\n"));
            Assert.That(text, Does.EndWith("peak 90% at #300; 599 of 600 frames show no change (longest still run #301…#600)"));

            // Up to 100 frames every value is shown.
            Assert.That(FrameChange.Describe(new double[101], Seconds(101, 60)), Does.StartWith("Change vs the previous frame, % of pixels (#1…#100): 0×100\n"));
        }

        [Test]
        public void OutputFolderMayBeAnywhereButWhereUnityImports()
        {
            var project = Path.Combine(Path.GetTempPath(), "KenseiProject");
            Assert.That(RecordFramesTool.ResolveOutputDir("Recordings/run1/", project), Is.EqualTo(Path.GetFullPath(Path.Combine(project, "Recordings", "run1"))));
            Assert.That(RecordFramesTool.ResolveOutputDir(Path.Combine(Path.GetTempPath(), "elsewhere"), project),
                Is.EqualTo(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "elsewhere"))));
            Assert.Throws<InvalidParamsException>(() => RecordFramesTool.ResolveOutputDir("Assets/Frames", project));
            Assert.Throws<InvalidParamsException>(() => RecordFramesTool.ResolveOutputDir("Packages", project));
            Assert.Throws<InvalidParamsException>(() => RecordFramesTool.ResolveOutputDir(Path.GetPathRoot(Path.GetTempPath()), project));
            Assert.That(RecordFramesTool.FrameName(7), Is.EqualTo("frame_0007.png"));
            Assert.That(RecordFramesTool.FrameName(12345), Is.EqualTo("frame_12345.png"));
        }

        [Test]
        public void RecordingOnlyReplacesFilesInAFolderItMarked()
        {
            var own = Path.Combine(Path.GetTempPath(), "kensei-frame-tests-" + Guid.NewGuid().ToString("N"));
            var foreign = own + "-foreign";
            try
            {
                // A new folder is taken and marked.
                RecordFramesTool.CheckOutputDir(own);
                RecordFramesTool.PrepareDir(own, marked: true);
                Assert.That(File.Exists(Path.Combine(own, RecordFramesTool.MarkerName)), Is.True);

                // The next recording into it replaces the earlier one and leaves everything else alone.
                foreach (var name in new[] { "frame_0000.png", "frame_12345.png", "sheet.jpg", "video.mp4", "notes.txt", "frame_1.png" })
                    File.WriteAllText(Path.Combine(own, name), "x");
                RecordFramesTool.CheckOutputDir(own);
                RecordFramesTool.PrepareDir(own, marked: true);
                Assert.That(Directory.GetFiles(own).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal),
                    Is.EqualTo(new[] { RecordFramesTool.MarkerName, "frame_1.png", "notes.txt" }));

                // A folder with such files and no marker is somebody else's: refused, nothing deleted, not marked.
                Directory.CreateDirectory(foreign);
                File.WriteAllText(Path.Combine(foreign, "video.mp4"), "holiday");
                File.WriteAllText(Path.Combine(foreign, "frame_0001.png"), "x");
                var refused = Assert.Throws<InvalidParamsException>(() => RecordFramesTool.CheckOutputDir(foreign));
                Assert.That(refused.Message, Does.Contain("video.mp4").And.Contain(RecordFramesTool.MarkerName));
                Assert.Throws<InvalidParamsException>(() => RecordFramesTool.PrepareDir(foreign, marked: true));
                Assert.That(Directory.GetFiles(foreign).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal),
                    Is.EqualTo(new[] { "frame_0001.png", "video.mp4" }));

                // Other files do not make a folder somebody else's.
                File.Delete(Path.Combine(foreign, "video.mp4"));
                File.Delete(Path.Combine(foreign, "frame_0001.png"));
                File.WriteAllText(Path.Combine(foreign, "notes.txt"), "x");
                RecordFramesTool.CheckOutputDir(foreign);

                // The tool's own folders under Temp are new: no marker needed.
                Directory.Delete(foreign, true);
                RecordFramesTool.PrepareDir(foreign, marked: false);
                Assert.That(Directory.GetFiles(foreign), Is.Empty);
            }
            finally
            {
                if (Directory.Exists(own)) Directory.Delete(own, true);
                if (Directory.Exists(foreign)) Directory.Delete(foreign, true);
            }
        }

        [Test]
        public void OnlyAStartConditionCanExpire()
        {
            using (var plain = new RecordFramesTool.Recording(1, 30, 64, Path.GetTempPath(), false, null, null, 1))
            using (var waiting = new RecordFramesTool.Recording(1, 30, 64, Path.GetTempPath(), false, null, new FrameWait(() => false, null, null), 1))
            {
                System.Threading.Thread.Sleep(20);
                Assert.That(plain.StartExpired, Is.False, "nothing to wait for: slow frames are not a start condition that failed");
                Assert.That(waiting.StartExpired, Is.True);
            }
        }

        [Test]
        public void TheBudgetCountsFromWhenTheCallWasQueued()
        {
            var queuedLongAgo = new ToolCall("test", false, DateTime.UtcNow.AddSeconds(-10));
            Assert.That(FrameSnippets.Budget(queuedLongAgo, 118000)(), Is.InRange(107000, 108000));
            var clockSkew = new ToolCall("test", false, DateTime.UtcNow.AddSeconds(30));
            Assert.That(FrameSnippets.Budget(clockSkew, 118000)(), Is.EqualTo(118000));
        }

        [Test]
        public void SheetTimeGrowsWithTheFramesAndShrinksTheSheetWhenTimeIsShort()
        {
            // 512 px frames cost about 46 ms each to read back, 4096 px ones about 464 ms.
            Assert.That(RecordFramesTool.SheetReserveMs(512, 12), Is.EqualTo(500 + 12 * 46));
            Assert.That(RecordFramesTool.SheetReserveMs(4096, 48), Is.EqualTo(500 + 48 * 464));
            Assert.That(RecordFramesTool.SheetReserveMs(4096, 48), Is.LessThanOrEqualTo(30000));

            Assert.That(RecordFramesTool.SheetFramesThatFit(10000, 512 * 288, 12), Is.EqualTo(12));
            Assert.That(RecordFramesTool.SheetFramesThatFit(600, 512 * 288, 12), Is.EqualTo(2));
            Assert.That(RecordFramesTool.SheetFramesThatFit(400, 512 * 288, 12), Is.EqualTo(0));
            Assert.That(RecordFramesTool.SheetFramesThatFit(-5000, 512 * 288, 12), Is.EqualTo(0));
        }

        [UnityTest]
        public IEnumerator RecordingNeedsPlayMode()
        {
            var task = FrameToolCalls.Start("record_frames", new JObject { ["frames"] = 2 });
            yield return FrameToolCalls.Finish(task);
            Assert.That(FrameToolCalls.Failure(task), Is.TypeOf<ToolException>());
            Assert.That(FrameToolCalls.Failure(task).Message, Does.Contain("needs Play Mode"));

            foreach (var arguments in new[]
                     {
                         new JObject { ["frames"] = 2, ["seconds"] = 1 },
                         new JObject { ["frames"] = 5000 },
                         new JObject { ["fps"] = 500 },
                         new JObject { ["outputDir"] = "Assets/Frames" },
                     })
            {
                var bad = FrameToolCalls.Start("record_frames", arguments);
                yield return FrameToolCalls.Finish(bad);
                Assert.That(FrameToolCalls.Failure(bad), Is.TypeOf<InvalidParamsException>(), arguments.ToString());
            }
            FrameToolCalls.AssertNoHookLeft();
        }
    }

    /// <summary>
    /// The frame tools in Play Mode, entered without a domain reload (the test's own state must survive). In batch mode
    /// there is no Game view, so the pictures come from the main camera; in a windowed Editor the same tests go through
    /// the Game view.
    /// </summary>
    public class FrameToolsPlayModeTests
    {
        static readonly Regex FrameCounts = new Regex(@"Time\.frameCount (\d+)(?:…(\d+))?", RegexOptions.CultureInvariant);

        EnterPlayModeOptions _savedOptions;
        bool _savedOptionsEnabled, _savedRunInBackground;
        GameObject _camera;
        string _dir;

        [SetUp]
        public void SetUp()
        {
            FrameProbe.Reset();
            _savedOptions = EditorSettings.enterPlayModeOptions;
            _savedOptionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _savedRunInBackground = Application.runInBackground;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload;
            _camera = new GameObject("KenseiFrameTestCamera", typeof(Camera)) { tag = "MainCamera" };
            var camera = _camera.GetComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.red;
            camera.depth = 100;
            _dir = Path.Combine(Path.GetTempPath(), "kensei-frame-tests-" + Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void TearDown()
        {
            // A failed test may still be in Play Mode: leave it, so the next test starts clean.
            if (EditorApplication.isPlaying)
            {
                EditorApplication.isPaused = false;
                EditorApplication.isPlaying = false;
            }
            Time.captureFramerate = 0;
            EditorSettings.enterPlayModeOptions = _savedOptions;
            EditorSettings.enterPlayModeOptionsEnabled = _savedOptionsEnabled;
            if (_camera != null) Object.DestroyImmediate(_camera);
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }

        static Color32 CenterOf(byte[] image)
        {
            var texture = new Texture2D(2, 2);
            try
            {
                Assert.That(texture.LoadImage(image), Is.True);
                return texture.GetPixel(texture.width / 2, texture.height / 2);
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        [UnityTest]
        public IEnumerator PausesOnTheFrameTheConditionIsMetAndStepsFromThere()
        {
            yield return new EnterPlayMode();
            Assert.That(EditorApplication.isPlaying, Is.True);

            var task = FrameToolCalls.Start("wait_for", new JObject
            {
                ["condition"] = $"{FrameProbe.Name}.See(Time.frameCount) >= 10",
                ["onMet"] = "pause",
                ["watch"] = new JArray("Time.frameCount"),
            });
            yield return FrameToolCalls.Finish(task);
            var text = FrameToolCalls.Text(task.Result);
            Assert.That(task.Result.IsError, Is.False, text);
            Assert.That(text, Does.StartWith("Met after 10 frames, ").And.Contain("; paused on that frame"));

            // Every player frame was checked once, and the game stopped in the frame of the tenth check.
            var seen = FrameProbe.SeenFrames.ToArray();
            Assert.That(seen, Is.EqualTo(Enumerable.Range(seen[0], 10).ToArray()), "ten consecutive player frames");
            var metFrame = int.Parse(FrameCounts.Match(text).Groups[1].Value);
            Assert.That(metFrame, Is.EqualTo(seen[9]));
            Assert.That(EditorApplication.isPaused, Is.True);
            for (var i = 0; i < 5; i++) yield return null;
            Assert.That(Time.frameCount, Is.EqualTo(metFrame), "no frame ran after the met one");
            Assert.That(text, Does.Contain($"\nWatch Time.frameCount: {seen[0]}\n").And.Contain($" → {seen[9]}"), "the watch saw every frame");
            FrameToolCalls.AssertNoHookLeft();

            // On a paused game the wait runs exactly the frames asked for and pauses again.
            var pausedFor = Stopwatch.StartNew();
            while (pausedFor.ElapsedMilliseconds < 500) yield return null;
            var timeBefore = Time.timeAsDouble;
            var step = FrameToolCalls.Start("wait_for", new JObject { ["frames"] = 3 });
            yield return FrameToolCalls.Finish(step);
            text = FrameToolCalls.Text(step.Result);
            Assert.That(step.Result.IsError, Is.False, text);
            Assert.That(text, Does.StartWith("Waited 3 frames, ").And.Contain("paused again on that frame"));
            // The game time reported is what the three frames added to Time.time, nothing of the half second paused before.
            var reported = Regex.Match(text, @"^Waited 3 frames, (\d+\.\d+) s of game time \(Time\.time (\d+\.\d+) → (\d+\.\d+)\)");
            Assert.That(reported.Success, Is.True, text);
            Assert.That(double.Parse(reported.Groups[1].Value, CultureInfo.InvariantCulture), Is.EqualTo(Time.timeAsDouble - timeBefore).Within(0.0011), text);
            Assert.That(double.Parse(reported.Groups[2].Value, CultureInfo.InvariantCulture), Is.EqualTo(timeBefore).Within(0.0006), text);
            for (var i = 0; i < 5; i++) yield return null;
            Assert.That(EditorApplication.isPaused, Is.True);
            Assert.That(Time.frameCount, Is.EqualTo(metFrame + 3));

            EditorApplication.isPaused = false;
            FrameToolCalls.AssertNoHookLeft();
            Assert.That(Application.runInBackground, Is.EqualTo(_savedRunInBackground), "the override that keeps frames coming is undone");
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator ScreenshotShowsTheFrameThatMetTheCondition()
        {
            yield return new EnterPlayMode();
            // The picture must show what the met frame set, not the frame before it: blue from the fifth check on.
            var task = FrameToolCalls.Start("wait_for", new JObject
            {
                ["condition"] = "using UnityEngine;\n" +
                                $"if (++{FrameProbe.Name}.Calls < 5) return false;\n" +
                                "Camera.main.backgroundColor = Color.blue;\nreturn true;",
                ["onMet"] = "pause+screenshot",
                ["maxSize"] = 64,
            });
            yield return FrameToolCalls.Finish(task);
            var text = FrameToolCalls.Text(task.Result);
            Assert.That(task.Result.IsError, Is.False, text);
            Assert.That(text, Does.StartWith("Met after 5 frames, ").And.Contain("\nScreenshot: "));
            Debug.Log("wait_for screenshot source: " + text.Substring(text.IndexOf("\nScreenshot: ", StringComparison.Ordinal) + 1));

            var image = FrameToolCalls.Image(task.Result);
            Assert.That(image, Is.Not.Null, text);
            var center = CenterOf(Convert.FromBase64String((string)image["data"]));
            Assert.That(center.b, Is.GreaterThan(200), "blue: the met frame");
            Assert.That(center.r, Is.LessThan(60));
            Assert.That(EditorApplication.isPaused, Is.True);

            EditorApplication.isPaused = false;
            FrameToolCalls.AssertNoHookLeft();
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator LeavingPlayModeEndsTheWait()
        {
            yield return new EnterPlayMode();
            var task = FrameToolCalls.Start("wait_for", new JObject { ["condition"] = "false", ["timeoutMs"] = 60000 });
            // Past compiling: the wait itself must be the thing that Play Mode's end interrupts.
            yield return FrameToolCalls.Until(() => FrameHook.IsInstalled);
            for (var i = 0; i < 20; i++) yield return null;
            Assert.That(task.IsCompleted, Is.False);

            yield return new ExitPlayMode();
            yield return FrameToolCalls.Finish(task, 10000);
            Assert.That(task.Result.IsError, Is.True);
            Assert.That(FrameToolCalls.Text(task.Result), Does.StartWith("Play Mode was exited during the wait, after "));
            FrameToolCalls.AssertNoHookLeft();
            Assert.That(Application.runInBackground, Is.EqualTo(_savedRunInBackground));
        }

        [UnityTest]
        public IEnumerator RecordsNumberedFramesASheetAndTheChangeLine()
        {
            yield return new EnterPlayMode();
            Time.captureFramerate = 17; // must come back, whatever it was

            Task<ToolResult> task;
            // Subscribed first, so it runs before the recorder in every frame: frames #0…#2 stay red, #3 turns blue.
            using (FrameHook.Subscribe(() =>
                   {
                       if (Time.captureFramerate == 20 && ++FrameProbe.Calls == 3) Camera.main.backgroundColor = Color.blue;
                   }))
            {
                task = FrameToolCalls.Start("record_frames", new JObject
                {
                    ["frames"] = 6,
                    ["fps"] = 20,
                    ["maxSize"] = 65,
                    ["sheetFrames"] = 4,
                    ["video"] = true,
                    ["outputDir"] = _dir,
                    ["trigger"] = $"{FrameProbe.Name}.Value = UnityEngine.Time.frameCount;",
                });
                yield return FrameToolCalls.Finish(task);
            }
            var text = FrameToolCalls.Text(task.Result);
            Assert.That(task.Result.IsError, Is.False, text);
            Debug.Log("record_frames reply:\n" + text);

            // Six frames 1/20 s apart, whatever the real speed was.
            Assert.That(text, Does.StartWith("Recorded 6 frames at 20 fps: 0.250 s of game time "));
            var counts = FrameCounts.Match(text);
            var firstFrame = int.Parse(counts.Groups[1].Value);
            Assert.That(int.Parse(counts.Groups[2].Value), Is.EqualTo(firstFrame + 5), "six consecutive player frames");
            Assert.That(FrameProbe.Value, Is.EqualTo(firstFrame), "the trigger ran in the first recorded frame");

            var files = Directory.GetFiles(_dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.That(files, Is.EqualTo(new[]
            {
                RecordFramesTool.MarkerName, "frame_0000.png", "frame_0001.png", "frame_0002.png", "frame_0003.png", "frame_0004.png", "frame_0005.png", "sheet.jpg", "video.mp4",
            }));
            Assert.That(new FileInfo(Path.Combine(_dir, "video.mp4")).Length, Is.GreaterThan(0));
            Assert.That(text, Does.Contain("\nVideo: " + Path.Combine(_dir, "video.mp4")));

            var red = CenterOf(File.ReadAllBytes(Path.Combine(_dir, "frame_0002.png")));
            var blue = CenterOf(File.ReadAllBytes(Path.Combine(_dir, "frame_0003.png")));
            Assert.That(red, Is.EqualTo(new Color32(255, 0, 0, 255)));
            Assert.That(blue, Is.EqualTo(new Color32(0, 0, 255, 255)));
            var size = Regex.Match(text, @"\(frame_%04d\.png\), (\d+)×(\d+)");
            Assert.That(int.Parse(size.Groups[1].Value), Is.LessThanOrEqualTo(64).And.GreaterThan(0));
            Assert.That(int.Parse(size.Groups[1].Value) % 2 + int.Parse(size.Groups[2].Value) % 2, Is.EqualTo(0), "even sizes for the video");

            Assert.That(FrameToolCalls.Image(task.Result), Is.Not.Null, "the contact sheet");
            Assert.That(text, Does.Contain("\nSheet: 4 frames in 4×1, ").And.Contain("; shows #0 #2 #3 #5\n"));
            Assert.That(text, Does.Contain("\nChange vs the previous frame, % of pixels (#1…#5): 0 0 100 0 0\n"));
            Assert.That(text, Does.Contain("\nActivity: #3…#3 (0.150…0.150 s), peak 100% at #3; 4 of 5 frames show no change (longest still run #1…#2)"));

            Assert.That(Time.captureFramerate, Is.EqualTo(17), "captureFramerate is put back");
            Assert.That(EditorApplication.isPaused, Is.False, "the recording does not leave the game paused");
            Assert.That(Application.runInBackground, Is.EqualTo(_savedRunInBackground));
            FrameToolCalls.AssertNoHookLeft();
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator RecordingStartsOnItsConditionAndReportsWhatStoppedIt()
        {
            yield return new EnterPlayMode();

            // A paused game is resumed for the recording, which starts in the frame of the fourth check.
            EditorApplication.isPaused = true;
            yield return null;
            var started = FrameToolCalls.Start("record_frames", new JObject
            {
                ["seconds"] = 0.1,
                ["fps"] = 30,
                ["maxSize"] = 32,
                ["startCondition"] = $"{FrameProbe.Name}.See(UnityEngine.Time.frameCount) >= 4",
            });
            yield return FrameToolCalls.Finish(started);
            var text = FrameToolCalls.Text(started.Result);
            Assert.That(started.Result.IsError, Is.False, text);
            Assert.That(text, Does.StartWith("Recorded 3 frames at 30 fps: 0.067 s of game time "));
            Assert.That(int.Parse(FrameCounts.Match(text).Groups[1].Value), Is.EqualTo(FrameProbe.SeenFrames[3]));
            Assert.That(FrameProbe.SeenFrames.Count, Is.EqualTo(4), "the condition is not checked once recording began");
            Assert.That(text, Does.Contain("\nPlay Mode was paused: resumed for the recording and paused again."));
            Assert.That(EditorApplication.isPaused, Is.True);
            EditorApplication.isPaused = false;

            // No outputDir: a new folder under the project's Temp.
            var dir = Path.GetDirectoryName(Regex.Match(text, @"\nFrames: (.+?frame_0000\.png) … ").Groups[1].Value);
            Assert.That(dir, Does.StartWith(Path.Combine(Path.GetDirectoryName(Application.dataPath), "Temp", "KenseiUnityMCP", "Recordings")));
            Assert.That(File.Exists(Path.Combine(dir, "frame_0002.png")), Is.True);
            Assert.That(File.Exists(Path.Combine(dir, "sheet.jpg")), Is.True);
            Directory.Delete(dir, true);

            // A call that records nothing leaves no folder behind (it would count as one of the recordings kept).
            var kept = Directory.GetDirectories(Path.GetDirectoryName(dir));
            var nothing = FrameToolCalls.Start("record_frames", new JObject { ["frames"] = 2, ["startCondition"] = "false", ["startTimeoutMs"] = 300 });
            yield return FrameToolCalls.Finish(nothing);
            Assert.That(FrameToolCalls.Text(nothing.Result), Does.StartWith("Nothing was recorded: startCondition was not true within 300 ms"));
            Assert.That(Directory.GetDirectories(Path.GetDirectoryName(dir)), Is.EqualTo(kept));

            var never = FrameToolCalls.Start("record_frames", new JObject
            {
                ["frames"] = 2, ["startCondition"] = "false", ["startTimeoutMs"] = 300, ["outputDir"] = _dir,
            });
            yield return FrameToolCalls.Finish(never);
            Assert.That(never.Result.IsError, Is.True);
            Assert.That(FrameToolCalls.Text(never.Result), Does.StartWith("Nothing was recorded: startCondition was not true within 300 ms"));

            Time.captureFramerate = 0;
            var thrown = FrameToolCalls.Start("record_frames", new JObject
            {
                ["frames"] = 2, ["trigger"] = "throw new System.InvalidOperationException(\"no ability\");", ["outputDir"] = _dir,
            });
            yield return FrameToolCalls.Finish(thrown);
            Assert.That(thrown.Result.IsError, Is.True);
            Assert.That(FrameToolCalls.Text(thrown.Result), Does.StartWith("The trigger threw; nothing was recorded.\nSystem.InvalidOperationException: no ability"));
            Assert.That(Directory.GetFiles(_dir).Select(Path.GetFileName), Is.EqualTo(new[] { RecordFramesTool.MarkerName }), "only the folder's marker");

            Assert.That(Time.captureFramerate, Is.EqualTo(0));
            Assert.That(EditorApplication.isPaused, Is.False);
            FrameToolCalls.AssertNoHookLeft();
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator LeavingPlayModeEndsTheRecordingAndRestoresTheCaptureRate()
        {
            yield return new EnterPlayMode();
            Time.captureFramerate = 17; // must come back, whatever it was
            // Far more frames than fit before Play Mode ends.
            var task = FrameToolCalls.Start("record_frames", new JObject
            {
                ["frames"] = 1200, ["fps"] = 120, ["maxSize"] = 32, ["outputDir"] = _dir, ["startCondition"] = $"{FrameProbe.Name}.Value == 1",
            });
            yield return FrameToolCalls.WhileRunning(task, () => FrameHook.IsInstalled);
            for (var i = 0; i < 20; i++) yield return null;
            Assert.That(task.IsCompleted, Is.False);
            Assert.That(Time.captureFramerate, Is.EqualTo(17), "not touched before the recording starts");
            FrameProbe.Value = 1;
            yield return FrameToolCalls.WhileRunning(task, () => File.Exists(Path.Combine(_dir, RecordFramesTool.FrameName(3))));
            Assert.That(Time.captureFramerate, Is.EqualTo(120));

            yield return new ExitPlayMode();
            yield return FrameToolCalls.Finish(task, 10000);
            var text = FrameToolCalls.Text(task.Result);
            Assert.That(text, Does.StartWith("Recorded ").And.Contain("\nStopped early, at ").And.Contain(" of 1200 frames: Play Mode was exited"), text);
            Assert.That(Time.captureFramerate, Is.EqualTo(17));
            Assert.That(RecordFramesTool.IsRecording, Is.False);
            FrameToolCalls.AssertNoHookLeft();
        }

        [UnityTest]
        public IEnumerator ASecondRecordingIsRefusedWhileOneIsGoing()
        {
            yield return new EnterPlayMode();
            Time.captureFramerate = 17;
            var first = FrameToolCalls.Start("record_frames", new JObject
            {
                ["frames"] = 3, ["fps"] = 30, ["maxSize"] = 32, ["outputDir"] = _dir, ["startCondition"] = $"{FrameProbe.Name}.Value == 1",
            });
            yield return FrameToolCalls.Until(() => RecordFramesTool.IsRecording);

            // Two recordings would each save and restore Time.captureFramerate, and leave the first one's rate behind.
            var second = FrameToolCalls.Start("record_frames", new JObject { ["frames"] = 3, ["fps"] = 60, ["maxSize"] = 32 });
            yield return FrameToolCalls.Finish(second);
            Assert.That(FrameToolCalls.Failure(second), Is.TypeOf<ToolBusyException>());
            Assert.That(first.IsCompleted, Is.False, "the first recording goes on");

            FrameProbe.Value = 1;
            yield return FrameToolCalls.Finish(first);
            Assert.That(first.Result.IsError, Is.False, FrameToolCalls.Text(first.Result));
            Assert.That(FrameToolCalls.Text(first.Result), Does.StartWith("Recorded 3 frames at 30 fps: "));
            Assert.That(Time.captureFramerate, Is.EqualTo(17));
            Assert.That(RecordFramesTool.IsRecording, Is.False);
            FrameToolCalls.AssertNoHookLeft();
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator APauseFromOutsideEndsTheRecording()
        {
            yield return new EnterPlayMode();
            Time.captureFramerate = 17;
            var task = FrameToolCalls.Start("record_frames", new JObject
            {
                ["frames"] = 1200, ["fps"] = 120, ["maxSize"] = 32, ["outputDir"] = _dir, ["startCondition"] = $"{FrameProbe.Name}.Value == 1",
            });
            yield return FrameToolCalls.WhileRunning(task, () => FrameHook.IsInstalled);
            FrameProbe.Value = 1;
            yield return FrameToolCalls.WhileRunning(task, () => File.Exists(Path.Combine(_dir, RecordFramesTool.FrameName(2))));

            // What Error Pause, Debug.Break or the Pause button do: no frame follows, so the call must not sit out its time.
            EditorApplication.isPaused = true;
            yield return FrameToolCalls.Finish(task, 10000);
            var text = FrameToolCalls.Text(task.Result);
            Assert.That(text, Does.StartWith("Recorded ").And.Contain(" of 1200 frames: " + RecordFramesTool.PausedText), text);
            Assert.That(EditorApplication.isPaused, Is.True, "left paused, as the reply says");
            Assert.That(Time.captureFramerate, Is.EqualTo(17));
            Assert.That(RecordFramesTool.IsRecording, Is.False);

            EditorApplication.isPaused = false;
            FrameToolCalls.AssertNoHookLeft();
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator APauseFromOutsideEndsTheWait()
        {
            yield return new EnterPlayMode();
            var task = FrameToolCalls.Start("wait_for", new JObject { ["condition"] = "false", ["timeoutMs"] = 60000 });
            yield return FrameToolCalls.Until(() => FrameHook.IsInstalled);
            for (var i = 0; i < 10; i++) yield return null;
            Assert.That(task.IsCompleted, Is.False);

            EditorApplication.isPaused = true;
            yield return FrameToolCalls.Finish(task, 10000);
            Assert.That(task.Result.IsError, Is.True);
            Assert.That(FrameToolCalls.Text(task.Result), Does.StartWith("Play Mode got paused during the wait ").And.Contain("the Editor is left paused"));
            Assert.That(EditorApplication.isPaused, Is.True);

            EditorApplication.isPaused = false;
            FrameToolCalls.AssertNoHookLeft();
            yield return new ExitPlayMode();
        }
    }
}
