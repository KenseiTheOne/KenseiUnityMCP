using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum TestRunMode
    {
        EditMode,
        PlayMode,
        All,
    }

    internal static class TestJobStatus
    {
        public const string Running = "running";
        public const string Passed = "passed";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";
        public const string TimedOut = "timedOut";
        public const string Error = "error";

        /// <summary>Reported with isError: the tests failed, or the run did not finish normally.</summary>
        public static bool IsError(string status) => status == Failed || status == Cancelled || status == TimedOut || status == Error;
    }

    internal static class TestJobPhase
    {
        public const string Starting = "starting";     // before RunStarted
        public const string Running = "running";
        public const string Finishing = "finishing";   // the part has its result; the Test Framework cleans up
        public const string Cancelling = "cancelling"; // CancelTestRun was called
    }

    internal sealed class TestCounts
    {
        public int Passed, Failed, Skipped, Inconclusive;

        public int Total => Passed + Failed + Skipped + Inconclusive;

        public void Add(TestCounts other)
        {
            if (other == null) return;
            Passed += other.Passed;
            Failed += other.Failed;
            Skipped += other.Skipped;
            Inconclusive += other.Inconclusive;
        }

        public JObject ToJson() => new JObject
        {
            ["passed"] = Passed,
            ["failed"] = Failed,
            ["skipped"] = Skipped,
            ["inconclusive"] = Inconclusive,
        };

        public static TestCounts FromJson(JToken json) => json is JObject o
            ? new TestCounts
            {
                Passed = (int?)o["passed"] ?? 0,
                Failed = (int?)o["failed"] ?? 0,
                Skipped = (int?)o["skipped"] ?? 0,
                Inconclusive = (int?)o["inconclusive"] ?? 0,
            }
            : null;
    }

    /// <summary>What RunFinished reports for one part, already reduced to plain data (the adaptor dies with the domain).</summary>
    internal sealed class TestPartResult
    {
        public TestCounts Counts = new TestCounts();
        public double Duration;
        public List<string> Failures = new List<string>();
        /// <summary>Full names of the failed tests past the cap, at most <see cref="TestReport.MaxOmittedNames"/>.</summary>
        public List<string> OmittedNames = new List<string>();
    }

    /// <summary>One TestRunnerApi.Execute: the EditMode or the PlayMode half of a job.</summary>
    internal sealed class TestJobPart
    {
        public TestRunMode Mode;
        public string Guid;
        public DateTime StartedAt;
        public int StartedEpoch;
        public int? EndedEpoch;
        /// <summary>Set by RunFinished; null until then.</summary>
        public TestCounts Counts;
        public double Duration;
        /// <summary>
        /// Failed tests, each formatted as "Full.Name\nmessage\nstack", at most <see cref="TestReport.MaxFailures"/>
        /// (Counts.Failed tells how many were left out).
        /// </summary>
        public List<string> Failures = new List<string>();
        /// <summary>Full names of the failed tests left out of <see cref="Failures"/>, at most <see cref="TestReport.MaxOmittedNames"/>.</summary>
        public List<string> OmittedNames = new List<string>();
        public string Error;
        /// <summary>The run ended without RunFinished or OnError (cancelled, or dropped by the Test Framework).</summary>
        public bool NoResult;
        /// <summary>CancelTestRun was called for this part.</summary>
        public bool Cancelled;
        /// <summary>Another Test Framework run went at the same time, so callbacks were ignored.</summary>
        public bool Overlapped;
        public int FinishedTests;
        public int? TotalTests;

        public bool HasResult => Counts != null || Error != null;

        public JObject ToJson() => new JObject
        {
            ["mode"] = TestJob.ModeName(Mode),
            ["guid"] = Guid,
            ["startedAt"] = TestJob.Time(StartedAt),
            ["startedEpoch"] = StartedEpoch,
            ["endedEpoch"] = EndedEpoch,
            ["counts"] = Counts?.ToJson(),
            ["duration"] = Duration,
            ["failures"] = new JArray(Failures),
            ["omittedNames"] = new JArray(OmittedNames),
            ["error"] = Error,
            ["noResult"] = NoResult,
            ["cancelled"] = Cancelled,
            ["overlapped"] = Overlapped,
            ["finishedTests"] = FinishedTests,
            ["totalTests"] = TotalTests,
        };

        public static TestJobPart FromJson(JObject o) => new TestJobPart
        {
            Mode = TestJob.ParseMode((string)o["mode"]),
            Guid = (string)o["guid"],
            StartedAt = TestJob.ParseTime(o["startedAt"]) ?? DateTime.UtcNow,
            StartedEpoch = (int?)o["startedEpoch"] ?? 0,
            EndedEpoch = (int?)o["endedEpoch"],
            Counts = TestCounts.FromJson(o["counts"]),
            Duration = (double?)o["duration"] ?? 0,
            Failures = (o["failures"] as JArray)?.Select(t => (string)t).ToList() ?? new List<string>(),
            OmittedNames = (o["omittedNames"] as JArray)?.Select(t => (string)t).ToList() ?? new List<string>(),
            Error = (string)o["error"],
            NoResult = (bool?)o["noResult"] ?? false,
            Cancelled = (bool?)o["cancelled"] ?? false,
            Overlapped = (bool?)o["overlapped"] ?? false,
            FinishedTests = (int?)o["finishedTests"] ?? 0,
            TotalTests = (int?)o["totalTests"],
        };
    }

    /// <summary>A run_tests job. Lives in SessionState (see TestJobs), so it survives domain reloads but not an Editor restart.</summary>
    internal sealed class TestJob
    {
        public string Id;
        /// <summary>Id of the run_tests call that started it: a resumed call finds its job by it.</summary>
        public string CallId;
        public TestRunMode Mode;
        public string Filter;
        public string Category;
        public string Status = TestJobStatus.Running;
        public string Phase = TestJobPhase.Starting;
        public bool CancelRequested;
        public string CancelReason;
        public DateTime? CancelRequestedAt;
        public DateTime? PlayStuckSince;
        public bool GivenUp;
        public DateTime StartedAt;
        public int TimeoutSec;
        public DateTime? FinishedAt;
        public List<TestJobPart> Parts = new List<TestJobPart>();
        public int Current;
        /// <summary>First line of the result that explains an error (GiveUp, a PlayMode part that could not start), or null.</summary>
        public string Headline;
        /// <summary>Warnings at the end of the result, taken when the job finished (they read the Editor's state then).</summary>
        public List<string> Notes = new List<string>();

        string _resultText;
        string _storeJson;

        /// <summary>
        /// The result after the get_job header; null while running. Composed from the parts and cached, never stored:
        /// the failures are kept once, in the parts.
        /// </summary>
        public string ResultText => IsFinished ? _resultText ??= TestReport.Compose(this, Headline, Notes) : null;

        public bool IsFinished => Status != TestJobStatus.Running;

        public TestJobPart CurrentPart => Parts.Count > Current ? Parts[Current] : null;

        public bool HasFilter => !string.IsNullOrWhiteSpace(Filter) || !string.IsNullOrWhiteSpace(Category);

        /// <summary>The stored JSON; cached once the job is finished, as a finished job no longer changes.</summary>
        public string StoreJson()
        {
            if (_storeJson != null) return _storeJson;
            var json = Json.Serialize(ToJson());
            if (IsFinished) _storeJson = json;
            return json;
        }

        public static string NewId() => "t" + System.Guid.NewGuid().ToString("N").Substring(0, 8);

        public JObject ToJson() => new JObject
        {
            ["id"] = Id,
            ["callId"] = CallId,
            ["mode"] = ModeName(Mode),
            ["filter"] = Filter,
            ["category"] = Category,
            ["status"] = Status,
            ["phase"] = Phase,
            ["cancelRequested"] = CancelRequested,
            ["cancelReason"] = CancelReason,
            ["cancelRequestedAt"] = Time(CancelRequestedAt),
            ["playStuckSince"] = Time(PlayStuckSince),
            ["givenUp"] = GivenUp,
            ["startedAt"] = Time(StartedAt),
            ["timeoutSec"] = TimeoutSec,
            ["finishedAt"] = Time(FinishedAt),
            ["parts"] = new JArray(Parts.Select(p => p.ToJson())),
            ["current"] = Current,
            ["headline"] = Headline,
            ["notes"] = new JArray(Notes),
        };

        public static TestJob FromJson(JObject o) => new TestJob
        {
            Id = (string)o["id"],
            CallId = (string)o["callId"],
            Mode = ParseMode((string)o["mode"]),
            Filter = (string)o["filter"],
            Category = (string)o["category"],
            Status = (string)o["status"] ?? TestJobStatus.Error,
            Phase = (string)o["phase"],
            CancelRequested = (bool?)o["cancelRequested"] ?? false,
            CancelReason = (string)o["cancelReason"],
            CancelRequestedAt = ParseTime(o["cancelRequestedAt"]),
            PlayStuckSince = ParseTime(o["playStuckSince"]),
            GivenUp = (bool?)o["givenUp"] ?? false,
            StartedAt = ParseTime(o["startedAt"]) ?? DateTime.UtcNow,
            TimeoutSec = (int?)o["timeoutSec"] ?? TestJobs.DefaultTimeoutSec,
            FinishedAt = ParseTime(o["finishedAt"]),
            Parts = (o["parts"] as JArray)?.OfType<JObject>().Select(TestJobPart.FromJson).ToList() ?? new List<TestJobPart>(),
            Current = (int?)o["current"] ?? 0,
            Headline = (string)o["headline"],
            Notes = (o["notes"] as JArray)?.Select(t => (string)t).ToList() ?? new List<string>(),
        };

        public static string ModeName(TestRunMode mode) => SchemaBuilder.CamelCase(mode.ToString());

        public static TestRunMode ParseMode(string name) =>
            Enum.TryParse<TestRunMode>(name, true, out var mode) ? mode : TestRunMode.EditMode;

        public static string Time(DateTime? utc) => utc?.ToString("o", CultureInfo.InvariantCulture);

        // Json.TryParse keeps ISO strings as strings.
        public static DateTime? ParseTime(JToken token) =>
            DateTime.TryParse((string)token, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
                ? t
                : (DateTime?)null;
    }
}
