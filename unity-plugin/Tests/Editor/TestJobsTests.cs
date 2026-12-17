using System;
using System.Collections.Generic;
using System.Linq;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor.TestTools.TestRunner.Api;

namespace Kensei.UnityMcp.Tests
{
    /// <summary>
    /// run_tests jobs on their own <see cref="TestJobs"/> with a fake store, clock and Test Framework. These tests run
    /// inside a live job themselves (the package is testable in TestProject~), so they never touch TestJobs.Current,
    /// the SessionState key or the real TestRunnerApi.
    /// </summary>
    public class TestJobsTests
    {
        sealed class MemoryStore : ITestJobStore
        {
            public string Json = "";
            public int Saves;

            public string Load() => Json;

            public void Save(string json)
            {
                Json = json;
                Saves++;
            }
        }

        sealed class FakeRunner : ITestRunnerFacade
        {
            public readonly List<(TestMode mode, Filter[] filters)> Executed = new List<(TestMode, Filter[])>();
            public readonly List<string> Cancelled = new List<string>();
            public readonly List<object> Disposed = new List<object>();
            public readonly object Runner = new object();
            public bool ThrowOnExecute;
            public bool CancelResult = true;
            public bool? RunActive = false;
            public bool? Running = true;
            public int RunnerLookups;
            public string ScenesRefusal;
            public List<string> Leftovers = new List<string>();
            public bool? AsEditMode = false;
            public int CallbackRegistrations;

            public string Execute(TestMode mode, Filter[] filters)
            {
                if (ThrowOnExecute) throw new InvalidOperationException("boom");
                Executed.Add((mode, filters));
                return "g" + Executed.Count;
            }

            public bool CancelTestRun(string guid)
            {
                Cancelled.Add(guid);
                return CancelResult;
            }

            public bool? IsRunActive() => RunActive;
            public bool? IsRunning(string guid) => Running;
            public bool? OtherRun = false;
            public bool? OtherRunActive(string guid) => OtherRun;

            public object EditModeRunnerOf(string guid)
            {
                RunnerLookups++;
                return Runner;
            }

            public void DisposeEditModeRunner(object runner)
            {
                if (runner != null) Disposed.Add(runner);
            }

            public bool IsPlaying { get; set; }
            public bool IsPaused { get; set; }
            public bool IsCompiling { get; set; }
            public bool ScriptCompilationFailed { get; set; }
            public string PlayModeStartScene { get; set; }
            public int Epoch { get; set; } = 351;
            public string CheckScenes() => ScenesRefusal;
            public IReadOnlyList<string> LeftoverBootstrapScenes() => Leftovers;
            public bool? PlayModeRunsAsEditMode => AsEditMode;
            public void RegisterCallbacks() => CallbackRegistrations++;
            public readonly HashSet<string> TestNames = new HashSet<string>();
            public bool IsTestName(string fullName) => TestNames.Contains(fullName);
        }

        static readonly DateTime T0 = new DateTime(2026, 10, 7, 10, 0, 0, DateTimeKind.Utc);

        DateTime _now;
        MemoryStore _store;
        FakeRunner _runner;
        List<bool> _ticking;
        TestJobs _jobs;

        [SetUp]
        public void SetUp()
        {
            _now = T0;
            _store = new MemoryStore();
            _runner = new FakeRunner();
            _ticking = new List<bool>();
            _jobs = NewJobs();
        }

        TestJobs NewJobs()
        {
            var jobs = new TestJobs(_store, _runner, () => _now, on => _ticking.Add(on));
            jobs.Initialize();
            return jobs;
        }

        void Advance(double seconds) => _now = _now.AddSeconds(seconds);

        TestJob Start(TestRunMode mode = TestRunMode.EditMode, string filter = null, int timeoutSec = 1800)
        {
            _runner.RunActive = false;
            var job = _jobs.Start("call-1", mode, filter, null, timeoutSec);
            _runner.RunActive = true;
            return job;
        }

        static TestPartResult Result(int passed, int failed = 0, int skipped = 0, double duration = 0.5, params string[] failures) => new TestPartResult
        {
            Counts = new TestCounts { Passed = passed, Failed = failed, Skipped = skipped },
            Duration = duration,
            Failures = failures.ToList(),
        };

        /// <summary>The Test Framework reports the result, cleans up and stops; the poller finalizes.</summary>
        void FinishPart(TestPartResult result)
        {
            _jobs.OnRunStarted(result.Counts.Total);
            _jobs.OnRunFinished(() => result);
            _runner.RunActive = false;
            _jobs.Tick();
        }

        static string Text(ToolResult result) => (string)result.ToJson()["content"][0]["text"];

        static JObject HeaderOf(ToolResult result) => JObject.Parse(Text(result).Split('\n')[0]);

        // ---- dirty scenes -------------------------------------------------------------------------------------------

        [Test]
        public void DirtyScenesAndPrefabModeRefuseTheRun()
        {
            Assert.That(RunTestsTool.DecideDirtyScenes(new[] { ("Assets/A.unity", false), ("", false) }, null), Is.Null,
                "clean scenes, a clean untitled one included, are fine");

            var one = RunTestsTool.DecideDirtyScenes(new[] { ("Assets/A.unity", true), ("Assets/B.unity", false) }, null);
            Assert.That(one, Does.Contain("Assets/A.unity").And.Contain("save_scene").And.Contain("discard=true"));
            Assert.That(one, Does.Not.Contain("Assets/B.unity"));

            var untitled = RunTestsTool.DecideDirtyScenes(new[] { ("", true) }, null);
            Assert.That(untitled, Does.Contain("(untitled)").And.Contain("saveAs"));

            var several = RunTestsTool.DecideDirtyScenes(new[] { ("Assets/A.unity", true), ("Assets/B.unity", true), ("", true) }, null);
            Assert.That(several, Does.Contain("Assets/A.unity, Assets/B.unity, (untitled)"));

            var prefab = RunTestsTool.DecideDirtyScenes(new[] { ("Assets/A.unity", false) }, "Assets/P.prefab");
            Assert.That(prefab, Does.Contain("Assets/P.prefab").And.Contain("save_prefab").And.Contain("close_prefab discard=true"));
        }

        // ---- start --------------------------------------------------------------------------------------------------

        [Test]
        public void StartRefusesWithoutSideEffects()
        {
            var job = Start();
            var busy = Assert.Throws<ToolBusyException>(() => _jobs.Start("c2", TestRunMode.EditMode, null, null, 1800));
            Assert.That(busy.Message, Does.Contain(job.Id), "the refusal names the active job, so a lost jobId can be recovered");

            SetUp();
            _runner.RunActive = true;
            Assert.Throws<ToolBusyException>(() => _jobs.Start("c", TestRunMode.EditMode, null, null, 1800));
            _runner.RunActive = false;
            _runner.IsCompiling = true;
            Assert.Throws<ToolBusyException>(() => _jobs.Start("c", TestRunMode.EditMode, null, null, 1800));
            _runner.IsCompiling = false;
            _runner.IsPlaying = true;
            Assert.That(Assert.Throws<ToolException>(() => _jobs.Start("c", TestRunMode.PlayMode, null, null, 1800)).Message,
                Does.Contain("Exit Play Mode first"));
            _runner.IsPlaying = false;
            _runner.ScenesRefusal = "dirty!";
            Assert.That(Assert.Throws<ToolException>(() => _jobs.Start("c", TestRunMode.EditMode, null, null, 1800)).Message, Is.EqualTo("dirty!"));
            _runner.ScenesRefusal = null;
            _runner.RunActive = null;
            Assert.That(Assert.Throws<ToolException>(() => _jobs.Start("c", TestRunMode.All, null, null, 1800)).Message, Does.Contain("IsRunActive"));
            _runner.RunActive = false;
            _runner.ThrowOnExecute = true;
            Assert.That(Assert.Throws<ToolException>(() => _jobs.Start("c", TestRunMode.EditMode, null, null, 1800)).Message,
                Does.StartWith("The test run failed to start: boom"));

            Assert.That(_runner.Executed, Is.Empty);
            Assert.That(_jobs.Jobs, Is.Empty, "no job is left behind");
            Assert.That(_jobs.ActiveJobId, Is.Null);
        }

