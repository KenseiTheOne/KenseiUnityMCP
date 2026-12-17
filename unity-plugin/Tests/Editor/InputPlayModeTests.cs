#if KENSEI_MCP_UGUI
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.TestTools;
using UnityEngine.UI;
#if KENSEI_MCP_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
#endif

namespace Kensei.UnityMcp.Tests
{
    /// <summary>
    /// simulate_input and get_ui against a running game. These are EditMode tests that enter Play Mode themselves
    /// (the plugin's assemblies are Editor-only, so they cannot be PlayMode tests); entering reloads the domain, so
    /// every scene object is built after it and what the game received is collected in statics.
    /// </summary>
    public class InputPlayModeTests
    {
        static readonly List<string> Received = new List<string>();

        // Set by the last line of a scenario: a nested enumerator that was not run would otherwise pass as "no failures".
        static bool _scenarioDone;

        [UnityTearDown]
        public IEnumerator LeavePlayMode()
        {
            if (EditorApplication.isPlaying) yield return new ExitPlayMode();
        }

        /// <summary>Runs simulate_input to its end while the game keeps producing frames.</summary>
        static IEnumerator Simulate(JObject args, Action<bool, string> check)
        {
            Task<ToolResult> task;
            using (MainThread.KeepAwake())
            {
                task = UiTestKit.Invoke("simulate_input", args);
                var clock = Stopwatch.StartNew();
                while (!task.IsCompleted && clock.ElapsedMilliseconds < 60000) yield return null;
            }
            Assert.That(task.IsCompleted, Is.True, "simulate_input did not finish");
            Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
            check(task.Result.IsError, UiTestKit.TextOf(task.Result));
        }

        static IEnumerator Frames(int count)
        {
            for (var i = 0; i < count; i++) yield return null;
        }

        static string Id(Component component) => $"{component.name} #{component.gameObject.GetInstanceID()}";

        static Button NamedButton(Component parent, string name, float x, float y, float w = 120, float h = 40)
        {
            var button = UiTestKit.Button(parent, name, x, y, w, h);
            button.onClick.AddListener(() => Received.Add(name));
            return button;
        }

        static Slider Slider(Component parent, string name, float x, float y, float w, float h)
        {
            var slider = UiTestKit.Image(parent, name, x, y, w, h).gameObject.AddComponent<Slider>();
            var area = UiTestKit.Rect(slider, "Handle Slide Area", 0, 0, w, h);
            var handle = UiTestKit.Image(area, "Handle", 0, 0, 10, h);
            handle.raycastTarget = false;
            slider.handleRect = handle.rectTransform;
            slider.value = 0;
            return slider;
        }

        static ScrollRect Scroll(Component parent, string name, float x, float y, float w, float h, out RectTransform content)
        {
            var viewport = UiTestKit.Image(parent, name, x, y, w, h);
            viewport.gameObject.AddComponent<RectMask2D>();
            content = UiTestKit.Rect(viewport, "Content", 0, 0, w, h * 4);
            UiTestKit.Image(content, "Row", 0, 0, w, h * 4);
            var scroll = viewport.gameObject.AddComponent<ScrollRect>();
            scroll.content = content;
            scroll.viewport = viewport.rectTransform;
            scroll.horizontal = false;
            scroll.inertia = false;
            return scroll;
        }

        // ------------------------------------------------------------------ UI events path

        [UnityTest]
        public IEnumerator UiEventsPathDrivesUguiHandlers()
        {
            yield return new EnterPlayMode();
            yield return UiEventsScenario();
            Assert.That(_scenarioDone, Is.True, "the scenario ran to its end");
            yield return new ExitPlayMode();
        }

