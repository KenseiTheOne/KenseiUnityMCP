using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor.TestTools.TestRunner.Api;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// run_tests / get_job / cancel_job: a test run is a background job (<see cref="TestJobs"/>) that outlives the call
    /// and the domain reloads of Play Mode; the calls only start it, read it and cancel it.
    /// </summary>
    internal static class RunTestsTool
    {
        public const int MaxWaitSec = 20;
        const int CancelWaitSec = 20; // below the 30 s give-up of a cancel, so the answer agrees with the next get_job
        const int MinTimeoutSec = 10;
        const int MaxTimeoutSec = 86400;

        [UnityTool("run_tests",
            "Start a Unity Test Framework run as a background job and return {jobId, status:\"running\"} at once; get the " +
            "result with get_job, stop the run with cancel_job. With waitSec, a run that finishes within that many seconds " +
            "is answered right here, exactly as get_job would. Modes: editMode (default), playMode, all (EditMode, then " +
            "PlayMode). A PlayMode run enters and leaves Play Mode as the project's Enter Play Mode Options say (with or " +
            "without a domain reload). Refused in Play Mode and while a scene or Prefab Mode has unsaved changes (no " +
            "dialog); playMode and all are also refused while scripts have compile errors or " +
            "EditorSceneManager.playModeStartScene is set (Play Mode could not start the tests). Before a PlayMode run the Test Framework calls AssetDatabase.SaveAssets(), so modified assets are " +
            "written to disk. While the run is going, set_play_mode play/stop/pause, recompile, open_scene, open_prefab, " +
            "close_prefab and save_scene saveAs answer busy; do not edit the scene meanwhile. A group filter also runs the " +
            "[Explicit] tests of that group. timeoutSec and waitSec are in seconds. If this call times out or reports " +
            "'result unknown', do not start it again: the run may be going, so call get_job without jobId first.",
            TimeoutMs = 30000, CarryOverReload = true)]
        static async Task<ToolResult> RunTests(
            ToolCall call,
            [Description("editMode (default), playMode or all. The test assembly decides the mode: tests in an Editor-only " +
                         "assembly are EditMode, all others are PlayMode. A PlayMode test needs mode=playMode or mode=all. An " +
                         "assembly whose includePlatforms leaves out Editor is not loaded in the Editor: its tests run in no mode. " +
                         "playMode and all enter Play Mode even when no PlayMode test matches the filter.")]
            TestRunMode mode = TestRunMode.EditMode,
            [Description("Full test names separated by '|' (exact); write '\\|' for a '|' inside a name and '\\\\' for a backslash " +
                         "(a case name already shows a backslash as '\\\\', so it becomes '\\\\\\\\'). " +
                         "A single value that is a test's full name (Namespace.Class.Method) runs only that test; any other " +
                         "single value runs every test whose full name contains it (a namespace or fixture). Omit to run all " +
                         "tests of the selected mode.")]
            string filter = null,
            [Description("Only tests with this NUnit category.")]
            string category = null,
            [Description("Watchdog for the whole job, in seconds (10…86400): when it runs out, the run is cancelled and the job ends as timedOut.")]
            int timeoutSec = TestJobs.DefaultTimeoutSec,
            [Description("Seconds (0…20, more is cut to 20) to wait in this call: a run finished by then is answered as get_job " +
                         "would; otherwise the answer is {jobId, status:\"running\"}. Default 0: answer at once.")]
            int waitSec = 0)
        {
            if (timeoutSec < MinTimeoutSec || timeoutSec > MaxTimeoutSec)
                throw new InvalidParamsException($"timeoutSec must be {MinTimeoutSec}…{MaxTimeoutSec} seconds (not milliseconds)");
            var wait = ClampWaitSec(waitSec);
            var jobs = Jobs();
            var job = call.Resumed
                ? jobs.FindByCall(call.Id) ?? throw new ToolException("The test run was started, but its job was not found; call get_job without jobId")
                : jobs.Start(call.Id, mode, filter, category, timeoutSec);
            var id = job.Id;
            await WaitForJob(jobs, id, RemainingMs(wait, call.StartedAtUtc, DateTime.UtcNow));
            return RunTestsAnswer(jobs, id);
        }

        /// <summary>A job finished within waitSec is answered exactly as get_job would; a running one with the start answer.</summary>
        internal static ToolResult RunTestsAnswer(TestJobs jobs, string id) => jobs.IsFinished(id) ? jobs.Render(id) : jobs.StartResponse(id);

        [UnityTool("get_job",
            "Status and result of a test job started by run_tests. Waits up to waitSec seconds (long poll) for the job to " +
            "finish, then answers. A job's answer starts with a one-line JSON header {jobId, status, mode, filter, " +
            "category, …}: status is running, passed, failed, cancelled, timedOut or error; while running it also has phase " +
            "(starting/running/finishing/cancelling), elapsedSec, finishedTests/totalTests, and paused:true while Play Mode " +
            "is paused (the run does not advance: call set_play_mode resume). A finished job has finishedAgoSec and the " +
            "result after a blank line. With the header, isError means the tests failed or the run was cancelled, timed " +
            "out or failed; an answer without it is an error of this call (unknown job, timeout): read its text. jobId may " +
            "be omitted: the active job, else the latest finished one, which may be an earlier run or another client's: " +
            "compare its jobId with the one run_tests returned. If this call times out or reports 'result unknown', just " +
            "call it again: it only reads, and the job is not lost. During EditMode tests the main thread may be busy for " +
            "long stretches, so a timeout saying 'main thread busy' is normal: poll again. Finished jobs are kept for 30 " +
            "min (at most the 10 latest) and are lost when the Editor restarts.",
            ReadOnly = true, TimeoutMs = 45000, CarryOverReload = true)]
        static async Task<ToolResult> GetJob(
            ToolCall call,
            [Description("Job id from run_tests (\"t…\"). Default: the active job, else the latest finished one (check its jobId).")]
            string jobId = null,
            [Description("Seconds to wait for the job to finish (0…20, more is cut to 20; 0 = answer at once).")]
            int waitSec = MaxWaitSec)
        {
            var wait = ClampWaitSec(waitSec);
            var id = Jobs().Find(jobId).Id;
            await WaitForJob(Jobs(), id, RemainingMs(wait, call.StartedAtUtc, DateTime.UtcNow));
            return Jobs().Render(id);
        }

        [UnityTool("cancel_job",
            "Cancel a test job started by run_tests and wait (up to 20 s) for the Test Framework to clean up (leave Play " +
            "Mode, restore the scenes). Answers as get_job does, or with 'Cancel requested; the run is still cleaning up' " +
            "(then poll get_job). A finished job is left as it is, except a job that was given up while its run is still " +
            "going: then that run is cancelled again. If this call times out or reports 'result unknown', call it again: " +
            "a second cancel is harmless.",
            TimeoutMs = 45000, CarryOverReload = true)]
        static async Task<ToolResult> CancelJob(
            ToolCall call,
            [Description("Job id from run_tests (\"t…\").")]
            string jobId)
        {
            if (string.IsNullOrWhiteSpace(jobId)) throw new InvalidParamsException("jobId must not be empty");
            var id = Jobs().Find(jobId).Id;
            var immediate = Jobs().BeginCancel(id, call.Resumed);
            if (immediate != null) return immediate;
            await WaitForJob(Jobs(), id, RemainingMs(CancelWaitSec, call.StartedAtUtc, DateTime.UtcNow));
            return Jobs().CancelReply(id);
        }

        static TestJobs Jobs() => TestJobs.Current ?? throw new ToolException(
            "The test job store is not initialized; see get_logs level=error (a recompile reloads it)");

        static async Task WaitForJob(TestJobs jobs, string id, int ms)
        {
            if (ms <= 0 || jobs.IsFinished(id)) return;
            // TestJobs.Current is replaced on a domain reload, but then this wait is gone too.
            await MainThread.WaitUntil(() => jobs.IsFinished(id), ms);
        }

        /// <exception cref="InvalidParamsException">Negative.</exception>
        internal static int ClampWaitSec(int waitSec)
        {
            if (waitSec < 0) throw new InvalidParamsException($"waitSec must be 0…{MaxWaitSec} seconds");
            return Math.Min(waitSec, MaxWaitSec);
        }

        /// <summary>What is left of a wait of <paramref name="waitSec"/> that started with the call (a resumed call keeps its start).</summary>
        internal static int RemainingMs(int waitSec, DateTime startedAtUtc, DateTime nowUtc) =>
            (int)Math.Max(0, Math.Min(int.MaxValue, (startedAtUtc.AddSeconds(waitSec) - nowUtc).TotalMilliseconds));

        /// <summary>The parts of a job, in order: "all" is two runs, as one Execute with both modes skips the PlayMode tests.</summary>
        internal static TestMode[] PartModes(TestRunMode mode) => mode switch
        {
            TestRunMode.PlayMode => new[] { TestMode.PlayMode },
            TestRunMode.All => new[] { TestMode.EditMode, TestMode.PlayMode },
            _ => new[] { TestMode.EditMode },
        };

        /// <summary>The filters of one part (one Execute). targetPlatform stays null: otherwise it is a player build.</summary>
        /// <param name="isTestName">Whether a single value is a test method's full name (then only that test runs); null: never.</param>
        internal static Filter[] BuildFilters(string filter, string category, TestMode mode, Func<string, bool> isTestName = null)
        {
            Filter Make() => new Filter
            {
                testMode = mode,
                categoryNames = string.IsNullOrWhiteSpace(category) ? null : new[] { $"^{Regex.Escape(category.Trim())}$" },
            };

            if (string.IsNullOrWhiteSpace(filter)) return new[] { Make() };

            var names = SplitNames(filter);
            if (names.Length > 1)
            {
                var byNames = Make();
                byNames.testNames = names;
                return new[] { byNames };
            }

            // A single value is either an exact test name or a group substring; filters are OR-ed. The group is an
            // unanchored regex on full names, so a test's own name would also run its siblings with longer names
            // (Ns.Fix.Save → Ns.Fix.SaveAll): a value that names a test method runs only that test (its cases, if any).
            var exact = Make();
            exact.testNames = names;
            if (isTestName != null && isTestName(names[0])) return new[] { exact };
            var group = Make();
            group.groupNames = new[] { Regex.Escape(names[0]) };
            return new[] { exact, group };
        }

        /// <summary>
        /// The names of a filter, split on '|': "\|" is a '|' inside a name (a case like Fix.Check("a|b")) and "\\" a
        /// backslash; any other '\' stays as it is. Names are trimmed, empty ones dropped.
        /// </summary>
        internal static string[] SplitNames(string filter)
        {
            var names = new List<string>();
            var name = new StringBuilder();
            for (var i = 0; i < filter.Length; i++)
            {
                var c = filter[i];
                if (c == '\\' && i + 1 < filter.Length && (filter[i + 1] == '|' || filter[i + 1] == '\\'))
                    name.Append(filter[++i]);
                else if (c == '|')
                {
                    names.Add(name.ToString());
                    name.Clear();
                }
                else
                    name.Append(c);
            }
            names.Add(name.ToString());
            return names.Select(n => n.Trim()).Where(n => n.Length > 0).ToArray();
        }

        /// <summary>A full name as <see cref="SplitNames"/> reads it back: '\' and '|' escaped.</summary>
        internal static string EscapeName(string name) => name.Replace("\\", "\\\\").Replace("|", "\\|");

        /// <summary>
        /// The Test Framework asks to save modified scenes in a modal dialog (and cancelling it ends the run silently),
        /// so any unsaved scene or Prefab Mode refuses the run. Null when the run may start.
        /// </summary>
        /// <param name="scenes">Loaded scenes: path ("" for an untitled one) and dirty flag.</param>
        /// <param name="dirtyPrefabStage">Asset path of a Prefab Mode with unsaved changes, or null.</param>
        internal static string DecideDirtyScenes(IEnumerable<(string path, bool dirty)> scenes, string dirtyPrefabStage)
        {
            var dirty = scenes.Where(s => s.dirty).Select(s => string.IsNullOrEmpty(s.path) ? "(untitled)" : s.path).ToList();
            var problems = new List<string>();
            if (dirty.Count > 0)
                problems.Add($"the open scene(s) have unsaved changes: {string.Join(", ", dirty)} — save them with save_scene" +
                             (dirty.Contains("(untitled)") ? " (saveAs=\"Assets/….unity\" for an untitled one)" : "") +
                             ", or drop them with open_scene <path> discard=true");
            if (dirtyPrefabStage != null)
                problems.Add($"Prefab Mode has unsaved changes in {dirtyPrefabStage} — save_prefab, or close_prefab discard=true");
            return problems.Count == 0
                ? null
                : "The Test Framework would ask about unsaved changes in a modal dialog, so the run was not started: " +
                  string.Join("; ", problems);
        }
    }
}
