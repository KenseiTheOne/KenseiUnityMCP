using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// The moment up to which script sources are reflected in the loaded assemblies, in Unix milliseconds: a source
    /// file saved at or before it has been compiled into the code that is running now. The bridge compares it with
    /// the modification times of the sources to tell whether a tool call would run stale code. Pure state (no Unity
    /// API), kept in SessionState by <see cref="CompileTracker"/>.
    /// </summary>
    /// <remarks>
    /// A compilation is dated by its start, never by its end: the compiler reads the files after it starts, so a file
    /// saved while it runs may or may not be in the result and has to count as newer. recompile dates its compilation
    /// even earlier, right before the asset refresh that feeds it, because a file created after that refresh listed
    /// its folder is not compiled at all. For a compilation Unity starts on its own (Auto Refresh) the moment of the
    /// refresh is not observable, so a file created between that refresh and the start goes unnoticed; dating such
    /// compilations earlier by a margin would instead cost a second domain reload after every quick save-and-focus.
    /// </remarks>
    internal sealed class SourceStamp
    {
        /// <summary>Sources saved up to here are in the loaded assemblies; 0 when that is unknown.</summary>
        public long CompiledAtMs;
        /// <summary>Compiled without errors up to here, but the domain reload that loads the result is still due.</summary>
        public long PendingMs;
        /// <summary>The date of the compilation in progress.</summary>
        public long RunMs;
        /// <summary>Set by recompile right before its refresh: the exact date of the compilation that refresh starts.</summary>
        public long CheckMs;

        public static SourceStamp FromJson(JObject json) => new SourceStamp
        {
            CompiledAtMs = (long?)json?["compiledAt"] ?? 0,
            PendingMs = (long?)json?["pending"] ?? 0,
            RunMs = (long?)json?["run"] ?? 0,
            CheckMs = (long?)json?["check"] ?? 0,
        };

        public JObject ToJson() => new JObject
        {
            ["compiledAt"] = CompiledAtMs,
            ["pending"] = PendingMs,
            ["run"] = RunMs,
            ["check"] = CheckMs,
        };

        /// <param name="first">No state from an earlier domain of this Editor session.</param>
        /// <param name="editorStartedMs">Unity compiles before it loads the first domain, so the sources as of the
        /// Editor's start are a safe lower bound.</param>
        /// <param name="compilationFailed">The project does not compile, so nothing says what the loaded code was built from.</param>
        public void OnDomainLoaded(bool first, long editorStartedMs, bool compilationFailed)
        {
            if (first) CompiledAtMs = compilationFailed ? 0 : editorStartedMs;
            // Whatever was compiled before this reload is loaded now.
            CompiledAtMs = Math.Max(CompiledAtMs, PendingMs);
            PendingMs = 0;
            RunMs = 0;
        }

        /// <summary>The caller refreshes assets right after this and then requests a compilation.</summary>
        public void BeginCheck(long nowMs) => CheckMs = nowMs;

        /// <summary>The refresh did not lead to a compilation (e.g. it is put off until Play Mode ends).</summary>
        public void CancelCheck() => CheckMs = 0;

        public void OnCompilationStarted(long nowMs)
        {
            RunMs = CheckMs > 0 ? CheckMs : nowMs;
            CheckMs = 0;
        }

        /// <param name="failed">The compilation left errors: the loaded assemblies stay as they were.</param>
        /// <param name="compiledAssemblies">Assemblies rebuilt; when there are some, a domain reload follows.</param>
        public void OnCompilationFinished(bool failed, int compiledAssemblies)
        {
            var run = RunMs;
            RunMs = 0;
            if (failed || run == 0) return;
            // Nothing rebuilt: the loaded assemblies already match these sources, unless a reload is still due.
            if (compiledAssemblies > 0 || PendingMs > 0) PendingMs = Math.Max(PendingMs, run);
            else CompiledAtMs = Math.Max(CompiledAtMs, run);
        }
    }

    /// <summary>
    /// Records compiler messages per assembly. State lives in SessionState because the interesting moment —
    /// reporting a successful compile — happens after the domain reload it causes. The union of the latest
    /// messages of every assembly is the project's current error state, which is also what "nothing to rebuild"
    /// reports.
    /// </summary>
    internal static class CompileTracker
    {
        const string StateKey = "Kensei.UnityMcp.Compile";

        static JObject _state;
        static SourceStamp _stamp;
        static long _sourcesCompiledAtMs; // read by the socket threads (hello, ping)

        /// <summary>Thread-safe. See <see cref="SourceStamp.CompiledAtMs"/>.</summary>
        public static long SourcesCompiledAtMs => Interlocked.Read(ref _sourcesCompiledAtMs);

        public static int StartedRuns => (int?)_state["started"] ?? 0;
        public static int FinishedRuns => (int?)_state["finished"] ?? 0;

        /// <summary>Main thread, on every domain load.</summary>
        public static void Initialize()
        {
            _state = Json.TryParseObject(SessionState.GetString(StateKey, "")) ?? new JObject();
            _state["assemblies"] ??= new JObject();
            var stamp = _state["stamp"] as JObject;
            _stamp = SourceStamp.FromJson(stamp);
            _stamp.OnDomainLoaded(stamp == null, NowMs() - (long)(EditorApplication.timeSinceStartup * 1000),
                EditorUtility.scriptCompilationFailed);
            Save();
            CompilationPipeline.compilationStarted += OnStarted;
            CompilationPipeline.assemblyCompilationFinished += OnAssemblyFinished;
            CompilationPipeline.compilationFinished += OnFinished;
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
        }

        static void Shutdown()
        {
            CompilationPipeline.compilationStarted -= OnStarted;
            CompilationPipeline.assemblyCompilationFinished -= OnAssemblyFinished;
            CompilationPipeline.compilationFinished -= OnFinished;
            AssemblyReloadEvents.beforeAssemblyReload -= Shutdown;
        }

        static void OnStarted(object context)
        {
            _state["started"] = StartedRuns + 1;
            _state["runStarted"] = DateTime.UtcNow.Ticks;
            _state["runCompiled"] = 0;
            _state["runAssemblies"] = new JArray();
            _stamp.OnCompilationStarted(NowMs());
            Save();
        }

        static void OnAssemblyFinished(string assemblyPath, CompilerMessage[] messages)
        {
            _state["runCompiled"] = ((int?)_state["runCompiled"] ?? 0) + 1;
            ((_state["runAssemblies"] as JArray) ?? (JArray)(_state["runAssemblies"] = new JArray())).Add(assemblyPath);
            _state["assemblies"][assemblyPath] = new JArray(messages
                .Where(m => m.type == CompilerMessageType.Error || m.type == CompilerMessageType.Warning)
                .Select(m => new JObject
                {
                    ["error"] = m.type == CompilerMessageType.Error,
                    ["file"] = m.file,
                    ["line"] = m.line,
                    ["message"] = WithoutLocation(m.message, m.file),
                }));
            Save();
        }

        /// <summary>Unity's message repeats the location ("Foo.cs(5,38): error CS0029: …"); the report adds its own.</summary>
        internal static string WithoutLocation(string message, string file)
        {
            if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(file) || !message.StartsWith(file + "(", StringComparison.Ordinal))
                return message;
            var end = message.IndexOf("): ", file.Length, StringComparison.Ordinal);
            return end < 0 ? message : message.Substring(end + 3);
        }

        static void OnFinished(object context)
        {
            var started = (long?)_state["runStarted"] ?? DateTime.UtcNow.Ticks;
            _state["finished"] = FinishedRuns + 1;
            var compiled = (int?)_state["runCompiled"] ?? 0;
            // With nothing rebuilt the run reports no messages, so the standing state decides.
            var failed = DropSkippedErrors() || (compiled == 0 && EditorUtility.scriptCompilationFailed);
            _stamp.OnCompilationFinished(failed, compiled);
            _state["last"] = new JObject
            {
                ["durationMs"] = (long)TimeSpan.FromTicks(DateTime.UtcNow.Ticks - started).TotalMilliseconds,
                ["compiled"] = compiled,
            };
            Save();
        }

        /// <summary>Main thread. Call right before the asset refresh that precedes a requested compilation.</summary>
        public static void BeginSourceCheck()
        {
            _stamp.BeginCheck(NowMs());
            Save();
        }

        /// <summary>Main thread. The refresh after <see cref="BeginSourceCheck"/> started no compilation.</summary>
        public static void CancelSourceCheck()
        {
            _stamp.CancelCheck();
            Save();
        }

        static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        /// <summary>
        /// When a run fails, Unity skips the assemblies that depend on the broken one, so their stored errors are
        /// stale (possibly already fixed). Failed assemblies are always rebuilt, so the run's own set is the truth.
        /// </summary>
        /// <returns>Whether the run failed.</returns>
        static bool DropSkippedErrors()
        {
            var assemblies = (JObject)_state["assemblies"];
            var run = new HashSet<string>(((_state["runAssemblies"] as JArray) ?? new JArray()).Select(t => (string)t));
            if (!run.Any(path => HasErrors(assemblies[path]))) return false;
            foreach (var stale in assemblies.Properties().Where(a => !run.Contains(a.Name) && HasErrors(a.Value)).ToList())
                stale.Remove();
            return true;
        }

        /// <summary>
        /// When a fix only restores an assembly's last good sources (the broken file deleted or reverted), Unity does
        /// not rebuild it, so its stored errors stay. Errors of the last run are current; older ones only while Unity
        /// agrees that scripts are broken.
        /// </summary>
        static void DropStaleErrors()
        {
            if (EditorUtility.scriptCompilationFailed) return;
            var run = new HashSet<string>(((_state["runAssemblies"] as JArray) ?? new JArray()).Select(t => (string)t));
            var changed = false;
            foreach (var assembly in ((JObject)_state["assemblies"]).Properties().Where(a => !run.Contains(a.Name) && HasErrors(a.Value)).ToList())
            {
                assembly.Value = new JArray(assembly.Value.OfType<JObject>().Where(m => (bool?)m["error"] != true));
                changed = true;
            }
            if (changed) Save();
        }

        static bool HasErrors(JToken messages) =>
            messages is JArray list && list.OfType<JObject>().Any(m => (bool?)m["error"] == true);

        /// <summary>File names of the assemblies the project defines now; a deleted asmdef must not keep reporting.</summary>
        static HashSet<string> CurrentAssemblies() =>
            new HashSet<string>(CompilationPipeline.GetAssemblies().Select(a => Path.GetFileName(a.outputPath)),
                StringComparer.OrdinalIgnoreCase);

        static void Save()
        {
            _state["stamp"] = _stamp.ToJson();
            Interlocked.Exchange(ref _sourcesCompiledAtMs, _stamp.CompiledAtMs);
            SessionState.SetString(StateKey, Json.Serialize(_state));
        }

        public static CompileReport Report()
        {
            var current = CurrentAssemblies();
            DropStaleErrors();
            var messages = _state["assemblies"].Children<JProperty>()
                .Where(a => current.Contains(Path.GetFileName(a.Name)))
                .SelectMany(a => a.Value.OfType<JObject>())
                .Select(m => (error: (bool)m["error"], text: $"{m["file"]}:{m["line"]}: {m["message"]}"))
                .Distinct()
                .ToList();
            var last = _state["last"] as JObject;
            return new CompileReport
            {
                Known = last != null,
                DurationMs = (long?)last?["durationMs"] ?? 0,
                CompiledAssemblies = (int?)last?["compiled"] ?? 0,
                Errors = messages.Where(m => m.error).Select(m => m.text).ToList(),
                Warnings = messages.Where(m => !m.error).Select(m => m.text).ToList(),
            };
        }
    }

    internal sealed class CompileReport
    {
        const int MaxWarnings = 20;

        public bool Known;
        public long DurationMs;
        public int CompiledAssemblies;
        public List<string> Errors;
        public List<string> Warnings;

        /// <param name="rebuiltAll">A clean build: Unity may not report the assemblies it rebuilt, so never say "nothing to rebuild".</param>
        public ToolResult ToResult(bool afterReload, bool rebuiltAll = false)
        {
            if (!Known && EditorUtility.scriptCompilationFailed)
                return ToolResult.Error("FAILED: the project has compilation errors, but they were reported before the " +
                                        "plugin started; call recompile with force=true to see them");

            var sb = new StringBuilder();
            sb.Append(Errors.Count > 0 ? "FAILED, " : "OK, ");
            sb.Append(CompiledAssemblies > 0 || rebuiltAll
                ? (DurationMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s, "
                : "nothing to rebuild, ");
            sb.Append($"{Errors.Count} errors, {Warnings.Count} warnings");
            if (afterReload) sb.Append(" (domain reloaded)");
            foreach (var error in Errors) sb.Append('\n').Append(error);
            foreach (var warning in Warnings.Take(MaxWarnings)) sb.Append('\n').Append(warning);
            if (Warnings.Count > MaxWarnings) sb.Append($"\n… and {Warnings.Count - MaxWarnings} more warnings");
            return Errors.Count > 0 ? ToolResult.Error(sb.ToString()) : ToolResult.Text(sb.ToString());
        }
    }

    internal static class RecompileTool
    {
        const int StartTimeoutMs = 10_000;
        const int CompileTimeoutMs = 290_000;
        const int ReloadGraceMs = 5_000;

        [UnityTool("recompile",
            "Refresh assets and recompile scripts, then wait for the result: 'OK, 3.4 s, 0 errors, 2 warnings' plus " +
            "file:line: message for errors and up to 20 warnings. A successful compile is reported after the domain " +
            "reload it causes. If a compilation is already running, waits for it instead. Busy while a run_tests job is going.",
            TimeoutMs = 300000, CarryOverReload = true)]
        static async Task<ToolResult> Recompile(
            ToolCall call,
            [Description("Clean build: discard the build cache and recompile every assembly.")] bool force = false,
            [Description("Answer busy instead of recompiling when the Editor is in Play Mode or entering it, where a " +
                         "recompile reloads the domain under the running game or is put off. The bridge sets it for " +
                         "the recompile it runs on its own before a tool call.")] bool editModeOnly = false)
        {
            if (call.Resumed) return CompileTracker.Report().ToResult(afterReload: true, rebuiltAll: force);
            // A recompile in the middle of a PlayMode run can leave it waiting forever.
            TestJobs.ThrowIfBusy();
            // Checked here, where it runs: the caller's last look at the play state may predate a Play Mode entry.
            if (editModeOnly && EditorApplication.isPlayingOrWillChangePlaymode)
                throw new ToolBusyException("the Editor is in Play Mode or entering it; not recompiled (editModeOnly)");

            var startedBefore = CompileTracker.StartedRuns;
            var finishedBefore = CompileTracker.FinishedRuns;
            if (!EditorApplication.isCompiling)
            {
                // An unfocused Editor does not auto-refresh, so new and edited scripts are only seen after this (M0).
                // Sources saved up to this moment are what the compilation started by this refresh builds.
                CompileTracker.BeginSourceCheck();
                AssetDatabase.Refresh();
                CompilationPipeline.RequestScriptCompilation(
                    force ? RequestScriptCompilationOptions.CleanBuildCache : RequestScriptCompilationOptions.None);
            }

            var started = await MainThread.WaitUntil(
                () => EditorApplication.isCompiling || CompileTracker.StartedRuns > startedBefore, StartTimeoutMs);
            if (!started)
            {
                // Nothing was triggered: report the standing state, not the stats of some earlier run.
                CompileTracker.CancelSourceCheck();
                var standing = CompileTracker.Report();
                standing.CompiledAssemblies = 0;
                return standing.ToResult(afterReload: false);
            }

            if (!await MainThread.WaitUntil(
                    () => CompileTracker.FinishedRuns > finishedBefore && !EditorApplication.isCompiling, CompileTimeoutMs))
                throw new ToolException("Timed out waiting for script compilation to finish");

            var report = CompileTracker.Report();
            if (report.Errors.Count > 0 || (report.CompiledAssemblies == 0 && !force))
                return report.ToResult(afterReload: false, rebuiltAll: force);

            // New assemblies normally trigger a domain reload right away; if it starts during this wait the call is
            // carried over and answered from the next domain.
            await MainThread.Delay(ReloadGraceMs);
            return CompileTracker.Report().ToResult(afterReload: false, rebuiltAll: force);
        }
    }
}
