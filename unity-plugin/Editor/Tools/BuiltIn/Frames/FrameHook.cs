using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// Calls its subscribers once per frame, for wait_for and record_frames. In Play Mode the call comes from a
    /// PlayerLoop system placed right after the scripts' LateUpdate: it runs in every player frame, inside the frame
    /// (pausing there stops the game on that very frame) and before the frame is rendered. EditorApplication.update
    /// would not do: it also runs while the game is paused and outside the frame. In Edit Mode there are no player
    /// frames, so the call comes from EditorApplication.update.
    /// Subscribe and dispose only from Editor ticks (tool code), never from inside a frame callback: the player loop
    /// must not be replaced while it runs. Nothing is left installed once the last subscriber is gone.
    /// </summary>
    internal static class FrameHook
    {
        static readonly List<Action> Subscribers = new List<Action>();
        static Action[] _snapshot = Array.Empty<Action>();
        static int _lastPlayerFrame;

        public static bool IsInstalled { get; private set; }

        public static IDisposable Subscribe(Action onFrame)
        {
            Subscribers.Add(onFrame);
            _snapshot = Subscribers.ToArray();
            if (!IsInstalled) Install();
            return new Subscription(onFrame);
        }

        /// <summary>True if the hook's system is in the current player loop. For tests.</summary>
        internal static bool IsInPlayerLoop() => Contains(PlayerLoop.GetCurrentPlayerLoop());

        static void Install()
        {
            IsInstalled = true;
            // The frame that has just ended must not look like one the system missed.
            _lastPlayerFrame = Time.frameCount;
            InstallSystem();
            EditorApplication.update += OnEditorUpdate;
            // A delegate of the unloaded domain must not stay in the native player loop.
            AssemblyReloadEvents.beforeAssemblyReload += Uninstall;
        }

        static void Uninstall()
        {
            if (!IsInstalled) return;
            IsInstalled = false;
            EditorApplication.update -= OnEditorUpdate;
            AssemblyReloadEvents.beforeAssemblyReload -= Uninstall;
            try
            {
                var loop = PlayerLoop.GetCurrentPlayerLoop();
                if (Strip(ref loop)) PlayerLoop.SetPlayerLoop(loop);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{PluginInfo.LogPrefix} could not remove the frame hook from the player loop: {e.Message}");
            }
        }

        static void InstallSystem()
        {
            try
            {
                var loop = PlayerLoop.GetCurrentPlayerLoop();
                Strip(ref loop);
                var system = new PlayerLoopSystem { type = typeof(FrameHook), updateDelegate = OnPlayerLoop };
                var phases = loop.subSystemList ?? Array.Empty<PlayerLoopSystem>();
                var lateUpdate = Array.FindIndex(phases, p => p.type == typeof(PreLateUpdate));
                // PreLateUpdate ends with the scripts' LateUpdate; without that phase, the end of the frame will do.
                if (lateUpdate >= 0) phases[lateUpdate].subSystemList = Append(phases[lateUpdate].subSystemList, system);
                else loop.subSystemList = Append(phases, system);
                PlayerLoop.SetPlayerLoop(loop);
            }
            catch (Exception e)
            {
                // OnEditorUpdate still delivers every frame, only later in it.
                Debug.LogWarning($"{PluginInfo.LogPrefix} could not add the frame hook to the player loop: {e.Message}");
            }
        }

        static void OnPlayerLoop()
        {
            // The Editor runs the player loop outside Play Mode too (repaints): Edit Mode counts Editor ticks instead.
            if (!Application.isPlaying) return;
            _lastPlayerFrame = Time.frameCount;
            Dispatch();
        }

        static void OnEditorUpdate()
        {
            if (!EditorApplication.isPlaying)
            {
                Dispatch();
                return;
            }
            if (EditorApplication.isPaused || Time.frameCount == _lastPlayerFrame) return;
            // A player frame ran without the system: something replaced the player loop (Unity entering Play Mode,
            // a package rebuilding it). Deliver the frame from here and put the system back.
            _lastPlayerFrame = Time.frameCount;
            Dispatch();
            InstallSystem();
        }

        static void Dispatch()
        {
            // The snapshot: a subscriber may be removed while the others are still being called.
            foreach (var subscriber in _snapshot)
            {
                try { subscriber(); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        static PlayerLoopSystem[] Append(PlayerLoopSystem[] systems, PlayerLoopSystem system)
        {
            var result = new PlayerLoopSystem[(systems?.Length ?? 0) + 1];
            systems?.CopyTo(result, 0);
            result[result.Length - 1] = system;
            return result;
        }

        /// <summary>Removes the hook's system anywhere under <paramref name="system"/>; true if it was there.</summary>
        static bool Strip(ref PlayerLoopSystem system)
        {
            var children = system.subSystemList;
            if (children == null) return false;
            var changed = false;
            var kept = new List<PlayerLoopSystem>(children.Length);
            foreach (var child in children)
            {
                if (child.type == typeof(FrameHook))
                {
                    changed = true;
                    continue;
                }
                var copy = child;
                changed |= Strip(ref copy);
                kept.Add(copy);
            }
            if (changed) system.subSystemList = kept.ToArray();
            return changed;
        }

        static bool Contains(PlayerLoopSystem system)
        {
            if (system.type == typeof(FrameHook)) return true;
            if (system.subSystemList == null) return false;
            foreach (var child in system.subSystemList)
                if (Contains(child)) return true;
            return false;
        }

        sealed class Subscription : IDisposable
        {
            Action _onFrame;

            public Subscription(Action onFrame) => _onFrame = onFrame;

            public void Dispose()
            {
                if (_onFrame == null) return;
                Subscribers.Remove(_onFrame);
                _onFrame = null;
                _snapshot = Subscribers.ToArray();
                if (Subscribers.Count == 0) Uninstall();
            }
        }
    }
}
