using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor.TestTools.TestRunner.Api;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>The texts of run_tests / get_job / cancel_job: a one-line JSON header, then the result.</summary>
    internal static class TestReport
    {
        const int StackLines = 15;

        /// <summary>Failed tests kept per part; the rest are only named ("+N more failures … names").</summary>
        public const int MaxFailures = 50;

        /// <summary>Names of the failed tests past <see cref="MaxFailures"/> kept per part; the rest are only counted.</summary>
        public const int MaxOmittedNames = 500;

        /// <summary>Longest message, and longest stack excerpt, kept per failed test.</summary>
        public const int MaxMessageChars = 2048;

        public const string FallbackText = "The test run ended without a result (it was cancelled from the Test Runner window, or the " +
                                           "Test Framework failed to resume it after a domain reload); see get_logs level=error";
        public const string AbortedText = "The PlayMode run was aborted: Play Mode was exited during the run";

        public static TestPartResult FromResult(ITestResultAdaptor run)
        {
            var leaves = new List<ITestResultAdaptor>();
            CollectLeaves(run, leaves);
            var result = new TestPartResult
            {
                Duration = run.Duration,
                Counts = new TestCounts
                {
                    Passed = leaves.Count(r => r.TestStatus == TestStatus.Passed),
                    Failed = leaves.Count(r => r.TestStatus == TestStatus.Failed),
                    Skipped = leaves.Count(r => r.TestStatus == TestStatus.Skipped),
                    Inconclusive = leaves.Count(r => r.TestStatus == TestStatus.Inconclusive),
                },
            };
            // Bounded: a mass failure must not swell SessionState (saved on every change) or the get_job answer. The
            // failures past the cap keep their names only, so they can be run again with filter="A|B".
            var failed = leaves.Where(r => r.TestStatus == TestStatus.Failed).ToList();
            var root = ProjectRoot();
            foreach (var f in failed.Take(MaxFailures))
                result.Failures.Add(Failure(f.FullName, f.Message, f.StackTrace, root));
            result.OmittedNames.AddRange(failed.Skip(MaxFailures).Take(MaxOmittedNames).Select(f => f.FullName));
            return result;
        }

        /// <param name="projectRoot">Cut from the stack paths, so they read Assets/… and Packages/…; null keeps them.</param>
        public static string Failure(string fullName, string message, string stackTrace, string projectRoot = null)
        {
            var sb = new StringBuilder(fullName);
            if (!string.IsNullOrWhiteSpace(message)) sb.Append('\n').Append(Truncate(message.Trim(), MaxMessageChars));
            var stack = Truncate(FirstLines(stackTrace, StackLines, projectRoot), MaxMessageChars);
            if (stack.Length > 0) sb.Append('\n').Append(stack);
            return sb.ToString();
        }

        /// <summary>The project folder, or null when it cannot be read.</summary>
        static string ProjectRoot()
        {
            try { return Path.GetDirectoryName(UnityEngine.Application.dataPath); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// The line with every "&lt;projectRoot&gt;/" cut out (either separator, any case), so a stack frame reads
        /// Assets/…/File.cs:12. A line without the root is returned as it is.
        /// </summary>
        internal static string StripProjectRoot(string line, string projectRoot)
        {
            if (string.IsNullOrEmpty(line) || string.IsNullOrEmpty(projectRoot)) return line;
            var root = projectRoot.Replace('\\', '/').TrimEnd('/') + "/";
            if (root.Length == 1) return line;
            var normalized = line.Replace('\\', '/');
            var at = normalized.IndexOf(root, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return line;
            var sb = new StringBuilder();
            var from = 0;
            while (at >= 0)
            {
                sb.Append(normalized, from, at - from);
                from = at + root.Length;
                at = normalized.IndexOf(root, from, StringComparison.OrdinalIgnoreCase);
            }
            return sb.Append(normalized, from, normalized.Length - from).ToString();
        }

        public static string ModeLabel(TestRunMode mode) => mode == TestRunMode.PlayMode ? "PlayMode" : "EditMode";

        /// <summary>The first line of every get_job answer.</summary>
        public static JObject Header(TestJob job, DateTime now, bool paused)
        {
            var header = new JObject
            {
                ["jobId"] = job.Id,
                ["status"] = job.Status,
                ["mode"] = TestJob.ModeName(job.Mode),
            };
            // They tell the run apart from an earlier one (get_job without jobId answers the latest).
            if (!string.IsNullOrWhiteSpace(job.Filter)) header["filter"] = job.Filter;
            if (!string.IsNullOrWhiteSpace(job.Category)) header["category"] = job.Category;
            var part = job.CurrentPart;
            if (!job.IsFinished)
            {
                if (job.Mode == TestRunMode.All && part != null) header["part"] = TestJob.ModeName(part.Mode);
                header["phase"] = job.Phase;
                header["elapsedSec"] = Seconds(now - job.StartedAt);
                if (part != null)
                {
                    header["finishedTests"] = part.FinishedTests;
                    if (part.TotalTests != null) header["totalTests"] = part.TotalTests;
                }
                if (paused) header["paused"] = true;
                header["timeoutSec"] = job.TimeoutSec;
                return header;
            }
            header["elapsedSec"] = Seconds((job.FinishedAt ?? now) - job.StartedAt);
            header["finishedAgoSec"] = Seconds(now - (job.FinishedAt ?? now));
            header["counts"] = Sum(job).ToJson();
            return header;
        }

        public static JObject StartHeader(TestJob job) => new JObject
        {
            ["jobId"] = job.Id,
            ["status"] = TestJobStatus.Running,
            ["mode"] = TestJob.ModeName(job.Mode),
            ["hint"] = "Poll get_job {jobId} until it finishes; cancel_job stops the run.",
        };

        public static TestCounts Sum(TestJob job)
        {
            var sum = new TestCounts();
            foreach (var part in job.Parts) sum.Add(part.Counts);
            return sum;
        }

        /// <summary>The result text of a finished job (everything after the header).</summary>
        /// <param name="headline">First line that explains an error (GiveUp, a PlayMode part that could not start), or null.</param>
        public static string Compose(TestJob job, string headline, IEnumerable<string> notes)
        {
            var lines = new List<string>();
            switch (job.Status)
            {
                case TestJobStatus.Cancelled:
                    lines.Add("Cancelled; Edit Mode restored");
                    break;
                case TestJobStatus.TimedOut:
                    lines.Add($"Timed out after {job.TimeoutSec} s; the run was cancelled");
                    break;
            }
            if (headline != null) lines.Add(headline);
            else if (job.Status == TestJobStatus.Error && job.Parts.Any(p => p.NoResult && !p.Cancelled && p.Error == null))
                lines.Add(FallbackText);

            var wall = Seconds((job.FinishedAt ?? job.StartedAt) - job.StartedAt);
            var finished = job.Parts.Where(p => p.HasResult).ToList();
            var failures = new List<string>();
            if (job.Mode != TestRunMode.All)
            {
                var part = job.Parts.FirstOrDefault();
                if (part != null && part.HasResult)
                {
                    lines.Add(PartLine(part, job.HasFilter, $"wall {Format1(wall)} s"));
                    failures.AddRange(part.Failures.Select(f => "✗ " + f));
                    AddOmitted(failures, part, null);
                }
            }
            else if (finished.Count > 0)
            {
                var sum = Sum(job);
                var matched = finished.Any(p => p.Counts != null && p.Counts.Total > 0) || finished.Any(p => p.Error != null);
                if (!matched && job.Parts.Count == 2)
                {
                    lines.Add("No tests matched (EditMode, PlayMode)");
                }
                else
                {
                    if (job.Status == TestJobStatus.Passed || job.Status == TestJobStatus.Failed)
                        lines.Add($"{Verdict(sum)}: {CountsText(sum)} (wall {Format1(wall)} s)");
                    foreach (var part in finished)
                    {
                        lines.Add(PartLine(part, false, null));
                        failures.AddRange(part.Failures.Select(f => $"✗ [{ModeLabel(part.Mode)}] {f}"));
                        AddOmitted(failures, part, ModeLabel(part.Mode));
                    }
                }
            }

            var sb = new StringBuilder(string.Join("\n", lines));
            foreach (var failure in failures) sb.Append("\n\n").Append(failure);
            var noteList = notes?.Where(n => !string.IsNullOrEmpty(n)).ToList() ?? new List<string>();
            if (noteList.Count > 0) sb.Append(sb.Length > 0 ? "\n\n" : "").Append(string.Join("\n", noteList));
            return sb.ToString();
        }

        static void AddOmitted(List<string> failures, TestJobPart part, string label)
        {
            var omitted = (part.Counts?.Failed ?? 0) - part.Failures.Count;
            if (omitted <= 0) return;
            var text = $"+{omitted} more{(label == null ? "" : $" [{label}]")} failures not shown (only the first {MaxFailures} of a part are kept";
            var names = part.OmittedNames;
            if (names.Count == 0)
            {
                failures.Add(text + "; narrow the filter to see them)");
                return;
            }
            // Escaped as filter reads them, so a case like Fix.Check("a|b") stays one name when the line is pasted.
            var unnamed = omitted - names.Count;
            failures.Add(text + "); their names, to run them with filter: " + string.Join("|", names.Select(RunTestsTool.EscapeName)) +
                         (unnamed > 0 ? $" (+{unnamed} more not named)" : ""));
        }

        /// <summary>The text cut to <paramref name="max"/> characters, with the number of characters left out.</summary>
        internal static string Truncate(string text, int max)
        {
            if (text == null || text.Length <= max) return text;
            var cut = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
            return $"{text.Substring(0, cut)}… (+{text.Length - cut} chars)";
        }

        /// <param name="hintMode">Add the "needs mode=…" hint to "No … tests matched" (a single-mode run with a filter).</param>
        /// <param name="extra">Shown in the parentheses before the Play Mode note, e.g. "wall 6.8 s".</param>
        static string PartLine(TestJobPart part, bool hintMode, string extra)
        {
            var label = ModeLabel(part.Mode);
            if (part.Error != null) return $"{label} — ERROR: {part.Error}";
            var counts = part.Counts;
            if (counts.Total == 0)
            {
                if (extra == null) return $"{label} — no tests matched";
                var text = $"No {label} tests matched";
                if (hintMode)
                    text += (part.Mode == TestRunMode.PlayMode
                                ? " (EditMode tests need mode=editMode or mode=all"
                                : " (PlayMode tests need mode=playMode or mode=all") +
                            "; tests in an assembly whose includePlatforms leaves out Editor are not loaded in the Editor and run in no mode)";
                return text;
            }
            var parenthesis = new List<string>();
            if (extra != null) parenthesis.Add(extra);
            if (part.Mode == TestRunMode.PlayMode && part.EndedEpoch != null)
                parenthesis.Add(part.EndedEpoch != part.StartedEpoch ? "Play Mode with domain reload" : "Play Mode without domain reload");
            var line = $"{label} — {Verdict(counts)}: {CountsText(counts)} in {part.Duration.ToString("0.00", CultureInfo.InvariantCulture)} s";
            return parenthesis.Count > 0 ? $"{line} ({string.Join(", ", parenthesis)})" : line;
        }

        static string Verdict(TestCounts counts) => counts.Failed > 0 ? "FAILED" : "PASSED";

        static string CountsText(TestCounts c) =>
            $"{c.Passed} passed, {c.Failed} failed, {c.Skipped} skipped" + (c.Inconclusive > 0 ? $", {c.Inconclusive} inconclusive" : "");

        static double Seconds(TimeSpan span) => Math.Round(Math.Max(0, span.TotalSeconds), 1);

        static string Format1(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);

        static void CollectLeaves(ITestResultAdaptor result, List<ITestResultAdaptor> leaves)
        {
            if (!result.HasChildren)
            {
                if (!result.Test.IsSuite) leaves.Add(result);
                return;
            }
            foreach (var child in result.Children) CollectLeaves(child, leaves);
        }

        static string FirstLines(string text, int count, string projectRoot) => string.IsNullOrEmpty(text)
            ? ""
            : string.Join("\n", text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).Take(count)
                .Select(l => StripProjectRoot(l, projectRoot)));
    }
}
