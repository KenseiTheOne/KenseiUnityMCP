using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum InputVia
    {
        Auto,
        InputSystem,
        UiEvents,
    }

    internal enum PointerDevice
    {
        Touch,
        Mouse,
    }

    /// <summary>
    /// simulate_input: taps, presses, drags and keys played into the running game, frame by frame, from inside the
    /// Editor. The Input System is an optional package, so its backend is compiled only when the package is there
    /// (asmdef versionDefines) and used only when the project has it switched on.
    /// </summary>
    internal static class InputSimTool
    {
        /// <summary>How long a run may take; the tool's timeout is above it, so a run that hits this still reports.</summary>
        internal const int BudgetMs = 50_000;

        /// <summary>No new game frame for this long means the game is not running (a breakpoint, a blocked main loop).</summary>
        internal const int StallMs = 5_000;

        const string StepsSchema =
            "{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{" +
            "\"action\":{\"type\":\"string\",\"enum\":[\"tap\",\"long_press\",\"drag\",\"key\",\"wait\"]}," +
            "\"target\":{\"type\":[\"string\",\"integer\"]},\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}," +
            "\"to\":{\"type\":[\"string\",\"integer\"]},\"toX\":{\"type\":\"number\"},\"toY\":{\"type\":\"number\"}," +
            "\"frames\":{\"type\":\"integer\"},\"durationMs\":{\"type\":\"integer\"},\"holdMs\":{\"type\":\"integer\"}," +
            "\"key\":{\"type\":\"string\"},\"state\":{\"type\":\"string\",\"enum\":[\"press\",\"hold\",\"release\"]}," +
            "\"atFrame\":{\"type\":\"integer\"},\"atMs\":{\"type\":\"integer\"}},\"required\":[\"action\"],\"additionalProperties\":false}}";

        const string ActionSchema = "{\"type\":\"string\",\"enum\":[\"tap\",\"long_press\",\"drag\",\"key\",\"sequence\"]}";

        static bool _running;

        [UnityTool("simulate_input",
            "Play input into the running game (Play Mode only), frame by frame from inside the game loop, so a sequence " +
            "does not depend on call round trips. Actions: tap, long_press, drag (swipes, joysticks: a pointer travelling from " +
            "one point to another, optionally resting there for holdMs), key (press, hold or release) and sequence (a " +
            "list of such steps and waits). A pointer goes to a UI element from get_ui (instance id, hierarchy path or " +
            "\"Document//path\"; the centre of its visible part, looked up when the step starts; a non-UI scene object " +
            "is taken at its renderer's centre through the main camera) or to x,y in Game view pixels from the TOP-LEFT " +
            "corner, as get_ui prints them. " +
            "Injection, via=auto: with the Input System installed and enabled, state events are queued on a virtual " +
            "Touchscreen (or Mouse) and Keyboard — this reaches everything that reads the Input System (actions, " +
            "PlayerInput, device polling, uGUI through InputSystemUIInputModule, UI Toolkit) but not the legacy Input " +
            "class (Input.GetMouseButton/GetKey/touches) and not a uGUI EventSystem that runs StandaloneInputModule. " +
            "Otherwise (or via=uiEvents) the pointer is raycast through the EventSystem and the uGUI handlers under it " +
            "are called with ExecuteEvents (pointer down/up/click, drag begin/drag/end, drop; UI Toolkit panels through " +
            "their PanelEventHandler, or by pointer events sent to the panel when there is no EventSystem) — this " +
            "reaches UI handlers only: no Input.GetMouseButton/GetKey/touches, no Input System state, no OnMouseDown; " +
            "a key reaches only submit/cancel on the selected uGUI object and UI Toolkit key events. " +
            "The result names the path used and, per step, what was under the pointer or took the events (\"nothing " +
            "hit\" is a result, not an error), the frames taken and any keys left held. Pointers are always released " +
            "by the end of the call, and so is a key press that a failed or stopped run cut short; a key held with " +
            "state=hold stays down until state=release, the end of Play Mode or a domain reload. " +
            "Limits, checked before anything is injected: at most 100 steps and a plan of about 40 s by its own numbers " +
            "(frames counted at 10 per second, the rate of an unfocused Editor) — split longer plans into several calls. " +
            "At most 10 pointers can be down at once; how many overlap depends on the frame rate, so this is found out " +
            "while the run plays: a step that would press an 11th fails, and the run stops there with every pointer released. " +
            "While it runs, the game is kept running in an unfocused Editor (Application.runInBackground, and for the " +
            "Input System its focus settings) and these are put back afterwards.",
            TimeoutMs = 60000)]
        static async Task<ToolResult> SimulateInput(
            [Description("What to do: tap, long_press, drag, key, or sequence (then give 'steps')."), JsonSchema(ActionSchema)]
            string action,
            [Description("Pointer target: a UI element from get_ui — instance id, hierarchy path, or \"Document//path\" for UI Toolkit — pressed at the centre of its visible part. For drag: where it starts."), JsonTypes("string", "integer")]
            JToken target = null,
            [Description("Pointer position instead of 'target': Game view pixels from the left edge.")]
            float? x = null,
            [Description("Pointer position instead of 'target': Game view pixels from the TOP edge (y down, as in get_ui).")]
            float? y = null,
            [Description("drag: the element where it ends (same addressing as 'target')."), JsonTypes("string", "integer")]
            JToken to = null,
            [Description("drag: end position instead of 'to', pixels from the left edge.")]
            float? toX = null,
            [Description("drag: end position instead of 'to', pixels from the top edge.")]
            float? toY = null,
            [Description("Length in game frames (1-3600), instead of durationMs: how long a tap (default 2), long_press or key press stays down; for drag, how many frames the pointer travels (default 10).")]
            int? frames = null,
            [Description("Length in milliseconds of real time (0-30000), instead of frames: long_press defaults to 600.")]
            int? durationMs = null,
            [Description("drag: keep the pointer down at the end point for this many milliseconds before releasing (holding a joystick).")]
            int? holdMs = null,
            [Description("key: the key, by Input System or KeyCode name, case-insensitive: space, enter, escape, tab, a, 1, f5, leftArrow, leftShift…")]
            string key = null,
            [Description("key: press (down, then up after 'frames'/'durationMs'; default), hold (down and stays down after the call) or release.")]
            string state = null,
            [Description("sequence: the steps, each an object with 'action' (tap, long_press, drag, key, wait) and that action's own fields as above " +
                         "(target or x,y; to or toX,toY; frames or durationMs; holdMs; key, state). A step starts on the frame after the previous one " +
                         "ended; with 'atFrame' or 'atMs' (offset from the start of the sequence) it starts then, whatever else is going on — that is " +
                         "how two fingers overlap. wait needs frames or durationMs. Example: " +
                         "[{\"action\":\"drag\",\"x\":200,\"y\":1500,\"toX\":320,\"toY\":1400,\"holdMs\":1500},{\"action\":\"tap\",\"target\":\"Hud/Fire\",\"atMs\":500},{\"action\":\"wait\",\"frames\":30},{\"action\":\"key\",\"key\":\"escape\"}]"),
             JsonSchema(StepsSchema)]
            JToken steps = null,
            [Description("The device a pointer is played as on the Input System path: touch (default; steps may overlap as several fingers) or mouse (left button).")]
            PointerDevice pointer = PointerDevice.Touch,
            [Description("Injection path: auto (Input System when installed and enabled, else UI events), inputSystem, or uiEvents (ExecuteEvents on UI handlers only).")]
            InputVia via = InputVia.Auto)
        {
            var plan = Plan(action, target, x, y, to, toX, toY, frames, durationMs, holdMs, key, state, steps);
            if (!EditorApplication.isPlaying)
                throw new ToolException("simulate_input works in Play Mode only: enter it with set_play_mode play");
            if (EditorApplication.isPaused)
                throw new ToolException("Play Mode is paused, so no frame would take the input: set_play_mode resume first");
            if (_running) throw new ToolBusyException("another simulate_input call is still running");

            var backend = InputSession.Acquire(via, pointer);
            var runner = new InputRunner(plan, backend, UiTool.TapPoint);
            var driver = new Driver(runner);
            _running = true;
            // An unfocused Editor does not run game frames unless the player may run in the background. The override is
            // the one every frame-driving tool shares: counted, and undone after a domain reload.
            ScreenshotTool.BeginGrab(resume: false);
            try
            {
                using (MainThread.KeepAwake())
                {
                    driver.Start();
                    if (!await MainThread.WaitUntil(driver.Step, BudgetMs)) driver.OutOfTime();
                    if (driver.Ending != Ending.Finished)
                    {
                        runner.Abort();
                        // The releases just sent need a frame to reach the game before the virtual devices are removed.
                        var frame = Time.frameCount;
                        if (EditorApplication.isPlaying && !EditorApplication.isPaused)
                            await MainThread.WaitUntil(() => !EditorApplication.isPlaying || Time.frameCount > frame, 1000);
                    }
                }
            }
            finally
            {
                _running = false;
                driver.OutOfTime(); // no effect on a run that has ended; stops the ticks of one cut by an exception
                ScreenshotTool.EndGrab();
                // Again, for a run ended by an exception: aborting twice releases once.
                runner.Abort();
                InputSession.ReleaseIfIdle();
            }
            return Report(runner, driver, backend);
        }

        /// <summary>The steps the arguments describe.</summary>
        /// <exception cref="InvalidParamsException">Before anything is injected.</exception>
        internal static List<InputStep> Plan(string action, JToken target, float? x, float? y, JToken to, float? toX, float? toY,
            int? frames, int? durationMs, int? holdMs, string key, string state, JToken steps)
        {
            var name = (action ?? "").Replace("_", "").Trim().ToLowerInvariant();
            List<InputStep> plan;
            if (name == "sequence")
            {
                var extras = new (string name, bool given)[]
                {
                    ("target", target != null), ("x", x.HasValue), ("y", y.HasValue), ("to", to != null), ("toX", toX.HasValue), ("toY", toY.HasValue),
                    ("frames", frames.HasValue), ("durationMs", durationMs.HasValue), ("holdMs", holdMs.HasValue), ("key", key != null), ("state", state != null),
                }.Where(e => e.given).Select(e => e.name).ToList();
                if (extras.Count > 0)
                    throw new InvalidParamsException($"action sequence takes only 'steps' (plus pointer, via); '{string.Join("', '", extras)}' belong inside a step");
                plan = InputSteps.ParseSequence(steps);
            }
            else
            {
                if (steps != null) throw new InvalidParamsException("'steps' is for action sequence");
                if (name == "wait") throw new InvalidParamsException("'action' must be one of tap, long_press, drag, key, sequence (wait is a step of a sequence)");
                var json = new JObject { ["action"] = action };
                void Set(string field, JToken value)
                {
                    if (value != null && value.Type != JTokenType.Null) json[field] = value;
                }
                Set("target", target);
                Set("x", x.HasValue ? new JValue(x.Value) : null);
                Set("y", y.HasValue ? new JValue(y.Value) : null);
                Set("to", to);
                Set("toX", toX.HasValue ? new JValue(toX.Value) : null);
                Set("toY", toY.HasValue ? new JValue(toY.Value) : null);
                Set("frames", frames.HasValue ? new JValue(frames.Value) : null);
                Set("durationMs", durationMs.HasValue ? new JValue(durationMs.Value) : null);
                Set("holdMs", holdMs.HasValue ? new JValue(holdMs.Value) : null);
                Set("key", key != null ? new JValue(key) : null);
                Set("state", state != null ? new JValue(state) : null);
                var step = InputSteps.Parse(json, "simulate_input");
                plan = new List<InputStep> { step };
            }
            InputSteps.CheckBudget(plan);
            return plan;
        }

        internal enum Ending
        {
            Running,
            Finished,
            StepFailed,
            PlayModeEnded,
            Paused,
            Stalled,
            OutOfTime,
        }

        /// <summary>
        /// Plays the runner from inside the game loop, one tick per frame, and watches over it from the Editor's update.
        /// The ticks have to come from inside a frame: that is where Screen is the game's (see <see cref="GameFrame"/>),
        /// so the EventSystem's raycasts land where the game would put them, and the handlers a step calls run as they
        /// do for real input. The watch is what still runs when the game does not: paused, stopped, or stuck.
        /// </summary>
        internal sealed class Driver
        {
            readonly InputRunner _runner;
            readonly Stopwatch _sinceFrame = Stopwatch.StartNew();
            readonly CancellationTokenSource _cancel = new CancellationTokenSource();

            public Driver(InputRunner runner) => _runner = runner;

            public Ending Ending { get; private set; }
            public string Error { get; private set; }

            public void OutOfTime() => End(Ending.OutOfTime);

            /// <summary>Starts ticking with the game's frames; returns at once.</summary>
            public void Start() => _ = Play();

            async Task Play()
            {
                try
                {
                    while (Ending == Ending.Running)
                    {
                        await Awaitable.NextFrameAsync(_cancel.Token);
                        if (Ending != Ending.Running) break;
                        _sinceFrame.Restart();
                        if (_runner.Tick(new InputClock(Time.frameCount, Time.unscaledTimeAsDouble)))
                            End(_runner.Failure.HasValue ? Ending.StepFailed : Ending.Finished);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Stopped by the watch.
                }
                catch (Exception e)
                {
                    UnityEngine.Debug.LogException(e);
                    Error = $"{e.GetType().Name}: {e.Message}";
                    End(Ending.StepFailed);
                }
            }

            /// <summary>The wait condition, from the Editor's update: true when the run is over, one way or another. Never throws.</summary>
            public bool Step()
            {
                if (Ending != Ending.Running) return true;
                if (!EditorApplication.isPlaying) return End(Ending.PlayModeEnded);
                if (EditorApplication.isPaused) return End(Ending.Paused);
                return _sinceFrame.ElapsedMilliseconds > StallMs && End(Ending.Stalled);
            }

            bool End(Ending ending)
            {
                if (Ending == Ending.Running) Ending = ending;
                // No more ticks, whatever frame the game is in.
                if (!_cancel.IsCancellationRequested) _cancel.Cancel();
                return true;
            }
        }

        static ToolResult Report(InputRunner runner, Driver driver, IInputBackend backend)
        {
            var sb = new StringBuilder();
            sb.Append($"simulate_input via {backend.Name}: ");
            sb.Append(runner.StepCount == 1 ? "1 step" : $"{runner.StepCount} steps");
            sb.AppendLine($", {runner.Frames} frames, {runner.Seconds.ToString("0.00", CultureInfo.InvariantCulture)} s");
            foreach (var line in runner.Lines) sb.AppendLine(line);

            var ok = driver.Ending == Ending.Finished;
            if (!ok)
            {
                var unfinished = runner.Unfinished.ToList();
                var notRun = runner.NotRun.ToList();
                sb.Append("Stopped: ").Append(Reason(driver, runner));
                if (unfinished.Count > 0) sb.Append($"; cut short: step {string.Join(", ", unfinished)}");
                if (notRun.Count > 0) sb.Append($"; not run: step {string.Join(", ", notRun)}");
                sb.AppendLine(". Pointers that were down and keys of unfinished presses have been released.");
            }
            if (backend.HeldKeys.Count > 0)
                sb.AppendLine($"Held: key {string.Join(", key ", backend.HeldKeys)} (until key … state=release, the end of Play Mode or a domain reload)");
            foreach (var note in backend.Notes) sb.AppendLine(note);
            var text = sb.ToString().TrimEnd();
            return ok ? ToolResult.Text(text) : ToolResult.Error(text);
        }

        static string Reason(Driver driver, InputRunner runner)
        {
            switch (driver.Ending)
            {
                case Ending.PlayModeEnded: return $"Play Mode ended after {runner.Frames} frames";
                case Ending.Paused: return $"Play Mode was paused after {runner.Frames} frames (set_play_mode resume, then run the rest)";
                case Ending.Stalled: return $"the game produced no frame for {StallMs / 1000} s (a breakpoint, or the main loop is blocked)";
                case Ending.OutOfTime: return $"the run did not finish within {BudgetMs / 1000} s";
                default: return driver.Error ?? (runner.Failure.HasValue ? $"step {runner.Failure.Value.step} failed: {runner.Failure.Value.message}" : "the run failed");
            }
        }
    }

    /// <summary>
    /// The live backend. It outlives a call only while keys are held; virtual devices and overridden settings are
    /// given back when nothing is held, when Play Mode ends and before a domain reload.
    /// </summary>
    internal static class InputSession
    {
        static IInputBackend _backend;

        [InitializeOnLoadMethod]
        static void Initialize()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.ExitingPlayMode) Release();
            };
            AssemblyReloadEvents.beforeAssemblyReload += Release;
