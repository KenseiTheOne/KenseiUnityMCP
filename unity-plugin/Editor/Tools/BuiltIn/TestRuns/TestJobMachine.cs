using System;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum TestJobActionKind
    {
        Wait,
        /// <summary>The EditMode part of an "all" job is complete: start the PlayMode part.</summary>
        StartNext,
        /// <summary>The last part is complete: finalize with <see cref="TestJobStep.Status"/>.</summary>
        Finish,
        /// <summary>The watchdog ran out: cancel the run.</summary>
        Cancel,
        /// <summary>The run is stuck (cancel or cleanup does not finish, or Play Mode is left on): finalize as error with <see cref="TestJobStep.Text"/>.</summary>
        GiveUp,
    }

    internal readonly struct TestJobStep
    {
        public TestJobStep(TestJobActionKind kind, DateTime? playStuckSince, string status = null, string text = null, bool noResult = false)
        {
            Kind = kind;
            PlayStuckSince = playStuckSince;
            Status = status;
            Text = text;
            NoResult = noResult;
        }

        public TestJobActionKind Kind { get; }

        /// <summary>The job's new playStuckSince (the step does not change the job itself).</summary>
        public DateTime? PlayStuckSince { get; }

        public string Status { get; }
        public string Text { get; }

        /// <summary>The part ended without RunFinished or OnError.</summary>
        public bool NoResult { get; }

        public override string ToString() => $"{Kind} {Status} {Text}".Trim();
    }

    /// <summary>
    /// Decides what the poller does with the active job on each Editor update. Pure: every timestamp comes from the
    /// job (that is, from SessionState), so the timers keep counting across domain reloads.
    /// </summary>
    internal static class TestJobMachine
    {
        /// <summary>How long after the start of a part, and after a domain load, "no run and no result" is believed.</summary>
        public static readonly TimeSpan ResultGrace = TimeSpan.FromSeconds(1);

        public static readonly TimeSpan CancelGiveUp = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan PlayStuckGiveUp = TimeSpan.FromSeconds(15);

        public const string CancelStuckText = "The run could not be cancelled and may still be going; see get_logs level=error";
        public const string CleanupStuckText = "The run did not finish its cleanup and may still be going; see get_logs level=error";
        public const string PlayStuckText = "The test run ended, but the Editor is still in Play Mode; call set_play_mode stop (see get_logs level=error)";

        /// <param name="isRunActive">TestRunnerApi.IsRunActive, null when that internal method is missing.</param>
        /// <param name="isPlaying">EditorApplication.isPlayingOrWillChangePlaymode.</param>
        /// <param name="ownsGuid">TestRunnerApi.IsRunning(guid of the current part), null when unknown.</param>
        public static TestJobStep Step(TestJob job, DateTime now, bool? isRunActive, bool isPlaying, bool? ownsGuid, TimeSpan sinceDomainLoad)
        {
            var part = job.CurrentPart;
            var stuckSince = job.PlayStuckSince;
            // A run of someone else (the Test Runner window) does not keep ours going.
            var active = isRunActive == null ? (bool?)null : isRunActive == true && ownsGuid != false;

            if (active == null)
            {
                // Only EditMode jobs start without IsRunActive: the result is all there is to go by.
                if (part.HasResult && !isPlaying) return PartDone(job, null, false);
            }
            else if (active == false)
            {
                if (isPlaying)
                {
                    stuckSince ??= now;
                    if (now - stuckSince.Value > PlayStuckGiveUp)
                        return new TestJobStep(TestJobActionKind.GiveUp, stuckSince, TestJobStatus.Error, PlayStuckText);
                }
                else
                {
                    stuckSince = null;
                    if (part.HasResult) return PartDone(job, null, false);
                    if (now - part.StartedAt >= ResultGrace && sinceDomainLoad >= ResultGrace) return PartDone(job, null, true);
                }
            }
            else
            {
                stuckSince = null;
            }

            if (job.Phase == TestJobPhase.Cancelling && job.CancelRequestedAt is DateTime cancelAt && now - cancelAt > CancelGiveUp)
                return new TestJobStep(TestJobActionKind.GiveUp, stuckSince, TestJobStatus.Error, CancelStuckText);
            // A cancel in "finishing" does not call CancelTestRun, so nothing else would end a cleanup that hangs.
            if (job.Phase == TestJobPhase.Finishing && job.CancelRequestedAt is DateTime finishCancelAt && now - finishCancelAt > CancelGiveUp)
                return new TestJobStep(TestJobActionKind.GiveUp, stuckSince, TestJobStatus.Error, CleanupStuckText);
            if (!job.CancelRequested && now - job.StartedAt > TimeSpan.FromSeconds(job.TimeoutSec))
                return new TestJobStep(TestJobActionKind.Cancel, stuckSince, text: TestJobs.TimeoutReason);
            return new TestJobStep(TestJobActionKind.Wait, stuckSince);
        }

        static TestJobStep PartDone(TestJob job, DateTime? stuckSince, bool noResult)
        {
            var part = job.CurrentPart;
            if (job.Mode == TestRunMode.All && job.Current == 0 && !job.CancelRequested && !part.Cancelled && part.Error == null && !noResult)
                return new TestJobStep(TestJobActionKind.StartNext, stuckSince);
            return new TestJobStep(TestJobActionKind.Finish, stuckSince, FinalStatus(job, noResult), noResult: noResult);
        }

        /// <summary>Status of a job whose current (last) part is complete.</summary>
        public static string FinalStatus(TestJob job, bool noResult)
        {
            var part = job.CurrentPart;
            if (part.Cancelled || (noResult && job.CancelRequested))
                return job.CancelReason == TestJobs.TimeoutReason ? TestJobStatus.TimedOut : TestJobStatus.Cancelled;
            if (part.Error != null || noResult) return TestJobStatus.Error;
            foreach (var p in job.Parts)
                if (p.Counts?.Failed > 0) return TestJobStatus.Failed;
            return TestJobStatus.Passed;
        }
    }
}
