using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// How much of the picture changed from one recorded frame to the next, as text: the timing of an effect, frames
    /// in which nothing moved and flicker can be read from one line of numbers without opening an image.
    /// </summary>
    internal static class FrameChange
    {
        /// <summary>A pixel counts as changed when a colour channel moved by more than this (of 255): above
        /// rendering noise such as dithering, below any motion worth seeing.</summary>
        public const int Threshold = 10;

        const int MaxValues = 100;
        const int MinRun = 3;

        /// <summary>The share (0…1) of pixels that differ between two frames of the same size.</summary>
        public static double Fraction(Color32[] previous, Color32[] current)
        {
            if (previous.Length != current.Length || current.Length == 0) return 1;
            var changed = 0;
            for (var i = 0; i < current.Length; i++)
            {
                var a = previous[i];
                var b = current[i];
                if (Math.Abs(a.r - b.r) > Threshold || Math.Abs(a.g - b.g) > Threshold || Math.Abs(a.b - b.b) > Threshold) changed++;
            }
            return changed / (double)current.Length;
        }

        /// <summary>Recorded frames are opaque: a camera that clears alpha to 0 would save see-through PNGs.</summary>
        public static void MakeOpaque(Color32[] pixels)
        {
            for (var i = 0; i < pixels.Length; i++) pixels[i].a = 255;
        }

        /// <summary>
        /// The line of per-frame values and a summary. <paramref name="changes"/>[i] is frame i against frame i-1
        /// (index 0 is ignored: the first frame has nothing before it); <paramref name="seconds"/>[i] is when frame i
        /// was taken, counted from the first frame.
        /// </summary>
        public static string Describe(IReadOnlyList<double> changes, IReadOnlyList<double> seconds)
        {
            var count = changes.Count - 1;
            if (count < 1) return "Change: a single frame, nothing to compare";

            // A long recording is shown in groups, each by its largest value, so a one-frame flash still shows.
            var group = (count + MaxValues - 1) / MaxValues;
            var tokens = new List<string>();
            for (var start = 1; start <= count; start += group)
            {
                var max = 0.0;
                for (var i = start; i < Math.Min(start + group, count + 1); i++) max = Math.Max(max, changes[i]);
                tokens.Add(Percent(max));
            }

            var sb = new StringBuilder("Change vs the previous frame, % of pixels");
            sb.Append(group == 1 ? $" (#1…#{count})" : $" (#1…#{count}, each value the largest of {group} frames)").Append(':');
            for (var i = 0; i < tokens.Count;)
            {
                var run = 1;
                while (i + run < tokens.Count && tokens[i + run] == tokens[i]) run++;
                if (run >= MinRun) sb.Append(' ').Append(tokens[i]).Append('×').Append(run);
                else for (var k = 0; k < run; k++) sb.Append(' ').Append(tokens[i]);
                i += run;
            }

            // The groups above may hide single frames; these numbers come from every frame.
            int first = -1, last = -1, peak = -1, still = 0, stillRun = 0, longest = 0, longestEnd = 0;
            for (var i = 1; i <= count; i++)
            {
                if (changes[i] <= 0)
                {
                    still++;
                    if (++stillRun > longest) (longest, longestEnd) = (stillRun, i);
                    continue;
                }
                stillRun = 0;
                if (first < 0) first = i;
                last = i;
                if (peak < 0 || changes[i] > changes[peak]) peak = i;
            }
            if (first < 0) return sb.Append("\nNothing changed: every frame equals the one before it").ToString();
            sb.Append($"\nActivity: #{first}…#{last} ({FrameSnippets.Seconds(seconds[first])}…{FrameSnippets.Seconds(seconds[last])} s), peak {Percent(changes[peak])}% at #{peak}; ")
                .Append($"{still} of {count} frames show no change");
            if (longest > 1) sb.Append($" (longest still run #{longestEnd - longest + 1}…#{longestEnd})");
            return sb.ToString();
        }

        /// <summary>Whole percents; below 1 % one decimal, so a few changed pixels do not read as none.</summary>
        internal static string Percent(double fraction)
        {
            var percent = fraction * 100;
            if (percent <= 0) return "0";
            if (percent < 0.05) return "<0.1";
            if (percent < 0.95) return percent.ToString("0.0", CultureInfo.InvariantCulture);
            return Math.Round(percent).ToString(CultureInfo.InvariantCulture);
        }
    }
}
