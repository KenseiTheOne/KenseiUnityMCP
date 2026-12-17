using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Kensei.UnityMcp.Dialogs
{
    /// <summary>
    /// Windows: finds the Editor's modal windows with Win32 and presses a message box button by posting WM_COMMAND.
    /// <para>
    /// UNTESTED: written without a Windows machine, from the Win32 documentation. It compiles on every platform (so
    /// a mistake cannot break the plugin's build on Windows unnoticed) but has never run. Only <see cref="DialogWatch"/>
    /// creates it, and only in a Windows Editor. Where it has to guess, it guesses towards reporting less and
    /// pressing nothing.
    /// </para>
    /// <para>
    /// Every call here is safe from a thread that does not own the windows: enumeration and state queries read
    /// window-manager data, texts are read with SendMessageTimeout (never a plain SendMessage or GetWindowText, which
    /// would wait forever on a main thread that runs code instead of pumping messages), and the press is a
    /// PostMessage. No Windows permission is involved: the windows belong to this process.
    /// </para>
    /// <para>
    /// A window holds the main thread when that thread made it and it is visible and enabled while its owner is
    /// disabled: a modal window disables its owner for as long as it is open. A progress window has no owner, and a
    /// window another thread made (its message box, a floating helper) waits on that thread, so neither counts.
    /// Buttons are offered only for a dialog-class window ("#32770") that holds nothing but texts and buttons.
    /// </para>
    /// </summary>
    internal sealed class WindowsDialogs : IDialogBackend
    {
        const uint GwOwner = 4;
        const int GwlStyle = -16;
        const uint WmGetText = 0x000D;
        const uint WmCommand = 0x0111;
        const uint SmtoAbortIfHung = 0x0002;
        const long WsVisible = 0x10000000L;
        const long BsTypeMask = 0x0000000FL; // BS_PUSHBUTTON = 0, BS_DEFPUSHBUTTON = 1
        const long EsReadOnly = 0x0800L;
        const string DialogClass = "#32770";
        const int MaxWindows = 4096;
        const int MaxControls = 128;
        const int TextCapacity = 4096;
        /// <summary>For one text; the whole look is bounded by the caller's timeout.</summary>
        const int TextTimeoutMs = 200;

        readonly uint _pid = (uint)Process.GetCurrentProcess().Id;
        readonly uint _mainThreadId;

        /// <summary>Main thread only (and only on Windows): remembers which thread's windows can hold the Editor.</summary>
        public WindowsDialogs()
        {
            _mainThreadId = GetCurrentThreadId();
        }

        public DialogProbe Probe(int timeoutMs)
        {
            try
            {
                var windows = FindModalWindows(new Deadline(timeoutMs), out var unanswered);
                return unanswered ? DialogProbe.Unanswered : DialogProbe.Answered(windows.Select(w => w.Dialog).ToArray());
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                return DialogProbe.Unsupported;
            }
            catch (Exception e)
            {
                return DialogProbe.Failed(e.Message);
            }
        }

        public PressResult Press(ModalDialog expected, int buttonIndex, int timeoutMs)
        {
            try
            {
                var windows = FindModalWindows(new Deadline(timeoutMs), out var unanswered);
                if (unanswered) return new PressResult(PressOutcome.Unanswered);
                if (windows.Count == 0 || !windows[0].Dialog.Matches(expected)) return new PressResult(PressOutcome.Changed);
                var window = windows[0];
                if (buttonIndex < 0 || buttonIndex >= window.Buttons.Count) return new PressResult(PressOutcome.Failed, "no such button");

                var button = window.Buttons[buttonIndex];
                if (!IsWindowEnabled(button)) return new PressResult(PressOutcome.Failed, "the button is disabled");
                // WM_COMMAND with BN_CLICKED (0) in the high word is what the dialog receives when the button is clicked.
                var id = GetDlgCtrlID(button) & 0xFFFF;
                return PostMessageW(window.Handle, WmCommand, (IntPtr)id, button)
                    ? new PressResult(PressOutcome.Pressed)
                    : new PressResult(PressOutcome.Failed, $"PostMessage failed (Win32 error {Marshal.GetLastWin32Error()})");
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                return new PressResult(PressOutcome.Unsupported);
            }
            catch (Exception e)
            {
                return new PressResult(PressOutcome.Failed, e.Message);
            }
        }

        /// <summary>What Win32 says about a top-level window, as far as it decides whether the window is modal.</summary>
        internal struct WindowFacts
        {
            public uint ProcessId;
            public uint ThreadId;
            public bool Visible;
            public bool Enabled;
            public bool HasOwner;
            public bool OwnerEnabled;
        }

        /// <summary>
        /// True for a window of this process that the main thread made and that is visible and enabled while its
        /// owner is disabled.
        /// </summary>
        internal static bool HoldsMainThread(WindowFacts window, uint processId, uint mainThreadId) =>
            window.ProcessId == processId && window.ThreadId == mainThreadId
            && window.Visible && window.Enabled && window.HasOwner && !window.OwnerEnabled;

        internal enum ControlKind
        {
            /// <summary>A label, or a text box the user cannot type in (Unity's message box keeps its message in one).</summary>
            Text,
            PushButton,
            /// <summary>A check box, radio button or group box: part of a message box, never offered as a button.</summary>
            OtherButton,
            /// <summary>Anything else: an editable text box, a list, a tree, a toolbar.</summary>
            Foreign,
        }

        internal static ControlKind Classify(string className, long style)
        {
            if (IsClass(className, "Static")) return ControlKind.Text;
            if (IsClass(className, "Edit")) return (style & EsReadOnly) != 0 ? ControlKind.Text : ControlKind.Foreign;
            if (IsClass(className, "Button")) return (style & BsTypeMask) <= 1 ? ControlKind.PushButton : ControlKind.OtherButton;
            return ControlKind.Foreign;
        }

        /// <summary>
        /// Buttons are offered only for a dialog-class window whose every control (shown or hidden) is a text or a
        /// button. A file picker is a dialog too, and its Save and Cancel are ordinary push buttons, but it holds a
        /// dozen other kinds of controls; a form with an editable box submits what the box holds. An allow-list on
        /// purpose: a window never seen before must not become one whose buttons get pressed.
        /// </summary>
        internal static bool OffersButtons(string windowClass, IEnumerable<ControlKind> controls) =>
            IsClass(windowClass, DialogClass) && controls.All(kind => kind != ControlKind.Foreign);

        /// <summary>The time left of one look or press; every wait on the main thread is cut to it.</summary>
        internal sealed class Deadline
        {
            readonly Stopwatch _clock = Stopwatch.StartNew();
            readonly int _totalMs;

            public Deadline(int totalMs)
            {
                _totalMs = totalMs;
            }

            /// <summary>How long one more wait may take, at most <paramref name="capMs"/>; 0 when the time is up.</summary>
            public int Next(int capMs) => (int)Math.Max(0, Math.Min(capMs, _totalMs - _clock.ElapsedMilliseconds));
        }

        sealed class ModalWindow
        {
            public IntPtr Handle;
            public ModalDialog Dialog;
            public List<IntPtr> Buttons;
        }

        /// <summary>
        /// Top-level windows come in Z order, so the first modal one is the frontmost. <paramref name="unanswered"/>
        /// is set, and the search ends at once, when the main thread does not answer for a text or the time is up:
        /// a thread that waits in a dialog pumps messages, so it is not waiting in one.
        /// </summary>
        List<ModalWindow> FindModalWindows(Deadline deadline, out bool unanswered)
        {
            unanswered = false;
            var result = new List<ModalWindow>();
            var window = IntPtr.Zero;
            for (var i = 0; i < MaxWindows; i++)
            {
                window = FindWindowExW(IntPtr.Zero, window, null, null);
                if (window == IntPtr.Zero) break;

                var facts = new WindowFacts { Visible = IsWindowVisible(window), Enabled = IsWindowEnabled(window) };
                facts.ThreadId = GetWindowThreadProcessId(window, out facts.ProcessId);
                var owner = GetWindow(window, GwOwner);
                facts.HasOwner = owner != IntPtr.Zero;
                facts.OwnerEnabled = facts.HasOwner && IsWindowEnabled(owner);
                if (!HoldsMainThread(facts, _pid, _mainThreadId)) continue;

                var modal = ReadWindow(window, deadline);
                if (modal == null)
                {
                    unanswered = true;
                    return result;
                }
                // A window that shows neither a title nor a button asks nothing (a splash screen).
                if (modal.Dialog.Title.Length == 0 && modal.Buttons.Count == 0) continue;
                result.Add(modal);
            }
            return result;
        }

        /// <summary>Null when the main thread did not answer in time; nothing more is asked of it then.</summary>
        ModalWindow ReadWindow(IntPtr window, Deadline deadline)
        {
            if (!TryGetText(window, deadline, out var title)) return null;

            var texts = new List<string>();
            var buttons = new List<(IntPtr Handle, string Label, RECT Rect)>();
            var kinds = new List<ControlKind>();
            var complete = false; // every control was looked at

            var child = IntPtr.Zero;
            for (var i = 0; i <= MaxControls; i++)
            {
                child = FindWindowExW(window, child, null, null);
                if (child == IntPtr.Zero)
                {
                    complete = true;
                    break;
                }
                if (i == MaxControls) break;

                var style = GetWindowLongPtrW(child, GwlStyle).ToInt64();
                var kind = Classify(ClassName(child), style);
                kinds.Add(kind);
                if ((style & WsVisible) == 0) continue; // counted above, but neither shown nor offered
                if (kind == ControlKind.Text)
                {
                    if (!TryGetText(child, deadline, out var text)) return null;
                    texts.Add(text);
                }
                else if (kind == ControlKind.PushButton)
                {
                    if (!TryGetText(child, deadline, out var label)) return null;
                    label = StripMnemonic(label).Trim();
                    if (label.Length == 0) continue;
                    GetWindowRect(child, out var rect);
                    buttons.Add((child, label, rect));
                }
            }

            if (!complete || !OffersButtons(ClassName(window), kinds)) buttons.Clear();
            // As drawn: left to right, then top to bottom.
            var ordered = buttons.OrderBy(b => b.Rect.Top / 8).ThenBy(b => b.Rect.Left).ToList();
            return new ModalWindow
            {
                Handle = window,
                Dialog = ModalDialog.FromWindow(title, texts, ordered.Select(b => b.Label)),
                Buttons = ordered.Select(b => b.Handle).ToList(),
            };
        }

        /// <summary>
        /// Removes the "&amp;" that marks a button's keyboard shortcut ("&amp;Yes", "O&amp;K"): the first one that has a
        /// letter or digit right after it. Any other "&amp;" is part of the label ("Save &amp; Quit").
        /// </summary>
        internal static string StripMnemonic(string label)
        {
            if (string.IsNullOrEmpty(label)) return "";
            for (var i = 0; i + 1 < label.Length; i++)
                if (label[i] == '&' && char.IsLetterOrDigit(label[i + 1]))
                    return label.Remove(i, 1);
            return label;
        }

        static bool IsClass(string className, string expected) => string.Equals(className, expected, StringComparison.OrdinalIgnoreCase);

        static string ClassName(IntPtr window)
        {
            var buffer = new StringBuilder(256);
            return GetClassNameW(window, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
        }

        /// <summary>False when the window's thread did not answer in time, or no time is left.</summary>
        static bool TryGetText(IntPtr window, Deadline deadline, out string text)
        {
            text = "";
            var waitMs = deadline.Next(TextTimeoutMs);
            if (waitMs <= 0) return false;
            var buffer = new StringBuilder(TextCapacity);
            var sent = SendMessageTimeoutW(window, WmGetText, (IntPtr)buffer.Capacity, buffer, SmtoAbortIfHung, (uint)waitMs, out _);
            if (sent == IntPtr.Zero) return false;
            text = buffer.ToString();
            return true;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern IntPtr FindWindowExW(IntPtr parent, IntPtr childAfter, string className, string windowName);

        [DllImport("user32.dll", ExactSpelling = true)]
        static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool IsWindowEnabled(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true)]
        static extern IntPtr GetWindow(IntPtr window, uint command);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int GetClassNameW(IntPtr window, StringBuilder className, int maxCount);

        // The Editor is 64-bit only; user32 exports GetWindowLongPtrW only in 64-bit Windows.
        [DllImport("user32.dll", ExactSpelling = true)]
        static extern IntPtr GetWindowLongPtrW(IntPtr window, int index);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wParam, StringBuilder lParam, uint flags, uint timeoutMs, out IntPtr result);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", ExactSpelling = true)]
        static extern int GetDlgCtrlID(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetWindowRect(IntPtr window, out RECT rect);
    }
}
