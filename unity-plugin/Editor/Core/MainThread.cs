using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace Kensei.UnityMcp
{
    /// <summary>
    /// Runs work on the Editor main thread from <see cref="EditorApplication.update"/>, keeps volatile copies of
    /// Editor state for the socket threads, and wakes a throttled (unfocused) Editor via the internal
    /// EditorApplication.SignalTick, which is thread-safe. Without SignalTick everything still works, just with
    /// ~200 ms latency per hop instead of ~100 ms (M0 measurements).
    /// </summary>
    internal static class MainThread
    {
        const int PumpIntervalMs = 16;
        const int WakeTailTicks = 16; // ~250 ms of follow-up kicks after each Post

        static readonly ConcurrentQueue<Action> Queue = new ConcurrentQueue<Action>();
        static readonly List<Waiter> Waiters = new List<Waiter>();
        static Action _signalTick;
        static Action _callDelayFunctions;
        static Thread _pumpThread;
        static volatile bool _stopping;
        static int _wakeTicks;
        static int _keepAwake;

        // Snapshot read by the socket threads (ping); written only on the main thread.
        static long _updates;
        static long _lastUpdateTimestamp = Stopwatch.GetTimestamp();
        static volatile bool _isCompiling, _isPlaying, _isPaused, _isUpdating, _isPlayingOrWillChangePlaymode;

        public static bool HasSignalTick => _signalTick != null;

        /// <summary>Thread-safe: how many Editor updates have run in this domain. It stands still while the main thread is blocked.</summary>
        public static long Updates => Interlocked.Read(ref _updates);

        /// <summary>Main thread only.</summary>
        public static void Start()
        {
            var method = typeof(EditorApplication).GetMethod("SignalTick",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (method != null && method.ReturnType == typeof(void))
                _signalTick = (Action)Delegate.CreateDelegate(typeof(Action), method);

            method = typeof(EditorApplication).GetMethod("Internal_CallDelayFunctions",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (method != null && method.ReturnType == typeof(void))
                _callDelayFunctions = (Action)Delegate.CreateDelegate(typeof(Action), method);

            CaptureState();
            EditorApplication.update += Tick;
            _pumpThread = new Thread(Pump) { IsBackground = true, Name = "KenseiUnityMCP pump" };
            _pumpThread.Start();
        }

        /// <summary>Main thread only.</summary>
        public static void Stop()
        {
            _stopping = true;
            EditorApplication.update -= Tick;
            _pumpThread?.Join(200);
        }

        /// <summary>Thread-safe: queues <paramref name="action"/> for the next Editor update and wakes the Editor.</summary>
        public static void Post(Action action)
        {
            Queue.Enqueue(action);
            Wake();
        }

        public static void Wake()
        {
            Interlocked.Exchange(ref _wakeTicks, WakeTailTicks);
            Signal();
        }

        /// <summary>While held, the Editor is kept ticking (in-flight async tool calls finish sooner).</summary>
        public static IDisposable KeepAwake()
        {
            Interlocked.Increment(ref _keepAwake);
            Wake();
            return new Releaser();
        }

        /// <summary>
        /// Main thread only. Completes with true once <paramref name="condition"/> holds (checked every update),
        /// or with false after <paramref name="timeoutMs"/>.
        /// </summary>
        public static Task<bool> WaitUntil(Func<bool> condition, int timeoutMs)
        {
            if (condition()) return Task.FromResult(true);
            var waiter = new Waiter(condition, timeoutMs);
            Waiters.Add(waiter);
            return waiter.Completion.Task;
        }

        /// <summary>How many waits ended because their condition threw. For tests.</summary>
        internal static int FailedWaits { get; private set; }

        public static Task Delay(int ms) => WaitUntil(() => false, ms);

        /// <summary>Thread-safe; answers <c>ping</c> without touching Unity API.</summary>
        public static JObject PingSnapshot(int epoch)
        {
            var sinceUpdate = (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastUpdateTimestamp)) * 1000 / Stopwatch.Frequency;
            return new JObject
            {
                ["epoch"] = epoch,
                ["updates"] = Interlocked.Read(ref _updates),
                ["msSinceUpdate"] = sinceUpdate,
                ["queue"] = Queue.Count,
                ["isCompiling"] = _isCompiling,
                ["isPlaying"] = _isPlaying,
                ["isPaused"] = _isPaused,
                ["isUpdating"] = _isUpdating,
                // True from the moment Play Mode is requested: isPlaying only follows once it is entered.
                ["isPlayingOrWillChangePlaymode"] = _isPlayingOrWillChangePlaymode,
                ["signalTick"] = HasSignalTick,
            };
        }

        static void Tick()
        {
            Interlocked.Increment(ref _updates);
            Interlocked.Exchange(ref _lastUpdateTimestamp, Stopwatch.GetTimestamp());

            while (Queue.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception e) { Debug.LogException(e); }
                // A reply may already be on its way: a ping right after it must see what the action changed, not
                // wait for the end of the tick (delay callbacks below can take tens of ms after a domain reload).
                CaptureState();
            }

            CallDelayedWhileUnfocused();

            // Copy: completing a waiter runs continuations inline, which may add new waiters.
            foreach (var waiter in Waiters.ToArray())
            {
                if (!waiter.TryComplete()) continue;
                Waiters.Remove(waiter);
                CaptureState();
            }

            // After the work: a ping right after a reply must already see what that work changed (e.g. pause).
            CaptureState();
        }

        /// <summary>
        /// An unfocused Editor runs update but not EditorApplication.delayCall, so code that defers work with it (tool
        /// code, run_csharp snippets, Unity's own API) would wait for the user to focus the window. While the plugin
        /// keeps the Editor awake, run those callbacks the way the Editor does when focused.
        /// </summary>
        static void CallDelayedWhileUnfocused()
        {
            if (EditorApplication.delayCall == null) return;
            if (Volatile.Read(ref _keepAwake) == 0 && Volatile.Read(ref _wakeTicks) == 0) return;
            if (UnityEditorInternal.InternalEditorUtility.isApplicationActive) return;
            try
            {
                if (_callDelayFunctions != null)
                {
                    _callDelayFunctions();
                }
                else
                {
                    var delayed = EditorApplication.delayCall;
                    EditorApplication.delayCall = null;
                    delayed();
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        static void CaptureState()
        {
            _isCompiling = EditorApplication.isCompiling;
            _isPlaying = EditorApplication.isPlaying;
            _isPaused = EditorApplication.isPaused;
            _isUpdating = EditorApplication.isUpdating;
            _isPlayingOrWillChangePlaymode = EditorApplication.isPlayingOrWillChangePlaymode;
        }

        static void Pump()
        {
            while (!_stopping)
            {
                if (Volatile.Read(ref _keepAwake) > 0 || Volatile.Read(ref _wakeTicks) > 0)
                {
                    Signal();
                    if (Volatile.Read(ref _wakeTicks) > 0) Interlocked.Decrement(ref _wakeTicks);
                }
                Thread.Sleep(PumpIntervalMs);
            }
        }

        static void Signal()
        {
            var signal = _signalTick;
            if (signal == null) return;
            try { signal(); }
            catch (Exception) { _signalTick = null; } // never retry a broken wake-up
        }

        sealed class Releaser : IDisposable
        {
            int _released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0) Interlocked.Decrement(ref _keepAwake);
            }
        }

        sealed class Waiter
        {
            readonly Func<bool> _condition;
            readonly long _deadline;

            public Waiter(Func<bool> condition, int timeoutMs)
            {
                _condition = condition;
                _deadline = Stopwatch.GetTimestamp() + timeoutMs * Stopwatch.Frequency / 1000;
            }

            public TaskCompletionSource<bool> Completion { get; } = new TaskCompletionSource<bool>();

            public bool TryComplete()
            {
                bool met;
                try { met = _condition(); }
                catch (Exception e)
                {
                    FailedWaits++;
                    Completion.TrySetException(e);
                    // A caller may have stopped waiting (Task.WhenAny): reading the exception marks it observed,
                    // so it does not surface later as an unobserved one. A caller that awaits still gets it.
                    _ = Completion.Task.Exception;
                    return true;
                }
                if (!met && Stopwatch.GetTimestamp() < _deadline) return false;
                Completion.TrySetResult(met);
                return true;
            }
        }
    }
}
