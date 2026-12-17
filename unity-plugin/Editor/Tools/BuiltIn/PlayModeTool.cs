using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using UnityEditor;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum PlayModeAction
    {
        Play,
        Stop,
        Pause,
        Resume,
        Step,
    }

    /// <summary>Last <see cref="EditorApplication.playModeStateChanged"/> seen in this domain (main thread).</summary>
    internal static class PlayModeTracker
    {
        public static PlayModeStateChange? Last { get; private set; }

        public static void Initialize() =>
            Last = EditorApplication.isPlayingOrWillChangePlaymode ? (PlayModeStateChange?)null : PlayModeStateChange.EnteredEditMode;

        public static void Record(PlayModeStateChange state) => Last = state;

        /// <summary>Play Mode fully entered (not merely requested).</summary>
        public static bool InPlayMode => EditorApplication.isPlaying && Last == PlayModeStateChange.EnteredPlayMode;

        /// <summary>Edit Mode fully re-entered.</summary>
        public static bool InEditMode =>
            !EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode && Last != PlayModeStateChange.ExitingPlayMode;
    }

    internal static class PlayModeTool
    {
        const int TransitionTimeoutMs = 110_000;
        const int RefusalGraceMs = 1000;
        const int ResumeFallbackMs = 3000;

        [UnityTool("set_play_mode",
            "Enter, exit, pause, resume or step Play Mode. play/stop wait until the Editor has actually switched " +
            "(including a domain reload on entering Play Mode); pause/resume/step return immediately. While a run_tests " +
            "job is going, play/stop/pause answer busy, and so does step unless Play Mode is already paused (step pauses " +
            "it); resume still works (to unpause a run).",
            TimeoutMs = 120000, CarryOverReload = true)]
        static async Task<string> SetPlayMode(ToolCall call, [Description("Target state.")] PlayModeAction state)
        {
            if (!call.Resumed && BlockedDuringTestRun(state, EditorApplication.isPaused)) TestJobs.ThrowIfBusy();
            switch (state)
            {
                case PlayModeAction.Play: return await Play(call);
                case PlayModeAction.Stop: return await Stop(call);
                case PlayModeAction.Pause:
                    RequirePlaying();
                    EditorApplication.isPaused = true;
                    return "Paused";
                case PlayModeAction.Resume:
                    RequirePlaying();
                    EditorApplication.isPaused = false;
                    return "Resumed";
                default:
                    RequirePlaying();
                    EditorApplication.Step();
                    return "Stepped one frame (Play Mode is paused)";
            }
        }

        static async Task<string> Play(ToolCall call)
        {
            if (!call.Resumed)
            {
                if (EditorApplication.isPlaying && PlayModeTracker.Last != PlayModeStateChange.ExitingEditMode)
                    return "Already in Play Mode";
                if (EditorUtility.scriptCompilationFailed)
                    throw new ToolException("Cannot enter Play Mode: there are script compilation errors (see recompile)");
                EditorApplication.isPlaying = true;
            }

            // Unity silently refuses to enter Play Mode in some states (e.g. compile errors appearing meanwhile).
            var clock = Stopwatch.StartNew();
            bool Entered() =>
                PlayModeTracker.InPlayMode
                // After a reload the EnteredPlayMode event may have fired before this domain subscribed.
                || (call.Resumed && EditorApplication.isPlaying && PlayModeTracker.Last == null && clock.ElapsedMilliseconds > ResumeFallbackMs);
            bool Refused() => clock.ElapsedMilliseconds > RefusalGraceMs && !EditorApplication.isPlayingOrWillChangePlaymode;

            await MainThread.WaitUntil(() => Entered() || Refused(), TransitionTimeoutMs);
            if (Entered()) return call.Resumed ? "Entered Play Mode (after a domain reload)" : "Entered Play Mode";
            throw new ToolException(Refused()
                ? "Unity did not enter Play Mode (check get_logs for the reason)"
                : "Timed out waiting for Play Mode");
        }

        static async Task<string> Stop(ToolCall call)
        {
            if (!EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPlaying)
                return call.Resumed ? "Exited Play Mode (after a domain reload)" : "Already in Edit Mode";
            EditorApplication.isPlaying = false;
            if (!await MainThread.WaitUntil(() => PlayModeTracker.InEditMode, TransitionTimeoutMs))
                throw new ToolException("Timed out waiting for Edit Mode");
            return "Exited Play Mode";
        }

        /// <summary>
        /// A test job owns Play Mode: entering, leaving or pausing it would break the run; unpausing helps it. A step
        /// leaves Play Mode paused, so it is only harmless when Play Mode is paused already.
        /// </summary>
        internal static bool BlockedDuringTestRun(PlayModeAction state, bool isPaused) =>
            state == PlayModeAction.Play || state == PlayModeAction.Stop || state == PlayModeAction.Pause ||
            (state == PlayModeAction.Step && !isPaused);

        static void RequirePlaying()
        {
            if (!EditorApplication.isPlaying) throw new ToolException("Not in Play Mode");
        }
    }
}
