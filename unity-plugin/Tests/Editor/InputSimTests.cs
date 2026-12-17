using System.Collections.Generic;
using System.Linq;
using Kensei.UnityMcp.Tools;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace Kensei.UnityMcp.Tests
{
    /// <summary>
    /// simulate_input without Play Mode: argument checking, the step scheduler against a recording backend (what is
    /// sent on which frame), key names, and the refusal outside Play Mode.
    /// </summary>
    public class InputSimTests
    {
        /// <summary>Records every call with the frame it came on.</summary>
        sealed class RecordingBackend : IInputBackend
        {
            public readonly List<string> Calls = new List<string>();
            public readonly HashSet<string> Held = new HashSet<string>();
            public int Frame;
            public string Hit = "Thing #1";

            public string Name => "recording";
            public IReadOnlyList<string> Notes => new string[0];
            public IReadOnlyCollection<string> HeldKeys => Held;

            public string PointerDown(int pointer, Vector2 position)
            {
                Calls.Add($"{Frame}: down p{pointer} {position.x:0},{position.y:0}");
                return Hit;
            }

            public void PointerMove(int pointer, Vector2 position) => Calls.Add($"{Frame}: move p{pointer} {position.x:0},{position.y:0}");

            public string PointerUp(int pointer, Vector2 position)
            {
                Calls.Add($"{Frame}: up p{pointer} {position.x:0},{position.y:0}");
                return "click";
            }

            public string KeyDown(string key)
            {
                KeyNames.ToKeyCode(key);
                Held.Add(key);
                Calls.Add($"{Frame}: keydown {key}");
                return null;
            }

            public string KeyUp(string key)
            {
                Held.Remove(key);
                Calls.Add($"{Frame}: keyup {key}");
                return null;
            }

            public void ReleasePointers() => Calls.Add($"{Frame}: release all");
        }

        static List<InputStep> Steps(string json) => InputSteps.ParseSequence(JArray.Parse(json));

        static (Vector2, string) Resolve(JToken element, string what)
        {
            if ((string)element == "Missing") throw new ToolException("No object 'Missing'");
            return (new Vector2(100, 200), (string)element);
        }

        /// <summary>Ticks the runner once per frame (16 ms apart) until it reports the end; returns the number of ticks.</summary>
        static int Run(InputRunner runner, RecordingBackend backend, int maxFrames = 500, double frameSeconds = 0.016)
        {
            for (var frame = 0; frame < maxFrames; frame++)
            {
                backend.Frame = frame;
                if (runner.Tick(new InputClock(1000 + frame, 50 + frame * frameSeconds))) return frame + 1;
            }
            Assert.Fail("the run did not end:\n" + string.Join("\n", backend.Calls));
            return -1;
        }

        // ------------------------------------------------------------------ scheduling

        [Test]
        public void TapIsDownThenUpTwoFramesLater()
        {
            var backend = new RecordingBackend();
            var runner = new InputRunner(Steps("[{\"action\":\"tap\",\"x\":10,\"y\":20}]"), backend, Resolve);
            var ticks = Run(runner, backend);
            Assert.That(backend.Calls, Is.EqualTo(new[] { "0: down p1 10,20", "2: up p1 10,20" }));
            Assert.That(ticks, Is.EqualTo(4), "one more frame after the release, so the game has consumed it");
            Assert.That(runner.Frames, Is.EqualTo(3));
            Assert.That(runner.Lines.Single(), Is.EqualTo("1. tap at 10,20 → Thing #1; click"));
        }

        [Test]
        public void NothingHitIsReportedNotThrown()
        {
            var backend = new RecordingBackend { Hit = null };
            var runner = new InputRunner(Steps("[{\"action\":\"tap\",\"x\":10,\"y\":20,\"frames\":1}]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(runner.Failure, Is.Null);
            Assert.That(runner.Lines.Single(), Is.EqualTo("1. tap at 10,20 → nothing hit; click"));
        }

        [Test]
        public void SequenceStepsFollowEachOtherInOrder()
        {
            var backend = new RecordingBackend();
            var runner = new InputRunner(Steps(
                "[{\"action\":\"tap\",\"x\":1,\"y\":1,\"frames\":1}," +
                "{\"action\":\"wait\",\"frames\":3}," +
                "{\"action\":\"tap\",\"target\":\"Play\",\"frames\":1}," +
                "{\"action\":\"key\",\"key\":\"space\",\"frames\":2}]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(backend.Calls, Is.EqualTo(new[]
            {
                "0: down p1 1,1", "1: up p1 1,1",
                // wait: frames 2..5; each step starts on the frame after the previous one ended
                "6: down p1 100,200", "7: up p1 100,200",
                "8: keydown space", "10: keyup space",
            }));
            Assert.That(runner.Lines.ToArray(), Is.EqualTo(new[]
            {
                "1. tap at 1,1 → Thing #1; click",
                "2. wait 3 frames",
                "3. tap Play at 100,200 → Thing #1; click",
                "4. key space press",
            }));
        }

        [Test]
        public void StepsWithAnOffsetOverlapAsSeparatePointers()
        {
            var backend = new RecordingBackend();
            var runner = new InputRunner(Steps(
                "[{\"action\":\"drag\",\"x\":0,\"y\":0,\"toX\":40,\"toY\":0,\"frames\":4}," +
                "{\"action\":\"tap\",\"x\":500,\"y\":500,\"frames\":1,\"atFrame\":2}]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(backend.Calls, Is.EqualTo(new[]
            {
                "0: down p1 0,0", "1: move p1 10,0",
                "2: move p1 20,0", "2: down p2 500,500",
                "3: move p1 30,0", "3: up p2 500,500",
                "4: move p1 40,0", "5: up p1 40,0",
            }));
        }

        [Test]
        public void PointerIdsAreTheLowestFreeOnes()
        {
            // Twelve taps in a row, with key and wait steps between them, all use finger 1.
            var backend = new RecordingBackend();
            var steps = string.Join(",", Enumerable.Repeat("{\"action\":\"tap\",\"x\":1,\"y\":1,\"frames\":1},{\"action\":\"key\",\"key\":\"a\",\"frames\":1}", 12));
            var runner = new InputRunner(Steps("[" + steps + "]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(runner.Failure, Is.Null);
            Assert.That(backend.Calls.Where(c => c.Contains(" down ")).Select(c => c.Split(' ')[2]).Distinct(), Is.EqualTo(new[] { "p1" }));

            // An id is free again one frame after its release, never on the frame of the release itself.
            backend = new RecordingBackend();
            runner = new InputRunner(Steps(
                "[{\"action\":\"tap\",\"x\":1,\"y\":1,\"frames\":1,\"atFrame\":0}," +
                "{\"action\":\"tap\",\"x\":2,\"y\":2,\"frames\":1,\"atFrame\":1}," +
                "{\"action\":\"tap\",\"x\":3,\"y\":3,\"frames\":1,\"atFrame\":2}]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(backend.Calls, Is.EqualTo(new[]
            {
                "0: down p1 1,1",
                "1: up p1 1,1", "1: down p2 2,2",
                "2: up p2 2,2", "2: down p1 3,3",
                "3: up p1 3,3",
            }));

            // Ten fingers at once is the limit; the eleventh fails its step and everything is released.
            backend = new RecordingBackend();
            var presses = string.Join(",", Enumerable.Range(0, 11).Select(i => $"{{\"action\":\"long_press\",\"x\":{i},\"y\":0,\"frames\":30,\"atFrame\":0}}"));
            runner = new InputRunner(Steps("[" + presses + "]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(runner.Failure.Value.step, Is.EqualTo(11));
            Assert.That(runner.Failure.Value.message, Does.Contain("more than 10 pointers"));
            Assert.That(backend.Calls.Count(c => c.Contains(" down ")), Is.EqualTo(10));
            Assert.That(backend.Calls.Last(), Is.EqualTo("0: release all"));
        }

        [Test]
        public void DragTravelsByTimeAndHoldsBeforeReleasing()
        {
            var backend = new RecordingBackend();
            var runner = new InputRunner(Steps("[{\"action\":\"drag\",\"x\":0,\"y\":0,\"toX\":100,\"toY\":50,\"durationMs\":125,\"holdMs\":250}]"), backend, Resolve);
            // 62.5 ms frames (exact in binary): half way after one frame, there after two.
            Run(runner, backend, frameSeconds: 0.0625);
            Assert.That(backend.Calls.Take(3), Is.EqualTo(new[] { "0: down p1 0,0", "1: move p1 50,25", "2: move p1 100,50" }));
            // 250 ms of holding is four more frames, then one frame at rest before the release.
            Assert.That(backend.Calls.Last(), Is.EqualTo("7: up p1 100,50"));
            Assert.That(backend.Calls, Has.Count.EqualTo(4));
        }

        [Test]
        public void KeyHoldStaysDownUntilReleased()
        {
            var backend = new RecordingBackend();
            var runner = new InputRunner(Steps("[{\"action\":\"key\",\"key\":\"w\",\"state\":\"hold\"},{\"action\":\"wait\",\"frames\":5}]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(backend.Calls, Is.EqualTo(new[] { "0: keydown w" }));
            Assert.That(backend.HeldKeys, Is.EquivalentTo(new[] { "w" }));

            runner = new InputRunner(Steps("[{\"action\":\"key\",\"key\":\"w\",\"state\":\"release\"}]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(backend.HeldKeys, Is.Empty);
            Assert.That(runner.Lines.Single(), Is.EqualTo("1. key w release"));
        }

        [Test]
        public void AFailingStepStopsTheRunAndReleasesPointers()
        {
            var backend = new RecordingBackend();
            var runner = new InputRunner(Steps(
                "[{\"action\":\"drag\",\"x\":0,\"y\":0,\"toX\":40,\"toY\":0,\"frames\":20,\"atFrame\":0}," +
                "{\"action\":\"tap\",\"target\":\"Missing\",\"atFrame\":2}," +
                "{\"action\":\"tap\",\"x\":5,\"y\":5}]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(runner.Failure, Is.EqualTo((2, "No object 'Missing'")));
            Assert.That(backend.Calls.Last(), Is.EqualTo("2: release all"));
            Assert.That(runner.Unfinished, Is.EqualTo(new[] { 1 }));
            Assert.That(runner.NotRun, Is.EqualTo(new[] { 3 }));
            Assert.That(runner.Lines.Last(), Is.EqualTo("2. tap — failed: No object 'Missing'"));
        }

        [Test]
        public void AStoppedRunReleasesTheKeyOfAPressCutShort()
        {
            var backend = new RecordingBackend();
            var runner = new InputRunner(Steps(
                "[{\"action\":\"key\",\"key\":\"a\",\"state\":\"hold\",\"atFrame\":0}," +
                "{\"action\":\"key\",\"key\":\"w\",\"durationMs\":3000,\"atFrame\":0}," +
                "{\"action\":\"tap\",\"target\":\"Missing\",\"atFrame\":2}]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(runner.Failure.Value.step, Is.EqualTo(3));
            Assert.That(backend.Calls, Is.EqualTo(new[] { "0: keydown a", "0: keydown w", "2: keyup w" }), "the press is ended, the hold is kept");
            Assert.That(backend.HeldKeys, Is.EquivalentTo(new[] { "a" }), "only the key that was asked to stay down is reported as held");
            Assert.That(runner.Lines.ElementAt(1), Is.EqualTo("2. key w press (cut short: key released)"));

            // The same when the run is stopped from outside (Play Mode ended, out of time).
            backend = new RecordingBackend();
            runner = new InputRunner(Steps("[{\"action\":\"key\",\"key\":\"w\",\"frames\":100}]"), backend, Resolve);
            backend.Frame = 0;
            Assert.That(runner.Tick(new InputClock(1, 0)), Is.False);
            Assert.That(backend.HeldKeys, Is.EquivalentTo(new[] { "w" }));
            runner.Abort();
            Assert.That(backend.HeldKeys, Is.Empty);
            runner.Abort();
            Assert.That(backend.Calls, Is.EqualTo(new[] { "0: keydown w", "0: keyup w" }), "aborting twice releases once");

            // A press that ran to its end has nothing left to release.
            backend = new RecordingBackend();
            runner = new InputRunner(Steps("[{\"action\":\"key\",\"key\":\"w\",\"frames\":1}]"), backend, Resolve);
            Run(runner, backend);
            runner.Abort();
            Assert.That(backend.Calls, Is.EqualTo(new[] { "0: keydown w", "1: keyup w" }));
        }

        [Test]
        public void TheBudgetCountsFramesAtTheUnfocusedRate()
        {
            // 300 frames are 30 s at the 10 fps of an unfocused Editor: allowed. 500 would be 50 s: refused up front.
            Assert.That(() => InputSteps.CheckBudget(Steps("[{\"action\":\"wait\",\"frames\":300}]")), Throws.Nothing);
            Assert.That(() => InputSteps.CheckBudget(Steps("[{\"action\":\"wait\",\"frames\":500}]")),
                Throws.TypeOf<InvalidParamsException>().With.Message.Contains("frames counted at 10 fps"));
            Assert.That(InputSteps.MaxEstimatedSeconds * 1000, Is.LessThan(InputSimTool.BudgetMs), "a plan that passes the check fits the run's time");
        }

        [Test]
        public void AnUnknownKeyFailsItsStep()
        {
            var backend = new RecordingBackend();
            var runner = new InputRunner(Steps("[{\"action\":\"key\",\"key\":\"hyperdrive\"}]"), backend, Resolve);
            Run(runner, backend);
            Assert.That(runner.Failure.Value.message, Does.Contain("unknown key 'hyperdrive'"));
        }

        // ------------------------------------------------------------------ arguments

        [Test]
        public void PlanBuildsOneStepFromTheToolArguments()
        {
            var tap = InputSimTool.Plan("tap", "Canvas/Play", null, null, null, null, null, null, null, null, null, null, null).Single();
            Assert.That(tap.Kind, Is.EqualTo(StepKind.Tap));
            Assert.That((string)tap.From.Element, Is.EqualTo("Canvas/Play"));
            Assert.That((tap.Duration.IsTime, tap.Duration.Frames), Is.EqualTo((false, 2)));

            var press = InputSimTool.Plan("long_press", null, 10f, 20f, null, null, null, null, null, null, null, null, null).Single();
            Assert.That(press.Kind, Is.EqualTo(StepKind.LongPress));
            Assert.That(press.From.Point, Is.EqualTo(new Vector2(10, 20)));
            Assert.That((press.Duration.IsTime, press.Duration.Seconds), Is.EqualTo((true, 0.6)));
            Assert.That(InputSimTool.Plan("longPress", null, 1f, 2f, null, null, null, null, null, null, null, null, null).Single().Kind, Is.EqualTo(StepKind.LongPress));

            var drag = InputSimTool.Plan("drag", 123, null, null, null, 300f, 400f, null, 250, 1000, null, null, null).Single();
            Assert.That((int)drag.From.Element, Is.EqualTo(123));
            Assert.That(drag.To.Point, Is.EqualTo(new Vector2(300, 400)));
            Assert.That(drag.Duration.Seconds, Is.EqualTo(0.25));
            Assert.That(drag.Hold.Value.Seconds, Is.EqualTo(1.0));

            var key = InputSimTool.Plan("key", null, null, null, null, null, null, null, null, null, "Space", "hold", null).Single();
            Assert.That((key.Key, key.KeyMode), Is.EqualTo(("Space", KeyMode.Hold)));

            var sequence = InputSimTool.Plan("sequence", null, null, null, null, null, null, null, null, null, null, null,
                JArray.Parse("[{\"action\":\"tap\",\"x\":1,\"y\":2,\"atMs\":500},{\"action\":\"wait\",\"durationMs\":100}]"));
            Assert.That(sequence.Select(s => s.Kind), Is.EqualTo(new[] { StepKind.Tap, StepKind.Wait }));
            Assert.That(sequence[0].At.Value.Seconds, Is.EqualTo(0.5));
        }

        static void Rejected(string contains, string action, JToken target = null, float? x = null, float? y = null, JToken to = null,
            int? frames = null, int? durationMs = null, string key = null, string state = null, JToken steps = null)
        {
            Assert.That(() => InputSimTool.Plan(action, target, x, y, to, null, null, frames, durationMs, null, key, state, steps),
                Throws.TypeOf<InvalidParamsException>().With.Message.Contains(contains));
        }

        [Test]
        public void PlanRejectsWhatCannotBeRun()
        {
            Rejected("'action' must be one of tap, long_press, drag, key, sequence", "swipe", x: 1, y: 1);
            Rejected("wait is a step of a sequence", "wait", frames: 3);
            Rejected("needs 'target' (an element from get_ui) or both 'x' and 'y'", "tap");
            Rejected("needs 'target' (an element from get_ui) or both 'x' and 'y'", "tap", x: 5);
            Rejected("pass 'target' or 'x' and 'y', not both", "tap", target: "A", x: 1, y: 2);
            Rejected("needs 'to' (an element from get_ui) or both 'toX' and 'toY'", "drag", x: 1, y: 2);
            Rejected("pass 'frames' or 'durationMs', not both", "tap", x: 1, y: 2, frames: 2, durationMs: 100);
            Rejected("'frames' must be between 1 and 3600", "tap", x: 1, y: 2, frames: 0);
            Rejected("action tap does not take 'key'", "tap", x: 1, y: 2, key: "a");
            Rejected("action key needs 'key'", "key");
            Rejected("'state' must be one of press, hold, release", "key", key: "a", state: "smash");
            Rejected("state hold takes none", "key", key: "a", state: "hold", frames: 5);
            Rejected("action sequence needs 'steps'", "sequence");
            Rejected("action sequence takes only 'steps'", "sequence", x: 1, steps: JArray.Parse("[{\"action\":\"wait\",\"frames\":1}]"));
            Rejected("'steps' is for action sequence", "tap", x: 1, y: 2, steps: new JArray());
            Rejected("steps[1]: unknown field 'button'", "sequence", steps: JArray.Parse("[{\"action\":\"wait\",\"frames\":1},{\"action\":\"tap\",\"x\":1,\"y\":1,\"button\":2}]"));
            Rejected("steps[0]: a sequence cannot contain a sequence", "sequence", steps: JArray.Parse("[{\"action\":\"sequence\"}]"));
            Rejected("steps[0]: action wait needs 'frames' or 'durationMs'", "sequence", steps: JArray.Parse("[{\"action\":\"wait\"}]"));
            Rejected("Split it into several calls", "sequence",
                steps: JArray.Parse("[{\"action\":\"wait\",\"durationMs\":30000},{\"action\":\"wait\",\"durationMs\":30000}]"));
        }

        [Test]
        public void KeyNamesAcceptBothNamingSchemes()
        {
            Assert.That(KeyNames.ToKeyCode("space"), Is.EqualTo(KeyCode.Space));
            Assert.That(KeyNames.ToKeyCode("Enter"), Is.EqualTo(KeyCode.Return));
            Assert.That(KeyNames.ToKeyCode("esc"), Is.EqualTo(KeyCode.Escape));
            Assert.That(KeyNames.ToKeyCode("a"), Is.EqualTo(KeyCode.A));
            Assert.That(KeyNames.ToKeyCode("1"), Is.EqualTo(KeyCode.Alpha1));
            Assert.That(KeyNames.ToKeyCode("digit7"), Is.EqualTo(KeyCode.Alpha7));
            Assert.That(KeyNames.ToKeyCode("left_arrow"), Is.EqualTo(KeyCode.LeftArrow));
            Assert.That(KeyNames.ToKeyCode("up"), Is.EqualTo(KeyCode.UpArrow));
            Assert.That(KeyNames.ToKeyCode("leftCtrl"), Is.EqualTo(KeyCode.LeftControl));
            Assert.That(KeyNames.ToKeyCode("F5"), Is.EqualTo(KeyCode.F5));
            Assert.That(() => KeyNames.ToKeyCode("12"), Throws.TypeOf<InvalidParamsException>(), "a number is not a key name");
            Assert.That(() => KeyNames.ToKeyCode("none"), Throws.TypeOf<InvalidParamsException>());
            Assert.That(() => KeyNames.ToKeyCode(" "), Throws.TypeOf<InvalidParamsException>());

            // The Input System's Key enum is matched by name, here against a stand-in with its spelling.
            Assert.That(KeyNames.ToInputSystemKey("return", typeof(FakeKey)), Is.EqualTo(FakeKey.Enter));
            Assert.That(KeyNames.ToInputSystemKey("alpha3", typeof(FakeKey)), Is.EqualTo(FakeKey.Digit3));
            Assert.That(KeyNames.ToInputSystemKey("3", typeof(FakeKey)), Is.EqualTo(FakeKey.Digit3));
            Assert.That(KeyNames.ToInputSystemKey("leftControl", typeof(FakeKey)), Is.EqualTo(FakeKey.LeftCtrl));
            Assert.That(KeyNames.ToInputSystemKey("SPACE", typeof(FakeKey)), Is.EqualTo(FakeKey.Space));
            Assert.That(() => KeyNames.ToInputSystemKey("none", typeof(FakeKey)), Throws.TypeOf<InvalidParamsException>());
        }

        enum FakeKey
        {
            None,
            Space,
            Enter,
            Digit3,
            LeftCtrl,
        }

        // ------------------------------------------------------------------ outside Play Mode

        [Test]
        public void RefusesOutsidePlayMode()
        {
            var task = UiToolInvoker.Invoke("simulate_input", new JObject { ["action"] = "tap", ["x"] = 10, ["y"] = 10 });
            Assert.That(task.IsFaulted, Is.True, "the call fails at once");
            Assert.That(task.Exception.InnerException, Is.TypeOf<ToolException>());
            Assert.That(task.Exception.InnerException.Message, Is.EqualTo("simulate_input works in Play Mode only: enter it with set_play_mode play"));
        }

        [Test]
        public void BadArgumentsAreRejectedBeforeThePlayModeCheck()
        {
            var task = UiToolInvoker.Invoke("simulate_input", new JObject { ["action"] = "tap" });
            Assert.That(task.IsFaulted, Is.True);
            Assert.That(task.Exception.InnerException, Is.TypeOf<InvalidParamsException>());
        }

        [Test]
        public void SchemaListsTheActionsAndPaths()
        {
            ToolRegistry.Discover(_ => { }).TryGet("simulate_input", out var tool);
            var properties = tool.InputSchema["properties"];
            Assert.That(tool.InputSchema["required"].ToObject<string[]>(), Is.EqualTo(new[] { "action" }));
            Assert.That(properties["action"]["enum"].ToObject<string[]>(), Is.EqualTo(new[] { "tap", "long_press", "drag", "key", "sequence" }));
            Assert.That(properties["via"]["enum"].ToObject<string[]>(), Is.EqualTo(new[] { "auto", "inputSystem", "uiEvents" }));
            Assert.That(properties["pointer"]["enum"].ToObject<string[]>(), Is.EqualTo(new[] { "touch", "mouse" }));
            Assert.That(properties["target"]["type"].ToObject<string[]>(), Is.EqualTo(new[] { "string", "integer" }));
            Assert.That((string)properties["steps"]["type"], Is.EqualTo("array"));
            Assert.That(tool.ReadOnly, Is.False);
            Assert.That(tool.TimeoutMs, Is.GreaterThan(InputSimTool.BudgetMs), "a run that uses its whole budget still gets to report");
            Assert.That(tool.Description, Does.Contain("not the legacy Input").And.Contain("reaches UI handlers only"));
            Assert.That(tool.Description, Does.Contain("at most 100 steps").And.Contain("about 40 s").And.Contain("domain reload"), "the limits are told before an error");

            ToolRegistry.Discover(_ => { }).TryGet("get_ui", out var getUi);
            Assert.That(getUi.ReadOnly, Is.True);
            Assert.That(getUi.Description, Does.Contain("TOP-LEFT"));
            Assert.That(getUi.Description, Does.Contain("[blocked by <element>]").And.Contain("[not a raycast target here: the pointer goes to <element>]")
                .And.Contain("[off-screen]").And.Contain("[fully clipped by <mask>]"), "the flags are named as they are printed");
        }
    }

    /// <summary>Calls a tool the way the dispatcher does (no uGUI needed, unlike UiTestKit).</summary>
    internal static class UiToolInvoker
    {
        public static System.Threading.Tasks.Task<ToolResult> Invoke(string tool, JObject args)
        {
            Assert.That(ToolRegistry.Discover(_ => { }).TryGet(tool, out var found), Is.True, $"tool {tool} is registered");
            return found.Invoke(found.BindArguments(args ?? new JObject(), new ToolCall("test", false, System.DateTime.UtcNow)));
        }

        public static string Text(ToolResult result) => (string)result.ToJson()["content"][0]["text"];
    }
}
