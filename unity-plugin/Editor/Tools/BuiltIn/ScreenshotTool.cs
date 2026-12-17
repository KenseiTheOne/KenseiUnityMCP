using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum CaptureTarget
    {
        Game,
        Scene,
        Camera,
    }

    internal enum ImageFormat
    {
        Jpg,
        Png,
    }

    internal static class ScreenshotTool
    {
        const int EndOfFrameTimeoutMs = 2000;
        internal const string OverlayNote = "Note: Screen Space - Overlay UI is not captured outside Play Mode.";
        const string NoFrameNote = "Note: the Game view did not render a frame within 2 s; rendered the main " +
                                   "camera instead, without Screen Space - Overlay UI.";

        [UnityTool("screenshot",
            "Capture the Game view, the Scene view or a specific camera as an image, downscaled to maxSize on the " +
            "long side. In Play Mode the Game view is captured with all UI; outside Play Mode the main camera is " +
            "rendered instead (no Screen Space - Overlay UI).",
            ReadOnly = true, TimeoutMs = 30000)]
        static async Task<ToolResult> Screenshot(
            [Description("What to capture: \"game\" (default), \"scene\" or \"camera\".")]
            CaptureTarget? view = null,
            [Description("Camera object: instance id, hierarchy path (\"Root/Child\", \"SceneName:Root\"; same addressing as the scene " +
                         "tools' target) or a camera's name anywhere in the open scenes; implies view=camera."), JsonTypes("string", "integer")]
            JToken camera = null,
            [Description("Maximum width/height in pixels of the returned image.")]
            int maxSize = 1024,
            [Description("Image encoding.")]
            ImageFormat format = ImageFormat.Jpg,
            [Description("JPEG quality, 1-100.")]
            int quality = 80,
            [Description("Also save the full-resolution image to this .png/.jpg path inside the project folder (relative to it); the extension is added from 'format' if missing.")]
            string savePath = null,
            [Description("Deprecated name of 'view' (not an object: the camera object goes in 'camera').")]
            CaptureTarget? target = null)
        {
            if (maxSize < 16 || maxSize > 8192) throw new InvalidParamsException("maxSize must be between 16 and 8192");
            if (quality < 1 || quality > 100) throw new InvalidParamsException("quality must be between 1 and 100");
            if (view != null && target != null && view != target) throw new InvalidParamsException("pass only 'view' ('target' is its deprecated name)");
            view ??= target;
            if (view != null && view != CaptureTarget.Camera && camera != null)
                throw new InvalidParamsException("'camera' is only used with view=camera");
            // Validated before capturing, so a bad path changes nothing (a Play Mode capture resumes the game for a frame).
            var path = string.IsNullOrEmpty(savePath) ? null : ResolveSavePath(savePath, format);

            var kind = view ?? (camera == null ? CaptureTarget.Game : CaptureTarget.Camera);
            var notes = new List<string>();
            var full = await Capture(kind, camera, notes);
            try
            {
                if (path != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllBytes(path, Encode(full, FormatForFile(path, format), quality));
                    notes.Add($"Saved {full.width}×{full.height} to {path}");
                }

                var size = ImageScaling.FitWithin(full.width, full.height, maxSize);
                var bytes = size.x == full.width && size.y == full.height
                    ? Encode(full, format, quality)
                    : EncodeScaled(full, size, format, quality);

                var text = $"{size.x}×{size.y}, ~{ImageScaling.EstimateTokens(size.x, size.y)} tokens";
                if (notes.Count > 0) text += "\n" + string.Join("\n", notes);
                return new ToolResult()
                    .AddImage(bytes, format == ImageFormat.Png ? "image/png" : "image/jpeg")
                    .AddText(text);
            }
            finally
            {
                Object.DestroyImmediate(full);
            }
        }

        static async Task<Texture2D> Capture(CaptureTarget kind, JToken cameraQuery, List<string> notes)
        {
            switch (kind)
            {
                case CaptureTarget.Game when EditorApplication.isPlaying:
                    var frame = await CaptureGameView();
                    if (frame != null) return frame;
                    notes.Add(NoFrameNote);
                    return Render(MainCamera(), GameScreen.Size);
                case CaptureTarget.Game:
                    notes.Add(OverlayNote);
                    return Render(MainCamera(), GameScreen.Size);
                case CaptureTarget.Scene:
                    var view = SceneView.lastActiveSceneView;
                    if (view == null || view.camera == null) throw new ToolException("No Scene view is open");
                    var sceneCamera = view.camera;
                    var sceneSize = sceneCamera.pixelWidth > 0 && sceneCamera.pixelHeight > 0
                        ? new Vector2Int(sceneCamera.pixelWidth, sceneCamera.pixelHeight)
                        : new Vector2Int(1280, 720);
                    return Render(sceneCamera, sceneSize);
                default:
                    if (cameraQuery == null) throw new InvalidParamsException("view=camera needs 'camera'");
                    var cam = FindCamera(cameraQuery);
                    if (!EditorApplication.isPlaying) notes.Add(OverlayNote);
                    var texture = cam.targetTexture;
                    return Render(cam, texture != null ? new Vector2Int(texture.width, texture.height) : GameScreen.Size);
            }
        }

        static Camera MainCamera() => Camera.main
            ?? throw new ToolException("No enabled camera tagged MainCamera; pass 'camera' (a camera object), or view=scene");

        /// <summary>
        /// Play Mode: grab the composed Game view (including overlay UI) at the end of a frame, or null if no frame
        /// was rendered in time. Measured on an unfocused Editor: Play Mode runs no frames unless runInBackground is
        /// on, and a frame made by EditorApplication.Step() does not reach end-of-frame awaiters. So for the grab
        /// runInBackground is switched on and a paused game is resumed for one frame.
        /// </summary>
        static async Task<Texture2D> CaptureGameView()
        {
            using var cancel = new CancellationTokenSource();
            BeginGrab();
            try
            {
                var grab = GrabAtEndOfFrame(cancel.Token);
                await MainThread.WaitUntil(() => grab.IsCompleted, EndOfFrameTimeoutMs);
                if (grab.IsCompleted) return await grab;
                cancel.Cancel();
                return null;
            }
            finally
            {
                EndGrab();
            }
        }

        // Concurrent captures share one override: the first saves the original state, the last restores it. The saved
        // state also goes to SessionState, so a domain reload in the middle of a grab cannot leave the override on.
        const string GrabStateKey = "Kensei.UnityMcp.ScreenshotGrab";
        static int _grabs;
        static bool _savedRunInBackground, _savedPaused;

        /// <summary>
        /// A grab in flight has resumed a paused game and will pause it again: for a tool that starts meanwhile the game
        /// still counts as paused, whatever <see cref="EditorApplication.isPaused"/> says right now.
        /// </summary>
        internal static bool ResumedForGrab => _grabs > 0 && _savedPaused;

        /// <summary>
        /// Makes Play Mode render frames while the Editor is unfocused, until the matching <see cref="EndGrab"/>;
        /// <paramref name="resume"/> also unpauses it. Shared with get_render_stats, which samples frames the same way.
        /// </summary>
        internal static void BeginGrab(bool resume = true)
        {
            if (_grabs++ == 0)
            {
                _savedRunInBackground = Application.runInBackground;
                _savedPaused = EditorApplication.isPaused;
                SessionState.SetString(GrabStateKey, $"{_savedRunInBackground}|{_savedPaused}");
            }
            Application.runInBackground = true;
            if (resume) EditorApplication.isPaused = false;
        }

        internal static void EndGrab()
        {
            if (--_grabs > 0) return;
            Restore(_savedRunInBackground, _savedPaused);
            SessionState.EraseString(GrabStateKey);
        }

        static void Restore(bool runInBackground, bool paused)
        {
            Application.runInBackground = runInBackground;
            // Leaving Play Mode meanwhile must not make the next Play Mode start paused; isPlaying is still true
            // while Play Mode is exiting, hence the second check.
            if (paused && EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode)
                EditorApplication.isPaused = true;
        }

        /// <summary>Main thread, on domain load: undoes a grab cut short by a domain reload.</summary>
        internal static void RestoreAfterReload()
        {
            var saved = SessionState.GetString(GrabStateKey, "");
            if (saved.Length == 0) return;
            SessionState.EraseString(GrabStateKey);
            var parts = saved.Split('|');
            if (parts.Length == 2 && bool.TryParse(parts[0], out var runInBackground) && bool.TryParse(parts[1], out var paused))
                Restore(runInBackground, paused);
        }

        // Awaitable instead of a coroutine: a MonoBehaviour from this Editor-only assembly cannot be added to a
        // GameObject ("Can't add script behaviour ... because it is an editor script").
        static async Task<Texture2D> GrabAtEndOfFrame(CancellationToken token)
        {
            await Awaitable.EndOfFrameAsync(token);
            return ScreenCapture.CaptureScreenshotAsTexture();
        }

        internal static Texture2D Render(Camera camera, Vector2Int size)
        {
            var rt = RenderTexture.GetTemporary(size.x, size.y, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var previousTarget = camera.targetTexture;
            var previousActive = RenderTexture.active;
            try
            {
                var request = new RenderPipeline.StandardRequest { destination = rt };
                if (GraphicsSettings.currentRenderPipeline != null && RenderPipeline.SupportsRenderRequest(camera, request))
                {
                    RenderPipeline.SubmitRenderRequest(camera, request);
                }
                else
                {
                    camera.targetTexture = rt;
                    camera.Render();
                }

                RenderTexture.active = rt;
                var texture = new Texture2D(size.x, size.y, TextureFormat.RGBA32, false);
                texture.ReadPixels(new Rect(0, 0, size.x, size.y), 0, 0);
                texture.Apply();
                return texture;
            }
            finally
            {
                camera.targetTexture = previousTarget;
                RenderTexture.active = previousActive;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        /// <summary>
        /// The camera <paramref name="target"/> addresses as the scene tools do (id, path, "SceneName:" prefix); failing
        /// that, a camera with that name anywhere in the open scenes (the original M1 lookup).
        /// </summary>
        static Camera FindCamera(JToken target)
        {
            Object resolved = null;
            ToolException missed = null;
            try { resolved = Targets.Resolve(target, "camera"); }
            catch (ToolException e) { missed = e; }
            if (resolved != null)
            {
                if (resolved is Camera direct) return direct;
                var go = resolved as GameObject ?? (resolved as UnityEngine.Component)?.gameObject;
                var found = go == null ? null : go.GetComponent<Camera>();
                return found != null ? found : throw new ToolException($"{Targets.Describe(resolved)} has no Camera component");
            }
            if (target.Type != JTokenType.String) throw missed;
            return FindCameraByName(((string)target).Trim());
        }

        static Camera FindCameraByName(string query)
        {
            var cameras = Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .Where(c => c.cameraType == CameraType.Game || c.cameraType == CameraType.VR)
                .ToArray();
            var path = query.Trim('/');
            var byPath = cameras.FirstOrDefault(c => PathOf(c.transform) == path);
            if (byPath != null) return byPath;

            var byName = cameras.Where(c => c.name == query).ToArray();
            if (byName.Length == 1) return byName[0];
            if (byName.Length > 1)
            {
                var listed = byName.Select(c => $"{Targets.DisplayPath(c.gameObject)} #{c.gameObject.GetInstanceID()}");
                throw new ToolException($"Several cameras are named '{query}': {string.Join(", ", listed)}; pass the instance id (or the hierarchy path)");
            }
            var known = cameras.Length == 0 ? "none" : string.Join(", ", cameras.Select(c => PathOf(c.transform)));
            throw new ToolException($"Camera '{query}' not found. Cameras in open scenes: {known}");
        }

        static string PathOf(Transform transform) =>
            transform.parent == null ? transform.name : PathOf(transform.parent) + "/" + transform.name;

        /// <summary>
        /// The tool is read-only (auto-approvable, retried by the bridge), so it may only write image files inside the
        /// project folder.
        /// </summary>
        internal static string ResolveSavePath(string savePath, ImageFormat format, string projectPath = null)
        {
            projectPath = Path.GetFullPath(projectPath ?? Path.GetDirectoryName(Application.dataPath))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string path;
            try { path = Path.GetFullPath(Path.Combine(projectPath, savePath)); }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
                throw new InvalidParamsException($"savePath is not a valid path: {e.Message}");
            }
            if (!path.StartsWith(projectPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidParamsException($"savePath must be inside the project folder {projectPath}");
            if (Directory.Exists(path)) throw new InvalidParamsException($"savePath is a directory: {path}");
            if (!Path.HasExtension(path)) return path + (format == ImageFormat.Png ? ".png" : ".jpg");
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".png" && ext != ".jpg" && ext != ".jpeg")
                throw new InvalidParamsException($"savePath must end in .png, .jpg or .jpeg (got '{ext}')");
            return path;
        }

        // An explicit .png/.jpg in savePath wins over `format`, so the bytes always match the extension.
        static ImageFormat FormatForFile(string path, ImageFormat fallback)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext == ".png" ? ImageFormat.Png : ext == ".jpg" || ext == ".jpeg" ? ImageFormat.Jpg : fallback;
        }

        internal static byte[] EncodeScaled(Texture2D source, Vector2Int size, ImageFormat format, int quality)
        {
            var scaled = new Texture2D(size.x, size.y, TextureFormat.RGBA32, false);
            try
            {
                scaled.SetPixels32(ImageScaling.Downscale(source.GetPixels32(), source.width, source.height, size.x, size.y));
                scaled.Apply();
                return Encode(scaled, format, quality);
            }
            finally
            {
                Object.DestroyImmediate(scaled);
            }
        }

        internal static byte[] Encode(Texture2D texture, ImageFormat format, int quality) =>
            format == ImageFormat.Png ? texture.EncodeToPNG() : texture.EncodeToJPG(quality);
    }
}
