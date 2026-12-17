using System.Collections.Generic;

namespace Kensei.UnityMcp.Dialogs
{
    internal enum ProbeOutcome
    {
        /// <summary>The look succeeded; <see cref="DialogProbe.Dialogs"/> lists the modal windows (maybe none).</summary>
        Answered,
        /// <summary>The main thread did not serve the look in time: it runs code, it does not wait in a dialog.</summary>
        Unanswered,
        /// <summary>This platform or Editor mode has no way to look.</summary>
        Unsupported,
        /// <summary>The operating system refused or failed; <see cref="DialogProbe.Error"/> says how.</summary>
        Failed,
    }

    internal sealed class DialogProbe
    {
        static readonly ModalDialog[] None = new ModalDialog[0];

        DialogProbe(ProbeOutcome outcome, IReadOnlyList<ModalDialog> dialogs, string error)
        {
            Outcome = outcome;
            Dialogs = dialogs ?? None;
            Error = error;
        }

        public ProbeOutcome Outcome { get; }
        /// <summary>Frontmost first; never null.</summary>
        public IReadOnlyList<ModalDialog> Dialogs { get; }
        public string Error { get; }

        public static DialogProbe Answered(IReadOnlyList<ModalDialog> dialogs) => new DialogProbe(ProbeOutcome.Answered, dialogs, null);
        public static readonly DialogProbe Unanswered = new DialogProbe(ProbeOutcome.Unanswered, null, null);
        public static readonly DialogProbe Unsupported = new DialogProbe(ProbeOutcome.Unsupported, null, null);
        public static DialogProbe Failed(string error) => new DialogProbe(ProbeOutcome.Failed, null, error);
    }

    internal enum PressOutcome
    {
        /// <summary>The press was delivered to the button.</summary>
        Pressed,
        /// <summary>The frontmost dialog is no longer the expected one; nothing was pressed.</summary>
        Changed,
        /// <summary>The main thread did not serve the request in time; nothing was pressed.</summary>
        Unanswered,
        /// <summary>The request reached the main thread but its outcome was not reported in time.</summary>
        Unknown,
        Unsupported,
        Failed,
    }

    internal readonly struct PressResult
    {
        public PressResult(PressOutcome outcome, string error = null)
        {
            Outcome = outcome;
            Error = error;
        }

        public PressOutcome Outcome { get; }
        public string Error { get; }
    }

    /// <summary>
    /// Looks for modal windows and presses their buttons through the operating system. Both methods are called from
    /// socket threads while the main thread is blocked, must return within about <c>timeoutMs</c>, and must never
    /// touch Unity API.
    /// </summary>
    internal interface IDialogBackend
    {
        DialogProbe Probe(int timeoutMs);

        /// <summary>
        /// Presses button <paramref name="buttonIndex"/> of the frontmost modal dialog, but only while that dialog
        /// still <see cref="ModalDialog.Matches"/> <paramref name="expected"/>.
        /// </summary>
        PressResult Press(ModalDialog expected, int buttonIndex, int timeoutMs);
    }
}
