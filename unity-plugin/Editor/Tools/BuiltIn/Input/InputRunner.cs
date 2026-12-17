using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// One way of getting input into the running game. Positions are Game view pixels from the top-left corner, as
    /// everywhere in the UI tools; a backend converts them to what it feeds.
    /// </summary>
    internal interface IInputBackend
    {
        /// <summary>How the input is injected, for the first line of the result.</summary>
        string Name { get; }

        /// <summary>What this path cannot reach in the current scene, said once per result.</summary>
        IReadOnlyList<string> Notes { get; }

        /// <summary>Presses a pointer. Returns what took it (or is under it), or null when nothing was hit.</summary>
        string PointerDown(int pointer, Vector2 position);

        void PointerMove(int pointer, Vector2 position);

        /// <summary>Releases a pointer. Returns what that did (a click, the end of a drag), or null when unknown.</summary>
        string PointerUp(int pointer, Vector2 position);

        /// <summary>Presses a key and keeps it down. Returns what received it, or null.</summary>
        /// <exception cref="InvalidParamsException">Unknown key name.</exception>
        string KeyDown(string key);

        string KeyUp(string key);

        /// <summary>Keys that are down right now, by the names they were pressed with.</summary>
        IReadOnlyCollection<string> HeldKeys { get; }

        /// <summary>Lifts every pointer that is still down (a run that stops early must not leave a finger on the screen).</summary>
        void ReleasePointers();
    }

    /// <summary>
    /// Plays steps frame by frame: <see cref="Tick"/> is called once per game frame and performs whatever is due. A step
    /// with a start offset runs on its own track (so a drag can overlap a tap, as two fingers); any other step starts
    /// on the frame after the previous one ended. A pointer step takes the lowest free pointer id (1…10, the range
    /// every backend understands as a finger) for as long as it lasts.
    /// </summary>
    internal sealed class InputRunner
    {
        /// <summary>How many pointers can be down at once: touch ids 1…10.</summary>
        public const int MaxPointers = 10;

        readonly List<Run> _runs = new List<Run>();
        readonly IInputBackend _backend;
        readonly Func<JToken, string, (Vector2 point, string label)> _resolve;
        InputClock _start;
        InputClock _now;
        bool _started;

        sealed class Run
        {
            public InputStep Step;
            public int Pointer;
            public IEnumerator<InputSpan> Routine;
            public InputSpan Pending;
            public InputClock Since;
            public bool Started;
            public bool Done;
            public bool PointerDown;

            /// <summary>The key a press-mode step has down until its own release.</summary>
            public string PressedKey;

            public int EndFrame;
            public string Line;
        }

        /// <param name="resolve">Turns an element id into its tap point (top-left pixels) and a label, when the step starts.</param>
        public InputRunner(IReadOnlyList<InputStep> steps, IInputBackend backend, Func<JToken, string, (Vector2 point, string label)> resolve)
        {
            _backend = backend;
            _resolve = resolve;
            foreach (var step in steps) _runs.Add(new Run { Step = step });
        }

        public int StepCount => _runs.Count;
        public int Frames => _started ? _now.Frame - _start.Frame : 0;
        public double Seconds => _started ? _now.Time - _start.Time : 0;

        /// <summary>The step that failed (1-based) and why; the run stops there.</summary>
        public (int step, string message)? Failure { get; private set; }

        /// <summary>Steps that never started (1-based), when the run stopped early.</summary>
        public IEnumerable<int> NotRun => _runs.Select((run, i) => (run, i)).Where(x => !x.run.Started).Select(x => x.i + 1);

        /// <summary>Steps that had started but not ended (1-based).</summary>
        public IEnumerable<int> Unfinished => _runs.Select((run, i) => (run, i)).Where(x => x.run.Started && !x.run.Done).Select(x => x.i + 1);

        /// <summary>One line per step that started: what it did and what it hit.</summary>
        public IEnumerable<string> Lines => _runs.Where(r => r.Started).Select(r => $"{_runs.IndexOf(r) + 1}. {r.Line}");

        /// <summary>Performs what is due at <paramref name="now"/>. Returns true once every step has ended and one more frame has passed.</summary>
        public bool Tick(InputClock now)
        {
            if (Failure != null) return true;
            _now = now;
            if (!_started)
            {
                _start = now;
                _started = true;
            }

            for (var i = 0; i < _runs.Count; i++)
            {
                var run = _runs[i];
                if (run.Done) continue;
                var justStarted = false;
                if (!run.Started)
                {
                    if (!IsDue(i, now)) continue;
                    run.Started = justStarted = true;
                    run.Routine = Play(run);
                }
                else if (!run.Pending.Elapsed(run.Since, now))
                {
                    continue;
                }
                // At most one move per step per frame: every wait a step asks for costs a frame at the least.
                if (!justStarted && run.Since.Frame == now.Frame) continue;
                if (!Advance(run, i)) return true;
            }

            // One frame after the last step: the final release has been consumed by the game.
            return _runs.All(r => r.Done && now.Frame > r.EndFrame);
        }

        bool IsDue(int index, InputClock now)
        {
            var step = _runs[index].Step;
            if (step.At.HasValue) return step.At.Value.Elapsed(_start, now);
            if (index == 0) return true;
            var previous = _runs[index - 1];
            return previous.Done && now.Frame > previous.EndFrame;
        }

        bool Advance(Run run, int index)
        {
            try
            {
                if (run.Routine.MoveNext())
                {
                    run.Pending = run.Routine.Current;
                    run.Since = _now;
                }
                else
                {
                    run.Done = true;
                    run.EndFrame = _now.Frame;
                }
                return true;
            }
            catch (Exception e) when (e is ToolException || e is InvalidParamsException || e is InvalidOperationException)
            {
                run.Done = true;
                run.EndFrame = _now.Frame;
                run.Line = (run.Line == null ? Describe(run.Step) : run.Line) + " — failed: " + e.Message;
                Failure = (index + 1, e.Message);
                Abort();
                return false;
            }
        }

        /// <summary>
        /// Stops where it is: lifts the pointers that are down and releases the keys of press steps cut between their
        /// down and up. Keys held with state=hold stay: they were asked to.
        /// </summary>
        public void Abort()
        {
            if (_runs.Any(r => r.PointerDown)) _backend.ReleasePointers();
            foreach (var run in _runs)
            {
                run.PointerDown = false;
                if (run.PressedKey == null) continue;
                var key = run.PressedKey;
                run.PressedKey = null;
                try { _backend.KeyUp(key); }
                catch (Exception e) when (e is ToolException || e is InvalidParamsException || e is InvalidOperationException) { }
                if (!run.Done) run.Line += " (cut short: key released)";
            }
        }

        /// <summary>The lowest pointer id no other step is using. An id is kept for a frame after its release, so a new touch never begins on the frame the old one ends.</summary>
        int FreePointer()
        {
            for (var id = 1; id <= MaxPointers; id++)
            {
                var taken = false;
                foreach (var run in _runs)
                    taken |= run.Pointer == id && run.Started && (!run.Done || run.EndFrame >= _now.Frame);
                if (!taken) return id;
            }
            throw new InvalidOperationException($"more than {MaxPointers} pointers would be down at once");
        }

        IEnumerator<InputSpan> Play(Run run)
        {
            var step = run.Step;
            switch (step.Kind)
            {
                case StepKind.Tap:
                case StepKind.LongPress:
                {
                    var (point, label) = Resolve(step.From, "target");
                    run.Line = $"{(step.Kind == StepKind.Tap ? "tap" : "long_press")} {label}";
                    Press(run, point);
                    yield return step.Duration;
                    Release(run, point);
                    break;
                }
                case StepKind.Drag:
                {
                    var (from, fromLabel) = Resolve(step.From, "target");
                    var (to, toLabel) = Resolve(step.To, "to");
                    run.Line = $"drag {fromLabel} → {toLabel}";
                    Press(run, from);
                    var pressed = _now;
                    while (true)
                    {
                        yield return InputSpan.OfFrames(1);
                        var progress = step.Duration.Progress(pressed, _now);
                        _backend.PointerMove(run.Pointer, Vector2.Lerp(from, to, progress));
                        if (progress >= 1) break;
                    }
                    if (step.Hold.HasValue) yield return step.Hold.Value;
                    // The end position is seen for a frame before the release.
                    yield return InputSpan.OfFrames(1);
                    Release(run, to);
                    break;
                }
                case StepKind.Key:
                {
                    run.Line = $"key {step.Key} {step.KeyMode.ToString().ToLowerInvariant()}";
                    if (step.KeyMode != KeyMode.Release) Note(run, _backend.KeyDown(step.Key));
                    if (step.KeyMode == KeyMode.Press)
                    {
                        run.PressedKey = step.Key;
                        yield return step.Duration;
                        run.PressedKey = null;
                    }
                    if (step.KeyMode != KeyMode.Hold) Note(run, _backend.KeyUp(step.Key));
                    break;
                }
                default:
                    run.Line = $"wait {step.Duration}";
                    yield return step.Duration;
                    break;
            }
        }

        void Press(Run run, Vector2 point)
        {
            run.Pointer = FreePointer();
            var hit = _backend.PointerDown(run.Pointer, point);
            run.PointerDown = true;
            run.Line += " → " + (hit ?? "nothing hit");
        }

        void Release(Run run, Vector2 point)
        {
            var outcome = _backend.PointerUp(run.Pointer, point);
            run.PointerDown = false;
            Note(run, outcome);
        }

        static void Note(Run run, string note)
        {
            if (!string.IsNullOrEmpty(note)) run.Line += "; " + note;
        }

        (Vector2 point, string label) Resolve(PointerTarget target, string what)
        {
            if (target.Element == null) return (target.Point, "at " + Point(target.Point));
            var (point, label) = _resolve(target.Element, what);
            return (point, $"{label} at {Point(point)}");
        }

        static string Describe(InputStep step) => step.Kind == StepKind.LongPress ? "long_press" : step.Kind.ToString().ToLowerInvariant();

        static string Point(Vector2 point) => string.Format(CultureInfo.InvariantCulture, "{0},{1}", UiRect.Px(point.x), UiRect.Px(point.y));
    }
}
