using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Media;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal static class RecordFramesTool
    {
        const int ToolTimeoutMs = 120_000;
        const int ReplyMarginMs = 2_000;
        const int SheetBaseMs = 500;     // laying out, encoding and writing the sheet
        const int MaxSheetReserveMs = 30_000;
        const int MaxFrames = 1200;
        const int MaxFps = 120;
        const int MaxSheetFrames = 48;
        const int MaxLogs = 30;
        const int KeptRecordings = 10;
        const int MaxSkippedListed = 12;
        const double DefaultSeconds = 2;

        internal const string SheetName = "sheet.jpg";
        internal const string VideoName = "video.mp4";

        /// <summary>
        /// Marks an outputDir as one this tool has recorded into: only there may the next recording delete frames,
        /// sheet and video. A folder without it that holds such files is somebody else's and is refused.
        /// </summary>
        internal const string MarkerName = ".kensei-recording";

        const string MarkerText = "KenseiUnityMCP record_frames writes into this folder: its frame_NNNN.png, sheet.jpg and video.mp4 " +
                                  "are replaced by the next recording made here.\n";

        // One recording at a time: each saves and restores Time.captureFramerate, and two overlapping ones would leave
        // the first one's rate behind for good. Gone with the domain, like the recording itself.
        static bool _recording;

        internal static bool IsRecording => _recording;

        static void ThrowIfRecording()
        {
            if (_recording)
                throw new ToolBusyException("Another record_frames call is recording (it owns Time.captureFramerate until it ends); wait for it to finish");
        }

        static readonly Regex FrameFile = new Regex(@"^frame_\d{4,}\.png$", RegexOptions.CultureInvariant);

        internal static string FrameName(int index) => $"frame_{index.ToString("0000", CultureInfo.InvariantCulture)}.png";

        [UnityTool("record_frames",
            "Record the Game view in Play Mode as numbered PNG frames and return one contact sheet (a grid of evenly " +
            "spaced frames, each labelled #index and seconds since the first frame) plus a line of numbers: the share " +
            "of pixels that changed in every frame against the one before. Visual proof of motion (VFX, animation, UI " +
            "transitions): the numbers show when the picture starts and stops changing, frames where nothing moves and " +
            "flicker; the sheet shows what it looked like. Time.captureFramerate is set to fps for the recording (and " +
            "put back after it), so frames are exactly 1/fps of game time apart however slow capturing is; the game " +
            "does not run in real time meanwhile. startCondition (a C# bool, checked every frame as in wait_for) " +
            "delays the start; trigger (C# statements, e.g. firing an ability) runs once in the first recorded frame, " +
            "after the scripts' LateUpdate, so frame #0 is the moment of the trigger. A paused Play Mode is resumed for " +
            "the recording and paused again after it; a pause that comes during the recording ends it. Frames go to " +
            "Temp/KenseiUnityMCP/Recordings/<time> in the project (emptied when the Editor quits; the 10 latest are " +
            "kept) unless outputDir is given. One recording at a time (a second call answers busy). A call may take " +
            "120 s in all: a recording that does not fit stops early and says so. If the Game view is not drawn when " +
            "the recording starts (hidden tab, batch mode), the main camera is recorded instead, without Screen Space " +
            "- Overlay UI; if it stops being drawn midway, the recording stops there.",
            TimeoutMs = ToolTimeoutMs, CarryOverReload = true)]
        static async Task<ToolResult> RecordFrames(
            ToolCall call,
            [Description("Number of frames to record (1…1200). Pass this or seconds; neither means 2 seconds.")]
            int? frames = null,
            [Description("Game time to record, in seconds: seconds × fps frames.")]
            double? seconds = null,
            [Description("Frames per second of game time (1…120).")]
            int fps = 30,
            [Description("Folder for the frames: absolute, or relative to the project folder; not inside Assets or Packages. " +
                         "An earlier recording made into it by this tool is replaced; a folder that holds frame_NNNN.png, " +
                         "sheet.jpg or video.mp4 from elsewhere is refused. Default: a new folder under Temp.")]
            string outputDir = null,
            [Description("Maximum width/height in pixels of the saved frames (16…4096); larger Game views are downscaled.")]
            int maxSize = 512,
            [Description("C# statements run once in the first recorded frame (same code rules as wait_for's condition).")]
            string trigger = null,
            [Description("C# bool expression: recording starts in the first frame where it is true. Default: at once.")]
            string startCondition = null,
            [Description("How long to wait for startCondition, in ms of real time.")]
            int startTimeoutMs = 30000,
            [Description("How many frames the contact sheet shows (1…48), evenly spaced with the first and the last.")]
            int sheetFrames = 12,
            [Description("Frames per row of the sheet; 0 picks 4 (landscape frames) or 6 (portrait).")]
            int sheetColumns = 0,
            [Description("Longest side of the sheet in pixels (256…2576): what the sheet costs in tokens.")]
            int sheetMaxSize = 1280,
            [Description("Also write video.mp4 (H.264) at fps from the saved frames.")]
            bool video = false)
        {
            if (call.Resumed)
                return ToolResult.Error(WaitForTool.ReloadedText + " Frames saved before the reload are still in the output folder.");

            if (frames != null && seconds != null) throw new InvalidParamsException("pass frames or seconds, not both");
            if (fps < 1 || fps > MaxFps) throw new InvalidParamsException($"fps must be between 1 and {MaxFps}");
            if (seconds != null && !(seconds > 0)) throw new InvalidParamsException("seconds must be above 0");
            // 0.1 s × 30 fps is 3 frames, not the 4 that rounding 3.0000000000000004 up would give.
            var count = frames ?? Math.Ceiling((seconds ?? DefaultSeconds) * fps - 1e-6);
            if (!(count >= 1 && count <= MaxFrames))
                throw new InvalidParamsException($"a recording takes 1…{MaxFrames} frames (asked for {count.ToString(CultureInfo.InvariantCulture)})");
            if (maxSize < 16 || maxSize > 4096) throw new InvalidParamsException("maxSize must be between 16 and 4096");
            if (startTimeoutMs < 1) throw new InvalidParamsException("startTimeoutMs must be positive");
            if (sheetFrames < 1 || sheetFrames > MaxSheetFrames) throw new InvalidParamsException($"sheetFrames must be between 1 and {MaxSheetFrames}");
            if (sheetColumns < 0 || sheetColumns > MaxSheetFrames) throw new InvalidParamsException($"sheetColumns must be between 0 and {MaxSheetFrames}");
            if (sheetMaxSize < 256 || sheetMaxSize > 2576) throw new InvalidParamsException("sheetMaxSize must be between 256 and 2576");
            var projectPath = Path.GetDirectoryName(Application.dataPath);
            var explicitDir = string.IsNullOrWhiteSpace(outputDir) ? null : ResolveOutputDir(outputDir, projectPath);
            if (explicitDir != null) CheckOutputDir(explicitDir);

            if (!EditorApplication.isPlaying) throw new ToolException("record_frames needs Play Mode (set_play_mode play)");
            // A recording takes over the game's clock (and its pause): a test run must not lose them under its feet.
            TestJobs.ThrowIfBusy();
            ThrowIfRecording();

            // One budget for the whole call: past it the bridge has already answered with a timeout.
            var wall = Stopwatch.StartNew();
            var remaining = FrameSnippets.Budget(call, ToolTimeoutMs - ReplyMarginMs);

            var start = startCondition == null ? null : await FrameSnippets.Compile("startCondition", startCondition, remaining);
            var fire = trigger == null ? null : await FrameSnippets.Compile("trigger", trigger, remaining);
            // Compiling yields to the Editor: Play Mode may have ended meanwhile, or another recording begun.
            if (!EditorApplication.isPlaying) throw new ToolException("Play Mode was exited before the recording began");
            ThrowIfRecording();

            var dir = explicitDir ?? NewDefaultDir(projectPath);
            var logsBefore = Plugin.Logs.LastSeq;
            var wasPaused = EditorApplication.isPaused;
            var recording = new Recording((int)count, fps, maxSize, dir, video, fire,
                start == null ? null : new FrameWait(start, null, null), startTimeoutMs);
            string stopped = null;
            _recording = true;
            try
            {
                PrepareDir(dir, marked: explicitDir != null);
                var recordMs = Math.Max(0, remaining() - SheetReserveMs(maxSize, sheetFrames));
                // Play Mode runs no frames in an unfocused Editor unless runInBackground is on; a paused game runs none at all.
                ScreenshotTool.BeginGrab();
                try
                {
                    using (MainThread.KeepAwake())
                    using (FrameHook.Subscribe(recording.OnFrame))
                    {
                        // A pause that is not the tool's own (Error Pause, Debug.Break, the Pause button, another call)
                        // would hold the frames back until the time is up: it ends the recording instead.
                        await MainThread.WaitUntil(
                            () => recording.Finished || recording.StartExpired || EditorApplication.isPaused || LeftPlayMode(),
                            recordMs);
                        if (!recording.Finished)
                            stopped = LeftPlayMode() ? "Play Mode was exited"
                                : EditorApplication.isPaused ? PausedText
                                : recording.StartExpired ? $"startCondition was not true within {startTimeoutMs} ms"
                                : $"time ran out: of the {ToolTimeoutMs / 1000} s a call may take, {recordMs / 1000} s were left for recording " +
                                  "(an unfocused Editor runs only about 10 frames a second); record fewer frames per call";
                    }
                }
                finally
                {
                    ScreenshotTool.EndGrab();
                    recording.Dispose(); // puts Time.captureFramerate back and closes the video
                }
            }
            finally
            {
                _recording = false;
                // An empty folder would count as one of the kept recordings and push a real one out.
                if (explicitDir == null && recording.Frames.Count == 0) DeleteIfEmpty(dir);
            }

            stopped ??= recording.Stopped;
            var saved = recording.Frames;
            var logs = CSharpRunner.Logs(logsBefore, MaxLogs);
            if (recording.Error != null) return ToolResult.Error($"{recording.Error}{Kept(saved.Count, dir)}{logs}");
            if (saved.Count == 0) return ToolResult.Error($"Nothing was recorded: {stopped ?? "no frame arrived"}{logs}");

            var first = saved[0];
            var last = saved[saved.Count - 1];
            var text = new StringBuilder();
            text.Append($"Recorded {saved.Count} frame{(saved.Count == 1 ? "" : "s")} at {fps} fps: ")
                .Append($"{FrameSnippets.Seconds(last.Time - first.Time)} s of game time (Time.time {FrameSnippets.Seconds(first.Time)}…{FrameSnippets.Seconds(last.Time)}), ")
                .Append($"Time.frameCount {first.FrameCount}…{last.FrameCount}; wall {wall.ElapsedMilliseconds} ms");
            if (saved.Count < count) text.Append($"\nStopped early, at {saved.Count} of {count} frames: {stopped ?? "no more frames arrived"}");
            text.Append($"\nFrames: {Path.Combine(dir, FrameName(0))} … {FrameName(saved.Count - 1)} (frame_%04d.png), {recording.Width}×{recording.Height}");
            if (recording.SourceWidth != recording.Width || recording.SourceHeight != recording.Height)
                text.Append($" from {recording.SourceWidth}×{recording.SourceHeight}");
            text.Append($"\nSource: {recording.Source}");
            // Retries of a frame that was never recorded in the end (the Game view went away) are not gaps in the recording.
            var skipped = recording.SkippedBefore.Where(i => i < saved.Count).ToList();
            if (skipped.Count > 0)
                text.Append($"\nThe Game view did not draw {skipped.Count} player frame{(skipped.Count == 1 ? "" : "s")}: ")
                    .Append($"they are missing before {string.Join(" ", skipped.Distinct().Take(MaxSkippedListed).Select(i => "#" + i))}")
                    .Append(skipped.Distinct().Count() > MaxSkippedListed ? " …" : "")
                    .Append(", where game time jumps by more than 1/fps");
            if (wasPaused) text.Append("\nPlay Mode was paused: resumed for the recording and paused again.");
            if (recording.VideoPath != null) text.Append($"\nVideo: {recording.VideoPath}");
            if (recording.VideoNote != null) text.Append($"\n{recording.VideoNote}");

            var result = new ToolResult();
            try
            {
                // Reading the frames back takes time: with little left, the sheet shows fewer of them, or is left out.
                var fit = SheetFramesThatFit(remaining(), (long)recording.Width * recording.Height, sheetFrames);
                if (fit == 0)
                {
                    text.Append("\nNo contact sheet: the call had no time left for it (the frames are saved)");
                }
                else
                {
                    var sheet = BuildSheet(recording, dir, fit, sheetColumns, sheetMaxSize, out var sheetLine);
                    result.AddImage(sheet, "image/jpeg");
                    text.Append('\n').Append(sheetLine);
                    if (fit < sheetFrames) text.Append($" (fewer than the {sheetFrames} asked for: the call was running out of time)");
                }
            }
            catch (Exception e)
            {
                // The frames are on disk and the numbers below still tell the story.
                text.Append($"\nNo contact sheet: {e.Message}");
            }
            text.Append('\n').Append(FrameChange.Describe(saved.Select(f => f.Change).ToList(), saved.Select(f => f.Time - first.Time).ToList()));
            text.Append(logs);
            return result.AddText(text.ToString());
        }

        internal const string PausedText =
            "Play Mode got paused during the recording (Error Pause, Debug.Break, the Pause button or another call); the Editor is left paused";

        static bool LeftPlayMode() => !EditorApplication.isPlaying || !EditorApplication.isPlayingOrWillChangePlaymode;

        /// <summary>Roughly what reading one saved frame back for the sheet costs: decoding its PNG and scaling it down.</summary>
        static int SheetFrameCostMs(long framePixels) => 40 + (int)(framePixels * 45 / 1_000_000);

        /// <summary>Time kept back from recording for the sheet; the frame size is not known yet, so 16:9 at maxSize is assumed.</summary>
        internal static int SheetReserveMs(int maxSize, int sheetFrames) =>
            Math.Min(MaxSheetReserveMs, SheetBaseMs + sheetFrames * SheetFrameCostMs((long)maxSize * maxSize * 9 / 16));

        /// <summary>How many of the <paramref name="asked"/> sheet frames can still be read back in the time left.</summary>
        internal static int SheetFramesThatFit(int remainingMs, long framePixels, int asked) =>
            Math.Max(0, Math.Min(asked, (remainingMs - SheetBaseMs) / SheetFrameCostMs(framePixels)));

        static string Kept(int saved, string dir) => saved == 0 ? "" : $"\n{saved} frame{(saved == 1 ? "" : "s")} saved before that: {dir}";

        static byte[] BuildSheet(Recording recording, string dir, int sheetFrames, int columns, int maxSize, out string line)
        {
            var frames = recording.Frames;
            var indices = ContactSheet.SampleIndices(frames.Count, sheetFrames);
            var layout = ContactSheet.Arrange(indices.Length, recording.Width, recording.Height, columns, maxSize);
            var cells = new List<Color32[]>();
            var labels = new List<string>();
            var frame = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            var sheet = new Texture2D(layout.Width, layout.Height, TextureFormat.RGBA32, false);
            byte[] bytes;
            try
            {
                // Read back from disk: keeping every frame in memory until the sheet is laid out would cost too much.
                foreach (var index in indices)
                {
                    if (!frame.LoadImage(File.ReadAllBytes(Path.Combine(dir, FrameName(index)))))
                        throw new IOException($"{FrameName(index)} could not be read back");
                    var pixels = frame.GetPixels32();
                    cells.Add(frame.width == layout.CellWidth && frame.height == layout.CellHeight
                        ? pixels
                        : ImageScaling.Downscale(pixels, frame.width, frame.height, layout.CellWidth, layout.CellHeight));
                    labels.Add($"#{index} {(frames[index].Time - frames[0].Time).ToString("0.00", CultureInfo.InvariantCulture)}s");
                }
                sheet.SetPixels32(ContactSheet.Compose(layout, cells, labels));
                sheet.Apply();
                bytes = sheet.EncodeToJPG(85);
            }
            finally
            {
                Object.DestroyImmediate(frame);
                Object.DestroyImmediate(sheet);
            }
            var path = Path.Combine(dir, SheetName);
            File.WriteAllBytes(path, bytes);
            line = $"Sheet: {indices.Length} frame{(indices.Length == 1 ? "" : "s")} in {layout.Columns}×{layout.Rows}, {layout.Width}×{layout.Height}, " +
                   $"~{ImageScaling.EstimateTokens(layout.Width, layout.Height)} tokens, saved as {SheetName}; shows {string.Join(" ", indices.Select(i => "#" + i))}";
            return bytes;
        }

        /// <exception cref="InvalidParamsException">Not a usable folder, or one Unity would import.</exception>
        internal static string ResolveOutputDir(string outputDir, string projectPath)
        {
            projectPath = Path.GetFullPath(projectPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string path;
            try { path = Path.GetFullPath(Path.Combine(projectPath, outputDir.Trim())); }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
                throw new InvalidParamsException($"outputDir is not a valid path: {e.Message}");
            }
            // "/" would trim to an empty path below.
            if (string.Equals(Path.GetPathRoot(path), path, StringComparison.Ordinal))
                throw new InvalidParamsException($"outputDir must be a folder, not the filesystem root {path}");
            path = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (path.Length == 0) throw new InvalidParamsException("outputDir must be a folder, not a filesystem root");
            // Unity would import every frame as a texture.
            foreach (var imported in new[] { "Assets", "Packages" })
            {
                var root = Path.Combine(projectPath, imported);
                if (path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidParamsException($"outputDir must not be inside the project's {imported} folder (Unity would import every frame)");
            }
            if (File.Exists(path)) throw new InvalidParamsException($"outputDir is a file: {path}");
            return path;
        }

        /// <summary>
        /// Under Temp: Unity empties it when the Editor quits and never imports it, so recordings nobody asked to keep
        /// do not pile up in the project. The oldest ones go once there are more than <see cref="KeptRecordings"/>.
        /// </summary>
        static string NewDefaultDir(string projectPath)
        {
            var root = Path.Combine(projectPath, "Temp", "KenseiUnityMCP", "Recordings");
            Directory.CreateDirectory(root);
            // The names sort by time.
            var old = Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal).ToList();
            for (var i = 0; i <= old.Count - KeptRecordings; i++)
            {
                try { Directory.Delete(old[i], true); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { } // still open somewhere: next time
            }
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var dir = Path.Combine(root, stamp);
            for (var n = 2; Directory.Exists(dir); n++) dir = Path.Combine(root, $"{stamp}-{n}");
            return dir;
        }

        /// <summary>The files in <paramref name="dir"/> that a recording would replace.</summary>
        static string[] Leftovers(string dir) => Directory.GetFiles(dir)
            .Where(f => FrameFile.IsMatch(Path.GetFileName(f)) || Path.GetFileName(f) == SheetName || Path.GetFileName(f) == VideoName)
            .ToArray();

        /// <summary>
        /// Refuses an outputDir whose frames, sheet or video this tool did not write (no <see cref="MarkerName"/> there):
        /// recording into it would delete somebody's files.
        /// </summary>
        /// <exception cref="InvalidParamsException">The folder holds such files, or cannot be read.</exception>
        internal static void CheckOutputDir(string dir)
        {
            string[] foreign;
            try
            {
                if (!Directory.Exists(dir) || File.Exists(Path.Combine(dir, MarkerName))) return;
                foreign = Leftovers(dir);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new InvalidParamsException($"outputDir {dir} cannot be read: {e.Message}");
            }
            if (foreign.Length == 0) return;
            var names = string.Join(", ", foreign.Take(3).Select(Path.GetFileName)) + (foreign.Length > 3 ? ", …" : "");
            throw new InvalidParamsException(
                $"outputDir {dir} already holds {foreign.Length} file{(foreign.Length == 1 ? "" : "s")} a recording would replace ({names}) " +
                $"and record_frames did not put them there (no {MarkerName} file); pass an empty or a new folder");
        }

        /// <summary>
        /// Creates the folder. An outputDir (<paramref name="marked"/>) gets the marker on its first recording; one that
        /// has it loses what the earlier recording left, so two never mix. The default folders are new and need neither.
        /// </summary>
        internal static void PrepareDir(string dir, bool marked)
        {
            try
            {
                Directory.CreateDirectory(dir);
                if (!marked) return;
                var marker = Path.Combine(dir, MarkerName);
                if (File.Exists(marker))
                {
                    foreach (var file in Leftovers(dir)) File.Delete(file);
                    return;
                }
                CheckOutputDir(dir); // again: the folder may have filled up since the arguments were checked
                File.WriteAllText(marker, MarkerText);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException)
            {
                throw new ToolException($"Cannot use the output folder {dir}: {e.Message}");
            }
        }

        /// <summary>Removes a default folder that got no frame (not recursive: anything in it stays).</summary>
        static void DeleteIfEmpty(string dir)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        internal sealed class RecordedFrame
        {
            public int Index, FrameCount;
            public double Time;
            /// <summary>Share of pixels (0…1) that differ from the frame before.</summary>
            public double Change;
        }

        /// <summary>
        /// One recording, fed by <see cref="FrameHook"/>: waits for its start, then grabs one picture per frame and
        /// saves it (downscaled as the screenshot tool does it: on the CPU, on the bytes the Game view shows, so
        /// Linear-space projects keep their colours).
        /// </summary>
        internal sealed class Recording : IDisposable
        {
            readonly int _target, _fps, _maxSize, _startTimeoutMs;
            readonly string _dir;
            readonly bool _video;
            readonly Func<object> _trigger;
            readonly FrameWait _start;
            readonly FrameGrabber _grabber = new FrameGrabber(acceptLater: false);
            readonly Stopwatch _sinceCall = Stopwatch.StartNew();

            bool _started, _rateSet;
            int _requested, _savedCaptureRate;
            Color32[] _previous, _buffer;
            bool _rawPixels = true;
            Texture2D _small;
            MediaEncoder _encoder;

            public Recording(int target, int fps, int maxSize, string dir, bool video, Func<object> trigger, FrameWait start, int startTimeoutMs)
            {
                _target = target;
                _fps = fps;
                _maxSize = maxSize;
                _dir = dir;
                _video = video;
                _trigger = trigger;
                _start = start;
                _startTimeoutMs = startTimeoutMs;
            }

            public List<RecordedFrame> Frames { get; } = new List<RecordedFrame>();

            /// <summary>Indices of the frames recorded one player frame late, because the Game view skipped drawing one.</summary>
            public List<int> SkippedBefore { get; } = new List<int>();

            /// <summary>No more frames will come: all are saved, or the recording stopped or failed.</summary>
            public bool Finished { get; private set; }

            /// <summary>Why it ended before the last frame, when it was not an error.</summary>
            public string Stopped { get; private set; }

            public string Error { get; private set; }
            public string VideoPath { get; private set; }
            public string VideoNote { get; private set; }
            public int Width { get; private set; }
            public int Height { get; private set; }
            public int SourceWidth { get; private set; }
            public int SourceHeight { get; private set; }

            /// <summary>The start condition has not come true in its time (never so without a start condition).</summary>
            public bool StartExpired => _start != null && !_started && !Finished && _sinceCall.ElapsedMilliseconds > _startTimeoutMs;

            public string Source => _grabber.Describe();

            public void OnFrame()
            {
                if (Finished) return;
                _grabber.OnFrame();
                if (_grabber.Stalled)
                {
                    Stop("the Game view stopped being drawn (was its tab hidden?)");
                    return;
                }
                // The first frames only find out whether the Game view is drawn: every recorded frame must be its own.
                if (!_grabber.Ready) return;
                // The Game view did not draw the frame asked for last: its number goes to this frame instead. Game time
                // has moved on by one more 1/fps there, which the frames' own times show.
                if (_grabber.TakeSkipped() > 0)
                {
                    _requested--;
                    SkippedBefore.Add(_requested);
                }

                if (!_started)
                {
                    if (_start != null)
                    {
                        _start.OnFrame();
                        if (_start.Status == FrameWaitStatus.Failed) Fail($"startCondition failed in frame {_start.Frames}.\n{_start.Error}");
                        if (_start.Status != FrameWaitStatus.Met) return;
                    }
                    _started = true;
                    try
                    {
                        _trigger?.Invoke();
                    }
                    catch (Exception e)
                    {
                        Fail($"The trigger threw; nothing was recorded.\n{FrameSnippets.DescribeException(e)}");
                        return;
                    }
                    // From the next frame on: every frame is exactly 1/fps of game time after the one before.
                    _savedCaptureRate = Time.captureFramerate;
                    Time.captureFramerate = _fps;
                    _rateSet = true;
                    AssemblyReloadEvents.beforeAssemblyReload += RestoreCaptureRate;
                }

                if (_requested >= _target) return;
                var frame = new RecordedFrame { Index = _requested++, FrameCount = Time.frameCount, Time = Time.timeAsDouble };
                _grabber.Grab(picture => Save(frame, picture));
            }

            /// <summary>Ends the recording from outside (time ran out, Play Mode ended).</summary>
            public void Stop(string why)
            {
                if (Finished) return;
                Stopped = why;
                Finish();
            }

            public void Dispose()
            {
                Finish();
                _grabber.Dispose();
                if (_small != null) Object.DestroyImmediate(_small);
                _small = null;
            }

            void Fail(string error)
            {
                if (Finished) return;
                Error = error;
                Finish();
            }

            void Finish()
            {
                Finished = true;
                RestoreCaptureRate();
                if (_encoder == null) return;
                try
                {
                    _encoder.Dispose(); // writes the file's end
                }
                catch (Exception e)
                {
                    VideoPath = null;
                    VideoNote = $"No video: {e.Message}";
                }
                _encoder = null;
            }

            void RestoreCaptureRate()
            {
                if (!_rateSet) return;
                _rateSet = false;
                Time.captureFramerate = _savedCaptureRate;
                AssemblyReloadEvents.beforeAssemblyReload -= RestoreCaptureRate;
            }

            void Save(RecordedFrame frame, Texture2D picture)
            {
                try
                {
                    if (Finished) return; // stopped while this frame was on its way
                    if (picture == null)
                    {
                        // The tool's own wait reports the end of Play Mode; anything else is a failure.
                        if (EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode)
                            Fail(_grabber.Error ?? "A frame gave no picture");
                        return;
                    }

                    var size = ImageScaling.FitWithin(picture.width, picture.height, _maxSize);
                    // H.264 takes even sizes only.
                    if (_video) size = new Vector2Int(Math.Max(2, size.x & ~1), Math.Max(2, size.y & ~1));
                    if (_small == null)
                    {
                        SourceWidth = picture.width;
                        SourceHeight = picture.height;
                        Width = size.x;
                        Height = size.y;
                        _small = new Texture2D(size.x, size.y, TextureFormat.RGBA32, false);
                        if (_video) OpenVideo();
                    }
                    else if (picture.width != SourceWidth || picture.height != SourceHeight)
                    {
                        Stop($"the picture changed size from {SourceWidth}×{SourceHeight} to {picture.width}×{picture.height}");
                        return;
                    }

                    var pixels = ReadPixels(picture);
                    if (size.x != picture.width || size.y != picture.height)
                        pixels = ImageScaling.Downscale(pixels, picture.width, picture.height, size.x, size.y);
                    FrameChange.MakeOpaque(pixels);
                    frame.Change = _previous == null ? 0 : FrameChange.Fraction(_previous, pixels);
                    // Saved at full size, the buffer just read is kept as the previous frame, and the one it replaces
                    // is read into next: two buffers taking turns.
                    var replaced = _previous;
                    _previous = pixels;
                    if (ReferenceEquals(pixels, _buffer)) _buffer = replaced;

                    _small.SetPixels32(pixels);
                    _small.Apply();
                    File.WriteAllBytes(Path.Combine(_dir, FrameName(frame.Index)), _small.EncodeToPNG());
                    AddToVideo();
                    Frames.Add(frame);
                    // Also puts the capture rate back: the frame after the last recorded one runs at the game's own pace.
                    if (Frames.Count == _target) Finish();
                }
                catch (Exception e)
                {
                    Fail($"Saving frame #{frame.Index} failed: {e.Message}");
                }
                finally
                {
                    if (picture != null) Object.DestroyImmediate(picture);
                }
            }

            /// <summary>
            /// The picture's pixels without a new full-size array per frame (8 MB each at 1080p): copied from the
            /// texture's own RGBA32 data into a buffer that is reused. Any other format goes through GetPixels32.
            /// </summary>
            Color32[] ReadPixels(Texture2D picture)
            {
                if (_rawPixels && picture.format == TextureFormat.RGBA32)
                {
                    try
                    {
                        var raw = picture.GetPixelData<Color32>(0);
                        if (raw.Length == picture.width * picture.height)
                        {
                            if (_buffer == null || _buffer.Length != raw.Length) _buffer = new Color32[raw.Length];
                            raw.CopyTo(_buffer);
                            return _buffer;
                        }
                    }
                    catch (Exception e) when (e is InvalidOperationException || e is ArgumentException || e is UnityException)
                    {
                    }
                    _rawPixels = false; // not readable that way here: do not try again
                }
                return picture.GetPixels32();
            }

            void OpenVideo()
            {
                var path = Path.Combine(_dir, VideoName);
                try
                {
                    var bitRate = (uint)Math.Min(20_000_000L, Math.Max(1_000_000L, (long)Width * Height * _fps / 4));
                    var attributes = new VideoTrackEncoderAttributes(new H264EncoderAttributes
                    {
                        gopSize = (uint)_fps,
                        numConsecutiveBFrames = 0,
                        profile = VideoEncodingProfile.H264High,
                    })
                    {
                        frameRate = new MediaRational(_fps),
                        width = (uint)Width,
                        height = (uint)Height,
                        targetBitRate = bitRate,
                    };
                    _encoder = new MediaEncoder(path, attributes);
                    VideoPath = path;
                }
                catch (Exception e)
                {
                    VideoNote = $"No video: the encoder did not start ({e.Message})";
                }
            }

            void AddToVideo()
            {
                if (_encoder == null) return;
                try
                {
                    if (_encoder.AddFrame(_small)) return;
                    VideoNote = "No video: the encoder refused a frame";
                }
                catch (Exception e)
                {
                    VideoNote = $"No video: {e.Message}";
                }
                // The frames and the sheet are what matters: go on without the video.
                try { _encoder.Dispose(); }
                catch (Exception) { }
                _encoder = null;
                VideoPath = null;
            }
        }
    }
}