        [Test]
        public void StartPersistsTheJobAndStartsThePoller()
        {
            var job = Start(TestRunMode.PlayMode, "My.Tests");
            Assert.That(job.Id, Does.Match("^t[0-9a-f]{8}$"));
            Assert.That(_runner.Executed.Single().mode, Is.EqualTo(TestMode.PlayMode));
            Assert.That(_runner.Executed.Single().filters.All(f => f.testMode == TestMode.PlayMode), Is.True);
            Assert.That(job.CurrentPart.Guid, Is.EqualTo("g1"));
            Assert.That(job.CurrentPart.StartedEpoch, Is.EqualTo(351));
            Assert.That(job.Phase, Is.EqualTo(TestJobPhase.Starting));
            Assert.That(_ticking, Is.EqualTo(new[] { true }));
            Assert.That((string)JObject.Parse(_store.Json)["active"], Is.EqualTo(job.Id));
            Assert.That(_jobs.FindByCall("call-1"), Is.SameAs(job));

            var start = JObject.Parse(Text(_jobs.StartResponse(job.Id)));
            Assert.That((string)start["jobId"], Is.EqualTo(job.Id));
            Assert.That((string)start["status"], Is.EqualTo("running"));
            Assert.That((string)start["mode"], Is.EqualTo("playMode"));
        }

        [Test]
        public void ASingleValueThatNamesATestRunsOnlyThatTest()
        {
            _runner.TestNames.Add("My.Tests.Save");
            Start(filter: "My.Tests.Save");
            var filters = _runner.Executed.Single().filters;
            Assert.That(filters.Single().testNames, Is.EqualTo(new[] { "My.Tests.Save" }), "My.Tests.SaveAll must not run");
            Assert.That(filters.Single().groupNames, Is.Null);

            SetUp();
            Start(filter: "My.Tests");
            Assert.That(_runner.Executed.Single().filters.Length, Is.EqualTo(2), "a group keeps its substring match");
        }

        [Test]
        public void PingSeesTheActiveJob()
        {
            Assert.That(_jobs.ActiveInfo, Is.Null);
            var job = Start(TestRunMode.PlayMode);
            Assert.That(_jobs.ActiveInfo.ToJson().ToString(Newtonsoft.Json.Formatting.None),
                Is.EqualTo($"{{\"jobId\":\"{job.Id}\",\"mode\":\"playMode\",\"phase\":\"starting\"}}"));
            _jobs.OnRunStarted(2);
            Assert.That(_jobs.ActiveInfo.Phase, Is.EqualTo("running"));
            Assert.That(NewJobs().ActiveInfo.Id, Is.EqualTo(job.Id), "a new domain shows it at once");
            FinishPart(Result(2));
            Assert.That(_jobs.ActiveInfo, Is.Null);

            _runner.ThrowOnExecute = true;
            Assert.Throws<ToolException>(() => _jobs.Start("c", TestRunMode.EditMode, null, null, 1800));
            Assert.That(_jobs.ActiveInfo, Is.Null, "a run that failed to start is not shown");
        }

        // ---- lifecycle ----------------------------------------------------------------------------------------------

        [Test]
        public void EditModeJobFinishesOnlyAfterTheRunStops()
        {
            var job = Start();
            _jobs.OnRunStarted(3);
            Assert.That(job.Phase, Is.EqualTo(TestJobPhase.Running));
            for (var i = 0; i < 3; i++) _jobs.OnTestFinished();
            _jobs.OnRunFinished(() => Result(3));
            Assert.That(job.Phase, Is.EqualTo(TestJobPhase.Finishing));

            _jobs.Tick();
            Assert.That(job.IsFinished, Is.False, "the Test Framework is still cleaning up");

            _runner.RunActive = false;
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Passed));
            Assert.That(_jobs.ActiveJobId, Is.Null);
            Assert.That(_ticking.Last(), Is.False);

