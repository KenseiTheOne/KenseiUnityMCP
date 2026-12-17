using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Kensei.UnityMcp.Dialogs
{
    /// <summary>
    /// macOS: reads the Editor's own modal windows through the Accessibility API and presses their buttons.
    /// <para>
    /// A process may ask Accessibility about itself without the Accessibility permission (measured: it works with
    /// AXIsProcessTrusted() == false, and none of these calls can raise a permission prompt). Such a request is not
    /// sent anywhere: it runs AppKit code on the calling thread, and AppKit belongs to the main thread. So the socket
    /// thread never calls Accessibility. It signals a run loop source installed on the main run loop for the common
    /// modes, which include the modal-panel mode, and the main thread itself reads the windows (and presses the
    /// button) from inside the dialog's event loop. The only native calls made off the main thread are
    /// CFRunLoopSourceSignal and CFRunLoopWakeUp, both documented as thread-safe.
    /// </para>
    /// <para>
    /// A main thread that runs code (an import, a compilation, a long tool call) does not run its run loop, so the
    /// source does not fire and the look ends as <see cref="ProbeOutcome.Unanswered"/>: that is how "busy" is told
    /// from "waiting in a dialog". The source is invalidated before every domain reload, so native code never calls
    /// into an unloaded domain.
    /// </para>
    /// </summary>
    internal sealed class MacDialogs : IDialogBackend
    {
        const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
        const string LibSystem = "/usr/lib/libSystem.dylib";

        const int AxSuccess = 0;
        const int AxNoValue = -25212;
        /// <summary>Bounds a request that leaves the process (a file picker's content lives in a system service).</summary>
        const float AxMessagingTimeoutSeconds = 0.25f;
        const int MaxWindows = 64;
        const int MaxChildren = 128;
        const int MaxStringLength = 4096;
        /// <summary>Extra wait for a job the main thread has already started: it ends within milliseconds.</summary>
        const int RunningGraceMs = 1500;
        const string PrivateModeName = "KenseiUnityMcpDialogs";

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void PerformCallback(IntPtr info);

        static readonly object SourceLock = new object();
        static PerformCallback _perform; // keeps the native thunk alive for as long as the source exists
        static IntPtr _source;
        static IntPtr _mainLoop;
        static IntPtr _privateMode;
        static int _pid;
        static Names _names;
        static Job _pending;
        static bool _unloadHooked;

        public static bool Installed
        {
            get { lock (SourceLock) return _source != IntPtr.Zero; }
        }

        /// <summary>Main thread only. Returns false (and installs nothing) when the system libraries are not as expected.</summary>
        public static bool Install()
        {
            lock (SourceLock)
            {
                if (_source != IntPtr.Zero) return true;
                try
                {
                    var commonModes = ReadSymbol("kCFRunLoopCommonModes");
                    var mainLoop = CFRunLoopGetMain();
                    if (commonModes == IntPtr.Zero || mainLoop == IntPtr.Zero) return false;

                    _pid = Process.GetCurrentProcess().Id;
                    _names = Names.Create();
                    _perform = Perform;
                    var context = new CFRunLoopSourceContext { perform = Marshal.GetFunctionPointerForDelegate(_perform) };
                    var source = CFRunLoopSourceCreate(IntPtr.Zero, IntPtr.Zero, ref context);
                    if (source == IntPtr.Zero)
                    {
                        _names.Release();
                        _perform = null;
                        return false;
                    }
                    CFRunLoopAddSource(mainLoop, source, commonModes);
                    // A mode nothing else is registered in: tests serve the source through it without running the
                    // Editor's own timers and sources. Nobody runs it otherwise.
                    _privateMode = NewString(PrivateModeName);
                    CFRunLoopAddSource(mainLoop, source, _privateMode);
                    _mainLoop = mainLoop;
                    _source = source;
                    // Backstop for a reload whose beforeAssemblyReload handlers never reached Uninstall (an earlier
                    // handler threw): the source must not outlive the domain its callback lives in.
                    if (!_unloadHooked)
                    {
                        AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
                        _unloadHooked = true;
                    }
                    return true;
                }
                catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
                {
                    _perform = null;
                    return false;
                }
            }
        }

        static void OnDomainUnload(object sender, EventArgs e) => Uninstall();

        /// <summary>
        /// Any thread; safe to call twice. After it returns the callback does nothing more: the source is invalidated
        /// (CFRunLoopSourceInvalidate is thread-safe), and a callback that was already running has finished, because
        /// it holds the same lock while it works.
        /// </summary>
        public static void Uninstall()
        {
            lock (SourceLock)
            {
                if (_source == IntPtr.Zero) return;
                CFRunLoopSourceInvalidate(_source);
                CFRelease(_source);
                _source = IntPtr.Zero;
                _mainLoop = IntPtr.Zero;
                CFRelease(_privateMode);
                _privateMode = IntPtr.Zero;
                _names.Release();
                Volatile.Write(ref _pending, null);
                // _perform stays referenced until the domain goes: nothing calls it, and freeing it buys nothing.
            }
        }

        public DialogProbe Probe(int timeoutMs)
        {
            var job = new Job();
            return ProbeFor(Run(job, timeoutMs), job.Probe);
        }

        public PressResult Press(ModalDialog expected, int buttonIndex, int timeoutMs)
        {
            var job = new Job { Expected = expected, ButtonIndex = buttonIndex };
            return PressFor(Run(job, timeoutMs), job.Press);
        }

        internal const string StillLooking = "the main thread took the request but has not finished it yet";

        /// <summary>
        /// What a look that ended as <paramref name="end"/> tells. Only a request the main thread never took means
        /// "it runs code, it is not in a dialog"; one it took and did not finish says nothing either way.
        /// </summary>
        internal static DialogProbe ProbeFor(JobEnd end, DialogProbe served)
        {
            switch (end)
            {
                case JobEnd.Done: return served ?? DialogProbe.Failed("the look ended without a result");
                case JobEnd.NotInstalled: return DialogProbe.Unsupported;
                case JobEnd.Started: return DialogProbe.Failed(StillLooking);
                default: return DialogProbe.Unanswered;
            }
        }

        internal static PressResult PressFor(JobEnd end, PressResult served)
        {
            switch (end)
            {
                case JobEnd.Done: return served;
                case JobEnd.NotInstalled: return new PressResult(PressOutcome.Unsupported);
                case JobEnd.Started: return new PressResult(PressOutcome.Unknown);
                default: return new PressResult(PressOutcome.Unanswered);
            }
        }

        /// <summary>
        /// For tests, main thread only: serves the source the way the Editor's event loop does, but in the private
        /// mode, so nothing else of the Editor runs.
        /// </summary>
        internal static void RunMainLoopOnce(double seconds)
        {
            if (_privateMode != IntPtr.Zero) CFRunLoopRunInMode(_privateMode, seconds, true);
        }

        /// <summary>How a request to the main thread ended for the thread that made it.</summary>
        internal enum JobEnd
        {
            Done,
            /// <summary>The main thread never took it within the wait: it does not run its event loop.</summary>
            NotStarted,
            /// <summary>The main thread took it but did not finish within the wait and the grace period.</summary>
            Started,
            NotInstalled,
        }

        sealed class Job
        {
            public const int Queued = 0, Running = 1, Abandoned = 2;
            public int State;
            public readonly ManualResetEventSlim Finished = new ManualResetEventSlim(false);
            /// <summary>Set for a press: the dialog the caller read, and the button to press in it.</summary>
            public ModalDialog Expected;
            public int ButtonIndex;
            public DialogProbe Probe;
            public PressResult Press;
        }

        /// <summary>Hands the job to the main thread and waits for it. Any thread.</summary>
        static JobEnd Run(Job job, int timeoutMs)
        {
            lock (SourceLock)
            {
                if (_source == IntPtr.Zero) return JobEnd.NotInstalled;
                // A job left behind by a caller that stopped waiting is replaced: it was abandoned, so it does nothing.
                Volatile.Write(ref _pending, job);
                CFRunLoopSourceSignal(_source);
                CFRunLoopWakeUp(_mainLoop);
            }
            if (job.Finished.Wait(timeoutMs)) return JobEnd.Done;
            if (Interlocked.CompareExchange(ref job.State, Job.Abandoned, Job.Queued) == Job.Queued)
            {
                Interlocked.CompareExchange(ref _pending, null, job);
                return JobEnd.NotStarted;
            }
            return job.Finished.Wait(RunningGraceMs) ? JobEnd.Done : JobEnd.Started;
        }

        /// <summary>Run loop source callback: main thread, possibly inside a modal dialog's event loop. Must not throw.</summary>
        [AOT.MonoPInvokeCallback(typeof(PerformCallback))]
        static void Perform(IntPtr info)
        {
            try
            {
                // Held while the windows are read, so Uninstall on another thread cannot free what the scan uses.
                // Nobody holds this lock while waiting for the main thread, so taking it here cannot deadlock.
                lock (SourceLock)
                {
                    if (_source == IntPtr.Zero) return;
                    var job = Interlocked.Exchange(ref _pending, null);
                    if (job == null) return;
                    if (Interlocked.CompareExchange(ref job.State, Job.Running, Job.Queued) != Job.Queued) return;
                    try
                    {
                        Serve(job);
                    }
                    catch (Exception e)
                    {
                        job.Probe = DialogProbe.Failed(e.Message);
                        job.Press = new PressResult(PressOutcome.Failed, e.Message);
                    }
                    job.Finished.Set();
                }
            }
            catch
            {
                // Nothing may escape into the native run loop.
            }
        }

        static void Serve(Job job)
        {
            using (var scan = new Scan())
            {
                scan.Run();
                job.Probe = scan.Error != null ? DialogProbe.Failed(scan.Error) : DialogProbe.Answered(scan.Dialogs.ToArray());
                if (job.Expected == null) return;

                if (scan.Error != null)
                {
                    job.Press = new PressResult(PressOutcome.Failed, scan.Error);
                }
                else if (scan.Dialogs.Count == 0 || !scan.Dialogs[0].Matches(job.Expected))
                {
                    job.Press = new PressResult(PressOutcome.Changed);
                }
                else if (job.ButtonIndex < 0 || job.ButtonIndex >= scan.Buttons[0].Count)
                {
                    job.Press = new PressResult(PressOutcome.Failed, "no such button");
                }
                else
                {
                    var error = AXUIElementPerformAction(scan.Buttons[0][job.ButtonIndex], _names.Press);
                    job.Press = error == AxSuccess
                        ? new PressResult(PressOutcome.Pressed)
                        : new PressResult(PressOutcome.Failed, $"the Accessibility press failed (AXError {error})");
                }
            }
        }

        /// <summary>One pass over the application's windows. Main thread only; owns the CF objects it copied.</summary>
        sealed class Scan : IDisposable
        {
            readonly List<IntPtr> _owned = new List<IntPtr>();
            public readonly List<ModalDialog> Dialogs = new List<ModalDialog>();
            /// <summary>Parallel to <see cref="Dialogs"/>: the elements of each dialog's buttons, valid until disposal.</summary>
            public readonly List<List<IntPtr>> Buttons = new List<List<IntPtr>>();
            public string Error;

            public void Run()
            {
                var app = AXUIElementCreateApplication(_pid);
                if (app == IntPtr.Zero)
                {
                    Error = "AXUIElementCreateApplication returned null";
                    return;
                }
                _owned.Add(app);
                AXUIElementSetMessagingTimeout(app, AxMessagingTimeoutSeconds);

                var error = AXUIElementCopyAttributeValue(app, _names.Windows, out var windows);
                if (error == AxNoValue) return; // no windows at all
                if (error != AxSuccess)
                {
                    Error = $"the Editor's windows could not be read (AXError {error})";
                    return;
                }
                if (windows == IntPtr.Zero) return;
                _owned.Add(windows);
                if (CFGetTypeID(windows) != CFArrayGetTypeID()) return;

                var count = Math.Min((long)CFArrayGetCount(windows), MaxWindows);
                for (long i = 0; i < count; i++)
                {
                    var window = CFArrayGetValueAtIndex(windows, (IntPtr)i);
                    if (window == IntPtr.Zero) continue;
                    AXUIElementSetMessagingTimeout(window, AxMessagingTimeoutSeconds);
                    if (ReadBool(window, _names.Modal) != true) continue;
                    ReadWindow(window);
                }
            }

            void ReadWindow(IntPtr window)
            {
                var title = ReadString(window, _names.Title);
                var texts = new List<string>();
                var names = new List<string>();
                var elements = new List<IntPtr>();
                var roles = new List<string>();
                var complete = false; // every child was looked at

                if (AXUIElementCopyAttributeValue(window, _names.Children, out var children) == AxSuccess && children != IntPtr.Zero)
                {
                    _owned.Add(children);
                    var total = CFGetTypeID(children) == CFArrayGetTypeID() ? (long)CFArrayGetCount(children) : -1;
                    var count = Math.Min(total, MaxChildren);
                    complete = total >= 0 && total <= MaxChildren;
                    for (long i = 0; i < count; i++)
                    {
                        var child = CFArrayGetValueAtIndex(children, (IntPtr)i);
                        if (child == IntPtr.Zero)
                        {
                            roles.Add("");
                            continue;
                        }
                        AXUIElementSetMessagingTimeout(child, AxMessagingTimeoutSeconds);
                        var role = ReadString(child, _names.Role);
                        roles.Add(role);
                        if (role == "AXStaticText")
                        {
                            texts.Add(ReadString(child, _names.Value));
                        }
                        else if (role == "AXButton")
                        {
                            // The close/minimize/zoom buttons of a window have no title; a disabled button cannot be pressed.
                            var name = ReadString(child, _names.Title).Trim();
                            if (name.Length == 0 || ReadBool(child, _names.Enabled) == false) continue;
                            names.Add(name);
                            elements.Add(child);
                        }
                    }
                }

                // The splash screen shown while a project opens is such a window: it asks nothing and closes by itself.
                if (title.Trim().Length == 0 && names.Count == 0) return;

                // Buttons are offered only for a window built like a message box. A file picker or a form is reported
                // by its title alone: pressing its Save or OK would submit whatever it holds at that moment.
                if (!complete || !IsBuiltLikeAMessageBox(roles))
                {
                    names.Clear();
                    elements.Clear();
                }

                var dialog = ModalDialog.FromWindow(title, texts, names);
                if (dialog.Buttons.Count != elements.Count) elements.Clear(); // never press by a list that does not line up
                Dialogs.Add(elements.Count == dialog.Buttons.Count ? dialog : new ModalDialog(dialog.Title, dialog.Message, null));
                Buttons.Add(elements);
            }

            public void Dispose()
            {
                foreach (var cf in _owned) CFRelease(cf);
                _owned.Clear();
            }

            static string ReadString(IntPtr element, IntPtr attribute)
            {
                if (AXUIElementCopyAttributeValue(element, attribute, out var value) != AxSuccess || value == IntPtr.Zero) return "";
                try
                {
                    return CFGetTypeID(value) == CFStringGetTypeID() ? ToManaged(value) : "";
                }
                finally
                {
                    CFRelease(value);
                }
            }

            static bool? ReadBool(IntPtr element, IntPtr attribute)
            {
                if (AXUIElementCopyAttributeValue(element, attribute, out var value) != AxSuccess || value == IntPtr.Zero) return null;
                try
                {
                    return CFGetTypeID(value) == CFBooleanGetTypeID() ? CFBooleanGetValue(value) : (bool?)null;
                }
                finally
                {
                    CFRelease(value);
                }
            }
        }

        /// <summary>
        /// The roles an alert's window holds directly, as a real Editor showed them: an icon, the title and message
        /// texts, the buttons. AXCheckBox is the "don't ask again" box of an alert with an opt-out.
        /// </summary>
        static readonly HashSet<string> MessageBoxRoles = new HashSet<string>(StringComparer.Ordinal)
        {
            "AXStaticText", "AXButton", "AXImage", "AXCheckBox",
        };

        /// <summary>
        /// True when every direct child of a window has one of the <see cref="MessageBoxRoles"/>. Anything else (a
        /// text field, a list, a group, a child whose role cannot be read, such as a file picker's content that lives
        /// in a system service) makes the window something other than a message box. Written as an allow-list on
        /// purpose: a kind of window never seen before must not become one whose buttons get pressed.
        /// </summary>
        internal static bool IsBuiltLikeAMessageBox(IEnumerable<string> childRoles)
        {
            foreach (var role in childRoles)
                if (role == null || !MessageBoxRoles.Contains(role)) return false;
            return true;
        }

        /// <summary>The CFString constants the scan needs, created once per install.</summary>
        struct Names
        {
            public IntPtr Windows, Modal, Title, Children, Role, Value, Enabled, Press;

            public static Names Create() => new Names
            {
                Windows = NewString("AXWindows"),
                Modal = NewString("AXModal"),
                Title = NewString("AXTitle"),
                Children = NewString("AXChildren"),
                Role = NewString("AXRole"),
                Value = NewString("AXValue"),
                Enabled = NewString("AXEnabled"),
                Press = NewString("AXPress"),
            };

            public void Release()
            {
                foreach (var name in new[] { Windows, Modal, Title, Children, Role, Value, Enabled, Press })
                    if (name != IntPtr.Zero) CFRelease(name);
                this = default;
            }
        }

        static IntPtr NewString(string text) => CFStringCreateWithCharacters(IntPtr.Zero, text, (IntPtr)text.Length);

        static string ToManaged(IntPtr cfString)
        {
            var length = (int)Math.Min((long)CFStringGetLength(cfString), MaxStringLength);
            if (length <= 0) return "";
            var buffer = Marshal.AllocHGlobal(length * sizeof(char));
            try
            {
                CFStringGetCharacters(cfString, new CFRange { location = IntPtr.Zero, length = (IntPtr)length }, buffer);
                return Marshal.PtrToStringUni(buffer, length);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>Reads an exported pointer constant such as kCFRunLoopCommonModes.</summary>
        static IntPtr ReadSymbol(string name)
        {
            var address = dlsym(new IntPtr(-2) /* RTLD_DEFAULT */, name);
            return address == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(address);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CFRange
        {
            public IntPtr location;
            public IntPtr length;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CFRunLoopSourceContext
        {
            public IntPtr version; // 0: a source that fires when signaled
            public IntPtr info;
            public IntPtr retain;
            public IntPtr release;
            public IntPtr copyDescription;
            public IntPtr equal;
            public IntPtr hash;
            public IntPtr schedule;
            public IntPtr cancel;
            public IntPtr perform;
        }

        [DllImport(LibSystem)]
        static extern IntPtr dlsym(IntPtr handle, [MarshalAs(UnmanagedType.LPStr)] string symbol);

        [DllImport(CoreFoundation)]
        static extern IntPtr CFRunLoopGetMain();

        [DllImport(CoreFoundation)]
        static extern IntPtr CFRunLoopSourceCreate(IntPtr allocator, IntPtr order, ref CFRunLoopSourceContext context);

        [DllImport(CoreFoundation)]
        static extern void CFRunLoopAddSource(IntPtr runLoop, IntPtr source, IntPtr mode);

        [DllImport(CoreFoundation)]
        static extern void CFRunLoopSourceSignal(IntPtr source);

        [DllImport(CoreFoundation)]
        static extern void CFRunLoopWakeUp(IntPtr runLoop);

        [DllImport(CoreFoundation)]
        static extern void CFRunLoopSourceInvalidate(IntPtr source);

        [DllImport(CoreFoundation)]
        static extern int CFRunLoopRunInMode(IntPtr mode, double seconds, [MarshalAs(UnmanagedType.U1)] bool returnAfterSourceHandled);

        [DllImport(CoreFoundation)]
        static extern void CFRelease(IntPtr cf);

        [DllImport(CoreFoundation)]
        static extern UIntPtr CFGetTypeID(IntPtr cf);

        [DllImport(CoreFoundation)]
        static extern UIntPtr CFStringGetTypeID();

        [DllImport(CoreFoundation)]
        static extern UIntPtr CFArrayGetTypeID();

        [DllImport(CoreFoundation)]
        static extern UIntPtr CFBooleanGetTypeID();

        [DllImport(CoreFoundation)]
        [return: MarshalAs(UnmanagedType.U1)]
        static extern bool CFBooleanGetValue(IntPtr boolean);

        [DllImport(CoreFoundation)]
        static extern IntPtr CFArrayGetCount(IntPtr array);

        [DllImport(CoreFoundation)]
        static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, IntPtr index);

        [DllImport(CoreFoundation)]
        static extern IntPtr CFStringCreateWithCharacters(IntPtr allocator, [MarshalAs(UnmanagedType.LPWStr)] string characters, IntPtr length);

        [DllImport(CoreFoundation)]
        static extern IntPtr CFStringGetLength(IntPtr cfString);

        [DllImport(CoreFoundation)]
        static extern void CFStringGetCharacters(IntPtr cfString, CFRange range, IntPtr buffer);

        [DllImport(ApplicationServices)]
        static extern IntPtr AXUIElementCreateApplication(int pid);

        [DllImport(ApplicationServices)]
        static extern int AXUIElementSetMessagingTimeout(IntPtr element, float seconds);

        [DllImport(ApplicationServices)]
        static extern int AXUIElementCopyAttributeValue(IntPtr element, IntPtr attribute, out IntPtr value);

        [DllImport(ApplicationServices)]
        static extern int AXUIElementPerformAction(IntPtr element, IntPtr action);
    }
}
