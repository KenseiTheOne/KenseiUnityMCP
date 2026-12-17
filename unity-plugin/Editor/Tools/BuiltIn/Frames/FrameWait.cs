using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>C# given to the frame tools, compiled like a run_csharp snippet and called once per frame.</summary>
    internal static class FrameSnippets
    {
        const int MaxStackLines = 8;

        /// <param name="label">The argument's name, for error messages.</param>
        /// <exception cref="InvalidParamsException">The code awaits.</exception>
        /// <exception cref="ToolException">The code does not compile.</exception>
        public static async Task<Func<object>> Compile(string label, string code, Func<int> remainingMs)
        {
            if (string.IsNullOrWhiteSpace(code)) throw new InvalidParamsException($"{label} must not be empty");
            if (CSharpSource.Build(code).IsAsync)
                throw new InvalidParamsException($"{label} must not use await: it runs inside one frame");
            var (run, _, errors) = await CSharpRunner.GetOrCompile(code, remainingMs);
            if (run == null) throw new ToolException($"{label}: {errors}");
            // A delegate: the code runs every frame, and reflection would cost an allocation each time.
            return (Func<object>)Delegate.CreateDelegate(typeof(Func<object>), run);
        }

        /// <summary>
        /// Milliseconds left of a call's budget, counted from the moment the call was queued: the bridge's timer runs
        /// from then, so time spent waiting for a busy main thread is gone as well.
        /// </summary>
        public static Func<int> Budget(ToolCall call, int budgetMs)
        {
            var started = call.StartedAtUtc;
            return () => budgetMs - (int)Math.Max(0, Math.Min(int.MaxValue / 2, (DateTime.UtcNow - started).TotalMilliseconds));
        }

        /// <summary>The exception of a snippet with the snippet's own stack frames, without the frame tools under them.</summary>
        public static string DescribeException(Exception e)
        {
            var lines = ResultFormatter.DescribeException(e, MaxStackLines).Split('\n');
            return string.Join("\n", lines.Where(l => !l.StartsWith("at Kensei.UnityMcp.Tools.BuiltIn.", StringComparison.Ordinal)));
        }

        public static string Seconds(double seconds) => seconds.ToString("0.000", CultureInfo.InvariantCulture);
    }

    internal enum FrameWaitStatus
    {
        Waiting,
        Met,
        Failed,
    }

    /// <summary>
    /// One wait, fed by <see cref="FrameHook"/>: counts frames and game time, samples the watches, and checks its
    /// goal (a compiled condition, a number of frames or a time span) in every frame until it is met or throws.
    /// In Play Mode time is scaled game time (Time.time); in Edit Mode, where game time stands still, real time.
    /// </summary>
    internal sealed class FrameWait
    {
        readonly Func<object> _condition;
        readonly int _frames;
        readonly double _seconds;
        readonly FrameWatch[] _watches;
        bool _clockPlaying;
        double _clock;

        public FrameWait(Func<object> condition, int? frames, double? seconds, FrameWatch[] watches = null)
        {
            _condition = condition;
            _frames = frames ?? -1;
            _seconds = seconds ?? -1;
            _watches = watches ?? Array.Empty<FrameWatch>();
            _clockPlaying = EditorApplication.isPlaying;
            _clock = Now(_clockPlaying);
            StartTime = _clock;
        }

        /// <summary>
        /// The clock when the wait began: in Play Mode Time.time of the last frame before it (a paused game's frame), so
        /// that <see cref="Elapsed"/> is what the counted frames added to Time.time, one Time.deltaTime each.
        /// </summary>
        public double StartTime { get; }

        public FrameWaitStatus Status { get; private set; }

        /// <summary>Frames seen so far; the frame the wait ended in is the last one counted.</summary>
        public int Frames { get; private set; }

        /// <summary>Time passed since the wait began, in seconds.</summary>
        public double Elapsed { get; private set; }

        /// <summary>Why the wait failed: the exception of the condition, or what it returned instead of a bool.</summary>
        public string Error { get; private set; }

        /// <summary>Time.frameCount of the frame the wait ended in.</summary>
        public int EndFrameCount { get; private set; }

        /// <summary>Called inside the frame in which the goal is met.</summary>
        public Action OnMet;

        public void OnFrame()
        {
            if (Status != FrameWaitStatus.Waiting) return;
            Frames++;
            // Entering or leaving Play Mode switches the clock: such a frame adds no time.
            var playing = EditorApplication.isPlaying;
            var now = Now(playing);
            if (playing == _clockPlaying) Elapsed += Math.Max(0, now - _clock);
            _clockPlaying = playing;
            _clock = now;

            foreach (var watch in _watches) watch.Sample(Frames, Elapsed);

            bool met;
            try
            {
                met = IsMet();
            }
            catch (Exception e)
            {
                Fail(FrameSnippets.DescribeException(e));
                return;
            }
            if (!met) return;
            Status = FrameWaitStatus.Met;
            EndFrameCount = Time.frameCount;
            try
            {
                OnMet?.Invoke();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        bool IsMet()
        {
            if (_condition == null) return _frames >= 0 ? Frames >= _frames : Elapsed >= _seconds;
            var value = _condition();
            if (value is bool met) return met;
            Fail($"The condition must be a bool expression, but it returned {FrameWatch.Describe(value)}" +
                 (value == null ? "" : $" ({value.GetType().Name})"));
            return false;
        }

        void Fail(string error)
        {
            Status = FrameWaitStatus.Failed;
            Error = error;
            EndFrameCount = Time.frameCount;
        }

        static double Now(bool playing) => playing ? Time.timeAsDouble : EditorApplication.timeSinceStartup;
    }

    /// <summary>
    /// A watched expression: evaluated in every frame of a wait, it keeps the frames in which its value (as text)
    /// changed. Only the first <see cref="MaxChanges"/> changes are kept, plus the last one and the total, so a value
    /// that changes every frame costs a few lines, not one per frame.
    /// </summary>
    internal sealed class FrameWatch
    {
        public const int MaxChanges = 12;
        const int MaxValueChars = 80;

        readonly string _expression;
        readonly Func<object> _evaluate;
        readonly List<Change> _changes = new List<Change>();
        Change _lastChange;
        string _initial, _current;
        int _changeCount;
        double _min = double.PositiveInfinity, _max = double.NegativeInfinity;

        public FrameWatch(string expression, Func<object> evaluate)
        {
            _expression = expression;
            _evaluate = evaluate;
        }

        struct Change
        {
            public int Frame;
            public double Time;
            public string From, To;
        }

        public void Sample(int frame, double time)
        {
            string text;
            try
            {
                var value = _evaluate();
                text = Describe(value);
                if (IsNumber(value))
                {
                    var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    _min = Math.Min(_min, number);
                    _max = Math.Max(_max, number);
                }
            }
            catch (Exception e)
            {
                // A value like any other: an expression may throw until its object exists (and say when it appeared).
                e = ResultFormatter.Unwrap(e);
                text = Shorten($"<{e.GetType().Name}: {e.Message}>");
            }

            if (_current == null)
            {
                _initial = text;
            }
            else if (text != _current)
            {
                var change = new Change { Frame = frame, Time = time, From = _current, To = text };
                _changeCount++;
                if (_changes.Count < MaxChanges) _changes.Add(change);
                else _lastChange = change;
            }
            _current = text;
        }

        public void AppendTo(StringBuilder sb)
        {
            sb.Append("\nWatch ").Append(Shorten(_expression.Trim().Replace('\n', ' '))).Append(": ");
            if (_initial == null)
            {
                sb.Append("no frame ran");
                return;
            }
            sb.Append(_initial);
            if (_changeCount == 0)
            {
                sb.Append(" (never changed)");
                return;
            }
            foreach (var change in _changes) AppendChange(sb, change);
            var omitted = _changeCount - _changes.Count;
            if (omitted > 0)
            {
                sb.Append($"\n  … {omitted} more change{(omitted == 1 ? "" : "s")}; the last:");
                AppendChange(sb, _lastChange);
            }
            if (_min < _max)
                sb.Append($"\n  range {_min.ToString("R", CultureInfo.InvariantCulture)} … {_max.ToString("R", CultureInfo.InvariantCulture)}");
        }

        static void AppendChange(StringBuilder sb, Change change) =>
            sb.Append($"\n  frame {change.Frame}, {FrameSnippets.Seconds(change.Time)} s: {change.From} → {change.To}");

        /// <summary>A value on one short line: strings quoted, everything else as compact JSON.</summary>
        public static string Describe(object value)
        {
            if (value == null) return "null";
            return Shorten(ResultFormatter.ToJson(value).ToString(Formatting.None));
        }

        static string Shorten(string text) =>
            text.Length <= MaxValueChars ? text : text.Substring(0, MaxValueChars - 1) + "…";

        static bool IsNumber(object value) =>
            value != null && value.GetType().IsPrimitive && !(value is bool) && !(value is char) && !(value is IntPtr) && !(value is UIntPtr);
    }
}
