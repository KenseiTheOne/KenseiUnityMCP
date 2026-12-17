using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp.Dialogs
{
    /// <summary>
    /// What the socket threads do about modal dialogs: add the open ones to a <c>ping</c> answer and serve
    /// <c>dialog/answer</c>. Thread-safe, never touches Unity API, and every call returns within a few seconds even
    /// when the main thread never comes back.
    /// </summary>
    internal sealed class DialogService
    {
        /// <summary>
        /// A main thread that updated more recently than this is not looked at: it is running. (An unfocused Editor
        /// updates about every 200 ms.)
        /// </summary>
        public const int ProbeAfterMs = 1000;
        const int ProbeTimeoutMs = 300;
        const int PressTimeoutMs = 1000;
        /// <summary>How long a pressed dialog may take to go away before it is reported as still open.</summary>
        public const int DefaultCloseWaitMs = 2000;
        const int ClosePollMs = 50;
        /// <summary>Several bridges ping at once and <c>wait_ready</c> pings four times a second: one look serves them.</summary>
        const int AnsweredCacheMs = 250;
        const int UnansweredCacheMs = 1000;

        readonly object _gate = new object(); // one look or press at a time
        readonly IDialogBackend _backend;
        readonly Func<long> _updates;
        readonly int _closeWaitMs;
        DialogProbe _cached;
        long _cachedAt;

        /// <param name="updates">The main thread's update counter: it moves again once nothing blocks that thread.</param>
        public DialogService(IDialogBackend backend, Func<long> updates, int closeWaitMs = DefaultCloseWaitMs)
        {
            _backend = backend;
            _updates = updates;
            _closeWaitMs = closeWaitMs;
        }

        /// <summary>
        /// Adds <c>dialogs</c> (the modal windows open now, frontmost first; empty when the look found none) or
        /// <c>dialogProbe: "unanswered"</c> (the main thread runs code, so it is not waiting in a dialog) to a ping
        /// answer. Adds nothing while the main thread is updating, or when the look is unsupported or failed.
        /// </summary>
        public void Describe(JObject ping, long msSinceUpdate)
        {
            if (msSinceUpdate < ProbeAfterMs) return;
            DialogProbe probe;
            lock (_gate)
            {
                var maxAgeMs = _cached?.Outcome == ProbeOutcome.Unanswered ? UnansweredCacheMs : AnsweredCacheMs;
                if (_cached == null || ElapsedMs(_cachedAt) >= maxAgeMs)
                {
                    _cached = _backend.Probe(ProbeTimeoutMs);
                    _cachedAt = Stopwatch.GetTimestamp();
                }
                probe = _cached;
            }
            if (probe.Outcome == ProbeOutcome.Answered) ping["dialogs"] = new JArray(probe.Dialogs.Select(d => d.ToJson()));
            else if (probe.Outcome == ProbeOutcome.Unanswered) ping["dialogProbe"] = "unanswered";
        }

        /// <summary>
        /// Serves <c>dialog/answer {button?: string, index?: int, title?: string}</c>: presses one button of the
        /// frontmost modal dialog and reports whether the dialog went away. Returns the response message.
        /// </summary>
        public JObject Answer(JToken id, JObject parameters)
        {
            if (!TryRead(parameters, "button", JTokenType.String, out var buttonToken)
                || !TryRead(parameters, "index", JTokenType.Integer, out var indexToken)
                || !TryRead(parameters, "title", JTokenType.String, out var titleToken))
            {
                return Messages.Error(id, Messages.ErrorCodes.InvalidParams, "dialog/answer needs {button?: string, index?: integer, title?: string}");
            }
            var button = (string)buttonToken;
            var index = indexToken != null ? (int?)(long)indexToken : null;
            var title = (string)titleToken;
            if ((button == null) == (index == null))
                return Messages.Error(id, Messages.ErrorCodes.InvalidParams, "give either 'button' (a label) or 'index' (1-based), not both and not neither");

            lock (_gate)
            {
                _cached = null; // whatever happens next, what pings saw before is out of date
                var probe = _backend.Probe(ProbeTimeoutMs);
                switch (probe.Outcome)
                {
                    case ProbeOutcome.Unsupported:
                        return Messages.Error(id, Messages.ErrorCodes.DialogUnsupported, UnsupportedMessage);
                    case ProbeOutcome.Unanswered:
                        return Messages.Error(id, Messages.ErrorCodes.NoDialog,
                            "no modal dialog to answer: the main thread is not waiting in one (it is running code)");
                    case ProbeOutcome.Failed:
                        return Messages.Error(id, Messages.ErrorCodes.DialogFailed, $"could not look for modal dialogs: {probe.Error}");
                }
                if (probe.Dialogs.Count == 0)
                    return Messages.Error(id, Messages.ErrorCodes.NoDialog, "no modal dialog is open");

                var dialog = probe.Dialogs[0];
                if (title != null && !string.Equals(dialog.Title, title.Trim(), StringComparison.OrdinalIgnoreCase))
                    return Messages.Error(id, Messages.ErrorCodes.DialogChanged,
                        $"the open dialog is not \"{title.Trim()}\" but {dialog.Describe()}; nothing was pressed");

                var buttonIndex = dialog.FindButton(button, index, out var why);
                if (buttonIndex < 0) return Messages.Error(id, Messages.ErrorCodes.ButtonNotFound, $"{why}; nothing was pressed");

                var updatesBefore = _updates();
                var press = _backend.Press(dialog, buttonIndex, PressTimeoutMs);
                switch (press.Outcome)
                {
                    case PressOutcome.Pressed:
                    case PressOutcome.Unknown: // the main thread took the request: whether it pressed shows below
                        break;
                    case PressOutcome.Changed:
                        return Messages.Error(id, Messages.ErrorCodes.DialogChanged,
                            "the dialog changed or closed before the press; nothing was pressed");
                    case PressOutcome.Unanswered:
                        return Messages.Error(id, Messages.ErrorCodes.NoDialog,
                            "the main thread stopped waiting in the dialog before the press; nothing was pressed");
                    case PressOutcome.Unsupported:
                        return Messages.Error(id, Messages.ErrorCodes.DialogUnsupported, UnsupportedMessage);
                    default:
                        return Messages.Error(id, Messages.ErrorCodes.DialogFailed, $"{press.Error ?? "the press failed"}; the dialog may still be open");
                }

                var closed = WaitClosed(dialog, updatesBefore, out var openNow);
                _cached = null;
                return Messages.Ok(id, new JObject
                {
                    ["pressed"] = dialog.Buttons[buttonIndex],
                    ["title"] = dialog.Title,
                    ["closed"] = closed,
                    ["dialogs"] = new JArray(openNow.Dialogs.Select(d => d.ToJson())),
                });
            }
        }

        const string UnsupportedMessage =
            "this Editor cannot look for modal dialogs (supported in macOS and Windows Editors, not in batch mode)";

        /// <summary>
        /// The dialog is gone when the main thread updates again, when it runs code (it left the dialog's event loop),
        /// or when the frontmost dialog is a different one. A new dialog that looks exactly the same counts as the old
        /// one still being open. A look that fails tells nothing, so it is repeated until the wait runs out, and a
        /// dialog nobody could see closing is reported as not closed.
        /// </summary>
        bool WaitClosed(ModalDialog pressed, long updatesBefore, out DialogProbe openNow)
        {
            openNow = DialogProbe.Answered(null);
            var started = Stopwatch.GetTimestamp();
            for (;;)
            {
                if (_updates() != updatesBefore) return true;
                var probe = _backend.Probe(ProbeTimeoutMs);
                if (probe.Outcome == ProbeOutcome.Unanswered) return true;
                if (probe.Outcome == ProbeOutcome.Unsupported) return false; // the backend went away: nothing more to learn
                var answered = probe.Outcome == ProbeOutcome.Answered;
                if (answered && (probe.Dialogs.Count == 0 || !probe.Dialogs[0].Matches(pressed)))
                {
                    openNow = probe;
                    return true;
                }
                if (ElapsedMs(started) >= _closeWaitMs)
                {
                    if (answered) openNow = probe;
                    return false;
                }
                Thread.Sleep(ClosePollMs);
            }
        }

        /// <summary>False when the member is there with another type; a missing or null member reads as null.</summary>
        static bool TryRead(JObject parameters, string name, JTokenType type, out JToken value)
        {
            value = parameters?[name];
            if (value == null || value.Type == JTokenType.Null)
            {
                value = null;
                return true;
            }
            return value.Type == type;
        }

        static long ElapsedMs(long since) => (Stopwatch.GetTimestamp() - since) * 1000 / Stopwatch.Frequency;
    }
}