        // In its own method: the closure of a test's lambdas is created when the method starts, and the domain
        // reload of EnterPlayMode would leave the test resuming with that closure gone.
        static IEnumerator UiEventsScenario()
        {
            _scenarioDone = false;
            Received.Clear();
            var kit = new UiTestKit();
            new GameObject("EventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
            var canvas = kit.Canvas("Hud");
            var play = NamedButton(canvas, "Play", 10, 10);
            UiTestKit.Text(play, "Label", "Play", 0, 0, 120, 40);
            var other = NamedButton(canvas, "Other", 200, 10);
            var covered = NamedButton(canvas, "Covered", 10, 100);
            var cover = UiTestKit.Image(canvas, "Cover", 0, 90, 200, 60);
            var slider = Slider(canvas, "Volume", 10, 200, 200, 20);
            var scroll = Scroll(canvas, "List", 300, 100, 200, 100, out var content);
            // Graphics take raycasts only once their canvas has been drawn.
            yield return Frames(3);

            JObject Args(string json)
            {
                var args = JObject.Parse(json);
                args["via"] = "uiEvents";
                return args;
            }

            // A tap by path presses and clicks the button.
            yield return Simulate(Args("{\"action\":\"tap\",\"target\":\"Hud/Play\"}"), (isError, text) =>
            {
                Assert.That(isError, Is.False, text);
                Assert.That(text, Does.StartWith("simulate_input via UI events (ExecuteEvents; reaches UI handlers only, not Input.* or Input System polling): 1 step, "));
                Assert.That(text, Does.Contain($"1. tap {Id(play)} at 70,30 → {Id(play)} (Button); click → {Id(play)}"));
            });
            Assert.That(Received, Is.EqualTo(new[] { "Play" }));

            // By instance id, landing on the label inside: the press bubbles up to the button.
            play.transform.Find("Label").GetComponent<Text>().raycastTarget = true;
            yield return Frames(2);
            yield return Simulate(Args($"{{\"action\":\"tap\",\"target\":{play.gameObject.GetInstanceID()}}}"), (isError, text) =>
                Assert.That(text, Does.Contain($"→ {Id(play)} (Button) via Label #").And.Contain($"click → {Id(play)}")));
            Assert.That(Received, Is.EqualTo(new[] { "Play", "Play" }));

            // A covered button: the result names what took the press, and the button's onClick does not fire.
            yield return Simulate(Args("{\"action\":\"tap\",\"target\":\"Hud/Covered\"}"), (isError, text) =>
            {
                Assert.That(isError, Is.False, "missing the button is a result, not an error");
                Assert.That(text, Does.Contain($"1. tap {Id(covered)} at 70,120 → {Id(cover)} (no pointer handler on it or above it)"));
            });
            Assert.That(Received, Has.Count.EqualTo(2), "nothing clicked");

            // get_ui agrees, through the running EventSystem's raycast.
            string ui = null;
            yield return UiTestKit.GetUiAsync(null, text => ui = text);
            Assert.That(ui, Does.Contain("Play Mode").And.Not.Contain("pointer checks are computed from geometry"));
            Assert.That(UiTestKit.Line(ui, "Covered"), Does.EndWith($"[blocked by {Id(cover)}]"));
            Assert.That(UiTestKit.Line(ui, "Play"), Does.EndWith("Button 10,10,120,40 \"Play\""));

            // Nothing there.
            var screen = UiTestKit.Screen;
            yield return Simulate(Args($"{{\"action\":\"tap\",\"x\":{screen.x - 3},\"y\":{screen.y - 3}}}"), (isError, text) =>
            {
                Assert.That(isError, Is.False);
                Assert.That(text, Does.Contain($"1. tap at {screen.x - 3},{screen.y - 3} → nothing hit"));
            });
            Assert.That(Received, Has.Count.EqualTo(2));

            // A press released over another button is not a click.
            yield return Simulate(Args("{\"action\":\"drag\",\"target\":\"Hud/Play\",\"to\":\"Hud/Other\",\"frames\":4}"), (isError, text) =>
                Assert.That(text, Does.Contain($"no click: released over {Id(other)}")));
            Assert.That(Received, Has.Count.EqualTo(2));

            // A drag moves a slider: its value follows the pointer along the 200 px track.
            Assert.That(slider.value, Is.EqualTo(0f));
            yield return Simulate(Args("{\"action\":\"drag\",\"x\":30,\"y\":210,\"toX\":160,\"toY\":210,\"frames\":8}"), (isError, text) =>
            {
                Assert.That(isError, Is.False, text);
                Assert.That(text, Does.Contain($"1. drag at 30,210 → at 160,210 → {Id(slider)} (Slider); dragged {Id(slider)}"));
                Assert.That(text, Does.Match(@": 1 step, 1\d frames, "));
            });
            Assert.That(slider.value, Is.EqualTo(0.75f).Within(0.02f));
            yield return UiTestKit.GetUiAsync(null, text => ui = text);
            Assert.That(UiTestKit.Line(ui, "Volume"), Does.Contain("value=0.75"));

            // A swipe up scrolls a list: the content follows the pointer (less the drag threshold).
            Assert.That(content.anchoredPosition.y, Is.EqualTo(0f).Within(0.01f));
            yield return Simulate(Args("{\"action\":\"drag\",\"x\":400,\"y\":190,\"toX\":400,\"toY\":110,\"frames\":8}"), (isError, text) =>
                Assert.That(text, Does.Contain($"dragged {Id(scroll)}")));
            Assert.That(content.anchoredPosition.y, Is.InRange(60f, 80f));

            // A sequence runs in the order given, inside one call.
            Received.Clear();
            yield return Simulate(Args("{\"action\":\"sequence\",\"steps\":[" +
                                       "{\"action\":\"tap\",\"target\":\"Hud/Other\"}," +
                                       "{\"action\":\"wait\",\"frames\":3}," +
                                       "{\"action\":\"tap\",\"target\":\"Hud/Play\",\"frames\":1}," +
                                       "{\"action\":\"long_press\",\"target\":\"Hud/Other\",\"durationMs\":50}]}"), (isError, text) =>
            {
                Assert.That(isError, Is.False, text);
                Assert.That(text, Does.Contain(": 4 steps, "));
                Assert.That(text, Does.Contain($"1. tap {Id(other)}").And.Contain("2. wait 3 frames").And.Contain($"3. tap {Id(play)}").And.Contain($"4. long_press {Id(other)}"));
            });
            Assert.That(Received, Is.EqualTo(new[] { "Other", "Play", "Other" }));

            // A step whose target does not exist stops the run there; the rest is listed as not run.
            Received.Clear();
            yield return Simulate(Args("{\"action\":\"sequence\",\"steps\":[" +
                                       "{\"action\":\"tap\",\"target\":\"Hud/Play\"}," +
                                       "{\"action\":\"tap\",\"target\":\"Hud/NoSuchButton\"}," +
                                       "{\"action\":\"tap\",\"target\":\"Hud/Other\"}]}"), (isError, text) =>
            {
                Assert.That(isError, Is.True);
                Assert.That(text, Does.Contain("2. tap — failed: No object 'Hud/NoSuchButton'"));
                Assert.That(text, Does.Contain("Stopped: step 2 failed: No object 'Hud/NoSuchButton'").And.Contain("; not run: step 3"));
            });
            Assert.That(Received, Is.EqualTo(new[] { "Play" }));

            // The run-in-background override is the shared, counted one: a call inside another tool's grab leaves it on,
            // and the last one out restores the project's value.
            var runInBackground = Application.runInBackground;
            ScreenshotTool.BeginGrab(resume: false);
            yield return Simulate(Args("{\"action\":\"tap\",\"target\":\"Hud/Play\"}"), (isError, text) => Assert.That(isError, Is.False, text));
            Assert.That(Application.runInBackground, Is.True, "the other tool's grab is still running");
            ScreenshotTool.EndGrab();
            Assert.That(Application.runInBackground, Is.EqualTo(runInBackground));
            yield return Simulate(Args("{\"action\":\"tap\",\"target\":\"Hud/Play\"}"), (isError, text) => Assert.That(isError, Is.False, text));
            Assert.That(Application.runInBackground, Is.EqualTo(runInBackground), "a call on its own puts it back");

            // A paused game takes no input: refused up front.
            EditorApplication.isPaused = true;
            var paused = UiTestKit.Invoke("simulate_input", Args("{\"action\":\"tap\",\"x\":1,\"y\":1}"));
            EditorApplication.isPaused = false;
            Assert.That(paused.IsFaulted && paused.Exception.InnerException is ToolException, Is.True);
            Assert.That(paused.Exception.InnerException.Message, Does.Contain("Play Mode is paused"));
            _scenarioDone = true;
        }

        [UnityTest]
        public IEnumerator ReportsWhenPlayModeEndsMidSequence()
        {
            yield return new EnterPlayMode();
            Received.Clear();
            var kit = new UiTestKit();
            new GameObject("EventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
            var canvas = kit.Canvas("Hud");
            NamedButton(canvas, "Play", 10, 10);
            yield return Frames(3);

            var task = UiTestKit.Invoke("simulate_input", JObject.Parse(
                "{\"via\":\"uiEvents\",\"action\":\"sequence\",\"steps\":[{\"action\":\"tap\",\"target\":\"Hud/Play\"},{\"action\":\"wait\",\"durationMs\":20000},{\"action\":\"tap\",\"target\":\"Hud/Play\"}]}"));
            using (MainThread.KeepAwake())
            {
                while (Received.Count == 0 && !task.IsCompleted) yield return null;
                yield return Frames(3);
                Assert.That(task.IsCompleted, Is.False, "the sequence is waiting");
                yield return new ExitPlayMode();
                var clock = Stopwatch.StartNew();
                while (!task.IsCompleted && clock.ElapsedMilliseconds < 10000) yield return null;
            }
            Assert.That(task.IsCompleted && !task.IsFaulted, Is.True, "the call ends when Play Mode does");
            var text = UiTestKit.TextOf(task.Result);
            Assert.That(task.Result.IsError, Is.True);
            Assert.That(text, Does.Match(@"Stopped: Play Mode ended after \d+ frames; cut short: step 2; not run: step 3"));
            Assert.That(text, Does.Contain("1. tap Play #"));
        }

#if KENSEI_MCP_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
        // ------------------------------------------------------------------ Input System path

        [UnityTest]
        public IEnumerator InputSystemPathReachesUiAndGameCode()
        {
            yield return new EnterPlayMode();
            yield return InputSystemScenario();
            Assert.That(_scenarioDone, Is.True, "the scenario ran to its end");
            yield return new ExitPlayMode();
        }

        static IEnumerator InputSystemScenario()
        {
            _scenarioDone = false;
            Received.Clear();
            var background = InputSystem.settings.backgroundBehavior;
            var editorBehavior = InputSystem.settings.editorInputBehaviorInPlayMode;
            var runInBackground = Application.runInBackground;
            // Stand-ins for the desk's own devices (a batch-mode Editor may have none): whatever was "current" before a
            // run must be current after it, or game code reading Pointer.current would meet null.
            var deskMouse = InputSystem.AddDevice<Mouse>("DeskMouse");
            deskMouse.MakeCurrent();
            var deskKeyboard = InputSystem.AddDevice<Keyboard>("DeskKeyboard");
            deskKeyboard.MakeCurrent();
            var touchscreenBefore = Touchscreen.current;
            var devicesBefore = InputSystem.devices.Count;

            void AssertHandedBack(string after)
            {
                Assert.That(Pointer.current, Is.SameAs(deskMouse), $"Pointer.current after {after}");
                Assert.That(Mouse.current, Is.SameAs(deskMouse), $"Mouse.current after {after}");
                Assert.That(Touchscreen.current, Is.SameAs(touchscreenBefore), $"Touchscreen.current after {after}");
                Assert.That(Keyboard.current, Is.SameAs(deskKeyboard), $"Keyboard.current after {after}");
                Assert.That(Application.runInBackground, Is.EqualTo(runInBackground), $"Application.runInBackground after {after}");
                Assert.That(InputSystem.devices.Any(d => d.name.StartsWith("KenseiMcp")), Is.False, $"virtual devices after {after}");
            }

            var kit = new UiTestKit();
            var module = new GameObject("EventSystem", typeof(EventSystem), typeof(InputSystemUIInputModule)).GetComponent<InputSystemUIInputModule>();
            if (module.actionsAsset == null) module.AssignDefaultActions();
            var canvas = kit.Canvas("Hud");
            var play = NamedButton(canvas, "Play", 10, 10);
            var slider = Slider(canvas, "Volume", 10, 200, 200, 20);

            // Game code: an action on a key, and a poll of the touchscreen.
            var jump = new InputAction("Jump", binding: "<Keyboard>/space");
            jump.performed += _ => Received.Add("jump");
            jump.Enable();
            var run = new InputAction("Run", binding: "<Keyboard>/w");
            run.performed += _ => Received.Add("run");
            run.canceled += _ => Received.Add("run released");
            run.Enable();
            var touch = new InputAction("Touch", binding: "<Touchscreen>/primaryTouch/position");
            var touches = new List<Vector2>();
            touch.performed += context => touches.Add(context.ReadValue<Vector2>());
            touch.Enable();
            yield return Frames(3);

            var screen = UiTestKit.Screen;
            try
            {
                // A tap goes through a virtual touchscreen: the UI module clicks the button, game code sees the touch.
                yield return Simulate(JObject.Parse("{\"action\":\"tap\",\"target\":\"Hud/Play\"}"), (isError, text) =>
                {
                    Assert.That(isError, Is.False, text);
                    Assert.That(text, Does.StartWith("simulate_input via Input System (virtual Touchscreen): 1 step, "));
                    Assert.That(text, Does.Contain($"1. tap {Id(play)} at 70,30 → {Id(play)} (Button)"));
                });
                Assert.That(Received, Is.EqualTo(new[] { "Play" }), "the Input System UI module clicked the button");
                Assert.That(touches, Does.Contain(new Vector2(70, screen.y - 30)), "game code read the touch, in screen space");
                Assert.That(InputSystem.devices.Count, Is.EqualTo(devicesBefore), "the virtual touchscreen is gone");
                AssertHandedBack("a touch tap");

                // A key press performs an action bound to that key.
                yield return Simulate(JObject.Parse("{\"action\":\"key\",\"key\":\"space\",\"frames\":3}"), (isError, text) =>
                {
                    Assert.That(isError, Is.False, text);
                    Assert.That(text, Does.Contain("1. key space press"));
                });
                Assert.That(Received, Is.EqualTo(new[] { "Play", "jump" }));

                // A held key stays down after the call, on a device that stays; releasing it gives everything back.
                yield return Simulate(JObject.Parse("{\"action\":\"key\",\"key\":\"w\",\"state\":\"hold\"}"), (isError, text) =>
                    Assert.That(text, Does.Contain("Held: key w (until key … state=release, the end of Play Mode or a domain reload)")));
                Assert.That(Application.runInBackground, Is.EqualTo(runInBackground), "a held key does not keep the run-in-background override");
                yield return Frames(3);
                Assert.That(Received, Is.EqualTo(new[] { "Play", "jump", "run" }));
                Assert.That(Received, Does.Not.Contain("run released"), "still down between calls");
                Assert.That(InputSystem.devices.Any(d => d.name.StartsWith("KenseiMcpKeyboard")), Is.True, "on a virtual keyboard that stays");
                Assert.That(InputSystem.settings.backgroundBehavior, Is.EqualTo(InputSettings.BackgroundBehavior.IgnoreFocus), "the game keeps getting it unfocused");

                yield return Simulate(JObject.Parse("{\"action\":\"key\",\"key\":\"w\",\"state\":\"release\"}"), (isError, text) =>
                    Assert.That(text, Does.Not.Contain("Held:")));
                Assert.That(Received, Is.EqualTo(new[] { "Play", "jump", "run", "run released" }));
                Assert.That(InputSystem.devices.Count, Is.EqualTo(devicesBefore), "virtual devices are removed");
                Assert.That(InputSystem.devices.Any(d => d.name.StartsWith("KenseiMcp")), Is.False);
                Assert.That(InputSystem.settings.backgroundBehavior, Is.EqualTo(background), "settings are put back");
                Assert.That(InputSystem.settings.editorInputBehaviorInPlayMode, Is.EqualTo(editorBehavior));
                AssertHandedBack("a key release");

                // A press cut short by a failing step is released too: nothing is left held, the devices go.
                yield return Simulate(JObject.Parse("{\"action\":\"sequence\",\"steps\":[" +
                                                    "{\"action\":\"key\",\"key\":\"w\",\"durationMs\":3000,\"atMs\":0}," +
                                                    "{\"action\":\"tap\",\"target\":\"Hud/Missing\",\"atFrame\":3}]}"), (isError, text) =>
                {
                    Assert.That(isError, Is.True);
                    Assert.That(text, Does.Contain("1. key w press (cut short: key released)").And.Not.Contain("Held:"));
                });
                yield return Frames(2);
                Assert.That(Received.Skip(4), Is.EqualTo(new[] { "run", "run released" }));
                Assert.That(InputSystem.settings.backgroundBehavior, Is.EqualTo(background));
                AssertHandedBack("a run that failed with a key down");

                // A drag as a mouse moves a slider through the UI module.
                yield return Simulate(JObject.Parse("{\"action\":\"drag\",\"x\":30,\"y\":210,\"toX\":160,\"toY\":210,\"frames\":8,\"pointer\":\"mouse\"}"), (isError, text) =>
                {
                    Assert.That(isError, Is.False, text);
                    Assert.That(text, Does.StartWith("simulate_input via Input System (virtual Mouse)"));
                    Assert.That(text, Does.Contain($"→ {Id(slider)} (Slider)"));
                });
                Assert.That(slider.value, Is.EqualTo(0.75f).Within(0.02f));
                AssertHandedBack("a mouse drag");

                // The same UI can still be driven directly.
                yield return Simulate(JObject.Parse("{\"action\":\"tap\",\"target\":\"Hud/Play\",\"via\":\"uiEvents\"}"), (isError, text) =>
                    Assert.That(text, Does.Contain($"click → {Id(play)}")));
                Assert.That(Received.Last(), Is.EqualTo("Play"));
            }
            finally
            {
                InputSystem.RemoveDevice(deskMouse);
                InputSystem.RemoveDevice(deskKeyboard);
                jump.Dispose();
                run.Dispose();
                touch.Dispose();
            }
            _scenarioDone = true;
        }
#endif
    }
}
#endif
