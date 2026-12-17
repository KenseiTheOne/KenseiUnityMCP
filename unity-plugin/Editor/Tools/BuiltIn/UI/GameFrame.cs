using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// Runs work inside a frame of the running game. Tool code normally runs from the Editor's update, between game
    /// frames, where Screen.width/height are the size of the Game view's window, not its render resolution: an
    /// EventSystem raycast made there rejects every point beyond the window size (a 1080x1920 view shown at 0.3x), and
    /// UI Toolkit panels flip the y coordinate by the wrong height. Inside the game loop both are right, and handlers
    /// called from there see the Screen the game sees.
    /// </summary>
    internal static class GameFrame
    {
        /// <summary>
        /// Runs <paramref name="work"/> on the next game frame and returns its result; ran is false when no frame came
        /// within <paramref name="timeoutMs"/> (the game is paused or stuck). An unfocused Editor is kept rendering
        /// for the wait.
        /// </summary>
        public static async Task<(bool ran, T result)> Run<T>(Func<T> work, int timeoutMs)
        {
            using var cancel = new CancellationTokenSource();
            ScreenshotTool.BeginGrab(resume: false);
            try
            {
                var task = NextFrame(work, cancel.Token);
                using (MainThread.KeepAwake()) await MainThread.WaitUntil(() => task.IsCompleted, timeoutMs);
                if (task.IsCompleted) return (true, await task);
                cancel.Cancel();
                return (false, default);
            }
            finally
            {
                ScreenshotTool.EndGrab();
            }
        }

        static async Task<T> NextFrame<T>(Func<T> work, CancellationToken token)
        {
            await Awaitable.NextFrameAsync(token);
            return work();
        }
    }
}
