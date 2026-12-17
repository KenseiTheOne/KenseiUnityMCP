using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Unity.Profiling;
using Unity.Profiling.LowLevel;
using UnityEditor;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum StatUnit
    {
        Count,
        Bytes,
        /// <summary>Recorded in nanoseconds, reported in milliseconds.</summary>
        Time,
    }

    [Flags]
    internal enum StatFlags
    {
        None = 0,
        /// <summary>A breakdown row: when it is 0 in every frame it is folded into one line instead of a table row.</summary>
        Detail = 1,
        /// <summary>A FrameTimingManager counter: it reports a frame <see cref="RenderStatsSession.FrameTimingLag"/> frames late.</summary>
        Lagging = 2,
        /// <summary>The first available metric with this flag picks the worst frame.</summary>
        RanksFrames = 4,
        /// <summary>Shown for the worst frame.</summary>
        WorstFrameContext = 8,
        /// <summary>The counter reads 0 when nothing feeds it (no GPU timing, Profiler not recording): 0 is "no data", not a value.</summary>
        ZeroIsNoData = 16,
        FrameTiming = Lagging | ZeroIsNoData,
    }

    /// <summary>One row of the report: a profiler counter or marker, under the first of its names this Unity version has.</summary>
    internal sealed class StatMetric
    {
        public StatMetric(string label, StatUnit unit, ProfilerCategory category, StatFlags flags, params string[] statNames)
        {
            Label = label;
            Unit = unit;
            Category = category;
            Flags = flags;
            StatNames = statNames;
        }

        public string Label { get; }
        public StatUnit Unit { get; }
        public ProfilerCategory Category { get; }
        public StatFlags Flags { get; }
        public string[] StatNames { get; }

        public bool Has(StatFlags flag) => (Flags & flag) != 0;

        static readonly ProfilerCategory PlayerLoop = new ProfilerCategory("PlayerLoop");

        /// <summary>Stat names as of Unity 6000.3 (older names follow as fallbacks); a missing one is reported, not fatal.</summary>
        public static readonly IReadOnlyList<StatMetric> Defaults = new[]
        {
            new StatMetric("draw calls", StatUnit.Count, ProfilerCategory.Render, StatFlags.WorstFrameContext, "Draw Calls Count"),
            new StatMetric("batches", StatUnit.Count, ProfilerCategory.Render, StatFlags.WorstFrameContext, "Batches Count", "Total Batches Count"),
            new StatMetric("setpass calls", StatUnit.Count, ProfilerCategory.Render, StatFlags.WorstFrameContext, "SetPass Calls Count"),
            new StatMetric("triangles", StatUnit.Count, ProfilerCategory.Render, StatFlags.WorstFrameContext, "Triangles Count"),
            new StatMetric("vertices", StatUnit.Count, ProfilerCategory.Render, StatFlags.None, "Vertices Count"),
            new StatMetric("dynamic batches", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Dynamic Batches Count"),
            new StatMetric("dynamic batched draw calls", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Dynamic Batched Draw Calls Count"),
            new StatMetric("static batches", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Static Batches Count"),
            new StatMetric("static batched draw calls", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Static Batched Draw Calls Count"),
            new StatMetric("instanced batches", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Instanced Batches Count"),
            new StatMetric("instanced draw calls", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Instanced Batched Draw Calls Count"),
            new StatMetric("shadow casters", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Shadow Casters Count"),
            new StatMetric("skinned meshes", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Visible Skinned Meshes Count"),
            new StatMetric("render target switches", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Render Textures Changes Count"),
            new StatMetric("used textures", StatUnit.Count, ProfilerCategory.Render, StatFlags.ZeroIsNoData, "Used Textures Count"),
            new StatMetric("used textures mem", StatUnit.Bytes, ProfilerCategory.Render, StatFlags.ZeroIsNoData, "Used Textures Bytes"),
            new StatMetric("render textures", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Render Textures Count"),
            new StatMetric("render textures mem", StatUnit.Bytes, ProfilerCategory.Render, StatFlags.Detail, "Render Textures Bytes"),

            new StatMetric("frame ms", StatUnit.Time, ProfilerCategory.Internal, StatFlags.WorstFrameContext, "Main Thread"),
            // In the Editor the game's share of a frame: the rest of "frame ms" is the Editor's own loop and its idle wait.
            new StatMetric("player loop ms", StatUnit.Time, PlayerLoop, StatFlags.RanksFrames | StatFlags.WorstFrameContext, "PlayerLoop"),
            new StatMetric("cpu main thread ms", StatUnit.Time, ProfilerCategory.Render, StatFlags.FrameTiming, "CPU Main Thread Frame Time"),
            new StatMetric("cpu render thread ms", StatUnit.Time, ProfilerCategory.Render, StatFlags.FrameTiming, "CPU Render Thread Frame Time"),
            new StatMetric("gpu ms", StatUnit.Time, ProfilerCategory.Render, StatFlags.FrameTiming, "GPU Frame Time"),

            new StatMetric("gc alloc per frame", StatUnit.Bytes, ProfilerCategory.Memory, StatFlags.WorstFrameContext, "GC Allocated In Frame"),
            new StatMetric("gc used mem", StatUnit.Bytes, ProfilerCategory.Memory, StatFlags.None, "GC Used Memory"),
            new StatMetric("total used mem", StatUnit.Bytes, ProfilerCategory.Memory, StatFlags.None, "Total Used Memory"),
        };
    }

    /// <summary>What a sampling run collected: per metric one value per frame, or null where the counter is missing.</summary>
    internal sealed class RenderStatsData
    {
        public RenderStatsData(IReadOnlyList<StatMetric> metrics, IReadOnlyList<double[]> values, int[] frameCounts)
        {
            Metrics = metrics;
            Values = values;
            FrameCounts = frameCounts;
        }

        public IReadOnlyList<StatMetric> Metrics { get; }
        public IReadOnlyList<double[]> Values { get; }
        /// <summary>Time.frameCount of every sampled frame.</summary>
        public int[] FrameCounts { get; }
        public int Frames => FrameCounts.Length;
    }

    /// <summary>
    /// The profiler recorders of one get_render_stats call. Recorders are native objects: a call cut short by a domain
    /// reload never reaches its finally block, so every live session is also disposed on beforeAssemblyReload.
    /// </summary>
    internal sealed class RenderStatsSession : IDisposable
    {
        static readonly List<RenderStatsSession> Active = new List<RenderStatsSession>();

        readonly IReadOnlyList<StatMetric> _metrics;
        readonly ProfilerRecorder[] _recorders;
        readonly List<double>[] _values;
        readonly List<int> _frameCounts = new List<int>();
        readonly List<int> _sampleReadings = new List<int>();
        int _readings;

        /// <summary>
        /// How many frames late the FrameTimingManager counters report (they wait for the GPU's timing). Measured on
        /// 6000.3: "CPU Total Frame Time" repeats the "Main Thread" marker's value of 4 frames earlier.
        /// </summary>
        internal const int FrameTimingLag = 4;

        // The static constructor runs before the first session exists, so no session can miss a reload.
        static RenderStatsSession() => AssemblyReloadEvents.beforeAssemblyReload += DisposeAll;

        /// <summary>Recorders created and not yet disposed, over all sessions. For tests.</summary>
        internal static int LiveRecorders { get; private set; }

        public RenderStatsSession(IReadOnlyList<StatMetric> metrics, int capacity)
        {
            _metrics = metrics;
            _recorders = new ProfilerRecorder[metrics.Count];
            _values = new List<double>[metrics.Count];
            Active.Add(this);
            try
            {
                for (var i = 0; i < metrics.Count; i++)
                {
                    foreach (var name in metrics[i].StatNames)
                    {
                        // An unknown stat gives an invalid recorder, which holds nothing native.
                        var recorder = ProfilerRecorder.StartNew(metrics[i].Category, name);
                        if (!recorder.Valid) continue;
                        _recorders[i] = recorder;
                        _values[i] = new List<double>(capacity);
                        LiveRecorders++;
                        break;
                    }
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public bool Disposed { get; private set; }
        public int Frames => _frameCounts.Count;

        /// <summary>
        /// Once per frame, sampled or not (every Editor update in Edit Mode, every new game frame in Play Mode): reads
        /// the late counters, which are matched to their frames afterwards.
        /// </summary>
        public void Tick()
        {
            if (Disposed) return;
            Read(lagging: true);
            _readings++;
        }

        /// <summary>After <see cref="Tick"/>, for a frame that counts: records what the counters reported for the last completed frame.</summary>
        public void Sample(int frameCount)
        {
            if (Disposed) return;
            Read(lagging: false);
            _frameCounts.Add(frameCount);
            _sampleReadings.Add(_readings - 1);
        }

        void Read(bool lagging)
        {
            for (var i = 0; i < _recorders.Length; i++)
            {
                if (_values[i] == null || _metrics[i].Has(StatFlags.Lagging) != lagging) continue;
                var recorder = _recorders[i];
                _values[i].Add(recorder.DataType == ProfilerMarkerDataType.Double ? recorder.LastValueAsDouble : recorder.LastValue);
            }
        }

        public RenderStatsData Data()
        {
            var values = new double[_metrics.Count][];
            for (var i = 0; i < values.Length; i++)
            {
                if (_values[i] == null) continue;
                values[i] = _metrics[i].Has(StatFlags.Lagging)
                    ? MatchLate(_values[i], _sampleReadings, FrameTimingLag)
                    : _values[i].ToArray();
            }
            return new RenderStatsData(_metrics, values, _frameCounts.ToArray());
        }

        /// <summary>
        /// The value of a late counter for each sampled frame. <paramref name="readings"/> has one reading per frame,
        /// taken every frame from the start; <paramref name="sampleReadings"/> says which reading was taken in the
        /// frame each sample was recorded in. The reading taken <paramref name="lag"/> frames after that one is the
        /// one that describes the sample; 0 ("no data") where sampling ended before it was taken.
        /// </summary>
        internal static double[] MatchLate(IReadOnlyList<double> readings, IReadOnlyList<int> sampleReadings, int lag)
        {
            var matched = new double[sampleReadings.Count];
            for (var sample = 0; sample < matched.Length; sample++)
            {
                var reading = sampleReadings[sample] + lag;
                matched[sample] = reading < readings.Count ? readings[reading] : 0;
            }
            return matched;
        }

        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            Active.Remove(this);
            for (var i = 0; i < _recorders.Length; i++)
            {
                if (_values[i] == null || !_recorders[i].Valid) continue;
                _recorders[i].Dispose();
                LiveRecorders--;
            }
        }

        internal static void DisposeAll()
        {
            foreach (var session in Active.ToArray()) session.Dispose();
        }
    }

    internal static class RenderStatsReport
    {
        /// <param name="headline">Mode, view size and how many frames were sampled.</param>
        /// <param name="notes">Caveats that follow the table.</param>
        public static string Format(string headline, RenderStatsData data, IEnumerable<string> notes)
        {
            var sb = new StringBuilder(headline);
            var rows = new List<string[]>();
            var zero = new List<string>();
            var missing = new List<string>();
            for (var i = 0; i < data.Metrics.Count; i++)
            {
                var metric = data.Metrics[i];
                if (data.Values[i] == null)
                {
                    missing.Add(metric.Label);
                    continue;
                }
                var valid = Valid(metric, data.Values[i]);
                if (valid.Length == 0)
                {
                    missing.Add(metric.Label);
                    continue;
                }
                Array.Sort(valid);
                if (metric.Has(StatFlags.Detail) && valid[valid.Length - 1] == 0)
                {
                    zero.Add(metric.Label);
                    continue;
                }
                // The lower median, so that a count stays a value that was actually seen.
                var cells = new[] { valid[0], valid[(valid.Length - 1) / 2], valid[valid.Length - 1] };
                var label = valid.Length == data.Frames ? metric.Label : $"{metric.Label} ({valid.Length} frames)";
                rows.Add(new[] { label, FormatValue(cells[0], metric.Unit), FormatValue(cells[1], metric.Unit), FormatValue(cells[2], metric.Unit) });
            }

            if (rows.Count > 0)
            {
                rows.Insert(0, new[] { "", "min", "median", "max" });
                var widths = Enumerable.Range(0, 4).Select(c => rows.Max(r => r[c].Length)).ToArray();
                foreach (var row in rows)
                {
                    sb.Append('\n').Append(row[0].PadRight(widths[0]));
                    for (var c = 1; c < 4; c++) sb.Append("  ").Append(row[c].PadLeft(widths[c]));
                }
            }

            var worst = WorstFrame(data);
            if (worst != null) sb.Append('\n').Append(worst);
            if (zero.Count > 0) sb.Append("\n0 in every frame: ").Append(string.Join(", ", zero));
            if (missing.Count > 0) sb.Append("\nNot available here: ").Append(string.Join(", ", missing));
            foreach (var note in notes) sb.Append('\n').Append(note);
            return sb.ToString();
        }

        static double[] Valid(StatMetric metric, double[] values) =>
            metric.Has(StatFlags.ZeroIsNoData) ? values.Where(v => v > 0).ToArray() : (double[])values.Clone();

        static string WorstFrame(RenderStatsData data)
        {
            if (data.Frames < 2) return null;
            var rankBy = -1;
            for (var i = 0; i < data.Metrics.Count && rankBy < 0; i++)
                if (data.Metrics[i].Has(StatFlags.RanksFrames) && data.Values[i] != null) rankBy = i;
            if (rankBy < 0) return null;

            var ranked = data.Values[rankBy];
            var frame = 0;
            for (var f = 1; f < ranked.Length; f++)
                if (ranked[f] > ranked[frame]) frame = f;

            var parts = new List<string>();
            for (var i = 0; i < data.Metrics.Count; i++)
            {
                var metric = data.Metrics[i];
                if (i == rankBy || data.Values[i] == null || !metric.Has(StatFlags.WorstFrameContext)) continue;
                parts.Add($"{metric.Label} {FormatValue(data.Values[i][frame], metric.Unit)}");
            }
            // Outside Play Mode Time.frameCount stands still for most Editor ticks and would name nothing.
            var counted = true;
            for (var f = 1; f < data.FrameCounts.Length && counted; f++) counted = data.FrameCounts[f] > data.FrameCounts[f - 1];
            var line = $"Worst frame: #{frame + 1} of {data.Frames}{(counted ? $" (Time.frameCount {data.FrameCounts[frame]})" : "")}, " +
                       $"{data.Metrics[rankBy].Label} {FormatValue(ranked[frame], data.Metrics[rankBy].Unit)}";
            return parts.Count == 0 ? line : line + "; " + string.Join(", ", parts);
        }

        internal static string FormatValue(double value, StatUnit unit)
        {
            switch (unit)
            {
                case StatUnit.Time:
                    var ms = value / 1e6;
                    return ms.ToString(ms < 99.995 ? "0.00" : "0.0", CultureInfo.InvariantCulture);
                case StatUnit.Bytes:
                    if (value < 1024) return value.ToString("0", CultureInfo.InvariantCulture) + " B";
                    if (value < 1024 * 1024) return (value / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
                    if (value < 1024L * 1024 * 1024) return (value / (1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
                    return (value / (1024L * 1024 * 1024)).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
                default:
                    // Exact while it is short: budgets are checked against these numbers.
                    if (value < 100_000) return value.ToString("0", CultureInfo.InvariantCulture);
                    if (value < 1_000_000) return (value / 1000).ToString("0.0", CultureInfo.InvariantCulture) + "k";
                    return (value / 1_000_000).ToString("0.00", CultureInfo.InvariantCulture) + "M";
            }
        }
    }
}