#if KENSEI_MCP_INPUT_SYSTEM
            InputSystemBackend.RestoreAfterReload();
#endif
        }

        /// <exception cref="ToolException">The requested path is not available, or keys are held on another one.</exception>
        public static IInputBackend Acquire(InputVia via, PointerDevice pointer)
        {
            if (_backend != null)
            {
                if (Matches(_backend, via, pointer)) return _backend;
                if (_backend.HeldKeys.Count > 0)
                    throw new ToolException($"keys are still held via {_backend.Name} ({string.Join(", ", _backend.HeldKeys)}): release them before switching 'via' or 'pointer'");
                Release();
            }
            return _backend = Create(via, pointer);
        }

        static bool Matches(IInputBackend backend, InputVia via, PointerDevice pointer)
        {
#if KENSEI_MCP_INPUT_SYSTEM
            if (backend is InputSystemBackend inputSystem)
                return via != InputVia.UiEvents && inputSystem.UsesMouse == (pointer == PointerDevice.Mouse);
            return via == InputVia.UiEvents || (via == InputVia.Auto && !InputSystemBackend.Active);
#else
            return via != InputVia.InputSystem;
#endif
        }

        static IInputBackend Create(InputVia via, PointerDevice pointer)
        {
#if KENSEI_MCP_INPUT_SYSTEM
            if (via == InputVia.InputSystem && !InputSystemBackend.Active)
                throw new ToolException("via=inputSystem: the Input System package is installed but not enabled " +
                                        "(Player Settings → Active Input Handling is Input Manager (Old)). Use via=uiEvents, or enable it");
            if (via != InputVia.UiEvents && InputSystemBackend.Active) return new InputSystemBackend(pointer == PointerDevice.Mouse);
#else
            if (via == InputVia.InputSystem)
                throw new ToolException("via=inputSystem: the Input System package (com.unity.inputsystem) is not installed in this project. Use via=uiEvents");
#endif
            return new UiEventsBackend();
        }

        public static void ReleaseIfIdle()
        {
            if (_backend != null && _backend.HeldKeys.Count == 0) Release();
        }

        public static void Release()
        {
            var backend = _backend;
            _backend = null;
            if (backend == null) return;
            try
            {
                backend.ReleasePointers();
                (backend as IDisposable)?.Dispose();
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogException(e);
            }
        }
    }
}
