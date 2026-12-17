using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using Debug = UnityEngine.Debug;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>Where the job list is kept: SessionState in the Editor, memory in unit tests.</summary>
    internal interface ITestJobStore
    {
        string Load();
        void Save(string json);
    }

    internal sealed class SessionStateJobStore : ITestJobStore
    {
        readonly string _key;

        public SessionStateJobStore(string key) => _key = key;

        public string Load() => SessionState.GetString(_key, "");

        public void Save(string json) => SessionState.SetString(_key, json);
    }

    /// <summary>Everything <see cref="TestJobs"/> needs from the Test Framework and the Editor, so tests can fake it.</summary>
    internal interface ITestRunnerFacade
    {
        /// <summary>Starts a run and returns its guid.</summary>
        string Execute(TestMode mode, Filter[] filters);

        bool CancelTestRun(string guid);

        /// <summary>Any run (ours or not) is going; null when the internal method is missing.</summary>
        bool? IsRunActive();

        /// <summary>The run with this guid is going; null when the internal method is missing.</summary>
        bool? IsRunning(string guid);

        /// <summary>A run other than the one with this guid is going (TestRunnerApi.Execute does not refuse a second run); null when unknown.</summary>
        bool? OtherRunActive(string guid);

        object EditModeRunnerOf(string guid);
        void DisposeEditModeRunner(object runner);

        /// <summary>EditorApplication.isPlayingOrWillChangePlaymode.</summary>
        bool IsPlaying { get; }

        bool IsPaused { get; }
        bool IsCompiling { get; }

        /// <summary>EditorUtility.scriptCompilationFailed: Unity refuses to enter Play Mode.</summary>
        bool ScriptCompilationFailed { get; }

        /// <summary>EditorSceneManager.playModeStartScene (its asset path), or null when it is not set.</summary>
        string PlayModeStartScene { get; }

        /// <summary>The plugin's domain epoch: it grows with every domain reload.</summary>
        int Epoch { get; }

        /// <summary>Why the scenes do not allow a run (unsaved changes), or null.</summary>
        string CheckScenes();

        /// <summary>Bootstrap scenes of the Test Framework (Assets/InitTestScene….unity) that exist now.</summary>
        IReadOnlyList<string> LeftoverBootstrapScenes();

        /// <summary>PlayerSettings.runPlayModeTestAsEditModeTest; null when unknown.</summary>
        bool? PlayModeRunsAsEditMode { get; }

        /// <summary>Registers the Test Framework callbacks (once per domain).</summary>
        void RegisterCallbacks();

        /// <summary>A test method of a loaded assembly has exactly this full name (Namespace.Class.Method).</summary>
        bool IsTestName(string fullName);
    }

    /// <summary>What ping shows of the active job; immutable, as the socket threads read it.</summary>
    internal sealed class ActiveTestJobInfo
    {
        public ActiveTestJobInfo(string id, string mode, string phase)
        {
            Id = id;
            Mode = mode;
            Phase = phase;
        }

        public string Id { get; }
        public string Mode { get; }
        public string Phase { get; }

        public JObject ToJson() => new JObject { ["jobId"] = Id, ["mode"] = Mode, ["phase"] = Phase };
    }

    /// <summary>
    /// The run_tests jobs: the model in memory, a JSON copy in the store. A poller
    /// (<see cref="Tick"/> on every Editor update while a job is active) moves the job on, so it advances without any
    /// MCP call and across domain reloads; the Test Framework callbacks only record what happened. Tools use
    /// <see cref="Current"/>; unit tests build their own instance with fakes and never touch Current.
    /// </summary>
    internal sealed class TestJobs
    {
        public const string StoreKey = "Kensei.UnityMcp.TestJobs";
        public const int DefaultTimeoutSec = 1800;
        public const string TimeoutReason = "timeout";
        public const string CancelReason = "cancel";

        static readonly TimeSpan Retention = TimeSpan.FromMinutes(30);
        const int MaxFinished = 10;
        static readonly TimeSpan CounterFlushInterval = TimeSpan.FromSeconds(1);

        readonly ITestJobStore _store;
        readonly ITestRunnerFacade _runner;
        readonly Func<DateTime> _clock;
        readonly Action<bool> _setTicking;
        readonly List<TestJob> _jobs = new List<TestJob>();
        DateTime _loadedAt;
        DateTime _lastSave;
        bool _countersDirty;
        bool _ticking;
        string _tickFailedFor;
        // The EditMode runner of a cancelled part: the Test Framework skips its disposal (see FinishJob). Memory only.
        object _editModeRunner;

        public TestJobs(ITestJobStore store, ITestRunnerFacade runner, Func<DateTime> clock, Action<bool> setTicking = null)
        {
            _store = store;
            _runner = runner;
            _clock = clock;
            _setTicking = setTicking;
        }

        /// <summary>The Editor's instance, created by the plugin on every domain load.</summary>
        public static TestJobs Current { get; set; }

        /// <summary>The active job, a direct reference: the poller reads it every Editor update.</summary>
        public TestJob Active { get; private set; }

        public string ActiveJobId => Active?.Id;

        /// <summary>The active job for ping (bridge status and timeout diagnoses); updated on every save. Any thread.</summary>
        public ActiveTestJobInfo ActiveInfo => _activeInfo;

        volatile ActiveTestJobInfo _activeInfo;

        public IReadOnlyList<TestJob> Jobs => _jobs;

        /// <summary>The Editor's instance: SessionState, the real Test Framework, EditorApplication.update and KeepAwake.</summary>
        public static TestJobs ForEditor()
        {
            TestJobs jobs = null;
            IDisposable awake = null;
            jobs = new TestJobs(new SessionStateJobStore(StoreKey), new EditorTestRunner(), () => DateTime.UtcNow, on =>
            {
                if (on)
                {
                    EditorApplication.update += jobs.TickSafely;
                    // Without an MCP call nothing else keeps an unfocused Editor ticking.
                    awake = MainThread.KeepAwake();
                }
                else
                {
                    EditorApplication.update -= jobs.TickSafely;
                    awake?.Dispose();
                    awake = null;
                }
            });
            return jobs;
        }

        /// <summary>Main thread, on every domain load, after MainThread.Start.</summary>
        public void Initialize()
        {
            _loadedAt = _clock();
            _lastSave = _loadedAt;
            Load();
            Publish();
            _runner.RegisterCallbacks();
            SetTicking(ActiveJobId != null);
        }

        /// <summary>Before a domain reload and on quit.</summary>
        public void Shutdown()
        {
            Flush();
            SetTicking(false);
        }

        /// <summary>Writes the test counters kept in memory only.</summary>
        public void Flush()
        {
            if (_countersDirty) Save();
        }

        public static string BusyReason(string activeJobId) => activeJobId == null
            ? null
            : $"A test run is in progress (job {activeJobId}); wait with get_job or stop it with cancel_job";

        /// <summary>Refuses a tool that would break the active test run (set_play_mode, recompile, scene switches).</summary>
        public static void ThrowIfBusy()
        {
            var reason = BusyReason(Current?.ActiveJobId);
            if (reason != null) throw new ToolBusyException(reason);
        }

        // ---- start --------------------------------------------------------------------------------------------------

        /// <exception cref="ToolBusyException">Another run is going, or scripts are compiling.</exception>
        /// <exception cref="ToolException">
        /// Play Mode, a PlayMode run that could not enter Play Mode (<see cref="PlayModeRefusal"/>), unsaved scenes, missing
        /// internals, or Execute failed.
        /// </exception>
        public TestJob Start(string callId, TestRunMode mode, string filter, string category, int timeoutSec)
        {
            if (ActiveJobId != null)
                throw new ToolBusyException($"A test run started by the plugin is already in progress (job {ActiveJobId}); poll get_job or cancel_job");
            var runActive = _runner.IsRunActive();
            if (runActive == true)
            {
                var message = "A test run is already in progress in the Unity Test Runner";
                var givenUp = LatestFinished();
                // Only while that run itself goes: a run started from the Test Runner window is not the given-up one.
                if (givenUp != null && givenUp.GivenUp && _runner.IsRunning(givenUp.CurrentPart?.Guid) != false)
                    message += $"; it may be the run of job {givenUp.Id}, which was given up: it may be stopped with " +
                               $"cancel_job {givenUp.Id}, in the Test Runner window, or by waiting; see get_logs level=error";
                throw new ToolBusyException(message);
            }
            if (_runner.IsCompiling) throw new ToolBusyException("Scripts are compiling; call recompile first");
            if (_runner.IsPlaying) throw new ToolException("Exit Play Mode first (set_play_mode stop)");
            var refusal = mode == TestRunMode.EditMode ? null : PlayModeRefusal(_runner.ScriptCompilationFailed, _runner.PlayModeStartScene);
            if (refusal != null) throw new ToolException(refusal);
            refusal = _runner.CheckScenes();
            if (refusal != null) throw new ToolException(refusal);
            if (mode != TestRunMode.EditMode && runActive == null)
                throw new ToolException("PlayMode tests need Test Framework 1.6 internals (TestRunnerApi.IsRunActive), which were not found");

            var now = _clock();
            var job = new TestJob
            {
                Id = TestJob.NewId(),
                CallId = callId,
                Mode = mode,
                Filter = filter,
                Category = category,
                StartedAt = now,
                TimeoutSec = timeoutSec,
            };
            var partMode = mode == TestRunMode.PlayMode ? TestRunMode.PlayMode : TestRunMode.EditMode;
            job.Parts.Add(new TestJobPart { Mode = partMode, StartedAt = now, StartedEpoch = _runner.Epoch });
            _jobs.Add(job);
            Active = job;
            Save();
            try
            {
                job.CurrentPart.Guid = Execute(job, partMode);
            }
            catch (Exception e)
            {
                _jobs.Remove(job);
                Active = null;
                Save();
                throw new ToolException($"The test run failed to start: {e.Message}");
            }
            Save();
            SetTicking(true);
            return job;
        }

        /// <summary>
        /// Why a PlayMode part cannot start, or null. In both cases Unity never reaches Play Mode with the Test
        /// Framework's scene, and the Test Framework waits for it without a limit (EnterPlayModeTask, PlayModeRunTask):
        /// the job would sit in "starting" until the watchdog. The setting is only named, never changed.
        /// </summary>
        public static string PlayModeRefusal(bool scriptCompilationFailed, string playModeStartScene)
        {
            if (scriptCompilationFailed)
                return "Scripts have compile errors, so Unity cannot enter Play Mode and the PlayMode run would never start: " +
                       "fix them (see get_logs level=error), then call recompile";
            if (!string.IsNullOrEmpty(playModeStartScene))
                return $"EditorSceneManager.playModeStartScene is set to {playModeStartScene}: the Test Framework ignores it, " +
                       "so Play Mode would start in that scene instead of the test scene and the PlayMode run would never start; " +
                       "set it to null (for example with run_csharp), then run again";
            return null;
        }

        string Execute(TestJob job, TestRunMode partMode)
        {
            var testMode = partMode == TestRunMode.PlayMode ? TestMode.PlayMode : TestMode.EditMode;
            var guid = _runner.Execute(testMode, RunTestsTool.BuildFilters(job.Filter, job.Category, testMode, _runner.IsTestName));
            if (string.IsNullOrEmpty(guid)) throw new InvalidOperationException("TestRunnerApi.Execute returned no run id");
            return guid;
        }

        // ---- lookup -------------------------------------------------------------------------------------------------

        /// <summary>The job, or (jobId omitted) the active job, else the latest finished one.</summary>
        /// <exception cref="ToolException">Unknown job, or no jobs at all.</exception>
        public TestJob Find(string jobId)
        {
            Evict();
            if (string.IsNullOrWhiteSpace(jobId))
                return Active ?? LatestFinished() ?? throw new ToolException("No test jobs in this Editor session");
            jobId = jobId.Trim();
            return _jobs.FirstOrDefault(j => j.Id == jobId)
                   ?? throw new ToolException($"Unknown test job '{jobId}' (finished jobs are kept for 30 min, at most the " +
                                              $"{MaxFinished} latest, and are lost when the Editor restarts)");
        }

        /// <summary>The job started by the run_tests call with this id (the newest, as bridges reuse ids).</summary>
        public TestJob FindByCall(string callId) =>
            callId == null ? null : _jobs.Where(j => j.CallId == callId).OrderByDescending(j => j.StartedAt).FirstOrDefault();

        /// <summary>Finished, or gone (evicted): either way there is nothing left to wait for.</summary>
        public bool IsFinished(string jobId)
        {
            // A plain loop: waits call this every Editor update.
            for (var i = 0; i < _jobs.Count; i++)
                if (_jobs[i].Id == jobId) return _jobs[i].IsFinished;
            return true;
        }

        TestJob LatestFinished() => _jobs.Where(j => j.IsFinished).OrderByDescending(j => j.FinishedAt ?? j.StartedAt).FirstOrDefault();

        // ---- answers ------------------------------------------------------------------------------------------------

        /// <summary>The get_job answer: the JSON header, then the result (finished) or a status line (running).</summary>
        public ToolResult Render(string jobId)
        {
            var job = Find(jobId);
            var paused = IsPaused(job);
            var header = Json.Serialize(TestReport.Header(job, _clock(), paused));
            if (!job.IsFinished) return ToolResult.Text($"{header}\n\n{(paused ? PausedText : "Still running; call get_job again (cancel_job stops the run)")}");
            var text = string.IsNullOrEmpty(job.ResultText) ? header : $"{header}\n\n{job.ResultText}";
            return TestJobStatus.IsError(job.Status) ? ToolResult.Error(text) : ToolResult.Text(text);
        }

        public const string PausedText = "Play Mode is paused, so the run does not advance: call set_play_mode resume (or " +
                                         "cancel_job to stop it); the timeoutSec watchdog keeps counting";

        public ToolResult StartResponse(string jobId) => ToolResult.Text(Json.Serialize(TestReport.StartHeader(Find(jobId))));

        // Also in "starting": Play Mode entered paused (the Pause toggle left on, Error Pause in the first frames) never
        // reaches RunStarted. In Play Mode only: the toggle can be armed in Edit Mode before the part enters Play Mode.
        bool IsPaused(TestJob job) =>
            !job.IsFinished && job.CurrentPart?.Mode == TestRunMode.PlayMode &&
            (job.Phase == TestJobPhase.Starting || job.Phase == TestJobPhase.Running) && _runner.IsPlaying && _runner.IsPaused;

        // ---- cancel -------------------------------------------------------------------------------------------------

        /// <summary>
        /// First half of cancel_job: an immediate answer (the job is already finished), or null after requesting the
        /// cancel — then wait and answer with <see cref="CancelReply"/>.
        /// </summary>
        public ToolResult BeginCancel(string jobId, bool resumed)
        {
            var job = Find(jobId);
            if (job.IsFinished)
            {
                if (resumed) return null; // finished while this call was carried over: answer with the result
                var part = job.CurrentPart;
                if (job.GivenUp && part?.Guid != null && OwnRunGoes(part.Guid))
                {
                    // The only case where a finished job is touched: its run outlived the give-up.
                    var runner = part.Mode == TestRunMode.EditMode ? _runner.EditModeRunnerOf(part.Guid) : null;
                    var cancelled = _runner.CancelTestRun(part.Guid);
                    _runner.DisposeEditModeRunner(runner);
                    var header = Json.Serialize(TestReport.Header(job, _clock(), false));
                    // CancelTestRun answers false for a run it is already cancelling.
                    return ToolResult.Text($"{header}\n\nJob {job.Id} was given up, but its run was still going: " +
                                           (cancelled ? "cancelled it again" : "the Test Framework is already cancelling it") +
                                           "; see get_logs level=error (run_tests answers busy while that run is still going)");
                }
                return ToolResult.Text($"Job {job.Id} already finished: {job.Status}");
            }
            RequestCancel(job, CancelReason);
            return null;
        }

        public ToolResult CancelReply(string jobId)
        {
            var job = Find(jobId);
            if (job.IsFinished) return Render(jobId);
            var paused = IsPaused(job);
            var header = Json.Serialize(TestReport.Header(job, _clock(), paused));
            return ToolResult.Text($"{header}\n\n" + (paused
                ? PausedText
                : "Cancel requested; the run is still cleaning up — poll get_job for the result"));
        }

        /// <summary>The run with this guid still goes; without the internal IsRunning, any run.</summary>
        bool OwnRunGoes(string guid) => (_runner.IsRunning(guid) ?? _runner.IsRunActive()) == true;

        /// <summary>
        /// The one cancel procedure (cancel_job, the watchdog). Calls CancelTestRun at most once per job, and only
        /// before the part has its result: in "finishing" a cancel would skip the Test Framework's cleanup (undo,
        /// post-build cleanup), so then the flag only keeps the PlayMode part of an "all" job from starting and starts
        /// the 30 s give-up of a cleanup that hangs.
        /// </summary>
        /// <returns>Whether CancelTestRun was called.</returns>
        public bool RequestCancel(TestJob job, string reason)
        {
            if (job.IsFinished || job.CancelRequested) return false;
            job.CancelRequested = true;
            job.CancelReason = reason;
            job.CancelRequestedAt = _clock();
            var part = job.CurrentPart;
            var called = false;
            if (job.Phase == TestJobPhase.Starting || job.Phase == TestJobPhase.Running)
            {
                // A cancelled EditMode run skips EditModeRunTask, whose cancel branch would stop its runner (Test Framework
                // 1.6). UnlockReloadAssembliesTask (RunOnCancel) still releases the reload lock, but the runner keeps
                // RunningTests and its beforeAssemblyReload handler, which logs "Unexpected assembly reload" on the next
                // reload; disposing it unsubscribes. Take it before it is unreachable.
                if (part.Mode == TestRunMode.EditMode) _editModeRunner = _runner.EditModeRunnerOf(part.Guid);
                part.Cancelled = true;
                job.Phase = TestJobPhase.Cancelling;
                called = true;
                _runner.CancelTestRun(part.Guid); // false: already over or not started; the poller finalizes it
            }
            Save();
            return called;
        }

        // ---- callbacks (record only; Tick decides) ------------------------------------------------------------------

        TestJob Listening()
        {
            var job = Active;
            if (job == null || job.CurrentPart == null) return null;
            if (job.Phase != TestJobPhase.Starting && job.Phase != TestJobPhase.Running && job.Phase != TestJobPhase.Cancelling) return null;
            // The callbacks carry no run id: while another run goes beside ours (TestRunnerApi.Execute from run_csharp),
            // its events and ours cannot be told apart, so none is taken; the part then ends without a result and says why.
            if (_runner.OtherRunActive(job.CurrentPart.Guid) != true) return job;
            if (!job.CurrentPart.Overlapped)
            {
                job.CurrentPart.Overlapped = true;
                Save();
            }
            return null;
        }

        public void OnRunStarted(int totalTests)
        {
            var job = Listening();
            if (job == null) return;
            job.CurrentPart.TotalTests = totalTests;
            // Not from "cancelling": a cancel just before Play Mode may still see RunStarted, and the 30 s rule must hold.
            if (job.Phase == TestJobPhase.Starting) job.Phase = TestJobPhase.Running;
            Save();
        }

        public void OnTestFinished()
        {
            var job = Listening();
            if (job == null) return;
            job.CurrentPart.FinishedTests++;
            // Saved at most once a second (Tick) and before a reload: a save per test would be quadratic on big runs.
            _countersDirty = true;
        }

        public void OnRunFinished(Func<TestPartResult> result)
        {
            var job = Listening();
            if (job == null) return;
            var part = job.CurrentPart;
            // A run of someone else that happens to finish meanwhile.
            if (_runner.IsRunning(part.Guid) == false) return;
            var r = result();
            part.Counts = r.Counts;
            part.Duration = r.Duration;
            part.Failures = r.Failures;
            part.OmittedNames = r.OmittedNames;
            if (job.Phase != TestJobPhase.Cancelling) job.Phase = TestJobPhase.Finishing;
            Save();
        }

        public void OnError(string message)
        {
            var job = Listening();
            if (job == null) return;
            var part = job.CurrentPart;
            // The Test Framework's message is always generic; the real exception is only logged.
            part.Error = part.Mode == TestRunMode.PlayMode && part.Counts == null && !_runner.IsPlaying
                ? TestReport.AbortedText
                : $"{(message ?? "").Trim().TrimEnd('.')}; see get_logs level=error";
            if (job.Phase != TestJobPhase.Cancelling) job.Phase = TestJobPhase.Finishing;
            Save();
        }

        // ---- poller -------------------------------------------------------------------------------------------------

        public void TickSafely()
        {
            try
            {
                Tick();
            }
            catch (Exception e)
            {
                // Once per job, not every frame.
                if (_tickFailedFor == ActiveJobId) return;
                _tickFailedFor = ActiveJobId;
                Debug.LogException(e);
            }
        }

        public void Tick()
        {
            var job = Active;
            if (job == null || job.CurrentPart == null)
            {
                SetTicking(false);
                return;
            }
            var now = _clock();
            if (_countersDirty && now - _lastSave >= CounterFlushInterval) Save();

            var part = job.CurrentPart;
            var runActive = _runner.IsRunActive();
            // After a reload the reference is gone: ask again while the cancelled run is still there.
            if (part.Cancelled && part.Mode == TestRunMode.EditMode && _editModeRunner == null && runActive == true)
                _editModeRunner = _runner.EditModeRunnerOf(part.Guid);

            var step = TestJobMachine.Step(job, now, runActive, _runner.IsPlaying, _runner.IsRunning(part.Guid), now - _loadedAt);
            if (step.PlayStuckSince != job.PlayStuckSince)
            {
                job.PlayStuckSince = step.PlayStuckSince;
                Save();
            }
            switch (step.Kind)
            {
                case TestJobActionKind.Cancel:
                    RequestCancel(job, TimeoutReason);
                    break;
                case TestJobActionKind.StartNext:
                    part.EndedEpoch ??= _runner.Epoch; // the first sight: the next part may wait for a compilation
                    StartNext(job, now);
                    break;
                case TestJobActionKind.Finish:
                    part.NoResult = step.NoResult;
                    part.EndedEpoch = _runner.Epoch;
                    FinishJob(job, step.Status, null);
                    break;
                case TestJobActionKind.GiveUp:
                    job.GivenUp = true;
                    part.EndedEpoch ??= _runner.Epoch;
                    FinishJob(job, TestJobStatus.Error, step.Text);
                    break;
            }
        }

        void StartNext(TestJob job, DateTime now)
        {
            // A script saved during the EditMode part compiles now; its outcome decides whether Play Mode can be entered.
            if (_runner.IsCompiling)
            {
                // Step answers StartNext before its watchdog check, so the watchdog is kept here.
                if (!job.CancelRequested && now - job.StartedAt > TimeSpan.FromSeconds(job.TimeoutSec)) RequestCancel(job, TimeoutReason);
                return;
            }
            // EditMode tests may have dirtied the scenes; the Test Framework would then ask in a modal dialog.
            var refusal = PlayModeRefusal(_runner.ScriptCompilationFailed, _runner.PlayModeStartScene) ?? _runner.CheckScenes();
            if (refusal != null)
            {
                FinishJob(job, TestJobStatus.Error, $"The PlayMode part was not started: {refusal}");
                return;
            }
            var part = new TestJobPart { Mode = TestRunMode.PlayMode, StartedAt = now, StartedEpoch = _runner.Epoch };
            job.Parts.Add(part);
            job.Current = job.Parts.Count - 1;
            job.Phase = TestJobPhase.Starting;
            job.PlayStuckSince = null;
            try
            {
                part.Guid = Execute(job, TestRunMode.PlayMode);
            }
            catch (Exception e)
            {
                job.Parts.Remove(part);
                job.Current = job.Parts.Count - 1;
                FinishJob(job, TestJobStatus.Error, $"The PlayMode part failed to start: {e.Message}");
                return;
            }
            Save();
        }

        void FinishJob(TestJob job, string status, string headline)
        {
            var part = job.CurrentPart;
            if (part != null && part.Cancelled && part.Mode == TestRunMode.EditMode)
            {
                _runner.DisposeEditModeRunner(_editModeRunner);
                _editModeRunner = null;
            }

            job.Status = status;
            job.Phase = null;
            job.FinishedAt = _clock();
            job.PlayStuckSince = null;
            job.Headline = headline;
            job.Notes = Notes(job);
            if (Active == job) Active = null;
            Save();
            SetTicking(false);
        }

        List<string> Notes(TestJob job)
        {
            var notes = new List<string>();
            if (job.Mode == TestRunMode.All && job.Parts.Count == 1 && job.CancelRequested &&
                (job.Status == TestJobStatus.Passed || job.Status == TestJobStatus.Failed))
                notes.Add(job.CancelReason == TimeoutReason ? "Note: timed out before the PlayMode part" : "Note: cancelled before the PlayMode part");
            if (job.Parts.Any(p => p.Overlapped))
                notes.Add("Note: another Test Framework run went at the same time (TestRunnerApi.Execute); its events could not be " +
                          "told apart from this run's, so they were ignored and this result may be incomplete");
            if (job.Parts.Any(p => p.Mode == TestRunMode.PlayMode))
            {
                foreach (var scene in _runner.LeftoverBootstrapScenes() ?? Array.Empty<string>())
                    notes.Add($"Note: {scene} was left behind");
                if (_runner.PlayModeRunsAsEditMode == true)
                    notes.Add("Note: runPlayModeTestAsEditModeTest is on: PlayMode tests ran without entering Play Mode");
            }
            return notes;
        }

        // ---- storage ------------------------------------------------------------------------------------------------

        void Load()
        {
            _jobs.Clear();
            var state = Json.TryParseObject(_store.Load() ?? "");
            if (state == null)
            {
                Active = null;
                return;
            }
            foreach (var o in (state["jobs"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                TestJob job;
                try
                {
                    job = TestJob.FromJson(o);
                }
                catch (Exception e)
                {
                    // A job stored by another version of the plugin (SessionState outlives a package update): drop it.
                    Debug.LogWarning($"{PluginInfo.LogPrefix} dropped a test job that could not be read: {e.Message}");
                    continue;
                }
                if (job.Id != null) _jobs.Add(job);
            }
            var active = state["active"]?.Type == JTokenType.String ? (string)state["active"] : null;
            Active = active == null ? null : _jobs.FirstOrDefault(j => j.Id == active && !j.IsFinished);
        }

        void Save()
        {
            Evict();
            // Built by hand around each job's own JSON: a finished job caches its JSON, so the counter flush (once a
            // second) and the other saves serialize only the active job.
            var sb = new StringBuilder("{\"active\":").Append(Json.Serialize(new JValue(ActiveJobId))).Append(",\"jobs\":[");
            for (var i = 0; i < _jobs.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(_jobs[i].StoreJson());
            }
            _store.Save(sb.Append("]}").ToString());
            _lastSave = _clock();
            _countersDirty = false;
            Publish();
        }

        void Publish()
        {
            var job = Active;
            var info = _activeInfo;
            if (job == null)
                _activeInfo = null;
            else if (info == null || info.Id != job.Id || info.Phase != job.Phase)
                _activeInfo = new ActiveTestJobInfo(job.Id, TestJob.ModeName(job.Mode), job.Phase);
        }

        void Evict()
        {
            var now = _clock();
            _jobs.RemoveAll(j => j.IsFinished && j != Active && now - (j.FinishedAt ?? j.StartedAt) > Retention);
            var finished = _jobs.Where(j => j.IsFinished && j != Active).OrderByDescending(j => j.FinishedAt ?? j.StartedAt).ToList();
            foreach (var old in finished.Skip(MaxFinished)) _jobs.Remove(old);
        }

        void SetTicking(bool on)
        {
            if (_ticking == on) return;
            _ticking = on;
            _setTicking?.Invoke(on);
        }
    }
}
