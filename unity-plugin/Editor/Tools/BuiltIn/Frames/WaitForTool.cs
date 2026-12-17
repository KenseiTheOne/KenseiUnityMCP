using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal static class WaitForTool
    {
        const int ToolTimeoutMs = 120_000;
        const int ReplyMarginMs = 2_000;
        const int MaxWaitMs = 115_000;
        const int MaxWatches = 8;
        const int MaxLogs = 30;
        const int PictureTimeoutMs = 2000;

        internal const string ReloadedText =
            "A domain reload (a script recompile, or entering Play Mode with domain reload on) interrupted the call: " +
            "what it was waiting for is gone with the old domain. Call it again.";

        [UnityTool("wait_for",
            "Wait inside the Editor until something happens in the game, checked once per frame, and act in that very " +
            "frame. Pass exactly one of: condition (a C# bool expression, compiled once like run_csharp code: same " +
            "usings and project types, no await), frames (a number of frames) or seconds (game time, Time.time). In " +
            "Play Mode a frame is a player frame and the check runs right after the scripts' LateUpdate, before the " +
            "frame is rendered; in Edit Mode a frame is an Editor tick and time is real time. onMet: pause stops Play " +
            "Mode on that frame (no later frame runs); screenshot returns the Game view as that frame shows it; " +
            "pause+screenshot does both. watch lists C# expressions sampled every frame: the reply names the frames " +
            "where each value changed (old → new), which replaces step-and-read loops. A paused Play Mode is resumed " +
            "for the wait and paused again when it ends, so frames: N on a paused game steps N frames. Reply: met or " +
            "timed out, frames waited, time waited (in Play Mode the game time the frames added, Time.time before → " +
            "after: each frame adds its Time.deltaTime, about 0.1 s in an unfocused Editor), the exception if the condition threw (the wait stops at the first " +
            "one), the watched changes and the Console messages logged meanwhile. Leaving Play Mode ends the wait, " +
            "and so does a pause that is not this call's own.",
            TimeoutMs = ToolTimeoutMs, CarryOverReload = true)]
        static async Task<ToolResult> WaitFor(
            ToolCall call,
            [Description("C# bool expression (or statements that return a bool) evaluated every frame, e.g. " +
                         "\"GameObject.Find(\\\"Boss\\\") == null\" or \"Time.time > 12.5f\".")]
            string condition = null,
            [Description("Instead of condition: wait this many frames (1…100000).")]
            int? frames = null,
            [Description("Instead of condition: wait this many seconds of game time (scaled, so never ends at timeScale 0).")]
            double? seconds = null,
            [Description("What to do in the frame the wait is met: none (default), pause, screenshot or pause+screenshot. pause needs Play Mode."),
             JsonSchema("{\"type\":\"string\",\"enum\":[\"none\",\"pause\",\"screenshot\",\"pause+screenshot\"]}")]
            string onMet = "none",
            [Description("Up to 8 C# expressions sampled every frame; the reply lists the frames where each value changed " +
                         "(first 12 changes, the last one, the total, and the range of a number).")]
            string[] watch = null,
            [Description("Give up after this many ms of real time (default 60000, at most 115000).")]
            int timeoutMs = 60000,
            [Description("Maximum width/height in pixels of the screenshot.")]
            int maxSize = 1024)
        {
            if (call.Resumed) return ToolResult.Error(ReloadedText);

            var forms = (condition != null ? 1 : 0) + (frames != null ? 1 : 0) + (seconds != null ? 1 : 0);
            if (forms != 1) throw new InvalidParamsException("pass exactly one of condition, frames, seconds");
            if (frames != null && (frames < 1 || frames > 100_000)) throw new InvalidParamsException("frames must be between 1 and 100000");
            if (seconds != null && !(seconds > 0 && seconds <= 3600)) throw new InvalidParamsException("seconds must be above 0 and at most 3600");
            if (timeoutMs < 1 || timeoutMs > MaxWaitMs) throw new InvalidParamsException($"timeoutMs must be between 1 and {MaxWaitMs}");
            if (maxSize < 16 || maxSize > 8192) throw new InvalidParamsException("maxSize must be between 16 and 8192");
            watch ??= Array.Empty<string>();
            if (watch.Length > MaxWatches) throw new InvalidParamsException($"watch takes at most {MaxWatches} expressions");
            ParseOnMet(onMet, out var pause, out var screenshot);

            var playing = EditorApplication.isPlaying;
            if (pause && !playing) throw new ToolException("onMet pause needs Play Mode (set_play_mode play)");
            var wasPaused = playing && EditorApplication.isPaused;
            // Pausing or resuming Play Mode under a test run would break it, as set_play_mode pause would.
            if (pause || wasPaused) TestJobs.ThrowIfBusy();

            // One budget for the whole call: past it the bridge has already answered with a timeout.
            var remaining = FrameSnippets.Budget(call, ToolTimeoutMs - ReplyMarginMs);

            var compiledCondition = condition == null ? null : await FrameSnippets.Compile("condition", condition, remaining);
            var watches = new FrameWatch[watch.Length];
            for (var i = 0; i < watch.Length; i++)
                watches[i] = new FrameWatch(watch[i], await FrameSnippets.Compile($"watch[{i}]", watch[i], remaining));
            if (remaining() <= 0)
                return ToolResult.Error($"Nothing was waited for: the {ToolTimeoutMs / 1000} s a call may take were used up before the wait began");
            // Compiling yields to the Editor: Play Mode may have ended meanwhile.
            if (playing && !EditorApplication.isPlaying) return ToolResult.Error("Play Mode was exited before the wait began");

            var logsBefore = Plugin.Logs.LastSeq;
            var wait = new FrameWait(compiledCondition, frames, seconds, watches);
            var grabber = screenshot ? new FrameGrabber(acceptLater: true) : null;
            var picture = new Picture();
            wait.OnMet = () =>
            {
                if (EditorApplication.isPlaying && (pause || wasPaused)) EditorApplication.isPaused = true;
                grabber?.Grab(picture.Set);
            };

            // The picture of the met frame may take a moment more: that time is kept back.
            var waitMs = Math.Max(0, Math.Min(timeoutMs, remaining() - (screenshot ? PictureTimeoutMs : 0)));
            var waited = Stopwatch.StartNew();
            bool leftPlayMode = false, pausedByOther = false;
            // Play Mode runs no frames in an unfocused Editor unless runInBackground is on; a paused game runs none at all.
            if (playing) ScreenshotTool.BeginGrab();
            try
            {
                using (MainThread.KeepAwake())
                using (FrameHook.Subscribe(() =>
                       {
                           grabber?.OnFrame();
                           wait.OnFrame();
                       }))
                {
                    // The wait pauses the game only in the frame that meets it. A pause before that is somebody else's
                    // (Error Pause, Debug.Break, the Pause button, another call) and no frame would follow it.
                    await MainThread.WaitUntil(
                        () => wait.Status != FrameWaitStatus.Waiting || LeftPlayMode(playing) || (playing && EditorApplication.isPaused), waitMs);
                    waited.Stop();
                    leftPlayMode = wait.Status == FrameWaitStatus.Waiting && LeftPlayMode(playing);
                    pausedByOther = wait.Status == FrameWaitStatus.Waiting && !leftPlayMode && playing && EditorApplication.isPaused;
                    if (wait.Status == FrameWaitStatus.Met && grabber != null && !picture.Done)
                    {
                        // The Game view's picture comes at the end of the met frame. If the game is paused there and the
                        // Game view is not drawn, nothing more comes; a Game view never seen drawing gets less patience.
                        var patience = grabber.FromGameView ? PictureTimeoutMs : PictureTimeoutMs / 4;
                        await MainThread.WaitUntil(() => picture.Done, Math.Max(0, Math.Min(patience, remaining())));
                        if (!picture.Done) grabber.GiveUp();
                    }
                }
            }
            finally
            {
                if (playing) ScreenshotTool.EndGrab();
                grabber?.Dispose();
            }

            try
            {
                var text = new StringBuilder(Headline(wait, playing, leftPlayMode, pausedByOther, waitMs, waited.ElapsedMilliseconds, pause, wasPaused,
                    frames != null || seconds != null));
                foreach (var w in watches) w.AppendTo(text);
                text.Append(CSharpRunner.Logs(logsBefore, MaxLogs));

                if (wait.Status != FrameWaitStatus.Met) return ToolResult.Error(text.ToString());
                var result = new ToolResult();
                if (screenshot)
                {
                    if (picture.Texture != null)
                    {
                        var full = picture.Texture;
                        var size = ImageScaling.FitWithin(full.width, full.height, maxSize);
                        result.AddImage(size.x == full.width && size.y == full.height
                            ? ScreenshotTool.Encode(full, ImageFormat.Jpg, 80)
                            : ScreenshotTool.EncodeScaled(full, size, ImageFormat.Jpg, 80), "image/jpeg");
                        text.Append($"\nScreenshot: {size.x}×{size.y}, ~{ImageScaling.EstimateTokens(size.x, size.y)} tokens, {grabber.Describe()}");
                    }
                    else
                    {
                        text.Append($"\nNo screenshot: {grabber.Error ?? "the frame gave no picture"}");
                    }
                }
                return result.AddText(text.ToString());
            }
            finally
            {
                if (picture.Texture != null) Object.DestroyImmediate(picture.Texture);
            }
        }

        /// <summary>Play Mode, in which the wait began, has ended or is ending.</summary>
        static bool LeftPlayMode(bool startedPlaying) =>
            startedPlaying && (!EditorApplication.isPlaying || !EditorApplication.isPlayingOrWillChangePlaymode);

        static string Headline(FrameWait wait, bool playing, bool leftPlayMode, bool pausedByOther, int waitMs, long wallMs, bool pause,
            bool wasPaused, bool simple)
        {
            var frames = $"{wait.Frames} {(playing ? "frame" : "Editor tick")}{(wait.Frames == 1 ? "" : "s")}";
            // The frames' own Time.deltaTime, added up: what Time.time advanced from the frame before the wait to the last one.
            var time = playing
                ? $"{FrameSnippets.Seconds(wait.Elapsed)} s of game time (Time.time {FrameSnippets.Seconds(wait.StartTime)} → {FrameSnippets.Seconds(wait.StartTime + wait.Elapsed)})"
                : $"{FrameSnippets.Seconds(wait.Elapsed)} s (Edit Mode: Editor ticks and real time)";
            switch (wait.Status)
            {
                case FrameWaitStatus.Met:
                    var paused = !playing || !(pause || wasPaused) ? ""
                        : pause ? "; paused on that frame" : "; paused again on that frame (Play Mode was paused before)";
                    return $"{(simple ? "Waited" : "Met after")} {frames}, {time}; wall {wallMs} ms" +
                           (playing ? $"; Time.frameCount {wait.EndFrameCount}" : "") + paused;
                case FrameWaitStatus.Failed:
                    return $"The wait stopped in frame {wait.Frames} ({time}): the condition failed.\n{wait.Error}";
                default:
                    if (leftPlayMode) return $"Play Mode was exited during the wait, after {frames}, {time}; the condition was not met";
                    if (pausedByOther)
                        return "Play Mode got paused during the wait (Error Pause, Debug.Break, the Pause button or another call), " +
                               $"after {frames}, {time}; the condition was not met and the Editor is left paused";
                    var stuck = playing && wait.Frames == 0 ? " No player frame ran: is the Editor stalled (modal dialog, import)?" : "";
                    return $"Timed out after {waitMs} ms: not met within {frames}, {time}.{stuck}";
            }
        }

        static void ParseOnMet(string onMet, out bool pause, out bool screenshot)
        {
            switch ((onMet ?? "none").Trim().ToLowerInvariant())
            {
                case "none": pause = screenshot = false; break;
                case "pause": pause = true; screenshot = false; break;
                case "screenshot": pause = false; screenshot = true; break;
                case "pause+screenshot":
                case "screenshot+pause": pause = screenshot = true; break;
                default: throw new InvalidParamsException("argument 'onMet' must be one of \"none\", \"pause\", \"screenshot\", \"pause+screenshot\"");
            }
        }

        /// <summary>Where the met frame's picture lands; never reassigned, so waits may capture it.</summary>
        sealed class Picture
        {
            public bool Done { get; private set; }
            public Texture2D Texture { get; private set; }

            public void Set(Texture2D texture)
            {
                Texture = texture;
                Done = true;
            }
        }
    }
}
