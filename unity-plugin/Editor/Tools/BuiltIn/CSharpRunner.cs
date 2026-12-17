using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal static class CSharpRunner
    {
        const int MaxErrors = 20;
        const int MaxStackLines = 15;
        const int MaxLogs = 200;
        const int MaxWaitMs = 115_000;
        const int ToolTimeoutMs = 120_000;
        const int ReplyMarginMs = 2_000;

        // Compiles by SHA-256 of the generated text and defines; an assembly cannot be unloaded, so repeats (and
        // identical calls still compiling) share one.
        static readonly Dictionary<string, Task<CompiledSnippet>> Cache = new Dictionary<string, Task<CompiledSnippet>>();
        static int _loadedAssemblies;

        /// <summary>Thread-safe (read by ping).</summary>
        public static int LoadedAssemblies => Volatile.Read(ref _loadedAssemblies);

        [UnityTool("run_csharp",
            "Compile and run C# in the Unity Editor (main thread) and return the result. Leading 'using X;' lines (each " +
            "on its own line) become file usings (System, System.Linq, System.Collections.Generic, UnityEngine and " +
            "UnityEditor are already there); the rest is the body of 'static object Run()': a single expression is " +
            "returned as is, statements return null unless they 'return' a value; 'await' makes it async (a returned " +
            "Task is awaited too). Local functions work; type declarations, 'global using', 'dynamic', 'unsafe' and a " +
            "bare 'return;' do not. Project and package types and the project's scripting defines are available. " +
            "Reply: Result (strings verbatim, objects as JSON, UnityEngine.Object as {name, type, instanceId}), " +
            "everything logged to the Console meanwhile (from any source), and timings. Compile errors use the " +
            "snippet's own line numbers. The code cannot be interrupted: an endless loop freezes the Editor and " +
            "endless recursion (stack overflow) crashes it, losing unsaved changes.",
            TimeoutMs = ToolTimeoutMs)]
        static async Task<ToolResult> RunCSharp(
            [Description("C# statements or a single expression, optionally preceded by using directives.")]
            string code,
            [Description("How long to wait for an async result, in ms (default 60000, at most 115000). Only the wait is " +
                         "limited: code running on the main thread cannot be stopped.")]
            int timeoutMs = 60000)
        {
            if (string.IsNullOrWhiteSpace(code)) throw new InvalidParamsException("code must not be empty");
            if (timeoutMs < 1 || timeoutMs > MaxWaitMs) throw new InvalidParamsException($"timeoutMs must be between 1 and {MaxWaitMs}");

            // One budget for the whole call: past it the bridge has already answered with a timeout.
            var call = Stopwatch.StartNew();
            int Remaining() => ToolTimeoutMs - ReplyMarginMs - (int)call.ElapsedMilliseconds;

            var clock = Stopwatch.StartNew();
            var (run, compiledWith, compileErrors) = await GetOrCompile(code, Remaining);
            if (run == null) return ToolResult.Error(compileErrors);
            var compiled = compiledWith == null
                ? "Compile: cached (same code compiled earlier in this domain)"
                : $"Compile: {clock.ElapsedMilliseconds} ms with {compiledWith}";
            if (Remaining() <= 0)
                return ToolResult.Error($"{compiled}; the code was not run: the call's {ToolTimeoutMs} ms budget is used up");

            var logsBefore = Plugin.Logs.LastSeq;
            clock.Restart();
            try
            {
                var value = run.Invoke(null, null);
                // A loop: an async snippet can itself return a task ("Task.Run(async () => …)").
                for (var task = ResultFormatter.AsTask(value); task != null; task = ResultFormatter.AsTask(value))
                {
                    var waitMs = Math.Min(timeoutMs, Remaining());
                    // The wait outlives this iteration, so it must not see the loop variable change under it.
                    var current = task;
                    if (!current.IsCompleted)
                        await Task.WhenAny(current, MainThread.WaitUntil(() => current.IsCompleted, waitMs));
                    if (!task.IsCompleted)
                        return ToolResult.Error(
                            $"The code did not finish within {waitMs} ms; it keeps running in the background and its " +
                            $"result is lost.{Logs(logsBefore)}");
                    await task; // rethrows its exception
                    value = ResultFormatter.TaskResult(task);
                }
                var runMs = clock.ElapsedMilliseconds;

                if (value is ToolResult result) return result;
                // Formatting runs the code's lazy sequences and getters: inside the try, so their exceptions keep the logs.
                return ToolResult.Text($"Result: {ResultFormatter.ToText(value)}{Logs(logsBefore)}\n" +
                                       $"{compiled}; run: {runMs} ms");
            }
            catch (Exception e)
            {
                return ToolResult.Error($"{ResultFormatter.DescribeException(e, MaxStackLines)}{Logs(logsBefore)}\n" +
                                        $"{compiled}; failed after {clock.ElapsedMilliseconds} ms");
            }
        }

        sealed class CompiledSnippet
        {
            public MethodInfo Run;
            public string Compiler;
            public string Errors;
        }

        /// <returns>The entry point and the compiler used (null if cached), or a null entry point and the compile errors.</returns>
        internal static async Task<(MethodInfo run, string compiler, string errors)> GetOrCompile(string code, Func<int> remainingMs)
        {
            // Trailing whitespace changes nothing but the hash.
            code = code.TrimEnd();
            var defines = EditorUserBuildSettings.activeScriptCompilationDefines ?? Array.Empty<string>();
            var key = Sha256(string.Join(";", defines) + "\n" + CSharpSource.Build(code).Text);
            if (Cache.TryGetValue(key, out var pending))
            {
                var shared = await pending;
                return (shared.Run, null, shared.Errors);
            }

            var compile = Compile(code, defines, remainingMs);
            Cache[key] = compile;
            CompiledSnippet snippet;
            try
            {
                snippet = await compile;
            }
            catch (Exception)
            {
                Cache.Remove(key);
                throw;
            }
            if (snippet.Run == null) Cache.Remove(key);
            return (snippet.Run, snippet.Compiler, snippet.Errors);
        }

        static async Task<CompiledSnippet> Compile(string code, string[] defines, Func<int> remainingMs)
        {
            var source = CSharpSource.Build(code);
            var roslyn = Roslyn.Get();
            var references = ReferencePaths();
            var output = await CompileOffMainThread(roslyn, source, defines, references, remainingMs);
            if (output.Image == null && source.IsExpression)
            {
                // E.g. a void call such as "Debug.Log(1)": not an expression with a value, but a fine statement.
                var statements = CSharpSource.Build(code, allowExpression: false);
                var retry = await CompileOffMainThread(roslyn, statements, defines, references, remainingMs);
                if (retry.Image != null) (source, output) = (statements, retry);
            }
            if (output.Image == null) return new CompiledSnippet { Errors = FormatErrors(source, output.Errors) };

            var assembly = Assembly.Load(output.Image);
            Interlocked.Increment(ref _loadedAssemblies);
            var run = assembly.GetType(CSharpSource.ClassName).GetMethod(CSharpSource.MethodName, BindingFlags.Public | BindingFlags.Static);
            return new CompiledSnippet { Run = run, Compiler = roslyn.Description };
        }

        /// <summary>Compiles on a worker thread so the Editor keeps updating; resumes on the main thread.</summary>
        static async Task<CompileOutput> CompileOffMainThread(Roslyn roslyn, CSharpSource source, string[] defines,
            List<string> references, Func<int> remainingMs)
        {
            var name = "KenseiSnippet_" + Sha256(source.Text).Substring(0, 16);
            var compile = Task.Run(() => roslyn.Compile(name, source.Text, defines, references));
            await MainThread.WaitUntil(() => compile.IsCompleted, Math.Max(0, remainingMs()));
            if (!compile.IsCompleted) throw new ToolException($"Compilation did not finish within the call's {ToolTimeoutMs} ms budget");
            return compile.GetAwaiter().GetResult();
        }

        /// <summary>Every loaded assembly that has a file, the first of each name.</summary>
        static List<string> ReferencePaths()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var paths = new List<string>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;
                string location;
                try { location = assembly.Location; }
                catch (NotSupportedException) { continue; }
                if (string.IsNullOrEmpty(location) || !seen.Add(assembly.GetName().Name)) continue;
                paths.Add(location);
            }
            return paths;
        }

        internal static string FormatErrors(CSharpSource source, List<CompilerDiagnostic> errors)
        {
            var lines = errors.Take(MaxErrors).Select(e =>
            {
                var line = source.MapLine(e.Line);
                // A column on a generated line would point into the wrapper, not the snippet.
                var column = source.IsUserLine(e.Line) ? e.Column + 1 : 1;
                return $"{line}:{column}: error {e.Id}: {e.Message}";
            }).ToList();
            var header = $"Compilation failed: {errors.Count} error{(errors.Count == 1 ? "" : "s")}" +
                         (errors.Count > MaxErrors ? $" (first {MaxErrors} shown)" : "");
            return header + "\n" + string.Join("\n", lines);
        }

        internal static string Logs(long since, int max = MaxLogs)
        {
            var logs = Plugin.Logs.Query(LogLevel.Log, since, null, max);
            if (logs.Entries.Count == 0) return "";
            var sb = new StringBuilder("\nLogs:");
            foreach (var e in logs.Entries)
            {
                sb.Append($"\n[{e.Type}] ").Append(e.Message.Replace("\n", "\n    "));
                var stack = SnippetStack(e.Stack);
                if (stack.Length > 0) sb.Append("\n    ").Append(stack.Replace("\n", "\n    "));
            }
            if (logs.Matched > logs.Entries.Count) sb.Append($"\n… {logs.Matched - logs.Entries.Count} more (get_logs since={since})");
            return sb.ToString();
        }

        /// <summary>
        /// A Console stack trace (error and exception entries) without the logging call and the plugin's machinery
        /// under the snippet: everything after the snippet's last frame is how the plugin invoked it.
        /// </summary>
        internal static string SnippetStack(string stack)
        {
            if (string.IsNullOrEmpty(stack)) return "";
            var lines = stack.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
            while (lines.Count > 0 && IsLoggingFrame(lines[0])) lines.RemoveAt(0);
            var last = lines.FindLastIndex(l => l.StartsWith(CSharpSource.ClassName, StringComparison.Ordinal));
            if (last >= 0) lines.RemoveRange(last + 1, lines.Count - last - 1);
            else lines.RemoveAll(IsPlumbingFrame);
            return string.Join("\n", lines);
        }

        static bool IsLoggingFrame(string line) =>
            line.StartsWith("UnityEngine.Debug", StringComparison.Ordinal) || line.StartsWith("UnityEngine.Logger", StringComparison.Ordinal);

        static bool IsPlumbingFrame(string line) =>
            line.StartsWith("Kensei.UnityMcp.", StringComparison.Ordinal)
            || line.StartsWith("System.Reflection.", StringComparison.Ordinal)
            || line.StartsWith("System.Runtime.CompilerServices.", StringComparison.Ordinal)
            || line.StartsWith("System.Threading.", StringComparison.Ordinal)
            || line.StartsWith("UnityEngine.UnitySynchronizationContext", StringComparison.Ordinal)
            || line.StartsWith("UnityEditor.EditorApplication:Internal_CallUpdateFunctions", StringComparison.Ordinal);

        static string Sha256(string text)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