            var answer = _jobs.Render(job.Id);
            Assert.That(answer.IsError, Is.False);
            var header = HeaderOf(answer);
            Assert.That((string)header["status"], Is.EqualTo("passed"));
            Assert.That((int)header["counts"]["passed"], Is.EqualTo(3));
            Assert.That((double)header["finishedAgoSec"], Is.EqualTo(0));
            Assert.That(Text(answer), Does.Contain("\n\nEditMode — PASSED: 3 passed, 0 failed, 0 skipped in 0.50 s (wall 0.0 s)"));
            Assert.That(Text(_jobs.Render(job.Id)), Is.EqualTo(Text(answer)), "a finished job answers the same every time");
        }

        [Test]
        public void AllRunsPlayModeAfterAFailedEditModePart()
        {
            var job = Start(TestRunMode.All);
            FinishPart(Result(2, 1, failures: new[] { "A.Fail\nKE deliberate failure" }));
            Assert.That(job.IsFinished, Is.False);
            Assert.That(_runner.Executed.Select(e => e.mode), Is.EqualTo(new[] { TestMode.EditMode, TestMode.PlayMode }));
            Assert.That(job.Current, Is.EqualTo(1));
            Assert.That(job.Phase, Is.EqualTo(TestJobPhase.Starting));
            Assert.That(job.CurrentPart.Guid, Is.EqualTo("g2"));
            Assert.That(job.CurrentPart.FinishedTests, Is.EqualTo(0));
            Assert.That(job.CurrentPart.TotalTests, Is.Null);

            _runner.RunActive = true;
            _jobs.OnRunStarted(2);
            Assert.That(job.Phase, Is.EqualTo(TestJobPhase.Running), "callbacks of the new part are taken");
            _runner.Epoch++; // entering Play Mode reloaded the domain
            FinishPart(Result(2, 0, 1, 1.25));

            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Failed));
            var answer = _jobs.Render(job.Id);
            Assert.That(answer.IsError, Is.True);
            var text = Text(answer);
            Assert.That(text, Does.Contain("\n\nFAILED: 4 passed, 1 failed, 1 skipped (wall "));
            Assert.That(text, Does.Contain("\nEditMode — FAILED: 2 passed, 1 failed, 0 skipped in 0.50 s\n"));
            Assert.That(text, Does.Contain("\nPlayMode — PASSED: 2 passed, 0 failed, 1 skipped in 1.25 s (Play Mode with domain reload)"));
            Assert.That(text, Does.Contain("✗ [EditMode] A.Fail\nKE deliberate failure"));
            Assert.That((int)HeaderOf(answer)["counts"]["skipped"], Is.EqualTo(1));
        }

        [Test]
        public void AllStopsAfterAnEditModePartThatErredOrWasCancelled()
        {
            var job = Start(TestRunMode.All);
            _jobs.OnError("An unexpected error happened while running tests.");
            _runner.RunActive = false;
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(_runner.Executed.Count, Is.EqualTo(1));
            Assert.That(job.ResultText, Does.Contain("EditMode — ERROR: An unexpected error happened while running tests; see get_logs level=error"));

            SetUp();
            job = Start(TestRunMode.All);
            _jobs.OnRunStarted(5);
            _jobs.RequestCancel(job, TestJobs.CancelReason);
            _runner.RunActive = false;
            Advance(2);
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Cancelled));
            Assert.That(_runner.Executed.Count, Is.EqualTo(1), "the PlayMode part never starts");
            Assert.That(job.ResultText, Does.StartWith("Cancelled; Edit Mode restored"));
        }

        [Test]
        public void AllEndsAsErrorWhenTheScenesGotDirty()
        {
            var job = Start(TestRunMode.All);
            _runner.ScenesRefusal = "Assets/A.unity has unsaved changes";
            FinishPart(Result(3));
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(_runner.Executed.Count, Is.EqualTo(1));
            Assert.That(job.ResultText, Does.StartWith("The PlayMode part was not started: Assets/A.unity has unsaved changes"));
            Assert.That(job.ResultText, Does.Contain("EditMode — PASSED: 3 passed"), "the EditMode result is kept");
        }

        // ---- PlayMode that could not start -------------------------------------------------------------------------

        [Test]
        public void PlayModeRefusalNamesTheCauseAndTheWayOut()
        {
            Assert.That(TestJobs.PlayModeRefusal(false, null), Is.Null);
            Assert.That(TestJobs.PlayModeRefusal(false, ""), Is.Null);
            Assert.That(TestJobs.PlayModeRefusal(true, null), Does.Contain("compile errors").And.Contain("recompile").And.Contain("get_logs level=error"));
            var scene = TestJobs.PlayModeRefusal(false, "Assets/Boot.unity");
            Assert.That(scene, Does.Contain("playModeStartScene").And.Contain("Assets/Boot.unity").And.Contain("null"));
            Assert.That(TestJobs.PlayModeRefusal(true, "Assets/Boot.unity"), Does.Contain("compile errors"), "compile errors first: they block any Play Mode");
        }

        [Test]
        public void StartRefusesPlayModeWithCompileErrorsOrAStartScene()
        {
            _runner.ScriptCompilationFailed = true;
            foreach (var mode in new[] { TestRunMode.PlayMode, TestRunMode.All })
                Assert.That(Assert.Throws<ToolException>(() => _jobs.Start("c", mode, null, null, 1800)).Message,
                    Is.EqualTo(TestJobs.PlayModeRefusal(true, null)), mode.ToString());
            _runner.ScriptCompilationFailed = false;
            _runner.PlayModeStartScene = "Assets/Boot.unity";
            foreach (var mode in new[] { TestRunMode.PlayMode, TestRunMode.All })
                Assert.That(Assert.Throws<ToolException>(() => _jobs.Start("c", mode, null, null, 1800)).Message,
                    Does.Contain("Assets/Boot.unity"), mode.ToString());
            Assert.That(_runner.Executed, Is.Empty);
            Assert.That(_jobs.Jobs, Is.Empty, "no job is left behind");

            _runner.ScriptCompilationFailed = true;
            var job = Start();
            Assert.That(job.CurrentPart.Guid, Is.EqualTo("g1"), "EditMode tests run on the assemblies that are loaded");
        }

        [Test]
        public void AllEndsAsErrorWhenPlayModeCannotStartAfterTheEditModePart()
        {
            var job = Start(TestRunMode.All);
            _runner.ScriptCompilationFailed = true; // a script saved during the EditMode part does not compile
            FinishPart(Result(3));
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(_runner.Executed.Count, Is.EqualTo(1));
            Assert.That(job.ResultText, Does.StartWith($"The PlayMode part was not started: {TestJobs.PlayModeRefusal(true, null)}"));
            Assert.That(job.ResultText, Does.Contain("EditMode — PASSED: 3 passed"), "the EditMode result is kept");

            SetUp();
            job = Start(TestRunMode.All);
            _runner.PlayModeStartScene = "Assets/Boot.unity";
            FinishPart(Result(3));
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(_runner.Executed.Count, Is.EqualTo(1));
            Assert.That(job.ResultText, Does.StartWith("The PlayMode part was not started: EditorSceneManager.playModeStartScene is set to Assets/Boot.unity"));
        }

        [Test]
        public void AllWaitsForACompilationBeforeThePlayModePart()
        {
            var job = Start(TestRunMode.All);
            _runner.IsCompiling = true;
            FinishPart(Result(3));
            Advance(5);
            _jobs.Tick();
            Assert.That(job.IsFinished, Is.False);
            Assert.That(_runner.Executed.Count, Is.EqualTo(1), "Play Mode cannot be entered while scripts compile");
            Assert.That(job.Parts[0].EndedEpoch, Is.EqualTo(351));

            _runner.Epoch++; // the compilation succeeded and reloaded the domain
            _runner.IsCompiling = false;
            _jobs.Tick();
            Assert.That(_runner.Executed.Select(e => e.mode), Is.EqualTo(new[] { TestMode.EditMode, TestMode.PlayMode }));
            Assert.That(job.Parts[0].EndedEpoch, Is.EqualTo(351), "the EditMode part ended before the wait");

            SetUp();
            job = Start(TestRunMode.All, timeoutSec: 10);
            _runner.IsCompiling = true;
            FinishPart(Result(3));
            Advance(11);
            _jobs.Tick();
            Assert.That(job.CancelRequested, Is.True, "the watchdog still runs while the part waits");
            Assert.That(_runner.Cancelled, Is.Empty, "the EditMode part has its result: nothing to cancel");
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Passed));
            Assert.That(_runner.Executed.Count, Is.EqualTo(1));
            Assert.That(job.ResultText, Does.EndWith("Note: timed out before the PlayMode part"));
        }

        // ---- size of the result -------------------------------------------------------------------------------------

        [Test]
        public void FailuresAreCappedPerPart()
        {
            var children = new List<ITestResultAdaptor>();
            for (var i = 0; i < 60; i++) children.Add(new FakeResult($"A.Fail{i}", TestStatus.Failed, new string('m', 5000), "at A.cs:1"));
            children.Add(new FakeResult("A.Pass", TestStatus.Passed));
            var result = TestReport.FromResult(new FakeResult("root", TestStatus.Failed, children: children.ToArray()));
            Assert.That(result.Counts.Failed, Is.EqualTo(60), "the counts are exact");
            Assert.That(result.Failures.Count, Is.EqualTo(TestReport.MaxFailures));
            Assert.That(result.Failures[0], Does.StartWith("A.Fail0\nmmm"));
            Assert.That(result.Failures[0], Does.Contain($"… (+{5000 - TestReport.MaxMessageChars} chars)\nat A.cs:1"));
            Assert.That(result.Failures[0].Length, Is.LessThan(TestReport.MaxMessageChars + 100));

            var job = Start();
            FinishPart(result);
            Assert.That(job.ResultText.Split(new[] { "✗ A.Fail" }, StringSplitOptions.None).Length - 1, Is.EqualTo(TestReport.MaxFailures));
            Assert.That(job.ResultText, Does.EndWith("\n\n+10 more failures not shown (only the first 50 of a part are kept); their names, " +
                                                     "to run them with filter: A.Fail50|A.Fail51|A.Fail52|A.Fail53|A.Fail54|A.Fail55|A.Fail56|" +
                                                     "A.Fail57|A.Fail58|A.Fail59"));
            Assert.That(NewJobs().Jobs.Single(j => j.Id == job.Id).CurrentPart.OmittedNames.Count, Is.EqualTo(10), "the names are stored");

            job = Start(TestRunMode.All);
            FinishPart(result);
            _runner.RunActive = true;
            FinishPart(Result(1));
            Assert.That(job.ResultText, Does.Contain("\n\n+10 more [EditMode] failures not shown (only the first 50 of a part are kept); their names"));

            // Beyond the name cap only a count; a job stored without names (older plugin) keeps the old hint.
            children.Clear();
            for (var i = 0; i < TestReport.MaxFailures + TestReport.MaxOmittedNames + 7; i++) children.Add(new FakeResult($"B.F{i}", TestStatus.Failed));
            var many = TestReport.FromResult(new FakeResult("root", TestStatus.Failed, children: children.ToArray()));
            Assert.That(many.OmittedNames.Count, Is.EqualTo(TestReport.MaxOmittedNames));
            job = Start();
            FinishPart(many);
            Assert.That(job.ResultText, Does.EndWith($"|B.F{TestReport.MaxFailures + TestReport.MaxOmittedNames - 1} (+7 more not named)"));

            var bare = Result(0, 3, failures: new[] { "A.F0" });
            job = Start();
            FinishPart(bare);
            Assert.That(job.ResultText, Does.EndWith("+2 more failures not shown (only the first 50 of a part are kept; narrow the filter to see them)"));
        }

        [Test]
        public void OmittedNamesAreEscapedForTheFilter()
        {
            var children = new List<ITestResultAdaptor>();
            for (var i = 0; i < TestReport.MaxFailures; i++) children.Add(new FakeResult($"A.Fail{i}", TestStatus.Failed));
            var omitted = new[] { @"A.Check(""a|b"")", @"A.Check(""c\"")", "A.Plain" };
            foreach (var name in omitted) children.Add(new FakeResult(name, TestStatus.Failed));
            var job = Start();
            FinishPart(TestReport.FromResult(new FakeResult("root", TestStatus.Failed, children: children.ToArray())));

            const string prefix = "to run them with filter: ";
            Assert.That(job.ResultText, Does.EndWith(prefix + @"A.Check(""a\|b"")|A.Check(""c\\"")|A.Plain"));
            var line = job.ResultText.Substring(job.ResultText.LastIndexOf(prefix, StringComparison.Ordinal) + prefix.Length);
            Assert.That(RunTestsTool.BuildFilters(line, null, TestMode.EditMode).Single().testNames, Is.EqualTo(omitted),
                "the line pasted into filter runs exactly these tests");
        }

        [Test]
        public void StackPathsAreRelativeToTheProject()
        {
            const string stack = "at A.B.Fail () [0x00001] in /Users/me/My Game/Assets/Tests/A.cs:21 \n" +
                                 "at NUnit.Framework.Assert.That () in <abc>:0\n" +
                                 "at C.D () in /Users/me/My Game/Packages/com.x/D.cs:3";
            var failure = TestReport.Failure("A.B.Fail", "boom", stack, "/Users/me/My Game");
            Assert.That(failure, Is.EqualTo("A.B.Fail\nboom\nat A.B.Fail () [0x00001] in Assets/Tests/A.cs:21 \n" +
                                             "at NUnit.Framework.Assert.That () in <abc>:0\nat C.D () in Packages/com.x/D.cs:3"));

            Assert.That(TestReport.StripProjectRoot(@"at X () in C:\Proj\Game\Assets\X.cs:5", @"C:\Proj\Game"), Is.EqualTo("at X () in Assets/X.cs:5"),
                "Windows paths, either separator");
            Assert.That(TestReport.StripProjectRoot("at X () in c:/proj/game/Assets/X.cs:5", "C:/Proj/Game/"), Is.EqualTo("at X () in Assets/X.cs:5"));
            Assert.That(TestReport.StripProjectRoot(@"at X () in D:\Other\X.cs:5", @"C:\Proj\Game"), Is.EqualTo(@"at X () in D:\Other\X.cs:5"),
                "a line without the root is kept as it is");
            Assert.That(TestReport.StripProjectRoot("/Users/me/Game2/Assets/X.cs", "/Users/me/Game"), Is.EqualTo("/Users/me/Game2/Assets/X.cs"),
                "only the whole folder");
            Assert.That(TestReport.Failure("A", null, "at /p/Assets/A.cs:1", null), Is.EqualTo("A\nat /p/Assets/A.cs:1"));
        }

        [Test]
        public void TruncateKeepsSurrogatePairsWhole()
        {
            Assert.That(TestReport.Truncate("abc", 3), Is.EqualTo("abc"));
            Assert.That(TestReport.Truncate(null, 3), Is.Null);
            Assert.That(TestReport.Truncate("abcdef", 3), Is.EqualTo("abc… (+3 chars)"));
            Assert.That(TestReport.Truncate("ab\U0001F600cd", 3), Is.EqualTo("ab… (+4 chars)"));
        }

        [Test]
        public void TheFailuresAreStoredOnceAndTheTextIsRebuiltFromThem()
        {
            var job = Start();
            FinishPart(Result(1, 1, failures: new[] { "A.Fail\nKE unique-failure-text" }));
            var text = Text(_jobs.Render(job.Id));

            Assert.That(_store.Json.Split(new[] { "unique-failure-text" }, StringSplitOptions.None).Length - 1, Is.EqualTo(1),
                "the store keeps the failures in the part only, not again in a result text");
            Assert.That(_store.Json, Does.Not.Contain("resultText"));

            var next = NewJobs(); // a domain reload
            Assert.That(Text(next.Render(job.Id)), Is.EqualTo(text), "the result reads the same in the new domain");
            Assert.That(next.Render(job.Id).IsError, Is.True);
        }

        [Test]
        public void AFinishedJobIsSerializedOnce()
        {
            var done = Start();
            FinishPart(Result(1));
            Assert.That(done.StoreJson(), Is.SameAs(done.StoreJson()), "cached: a finished job no longer changes");

            var running = Start();
            _jobs.OnRunStarted(2);
            var before = running.StoreJson();
            _jobs.OnTestFinished();
            Advance(1);
            _jobs.Tick();
            Assert.That(running.StoreJson(), Is.Not.EqualTo(before), "the active job is serialized afresh");
            var stored = Json.TryParseObject(_store.Json);
            Assert.That((string)stored["active"], Is.EqualTo(running.Id));
            Assert.That(stored["jobs"].Select(j => (string)j["id"]), Is.EqualTo(new[] { done.Id, running.Id }));
            Assert.That((int)stored["jobs"][1]["parts"][0]["finishedTests"], Is.EqualTo(1));
            Assert.That(Json.Serialize(stored["jobs"][0]), Is.EqualTo(done.StoreJson()));
        }

        // ---- the state machine --------------------------------------------------------------------------------------

        static TestJob MachineJob(TestRunMode mode = TestRunMode.EditMode, string phase = TestJobPhase.Running) => new TestJob
        {
            Id = "t00000001",
            Mode = mode,
            Phase = phase,
            StartedAt = T0,
            TimeoutSec = 1800,
            Parts = { new TestJobPart { Mode = mode == TestRunMode.PlayMode ? TestRunMode.PlayMode : TestRunMode.EditMode, Guid = "g1", StartedAt = T0 } },
        };

        static readonly TimeSpan Loaded = TimeSpan.FromMinutes(1);

        [Test]
        public void StepWaitsForTheRunToStopAndPlayModeToEnd()
        {
            var job = MachineJob();
            job.CurrentPart.Counts = new TestCounts { Passed = 1 };
            var at = T0.AddSeconds(5);
            Assert.That(TestJobMachine.Step(job, at, true, false, true, Loaded).Kind, Is.EqualTo(TestJobActionKind.Wait));
            Assert.That(TestJobMachine.Step(job, at, false, true, false, Loaded).Kind, Is.EqualTo(TestJobActionKind.Wait));

            var done = TestJobMachine.Step(job, at, false, false, false, Loaded);
            Assert.That(done.Kind, Is.EqualTo(TestJobActionKind.Finish));
            Assert.That(done.Status, Is.EqualTo(TestJobStatus.Passed));

            job.Mode = TestRunMode.All;
            Assert.That(TestJobMachine.Step(job, at, false, false, false, Loaded).Kind, Is.EqualTo(TestJobActionKind.StartNext));
            job.CurrentPart.Counts.Failed = 1;
            Assert.That(TestJobMachine.Step(job, at, false, false, false, Loaded).Kind, Is.EqualTo(TestJobActionKind.StartNext),
                "failed EditMode tests do not stop the PlayMode part");
            job.CancelRequested = true;
            var cancelled = TestJobMachine.Step(job, at, false, false, false, Loaded);
            Assert.That(cancelled.Kind, Is.EqualTo(TestJobActionKind.Finish));
            Assert.That(cancelled.Status, Is.EqualTo(TestJobStatus.Failed), "a cancel in finishing keeps the result");
        }

        [Test]
        public void StepFallsBackToNoResultOnlyAfterTheGrace()
        {
            var job = MachineJob();
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(0.5), false, false, null, Loaded).Kind, Is.EqualTo(TestJobActionKind.Wait),
                "right after Execute");
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(5), false, false, null, TimeSpan.FromSeconds(0.5)).Kind,
                Is.EqualTo(TestJobActionKind.Wait), "right after a domain load");

            var fallback = TestJobMachine.Step(job, T0.AddSeconds(5), false, false, null, Loaded);
            Assert.That(fallback.Kind, Is.EqualTo(TestJobActionKind.Finish));
            Assert.That(fallback.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(fallback.NoResult, Is.True);

            job.CancelRequested = true;
            job.CancelReason = TestJobs.CancelReason;
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(5), false, false, null, Loaded).Status, Is.EqualTo(TestJobStatus.Cancelled));
            job.CancelReason = TestJobs.TimeoutReason;
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(5), false, false, null, Loaded).Status, Is.EqualTo(TestJobStatus.TimedOut));

            // The PlayMode part of an "all" job starts long after the job: the grace counts from the part.
            job = MachineJob(TestRunMode.All);
            job.Parts.Add(new TestJobPart { Mode = TestRunMode.PlayMode, Guid = "g2", StartedAt = T0.AddSeconds(100) });
            job.Current = 1;
            job.Phase = TestJobPhase.Starting;
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(100.5), false, false, null, Loaded).Kind, Is.EqualTo(TestJobActionKind.Wait),
                "right after the part's Execute, though the job is 100 s old");
            var late = TestJobMachine.Step(job, T0.AddSeconds(102), false, false, null, Loaded);
            Assert.That(late.Kind, Is.EqualTo(TestJobActionKind.Finish));
            Assert.That(late.NoResult, Is.True);
        }

        [Test]
        public void StepTreatsSomeoneElsesRunAsOurRunEnded()
        {
            var job = MachineJob();
            job.CurrentPart.Counts = new TestCounts { Passed = 1 };
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(5), true, false, false, Loaded).Kind, Is.EqualTo(TestJobActionKind.Finish));
        }

        [Test]
        public void StepWithoutIsRunActiveGoesByTheResult()
        {
            var job = MachineJob();
            var at = T0.AddSeconds(60);
            Assert.That(TestJobMachine.Step(job, at, null, false, null, Loaded).Kind, Is.EqualTo(TestJobActionKind.Wait), "no fallback");
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(1801), null, false, null, Loaded).Kind, Is.EqualTo(TestJobActionKind.Cancel),
                "the watchdog still works");
            job.CurrentPart.Counts = new TestCounts { Passed = 1 };
            Assert.That(TestJobMachine.Step(job, at, null, false, null, Loaded).Kind, Is.EqualTo(TestJobActionKind.Finish));

            job = MachineJob();
            job.CurrentPart.Error = "An unexpected error happened while running tests; see get_logs level=error";
            var erred = TestJobMachine.Step(job, at, null, false, null, Loaded);
            Assert.That(erred.Kind, Is.EqualTo(TestJobActionKind.Finish), "an error without a summary is a result too");
            Assert.That(erred.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(erred.NoResult, Is.False);
        }

        [Test]
        public void StepWatchdogCancelsOnce()
        {
            foreach (var phase in new[] { TestJobPhase.Starting, TestJobPhase.Running, TestJobPhase.Finishing })
            {
                var job = MachineJob(phase: phase);
                var step = TestJobMachine.Step(job, T0.AddSeconds(1801), true, false, true, Loaded);
                Assert.That(step.Kind, Is.EqualTo(TestJobActionKind.Cancel), phase);
                Assert.That(step.Text, Is.EqualTo(TestJobs.TimeoutReason));
                job.CancelRequested = true;
                Assert.That(TestJobMachine.Step(job, T0.AddSeconds(1802), true, false, true, Loaded).Kind, Is.EqualTo(TestJobActionKind.Wait), phase);
            }
        }

        [Test]
        public void StepGivesUpOnAStuckCancelAndOnPlayModeLeftOn()
        {
            var job = MachineJob(phase: TestJobPhase.Cancelling);
            job.CancelRequested = true;
            job.CancelRequestedAt = T0.AddSeconds(10);
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(39), true, false, true, Loaded).Kind, Is.EqualTo(TestJobActionKind.Wait));
            var giveUp = TestJobMachine.Step(job, T0.AddSeconds(41), true, false, true, Loaded);
            Assert.That(giveUp.Kind, Is.EqualTo(TestJobActionKind.GiveUp));
            Assert.That(giveUp.Text, Is.EqualTo(TestJobMachine.CancelStuckText));

            job = MachineJob(TestRunMode.PlayMode);
            job.CurrentPart.Counts = new TestCounts { Passed = 1 };
            var first = TestJobMachine.Step(job, T0.AddSeconds(5), false, true, false, Loaded);
            Assert.That(first.Kind, Is.EqualTo(TestJobActionKind.Wait));
            Assert.That(first.PlayStuckSince, Is.EqualTo(T0.AddSeconds(5)), "set on the first sight");
            job.PlayStuckSince = first.PlayStuckSince;
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(15), false, true, false, Loaded).PlayStuckSince, Is.EqualTo(T0.AddSeconds(5)),
                "kept, not restarted");
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(15), true, true, true, Loaded).PlayStuckSince, Is.Null,
                "reset once the condition is gone");
            var stuck = TestJobMachine.Step(job, T0.AddSeconds(21), false, true, false, Loaded);
            Assert.That(stuck.Kind, Is.EqualTo(TestJobActionKind.GiveUp));
            Assert.That(stuck.Text, Does.Contain("set_play_mode stop"));

            job = MachineJob(phase: TestJobPhase.Finishing);
            job.CurrentPart.Counts = new TestCounts { Passed = 1 };
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(1000), true, false, true, Loaded).Kind, Is.EqualTo(TestJobActionKind.Wait),
                "a long cleanup without a cancel waits for the watchdog");
            job.CancelRequested = true;
            job.CancelRequestedAt = T0.AddSeconds(10);
            Assert.That(TestJobMachine.Step(job, T0.AddSeconds(39), true, false, true, Loaded).Kind, Is.EqualTo(TestJobActionKind.Wait));
            var hung = TestJobMachine.Step(job, T0.AddSeconds(41), true, false, true, Loaded);
            Assert.That(hung.Kind, Is.EqualTo(TestJobActionKind.GiveUp), "a cleanup that hangs after a cancel in finishing");
            Assert.That(hung.Text, Is.EqualTo(TestJobMachine.CleanupStuckText));
        }

        [Test]
        public void StepTimersSurviveADomainReload()
        {
            var job = MachineJob(phase: TestJobPhase.Cancelling);
            job.CancelRequested = true;
            job.CancelRequestedAt = T0.AddSeconds(100 - 29);
            var reloaded = TestJob.FromJson(JObject.Parse(Json.Serialize(job.ToJson())));
            var step = TestJobMachine.Step(reloaded, T0.AddSeconds(102), true, false, true, TimeSpan.Zero);
            Assert.That(step.Kind, Is.EqualTo(TestJobActionKind.GiveUp), "the 30 s count does not restart in the new domain");
        }

        // ---- the poller: watchdog and give-up -----------------------------------------------------------------------

        [Test]
        public void WatchdogInFinishingKeepsTheResultAndSkipsThePlayModePart()
        {
            var job = Start(TestRunMode.All, timeoutSec: 10);
            _jobs.OnRunStarted(1);
            _jobs.OnRunFinished(() => Result(1));
            Advance(11);
            _jobs.Tick();
            Assert.That(job.CancelRequested, Is.True);
            Assert.That(_runner.Cancelled, Is.Empty, "no CancelTestRun once the part has its result");

            _runner.RunActive = false;
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Passed));
            Assert.That(_runner.Executed.Count, Is.EqualTo(1));
            Assert.That(job.ResultText, Does.EndWith("Note: timed out before the PlayMode part"));
        }

        [Test]
        public void ACleanupThatHangsAfterACancelIsGivenUp()
        {
            var job = Start(TestRunMode.PlayMode);
            _jobs.OnRunStarted(1);
            _jobs.OnRunFinished(() => Result(1));
            Assert.That(_jobs.BeginCancel(job.Id, false), Is.Null);
            Assert.That(_runner.Cancelled, Is.Empty);
            Advance(31);
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(job.GivenUp, Is.True);
            Assert.That(job.ResultText, Does.StartWith(TestJobMachine.CleanupStuckText));
            Assert.That(_jobs.ActiveJobId, Is.Null, "the tools are no longer busy");

            Assert.That(Text(_jobs.BeginCancel(job.Id, false)), Does.Contain("cancelled it again"));
            Assert.That(_runner.Cancelled, Is.EqualTo(new[] { "g1" }), "now an explicit cancel_job may cut the cleanup short");
        }

        [Test]
        public void WatchdogCancelsARunningPart()
        {
            var job = Start(TestRunMode.PlayMode, timeoutSec: 10);
            _jobs.OnRunStarted(4);
            Advance(11);
            _jobs.Tick();
            Assert.That(_runner.Cancelled, Is.EqualTo(new[] { "g1" }));
            Assert.That(job.Phase, Is.EqualTo(TestJobPhase.Cancelling));
            Assert.That(job.CancelReason, Is.EqualTo(TestJobs.TimeoutReason));
            Assert.That(_runner.RunnerLookups, Is.EqualTo(0), "only an EditMode part has a runner to dispose");

            _runner.RunActive = false;
            Advance(2);
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.TimedOut));
            Assert.That(job.ResultText, Is.EqualTo("Timed out after 10 s; the run was cancelled"));
        }

        [Test]
        public void GiveUpReleasesTheJobAndCancelJobRetries()
        {
            var job = Start(TestRunMode.PlayMode);
            _jobs.OnRunStarted(4);
            Assert.That(_jobs.BeginCancel(job.Id, false), Is.Null);
            Advance(31);
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(job.GivenUp, Is.True);
            Assert.That(job.ResultText, Does.StartWith(TestJobMachine.CancelStuckText));
            Assert.That(_jobs.ActiveJobId, Is.Null);
            var reply = _jobs.CancelReply(job.Id);
            Assert.That(reply.IsError, Is.True);
            Assert.That((string)HeaderOf(reply)["status"], Is.EqualTo("error"));

            var busy = Assert.Throws<ToolBusyException>(() => _jobs.Start("c2", TestRunMode.EditMode, null, null, 1800));
            Assert.That(busy.Message, Does.Contain($"cancel_job {job.Id}"));

            var again = _jobs.BeginCancel(job.Id, false);
            Assert.That(again, Is.Not.Null);
            Assert.That(_runner.Cancelled.Count, Is.EqualTo(2), "a given-up job whose run still goes is cancelled again");
            Assert.That(Text(again), Does.Contain("cancelled it again"));
            Assert.That(Text(again), Does.Not.Contain("check with run_tests"), "run_tests is not a read-only check");

            _runner.CancelResult = false;
            Assert.That(Text(_jobs.BeginCancel(job.Id, false)), Does.Contain("the Test Framework is already cancelling it"),
                "CancelTestRun answers false for a run it is cancelling already");

            // That run ended, and someone started another one in the Test Runner window: it is not ours to cancel.
            _runner.Running = false;
            var cancels = _runner.Cancelled.Count;
            Assert.That(Text(_jobs.BeginCancel(job.Id, false)), Is.EqualTo($"Job {job.Id} already finished: error"));
            Assert.That(_runner.Cancelled.Count, Is.EqualTo(cancels));
            busy = Assert.Throws<ToolBusyException>(() => _jobs.Start("c3", TestRunMode.EditMode, null, null, 1800));
            Assert.That(busy.Message, Does.Not.Contain(job.Id), "the busy run is not the given-up one");
        }

        // ---- callbacks ----------------------------------------------------------------------------------------------

        [Test]
        public void CallbacksWithoutAnActiveJobChangeNothing()
        {
            var saves = _store.Saves;
            _jobs.OnRunStarted(3);
            _jobs.OnTestFinished();
            _jobs.OnRunFinished(() => throw new AssertionException("must not format a run that is not ours"));
            _jobs.OnError("x");
            _jobs.Flush();
            Assert.That(_store.Saves, Is.EqualTo(saves));
        }

        [Test]
        public void CallbacksIgnoreForeignRunsAndKeepCancelling()
        {
            var job = Start();
            _runner.Running = false;
            _jobs.OnRunFinished(() => throw new AssertionException("must not format a foreign run"));
            Assert.That(job.CurrentPart.Counts, Is.Null);

            _runner.Running = true;
            _jobs.RequestCancel(job, TestJobs.CancelReason);
            _jobs.OnRunStarted(3);
            Assert.That(job.Phase, Is.EqualTo(TestJobPhase.Cancelling), "RunStarted after a cancel keeps the 30 s rule");
            Assert.That(job.CurrentPart.TotalTests, Is.EqualTo(3));
        }

        [Test]
        public void CallbacksAreIgnoredWhileAnotherRunGoesBesideOurs()
        {
            var job = Start(TestRunMode.PlayMode);
            _jobs.OnRunStarted(2);
            _runner.OtherRun = true; // TestRunnerApi.Execute from run_csharp
            _jobs.OnRunStarted(9);
            _jobs.OnTestFinished();
            _jobs.OnError("An unexpected error happened while running tests.");
            _jobs.OnRunFinished(() => throw new AssertionException("must not format a run that cannot be told apart"));
            Assert.That(job.Phase, Is.EqualTo(TestJobPhase.Running));
            Assert.That(job.CurrentPart.TotalTests, Is.EqualTo(2));
            Assert.That(job.CurrentPart.FinishedTests, Is.EqualTo(0));
            Assert.That(job.CurrentPart.Error, Is.Null);
            Assert.That(job.CurrentPart.Overlapped, Is.True);

            _runner.RunActive = false;
            Advance(2);
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(job.ResultText, Does.Contain("Note: another Test Framework run went at the same time"));
        }

        [Test]
        public void ExitingPlayModeDuringThePlayModePartIsReportedAsAborted()
        {
            var job = Start(TestRunMode.PlayMode);
            _jobs.OnRunStarted(2);
            _runner.IsPlaying = false;
            _jobs.OnError("An unexpected error happened while running tests.");
            Assert.That(job.CurrentPart.Error, Is.EqualTo(TestReport.AbortedText));
        }

        // ---- cancel -------------------------------------------------------------------------------------------------

        [Test]
        public void RequestCancelCallsTheTestFrameworkOnceAndOnlyBeforeTheResult()
        {
            var job = Start();
            _jobs.OnRunStarted(3);
            Assert.That(_jobs.RequestCancel(job, TestJobs.CancelReason), Is.True);
            Assert.That(_runner.Cancelled, Is.EqualTo(new[] { "g1" }));
            Assert.That(_runner.RunnerLookups, Is.EqualTo(1), "the EditMode runner is taken before the cancel");
            Assert.That(job.Phase, Is.EqualTo(TestJobPhase.Cancelling));
            Assert.That(job.CancelRequestedAt, Is.EqualTo(_now));
            Assert.That(_jobs.RequestCancel(job, TestJobs.CancelReason), Is.False);
            Assert.That(_jobs.BeginCancel(job.Id, true), Is.Null);
            Assert.That(_runner.Cancelled.Count, Is.EqualTo(1), "a resumed cancel_job does not cancel again");

            _runner.RunActive = false;
            Advance(2);
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Cancelled));
            Assert.That(_runner.Disposed, Is.EqualTo(new[] { _runner.Runner }), "the cancelled EditMode runner is disposed");

            SetUp();
            job = Start();
            _jobs.OnRunFinished(() => Result(1));
            Assert.That(_jobs.RequestCancel(job, TestJobs.CancelReason), Is.False);
            Assert.That(_runner.Cancelled, Is.Empty, "in finishing a cancel would skip the cleanup");
            Assert.That(job.CancelRequested, Is.True);
        }

        [Test]
        public void CancelJobAnswers()
        {
            var job = Start();
            _jobs.OnRunStarted(3);
            Assert.That(_jobs.BeginCancel(job.Id, false), Is.Null);
            var pending = _jobs.CancelReply(job.Id);
            Assert.That(pending.IsError, Is.False, "the cancel was accepted");
            Assert.That(Text(pending), Does.Contain("Cancel requested; the run is still cleaning up"));
            Assert.That((string)HeaderOf(pending)["phase"], Is.EqualTo("cancelling"));

            _runner.RunActive = false;
            Advance(2);
            _jobs.Tick();
            var done = _jobs.CancelReply(job.Id);
            Assert.That(done.IsError, Is.True);
            Assert.That((string)HeaderOf(done)["status"], Is.EqualTo("cancelled"));

            var already = _jobs.BeginCancel(job.Id, false);
            Assert.That(already.IsError, Is.False);
            Assert.That(Text(already), Is.EqualTo($"Job {job.Id} already finished: cancelled"));
            Assert.That(_jobs.BeginCancel(job.Id, true), Is.Null, "a resumed call answers with the result");
        }

        // ---- storage ------------------------------------------------------------------------------------------------

        [Test]
        public void JobRoundTripsThroughJson()
        {
            var job = MachineJob(TestRunMode.All, TestJobPhase.Cancelling);
            job.CallId = "7";
            job.Filter = "A|B";
            job.Category = "Fast";
            job.CancelRequested = true;
            job.CancelReason = TestJobs.TimeoutReason;
            job.CancelRequestedAt = T0.AddSeconds(3);
            job.PlayStuckSince = T0.AddSeconds(4);
            job.GivenUp = true;
            job.FinishedAt = T0.AddSeconds(9);
            job.CurrentPart.Counts = new TestCounts { Passed = 1, Failed = 2, Skipped = 3, Inconclusive = 4 };
            job.CurrentPart.Failures.Add("A.B\nmessage");
            job.CurrentPart.EndedEpoch = 352;
            job.CurrentPart.TotalTests = 10;
            job.CurrentPart.Cancelled = true;
            job.CurrentPart.Overlapped = true;
            job.Headline = "headline";
            job.Notes.Add("Note: n");

            var json = job.ToJson();
            var back = TestJob.FromJson(JObject.Parse(Json.Serialize(json)));
            Assert.That(JToken.DeepEquals(back.ToJson(), json), Is.True, Json.Serialize(back.ToJson()));
            Assert.That(back.CancelRequestedAt, Is.EqualTo(job.CancelRequestedAt));
            Assert.That(back.PlayStuckSince, Is.EqualTo(job.PlayStuckSince));
            Assert.That(back.GivenUp, Is.True);
            Assert.That(back.Headline, Is.EqualTo("headline"));
            Assert.That(back.Notes, Is.EqualTo(new[] { "Note: n" }));
        }

        [Test]
        public void ActiveJobSurvivesANewInstance()
        {
            var job = Start();
            _jobs.OnRunStarted(3);
            _jobs.OnTestFinished();
            _jobs.Flush(); // beforeAssemblyReload

            _ticking.Clear();
            var next = NewJobs();
            Assert.That(next.ActiveJobId, Is.EqualTo(job.Id));
            Assert.That(next.Active.CurrentPart.FinishedTests, Is.EqualTo(1));
            Assert.That(_ticking, Is.EqualTo(new[] { true }), "the poller restarts in the new domain");
            Assert.That(_runner.CallbackRegistrations, Is.EqualTo(2), "callbacks are registered once per domain");
        }

        [Test]
        public void AJobThatCannotBeReadIsDropped()
        {
            // As stored by another version of the plugin: SessionState outlives a package update.
            _store.Json = "{\"active\":\"t00000001\",\"jobs\":[" +
                          "{\"id\":\"t00000001\",\"status\":\"running\",\"parts\":[{\"failures\":[{\"name\":\"A\"}]}]}," +
                          "{\"id\":\"t00000002\",\"status\":\"passed\",\"current\":\"abc\"}," +
                          "{\"id\":\"t00000003\",\"status\":\"passed\"}]}";
            var jobs = NewJobs();
            Assert.That(jobs.Jobs.Select(j => j.Id), Is.EqualTo(new[] { "t00000003" }));
            Assert.That(jobs.ActiveJobId, Is.Null);
        }

        [Test]
        public void FinishedTestsAreSavedAtMostOnceASecond()
        {
            Start();
            _jobs.OnRunStarted(100);
            var saves = _store.Saves;
            for (var i = 0; i < 100; i++) _jobs.OnTestFinished();
            Assert.That(_store.Saves, Is.EqualTo(saves));
            Advance(0.5);
            _jobs.Tick();
            Assert.That(_store.Saves, Is.EqualTo(saves));
            Advance(0.5);
            _jobs.Tick();
            Assert.That(_store.Saves, Is.EqualTo(saves + 1));
            Assert.That((int)JObject.Parse(_store.Json)["jobs"][0]["parts"][0]["finishedTests"], Is.EqualTo(100));
        }

        [Test]
        public void FindWithoutAnIdAndEviction()
        {
            Assert.That(Assert.Throws<ToolException>(() => _jobs.Find(null)).Message, Is.EqualTo("No test jobs in this Editor session"));
            Assert.That(Assert.Throws<ToolException>(() => _jobs.Find("tdeadbeef")).Message, Is.EqualTo(
                "Unknown test job 'tdeadbeef' (finished jobs are kept for 30 min, at most the 10 latest, and are lost when the Editor restarts)"));

            var ids = new List<string>();
            for (var i = 0; i < 12; i++)
            {
                ids.Add(Start().Id);
                FinishPart(Result(1));
                Advance(1);
            }
            Assert.That(_jobs.Find(null).Id, Is.EqualTo(ids.Last()), "no active job: the latest finished one");
            Assert.That(_jobs.Jobs.Count, Is.EqualTo(10));
            Assert.Throws<ToolException>(() => _jobs.Find(ids[0]));

            var active = Start();
            Assert.That(_jobs.Find(null), Is.SameAs(active));
            Assert.That(_jobs.Jobs.Count(j => !j.IsFinished), Is.EqualTo(1));

            Advance(31 * 60);
            Assert.Throws<ToolException>(() => _jobs.Find(ids.Last()), "kept for 30 min after finishing");
            Assert.That(_jobs.Find(active.Id), Is.SameAs(active), "the active job is never evicted");
        }

        // ---- tools --------------------------------------------------------------------------------------------------

        [Test]
        public void WaitIsCutAndCountedFromTheCallStart()
        {
            Assert.That(RunTestsTool.ClampWaitSec(0), Is.EqualTo(0));
            Assert.That(RunTestsTool.ClampWaitSec(21), Is.EqualTo(20));
            Assert.Throws<InvalidParamsException>(() => RunTestsTool.ClampWaitSec(-1));
            Assert.That(RunTestsTool.RemainingMs(20, T0, T0.AddSeconds(5)), Is.EqualTo(15000));
            Assert.That(RunTestsTool.RemainingMs(20, T0, T0.AddSeconds(25)), Is.EqualTo(0), "a resumed call past its budget answers at once");
        }

        [Test]
        public void RunTestsAnswersAFinishedJobAsGetJobAndARunningOneWithTheStart()
        {
            var job = Start();
            var running = RunTestsTool.RunTestsAnswer(_jobs, job.Id);
            Assert.That(Text(running), Is.EqualTo(Text(_jobs.StartResponse(job.Id))));
            Assert.That(running.IsError, Is.False);

            FinishPart(Result(1, 1, failures: new[] { "A.Fail" }));
            var finished = RunTestsTool.RunTestsAnswer(_jobs, job.Id);
            var get = _jobs.Render(job.Id);
            Assert.That(Text(finished), Is.EqualTo(Text(get)));
            Assert.That(finished.IsError, Is.EqualTo(get.IsError));
            Assert.That(finished.IsError, Is.True);
        }

        [Test]
        public void BusyReasonNamesTheJob()
        {
            Assert.That(TestJobs.BusyReason(null), Is.Null);
            Assert.That(TestJobs.BusyReason("t12345678"), Does.Contain("job t12345678").And.Contain("get_job").And.Contain("cancel_job"));
        }

        // ---- the texts ----------------------------------------------------------------------------------------------

        [Test]
        public void HeaderOfARunningJob()
        {
            var job = Start(TestRunMode.All);
            FinishPart(Result(1));
            _runner.RunActive = true;
            _jobs.OnRunStarted(12);
            for (var i = 0; i < 7; i++) _jobs.OnTestFinished();
            _runner.IsPlaying = true;
            _runner.IsPaused = true;
            Advance(41.24);
            var answer = _jobs.Render(job.Id);
            Assert.That(answer.IsError, Is.False);
            var header = HeaderOf(answer);
            Assert.That(Json.Serialize(header), Is.EqualTo(
                $"{{\"jobId\":\"{job.Id}\",\"status\":\"running\",\"mode\":\"all\",\"part\":\"playMode\",\"phase\":\"running\",\"elapsedSec\":41.2," +
                "\"finishedTests\":7,\"totalTests\":12,\"paused\":true,\"timeoutSec\":1800}"));
        }

        [Test]
        public void PausedIsShownBeforeRunStartedAndOnlyInPlayMode()
        {
            _runner.IsPaused = true; // the Pause toggle left on in Edit Mode
            var job = Start(TestRunMode.PlayMode);
            Assert.That(HeaderOf(_jobs.Render(job.Id))["paused"], Is.Null, "not in Play Mode yet");
            _runner.IsPlaying = true; // Play Mode entered paused: RunStarted never comes
            var header = HeaderOf(_jobs.Render(job.Id));
            Assert.That((string)header["phase"], Is.EqualTo("starting"));
            Assert.That((bool?)header["paused"], Is.True);
            Assert.That(Text(_jobs.Render(job.Id)), Does.EndWith("\n\n" + TestJobs.PausedText));
            Assert.That(TestJobs.PausedText, Does.Contain("set_play_mode resume").And.Contain("cancel_job"));

            _jobs.RequestCancel(job, TestJobs.CancelReason);
            Assert.That(HeaderOf(_jobs.Render(job.Id))["paused"], Is.Null, "a cancel runs in Editor updates, a pause does not stop it");
            Assert.That(Text(_jobs.CancelReply(job.Id)), Does.EndWith("Cancel requested; the run is still cleaning up — poll get_job for the result"));

            SetUp();
            job = Start(TestRunMode.EditMode);
            _runner.IsPlaying = true;
            _runner.IsPaused = true;
            Assert.That(HeaderOf(_jobs.Render(job.Id))["paused"], Is.Null, "EditMode tests do not run in player frames");
            Assert.That(Text(_jobs.Render(job.Id)), Does.EndWith("Still running; call get_job again (cancel_job stops the run)"));
        }

        [Test]
        public void TheHeaderTellsWhichRunItIs()
        {
            var job = _jobs.Start("c", TestRunMode.EditMode, "My.Tests", "Fast", 1800);
            _runner.RunActive = true;
            Advance(3);
            var running = HeaderOf(_jobs.Render(job.Id));
            Assert.That((string)running["filter"], Is.EqualTo("My.Tests"));
            Assert.That((string)running["category"], Is.EqualTo("Fast"));
            Assert.That((double)running["elapsedSec"], Is.EqualTo(3), "how long ago it started");
            Assert.That(running["finishedAgoSec"], Is.Null);

            FinishPart(Result(1));
            Advance(125.04);
            var finished = HeaderOf(_jobs.Render(job.Id));
            Assert.That(Json.Serialize(finished), Is.EqualTo(
                $"{{\"jobId\":\"{job.Id}\",\"status\":\"passed\",\"mode\":\"editMode\",\"filter\":\"My.Tests\",\"category\":\"Fast\"," +
                "\"elapsedSec\":3.0,\"finishedAgoSec\":125.0,\"counts\":{\"passed\":1,\"failed\":0,\"skipped\":0,\"inconclusive\":0}}"));
            Assert.That(HeaderOf(_jobs.Render(Start().Id))["filter"], Is.Null, "no filter: no field");
        }

        [Test]
        public void NothingMatchedHintsAtTheMode()
        {
            var job = Start(filter: "My.PlayTests");
            FinishPart(Result(0));
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Passed));
            Assert.That(job.ResultText, Is.EqualTo("No EditMode tests matched (PlayMode tests need mode=playMode or mode=all; tests in an " +
                                                   "assembly whose includePlatforms leaves out Editor are not loaded in the Editor and run in no mode)"));

            job = Start(TestRunMode.PlayMode, "My.EditTests");
            FinishPart(Result(0));
            Assert.That(job.ResultText, Does.StartWith("No PlayMode tests matched (EditMode tests need mode=editMode or mode=all; tests in an assembly whose includePlatforms"));

            job = Start();
            FinishPart(Result(0));
            Assert.That(job.ResultText, Is.EqualTo("No EditMode tests matched"));

            job = Start(TestRunMode.All);
            FinishPart(Result(0));
            _runner.RunActive = true;
            FinishPart(Result(0));
            Assert.That(job.ResultText, Is.EqualTo("No tests matched (EditMode, PlayMode)"));
        }

        [Test]
        public void NotesAndPlayModeMarks()
        {
            _runner.Leftovers.Add("Assets/InitTestScene1234.unity");
            var job = Start(TestRunMode.PlayMode);
            FinishPart(Result(2));
            Assert.That(job.ResultText, Does.Contain("PlayMode — PASSED: 2 passed, 0 failed, 0 skipped in 0.50 s (wall 0.0 s, Play Mode without domain reload)"));
            Assert.That(job.ResultText, Does.EndWith("\n\nNote: Assets/InitTestScene1234.unity was left behind"));

            _runner.Leftovers.Clear();
            _runner.AsEditMode = true;
            job = Start(TestRunMode.PlayMode);
            FinishPart(Result(1));
            Assert.That(job.ResultText, Does.Contain("Note: runPlayModeTestAsEditModeTest is on"));

            _runner.AsEditMode = false;
            job = Start();
            _jobs.OnRunFinished(() => Result(1));
            _jobs.RequestCancel(job, TestJobs.CancelReason);
            _runner.RunActive = false;
            _jobs.Tick();
            Assert.That(job.ResultText, Does.Not.Contain("Note:"), "no PlayMode part was ahead");
        }

        [Test]
        public void ErrorTimeoutAndFallbackTexts()
        {
            var job = Start(TestRunMode.PlayMode);
            _jobs.OnRunStarted(1);
            _runner.IsPlaying = true;
            _jobs.OnError("An unexpected error happened while running tests.");
            _runner.IsPlaying = false;
            _runner.RunActive = false;
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(job.ResultText, Is.EqualTo("PlayMode — ERROR: An unexpected error happened while running tests; see get_logs level=error"));

            job = Start();
            _runner.RunActive = false;
            Advance(2);
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.Error));
            Assert.That(job.ResultText, Is.EqualTo(TestReport.FallbackText));

            job = Start(TestRunMode.All, timeoutSec: 10);
            FinishPart(Result(3, 1, failures: new[] { "A.Fail" }));
            _runner.RunActive = true;
            _jobs.OnRunStarted(5);
            Advance(11);
            _jobs.Tick();
            Assert.That(_runner.Cancelled.Last(), Is.EqualTo(job.CurrentPart.Guid));
            _runner.RunActive = false;
            Advance(1);
            _jobs.Tick();
            Assert.That(job.Status, Is.EqualTo(TestJobStatus.TimedOut));
            Assert.That(job.ResultText, Does.StartWith("Timed out after 10 s; the run was cancelled\nEditMode — FAILED: 3 passed, 1 failed"));
            Assert.That(job.ResultText, Does.Contain("✗ [EditMode] A.Fail"));
            Assert.That(_jobs.Render(job.Id).IsError, Is.True);
        }

        /// <summary>A node of the tree RunStarted gets; TestCaseCount stays the unfiltered NUnit count.</summary>
        sealed class FakeTest : ITestAdaptor
        {
            public FakeTest(bool suite, int unfilteredCount, params ITestAdaptor[] children)
            {
                IsSuite = suite;
                TestCaseCount = unfilteredCount;
                Children = children;
            }

            public string Id => "";
            public string Name => "";
            public string FullName => "";
            public int TestCaseCount { get; }
            public bool HasChildren => Children.Any();
            public bool IsSuite { get; }
            public IEnumerable<ITestAdaptor> Children { get; }
            public ITestAdaptor Parent => null;
            public int TestCaseTimeout => 0;
            public NUnit.Framework.Interfaces.ITypeInfo TypeInfo => null;
            public NUnit.Framework.Interfaces.IMethodInfo Method => null;
            public object[] Arguments => null;
            public string[] Categories => Array.Empty<string>();
            public bool IsTestAssembly => false;
            public RunState RunState => RunState.Runnable;
            public string Description => "";
            public string SkipReason => "";
            public string ParentId => "";
            public string ParentFullName => "";
            public string UniqueName => "";
            public string ParentUniqueName => "";
            public int ChildIndex => -1;
            public TestMode TestMode => TestMode.EditMode;
        }

        /// <summary>A node of the result tree RunFinished gets.</summary>
        sealed class FakeResult : ITestResultAdaptor
        {
            public FakeResult(string fullName, TestStatus status, string message = null, string stack = null, ITestResultAdaptor[] children = null)
            {
                FullName = fullName;
                TestStatus = status;
                Message = message;
                StackTrace = stack;
                Children = children ?? Array.Empty<ITestResultAdaptor>();
                Test = new FakeTest(children != null, 0);
            }

            public ITestAdaptor Test { get; }
            public string Name => FullName;
            public string FullName { get; }
            public string ResultState => TestStatus.ToString();
            public TestStatus TestStatus { get; }
            public double Duration => 0.5;
            public DateTime StartTime => default;
            public DateTime EndTime => default;
            public string Message { get; }
            public string StackTrace { get; }
            public int AssertCount => 0;
            public int FailCount => 0;
            public int PassCount => 0;
            public int SkipCount => 0;
            public int InconclusiveCount => 0;
            public bool HasChildren => Children.Any();
            public IEnumerable<ITestResultAdaptor> Children { get; }
            public string Output => "";
            public NUnit.Framework.Interfaces.TNode ToXml() => null;
        }

        [Test]
        public void TotalTestsCountsTheLeavesLeftByTheFilter()
        {
            // An assembly of 170 tests, filtered down to one fixture with two tests and an empty suite.
            var tree = new FakeTest(true, 170,
                new FakeTest(true, 170,
                    new FakeTest(true, 2, new FakeTest(false, 1), new FakeTest(false, 1)),
                    new FakeTest(true, 5)));
            Assert.That(EditorTestRunner.CountLeaves(tree), Is.EqualTo(2));
            Assert.That(EditorTestRunner.CountLeaves(new FakeTest(true, 170)), Is.EqualTo(0));
            Assert.That(EditorTestRunner.CountLeaves(null), Is.EqualTo(0));
        }
    }
}
