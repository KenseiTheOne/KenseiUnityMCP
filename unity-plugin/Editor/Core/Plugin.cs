using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Kensei.UnityMcp.Dialogs;
using Kensei.UnityMcp.Tools;
using Kensei.UnityMcp.Tools.BuiltIn;
using Kensei.UnityMcp.Transport;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Kensei.UnityMcp
{
    /// <summary>
    /// Entry point. Started on every domain load; stops on <see cref="AssemblyReloadEvents.beforeAssemblyReload"/>
    /// and on Editor quit. Thread rule: connection threads only read the immutable fields set in <see cref="Start"/>,
    /// the volatile snapshot in <see cref="MainThread"/>, and hand everything else to the main thread.
    /// </summary>
    [InitializeOnLoad]
    internal sealed class Plugin : IServerHandler
    {
        const string KeyPrefix = "Kensei.UnityMcp.";
        internal const string EpochKey = KeyPrefix + "Epoch";
        const string TokenKey = KeyPrefix + "Token";
        const string StartedAtKey = KeyPrefix + "StartedAt";
        const string PortKey = KeyPrefix + "Port";
        const string CarriedKey = KeyPrefix + "Carried";
        const string CompletedKey = KeyPrefix + "Completed";
        const string LogsKey = KeyPrefix + "Logs";
        const string LogSeqKey = KeyPrefix + "LogSeq";
        const string ConsoleRowsKey = KeyPrefix + "ConsoleRows";

        readonly int _epoch;
        readonly string _token;
        readonly string _projectPath;
        readonly string _instanceId;
        readonly string _unityVersion = Application.unityVersion;
        readonly ToolRegistry _registry;
        readonly Dispatcher _dispatcher;
        readonly Server _server;

        static Plugin()
        {
            // Unity 6 import workers are separate Editor processes that also run [InitializeOnLoad] (M0).
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            try
            {
                _ = new Plugin(); // kept alive by its event subscriptions
            }
            catch (Exception e)
            {
                Debug.LogError($"{PluginInfo.LogPrefix} failed to start: {e}");
            }
        }

        public static LogBuffer Logs { get; } = new LogBuffer();

        Plugin()
        {
            _epoch = SessionState.GetInt(EpochKey, 0) + 1;
            SessionState.SetInt(EpochKey, _epoch);
            _token = SessionState.GetString(TokenKey, "");
            if (_token.Length == 0)
            {
                _token = NewToken();
                SessionState.SetString(TokenKey, _token);
                SessionState.SetString(StartedAtKey, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            }

            RestoreLogs();
            SubscribeToLogs();
            ScreenshotTool.RestoreAfterReload();

            _projectPath = Path.GetDirectoryName(Application.dataPath)?.Replace('\\', '/').TrimEnd('/');
            _instanceId = InstanceFile.IdFor(_projectPath);
            _registry = ToolRegistry.Discover(message => Debug.LogError($"{PluginInfo.LogPrefix} {message}"));

            CompileTracker.Initialize();
            PlayModeTracker.Initialize();
            // Hooks first: whatever starts below must be stopped before the next domain reload, even after a failure.
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorApplication.quitting += OnQuitting;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            MainThread.Start();
            try
            {
                DialogWatch.Start();
            }
            catch (Exception e)
            {
                // Only the dialog diagnosis depends on it: ping then says nothing about dialogs.
                Debug.LogWarning($"{PluginInfo.LogPrefix} modal dialog detection is off: {e.Message}");
            }
            // After MainThread.Start (KeepAwake needs SignalTick) and before carried calls resume (they are posted).
            try
            {
                TestJobs.Current = TestJobs.ForEditor();
                TestJobs.Current.Initialize();
            }
            catch (Exception e)
            {
                // Only the test tools depend on the store: they answer "not initialized", every other tool still works.
                TestJobs.Current = null;
                Debug.LogError($"{PluginInfo.LogPrefix} the test job store failed to load: {e}");
            }

            _server = new Server(_token, this);
            _dispatcher = new Dispatcher(_registry, _server.DeliverCompleted);
            _server.RestoreCompleted(TakeSessionArray(CompletedKey).OfType<JObject>());
            _server.Start(SessionState.GetInt(PortKey, 0));
            SessionState.SetInt(PortKey, _server.Port);
            WriteInstanceFile();

            var carried = TakeSessionArray(CarriedKey);
            if (carried.Count > 0) MainThread.Post(() => _dispatcher.Resume(carried));

            if (_epoch == 1)
                Debug.Log($"{PluginInfo.LogPrefix} {PluginInfo.Version} listening on 127.0.0.1:{_server.Port}");
        }

        public JObject BuildHello(JArray completed) => new JObject
        {
            ["type"] = "hello",
            ["ok"] = true,
            ["epoch"] = _epoch,
            ["pluginVersion"] = PluginInfo.Version,
            ["unityVersion"] = _unityVersion,
            ["projectPath"] = _projectPath,
            ["toolsHash"] = _registry.Hash,
            // Lets the bridge tell, without asking, whether script sources changed after the loaded code was compiled.
            ["sourcesCompiledAt"] = CompileTracker.SourcesCompiledAtMs,
            ["completed"] = completed,
        };

        public void OnRequest(Connection connection, JToken id, string method, JObject parameters)
        {
            switch (method)
            {
                case "ping":
                    var snapshot = MainThread.PingSnapshot(_epoch);
                    snapshot["rejectedTools"] = _registry.Rejected.Count;
                    snapshot["csharpAssemblies"] = CSharpRunner.LoadedAssemblies;
                    snapshot["sourcesCompiledAt"] = CompileTracker.SourcesCompiledAtMs;
                    // The active run_tests job, so bridge status (and its timeout diagnoses) show a run that is going.
                    var testJob = TestJobs.Current?.ActiveInfo;
                    if (testJob != null) snapshot["testJob"] = testJob.ToJson();
                    // Why the main thread is not updating, when the reason is a modal dialog. Looked up off the main thread.
                    DialogWatch.Describe(snapshot);
                    connection.Send(Messages.Ok(id, snapshot));
                    break;
                case "dialog/answer":
                    // Answered by this socket thread: the main thread is the one the dialog blocks.
                    connection.Send(DialogWatch.Answer(id, parameters));
                    break;
                case "tools/list":
                    connection.Send(Messages.Ok(id, new JRaw(_registry.ListJson)));
                    break;
                case "tools/call":
                    var name = parameters["name"] as JValue;
                    var arguments = parameters["arguments"];
                    if (name?.Type != JTokenType.String || (arguments != null && arguments.Type != JTokenType.Object && arguments.Type != JTokenType.Null))
                    {
                        connection.Send(Messages.Error(id, Messages.ErrorCodes.InvalidParams, "tools/call needs {name: string, arguments?: object}"));
                        break;
                    }
                    _dispatcher.Enqueue(id, (string)name, arguments as JObject, connection.Send);
                    break;
                default:
                    connection.Send(Messages.Error(id, Messages.ErrorCodes.UnknownMethod, $"unknown method '{method}'"));
                    break;
            }
        }

        public void OnError(Exception e) =>
            MainThread.Post(() => Debug.LogWarning($"{PluginInfo.LogPrefix} connection error: {e}"));

        // Members may be null here if the constructor failed half-way.
        void OnBeforeAssemblyReload()
        {
            // Shutdown must run whatever the bookkeeping does: threads and native hooks left behind by a failed
            // handler would outlive the domain (a listener thread hangs the unload; see DialogWatch for the hooks).
            try
            {
                // Console rows past this mark (later beforeAssemblyReload handlers, the next domain's [InitializeOnLoad]
                // code running before ours) are picked up from the Console by the next domain.
                Application.logMessageReceivedThreaded -= OnLogMessage;
                SessionState.SetInt(ConsoleRowsKey, ConsoleEntries.Count());
                if (_dispatcher != null && _server != null)
                {
                    var carried = _dispatcher.TakeCarryable();
                    SessionState.SetString(CarriedKey, Json.Serialize(carried));
                    _server.Broadcast(Messages.Reloading(_epoch, new JArray(carried.Select(c => c["id"]))));
                    SessionState.SetString(CompletedKey, Json.Serialize(new JArray(_server.FreshCompleted())));
                }
                SessionState.SetString(LogsKey, Json.Serialize(Logs.Persist()));
                SessionState.SetString(LogSeqKey, Logs.LastSeq.ToString(CultureInfo.InvariantCulture));
            }
            finally
            {
                Shutdown();
            }
        }

        void OnQuitting()
        {
            Shutdown();
            try { InstanceFile.Delete(_instanceId); }
            catch (Exception e) { Debug.LogWarning($"{PluginInfo.LogPrefix} could not delete the instance file: {e.Message}"); }
        }

        void Shutdown()
        {
            // Guarded like Initialize: whatever follows must still run before the domain reloads.
            try
            {
                TestJobs.Current?.Shutdown();
            }
            catch (Exception e)
            {
                Debug.LogError($"{PluginInfo.LogPrefix} the test job store failed to shut down: {e}");
            }
            Application.logMessageReceivedThreaded -= OnLogMessage;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            EditorApplication.quitting -= OnQuitting;
            _server?.Stop();
            try
            {
                DialogWatch.Stop();
            }
            catch (Exception e)
            {
                Debug.LogError($"{PluginInfo.LogPrefix} modal dialog detection failed to stop: {e}");
            }
            MainThread.Stop();
        }

        void OnPlayModeChanged(PlayModeStateChange state)
        {
            // Measured: after leaving Play Mode (entered with a domain reload) the log callback no longer fires
            // until the next domain reload, so subscribe again on every transition, and once more a frame later.
            SubscribeToLogs();
            EditorApplication.delayCall += SubscribeToLogs;
            PlayModeTracker.Record(state);
            _server?.Broadcast(Messages.PlayModeChanged(state.ToString()));
        }

        static void OnLogMessage(string message, string stackTrace, LogType type) =>
            Logs.Add(type, message, stackTrace, DateTime.UtcNow);

        static void SubscribeToLogs()
        {
            Application.logMessageReceivedThreaded -= OnLogMessage;
            Application.logMessageReceivedThreaded += OnLogMessage;
        }

        void WriteInstanceFile()
        {
            var content = new JObject
            {
                ["protocol"] = PluginInfo.Protocol,
                ["id"] = _instanceId,
                ["projectPath"] = _projectPath,
                ["projectName"] = Path.GetFileName(_projectPath),
                ["unityVersion"] = _unityVersion,
                ["pluginVersion"] = PluginInfo.Version,
                ["pid"] = Process.GetCurrentProcess().Id,
                ["port"] = _server.Port,
                ["token"] = _token,
                ["epoch"] = _epoch,
                ["startedAt"] = SessionState.GetString(StartedAtKey, ""),
            };
            InstanceFile.Write(_instanceId, content);
        }

        static void RestoreLogs()
        {
            var lastSeq = long.TryParse(SessionState.GetString(LogSeqKey, "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq) ? seq : 0;
            Logs.Restore(TakeSessionArray(LogsKey), lastSeq);

            // Messages logged while no domain was listening: after the previous domain stopped capturing and before
            // this one starts (e.g. [InitializeOnLoad] code of assemblies initialized before this one).
            var mark = SessionState.GetInt(ConsoleRowsKey, -1);
            SessionState.EraseInt(ConsoleRowsKey);
            if (mark < 0) return;
            try
            {
                foreach (var e in ConsoleEntries.Since(mark)) Logs.Add(e.Type, e.Message, e.Stack, DateTime.UtcNow);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{PluginInfo.LogPrefix} could not read Console entries logged during the reload: {e.Message}");
            }
        }

        static JArray TakeSessionArray(string key)
        {
            var text = SessionState.GetString(key, "");
            SessionState.EraseString(key);
            return Json.TryParseArray(text) ?? new JArray();
        }

        static string NewToken()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var sb = new StringBuilder(64);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
