using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum StepKind
    {
        Tap,
        LongPress,
        Drag,
        Key,
        Wait,
    }

    internal enum KeyMode
    {
        Press,
        Hold,
        Release,
    }

    /// <summary>A moment of the run: the game frame and the unscaled game time.</summary>
    internal readonly struct InputClock
    {
        public InputClock(int frame, double time)
        {
            Frame = frame;
            Time = time;
        }

        public int Frame { get; }
        public double Time { get; }
    }

    /// <summary>A duration or an offset, in frames (repeatable) or in real seconds.</summary>
    internal readonly struct InputSpan
    {
        InputSpan(int frames, double seconds, bool isTime)
        {
            Frames = frames;
            Seconds = seconds;
            IsTime = isTime;
        }

        public int Frames { get; }
        public double Seconds { get; }
        public bool IsTime { get; }

        public static InputSpan OfFrames(int frames) => new InputSpan(frames, 0, false);
        public static InputSpan OfMs(int ms) => new InputSpan(0, ms / 1000.0, true);

        public bool Elapsed(InputClock start, InputClock now) =>
            IsTime ? now.Time - start.Time >= Seconds : now.Frame - start.Frame >= Frames;

        /// <summary>0…1 of the way through.</summary>
        public float Progress(InputClock start, InputClock now)
        {
            if (IsTime) return Seconds <= 0 ? 1 : Mathf.Clamp01((float)((now.Time - start.Time) / Seconds));
            return Frames <= 0 ? 1 : Mathf.Clamp01((now.Frame - start.Frame) / (float)Frames);
        }

        /// <summary>An upper estimate in seconds for budgeting, assuming at least <paramref name="fps"/> frames a second.</summary>
        public double Estimate(double fps) => IsTime ? Seconds : Frames / fps;

        public override string ToString() => IsTime
            ? (Seconds * 1000).ToString("0", CultureInfo.InvariantCulture) + " ms"
            : Frames + (Frames == 1 ? " frame" : " frames");
    }

    /// <summary>Where a pointer goes: an element (resolved when the step starts) or fixed top-left pixels.</summary>
    internal sealed class PointerTarget
    {
        public JToken Element;
        public Vector2 Point;

        public override string ToString() => Element != null
            ? Element.ToString()
            : string.Format(CultureInfo.InvariantCulture, "{0},{1}", UiRect.Px(Point.x), UiRect.Px(Point.y));
    }

    internal sealed class InputStep
    {
        public StepKind Kind;
        public PointerTarget From;
        public PointerTarget To;

        /// <summary>How long the pointer or key stays down (tap, long press, key press), the pointer travels (drag) or nothing happens (wait).</summary>
        public InputSpan Duration;

        /// <summary>Drag: how long the pointer rests at the end before it is released.</summary>
        public InputSpan? Hold;

        public string Key;
        public KeyMode KeyMode;

        /// <summary>Start offset from the beginning of the sequence; without it the step starts when the previous one has ended.</summary>
        public InputSpan? At;

        public bool UsesPointer => Kind == StepKind.Tap || Kind == StepKind.LongPress || Kind == StepKind.Drag;
    }

    /// <summary>Turns the tool's arguments into steps and rejects what cannot be run, before anything is injected.</summary>
    internal static class InputSteps
    {
        public const int MaxSteps = 100;
        public const int MaxFrames = 3600;
        public const int MaxMs = 30_000;

        /// <summary>What a run may take by its own numbers; the tool's time budget is above this.</summary>
        public const double MaxEstimatedSeconds = 40;

        // An unfocused Editor is throttled to about this many frames a second; frame counts are budgeted against it, so
        // that a plan that passes the check also finishes within the tool's time.
        const double BudgetFps = 10;

        static readonly string[] StepFields =
        {
            "action", "target", "x", "y", "to", "toX", "toY", "frames", "durationMs", "holdMs", "key", "state", "atFrame", "atMs",
        };

        public const string ActionNames = "tap, long_press, drag, key, wait";

        /// <summary>A step from its JSON form (a member of <c>steps</c>, or the tool's own arguments gathered into one object).</summary>
        /// <exception cref="InvalidParamsException">Unknown or missing fields, or values out of range.</exception>
        public static InputStep Parse(JObject json, string where)
        {
            foreach (var property in json.Properties())
                if (Array.IndexOf(StepFields, property.Name) < 0)
                    throw new InvalidParamsException($"{where}: unknown field '{property.Name}' (fields: {string.Join(", ", StepFields)})");

            var step = new InputStep { Kind = ParseKind(json["action"], where) };
            var frames = Int(json, "frames", where, 1, MaxFrames);
            var durationMs = Int(json, "durationMs", where, 0, MaxMs);
            var holdMs = Int(json, "holdMs", where, 0, MaxMs);
            if (frames.HasValue && durationMs.HasValue) throw new InvalidParamsException($"{where}: pass 'frames' or 'durationMs', not both");
            InputSpan? duration = frames.HasValue ? InputSpan.OfFrames(frames.Value)
                : durationMs.HasValue ? InputSpan.OfMs(durationMs.Value)
                : (InputSpan?)null;

            var atFrame = Int(json, "atFrame", where, 0, MaxFrames);
            var atMs = Int(json, "atMs", where, 0, MaxMs);
            if (atFrame.HasValue && atMs.HasValue) throw new InvalidParamsException($"{where}: pass 'atFrame' or 'atMs', not both");
            if (atFrame.HasValue) step.At = InputSpan.OfFrames(atFrame.Value);
            if (atMs.HasValue) step.At = InputSpan.OfMs(atMs.Value);

            switch (step.Kind)
            {
                case StepKind.Tap:
                    step.From = Target(json, "target", "x", "y", where);
                    step.Duration = duration ?? InputSpan.OfFrames(2);
                    Forbid(json, where, "tap", "to", "toX", "toY", "holdMs", "key", "state");
                    break;
                case StepKind.LongPress:
                    step.From = Target(json, "target", "x", "y", where);
                    step.Duration = duration ?? InputSpan.OfMs(600);
                    Forbid(json, where, "long_press", "to", "toX", "toY", "holdMs", "key", "state");
                    break;
                case StepKind.Drag:
                    step.From = Target(json, "target", "x", "y", where);
                    step.To = Target(json, "to", "toX", "toY", where);
                    step.Duration = duration ?? InputSpan.OfFrames(10);
                    if (holdMs.HasValue) step.Hold = InputSpan.OfMs(holdMs.Value);
                    Forbid(json, where, "drag", "key", "state");
                    break;
                case StepKind.Key:
                    step.Key = (json["key"]?.Type == JTokenType.String ? (string)json["key"] : null)?.Trim();
                    if (string.IsNullOrEmpty(step.Key)) throw new InvalidParamsException($"{where}: action key needs 'key' (a key name such as \"space\")");
                    step.KeyMode = ParseKeyMode(json["state"], where);
                    step.Duration = duration ?? InputSpan.OfFrames(2);
                    if (step.KeyMode != KeyMode.Press && duration.HasValue)
                        throw new InvalidParamsException($"{where}: 'frames'/'durationMs' set how long a press lasts; state {step.KeyMode.ToString().ToLowerInvariant()} takes none");
                    Forbid(json, where, "key", "target", "x", "y", "to", "toX", "toY", "holdMs");
                    break;
                default:
                    step.Duration = duration ?? throw new InvalidParamsException($"{where}: action wait needs 'frames' or 'durationMs'");
                    Forbid(json, where, "wait", "target", "x", "y", "to", "toX", "toY", "holdMs", "key", "state", "atFrame", "atMs");
                    break;
            }
            return step;
        }

        /// <summary>The steps of a sequence.</summary>
        public static List<InputStep> ParseSequence(JToken steps)
        {
            if (!(steps is JArray array) || array.Count == 0)
                throw new InvalidParamsException("action sequence needs 'steps': a non-empty array of step objects");
            if (array.Count > MaxSteps) throw new InvalidParamsException($"'steps' has {array.Count} entries; at most {MaxSteps}");
            var result = new List<InputStep>();
            for (var i = 0; i < array.Count; i++)
            {
                if (!(array[i] is JObject json)) throw new InvalidParamsException($"steps[{i}] must be an object such as {{\"action\":\"tap\",\"target\":\"Canvas/Play\"}}");
                result.Add(Parse(json, $"steps[{i}]"));
            }
            return result;
        }

        /// <exception cref="InvalidParamsException">The run cannot fit the tool's time budget.</exception>
        public static void CheckBudget(IReadOnlyList<InputStep> steps)
        {
            double end = 0;
            double longest = 0;
            foreach (var step in steps)
            {
                var length = step.Duration.Estimate(BudgetFps) + (step.Hold?.Estimate(BudgetFps) ?? 0) + 3 / BudgetFps;
                var start = step.At?.Estimate(BudgetFps) ?? end;
                end = start + length;
                longest = Math.Max(longest, end);
            }
            if (longest > MaxEstimatedSeconds)
                throw new InvalidParamsException(
                    $"the steps add up to about {longest:0} s (frames counted at {BudgetFps:0} fps); one call may take {MaxEstimatedSeconds:0} s. Split it into several calls");
        }

        static StepKind ParseKind(JToken token, string where)
        {
            var name = token?.Type == JTokenType.String ? ((string)token).Replace("_", "").Trim() : null;
            switch (name?.ToLowerInvariant())
            {
                case "tap": return StepKind.Tap;
                case "longpress": return StepKind.LongPress;
                case "drag": return StepKind.Drag;
                case "key": return StepKind.Key;
                case "wait": return StepKind.Wait;
                case "sequence": throw new InvalidParamsException($"{where}: a sequence cannot contain a sequence");
                default:
                    // "wait" exists only inside a sequence; "sequence" only as the tool's own action.
                    var allowed = where.StartsWith("steps[", StringComparison.Ordinal) ? ActionNames : "tap, long_press, drag, key, sequence";
                    throw new InvalidParamsException($"{where}: 'action' must be one of {allowed}");
            }
        }

        static KeyMode ParseKeyMode(JToken token, string where)
        {
            if (token == null || token.Type == JTokenType.Null) return KeyMode.Press;
            switch (token.Type == JTokenType.String ? ((string)token).Trim().ToLowerInvariant() : null)
            {
                case "press": return KeyMode.Press;
                case "hold": return KeyMode.Hold;
                case "release": return KeyMode.Release;
                default: throw new InvalidParamsException($"{where}: 'state' must be one of press, hold, release");
            }
        }

        static PointerTarget Target(JObject json, string element, string x, string y, string where)
        {
            var target = json[element];
            var hasTarget = target != null && target.Type != JTokenType.Null;
            var px = Number(json, x, where);
            var py = Number(json, y, where);
            if (hasTarget && (px.HasValue || py.HasValue))
                throw new InvalidParamsException($"{where}: pass '{element}' or '{x}' and '{y}', not both");
            if (hasTarget)
            {
                if (target.Type != JTokenType.String && target.Type != JTokenType.Integer)
                    throw new InvalidParamsException($"{where}: '{element}' must be an element id or path from get_ui (a string or an instance id)");
                return new PointerTarget { Element = target };
            }
            if (!px.HasValue || !py.HasValue)
                throw new InvalidParamsException($"{where}: needs '{element}' (an element from get_ui) or both '{x}' and '{y}' (Game view pixels from the top-left corner)");
            return new PointerTarget { Point = new Vector2(px.Value, py.Value) };
        }

        static void Forbid(JObject json, string where, string action, params string[] fields)
        {
            var given = fields.Where(f => json[f] != null && json[f].Type != JTokenType.Null).ToList();
            if (given.Count > 0) throw new InvalidParamsException($"{where}: action {action} does not take '{string.Join("', '", given)}'");
        }

        static int? Int(JObject json, string name, string where, int min, int max)
        {
            var token = json[name];
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type != JTokenType.Integer) throw new InvalidParamsException($"{where}: '{name}' must be an integer");
            var value = (long)token;
            if (value < min || value > max) throw new InvalidParamsException($"{where}: '{name}' must be between {min} and {max}");
            return (int)value;
        }

        static float? Number(JObject json, string name, string where)
        {
            var token = json[name];
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float) throw new InvalidParamsException($"{where}: '{name}' must be a number");
            var value = (float)token;
            if (float.IsNaN(value) || Math.Abs(value) > 100_000) throw new InvalidParamsException($"{where}: '{name}' is not a screen coordinate");
            return value;
        }
    }
}
