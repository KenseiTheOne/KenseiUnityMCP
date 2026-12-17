using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Kensei.UnityMcp.Dialogs
{
    /// <summary>
    /// Owns the platform's way of looking at modal dialogs for the lifetime of one domain. <see cref="Start"/> and
    /// <see cref="Stop"/> run on the main thread; <see cref="Describe"/> and <see cref="Answer"/> on socket threads.
    /// </summary>
    internal static class DialogWatch
    {
        static volatile DialogService _service;

        /// <summary>Main thread only.</summary>
        public static void Start()
        {
            // Batch mode shows no dialogs: the Editor answers them itself.
            if (_service != null || Application.isBatchMode) return;

            IDialogBackend backend = null;
            switch (Application.platform)
            {
                case RuntimePlatform.OSXEditor:
                    if (MacDialogs.Install()) backend = new MacDialogs();
                    break;
                case RuntimePlatform.WindowsEditor:
                    backend = new WindowsDialogs();
                    break;
            }
            if (backend == null) return;

            // Own hooks, not the plugin's shutdown path: the macOS backend must be gone before the domain is, even if
            // something else throws on the way to the reload. (A handler that throws before this one is reached skips
            // it too; for that case MacDialogs also uninstalls itself when the domain unloads.)
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
            _service = new DialogService(backend, () => MainThread.Updates);
        }

        /// <summary>Main thread only; safe to call twice.</summary>
        public static void Stop()
        {
            _service = null;
            AssemblyReloadEvents.beforeAssemblyReload -= Stop;
            EditorApplication.quitting -= Stop;
            MacDialogs.Uninstall();
        }

        /// <summary>Thread-safe: adds the modal dialogs open now to a <c>ping</c> answer (see <see cref="DialogService.Describe"/>).</summary>
        public static void Describe(JObject ping)
        {
            var service = _service;
            if (service == null) return;
            service.Describe(ping, (long)ping["msSinceUpdate"]);
        }

        /// <summary>Thread-safe: serves <c>dialog/answer</c> and returns the response message.</summary>
        public static JObject Answer(JToken id, JObject parameters)
        {
            var service = _service;
            return service != null
                ? service.Answer(id, parameters)
                : Messages.Error(id, Messages.ErrorCodes.DialogUnsupported,
                    "this Editor cannot look for modal dialogs (supported in macOS and Windows Editors, not in batch mode)");
        }
    }
}
