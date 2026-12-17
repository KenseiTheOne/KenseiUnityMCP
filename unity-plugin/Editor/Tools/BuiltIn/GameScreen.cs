using UnityEditor;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// The size the game is drawn at, as every tool that sizes a picture or a rect sees it: screenshot and
    /// record_frames when they render a camera, get_render_stats, get_game_view, and (through <see cref="UiScreen"/>)
    /// get_ui and simulate_input. One source, so that a camera picture and the UI rects measured on it agree.
    /// </summary>
    internal static class GameScreen
    {
        /// <summary>
        /// With a Game view (or Device Simulator) open: its render resolution. With none open Unity's
        /// Handles.GetMainGameViewSize answers a 640x480 default that nothing is laid out for, so the size the scene's
        /// canvases and cameras are laid out for (<see cref="LaidOut"/>, the last Game view's) is used instead.
        /// </summary>
        public static Vector2Int Size => (NoGameView() ? LaidOut() : null) ?? ViewSize();

        /// <summary>What Unity says the main Game view renders at; a 640x480 default when none is open.</summary>
        public static Vector2Int ViewSize()
        {
            var size = Handles.GetMainGameViewSize();
            return size.x >= 1 && size.y >= 1 ? new Vector2Int((int)size.x, (int)size.y) : new Vector2Int(1920, 1080);
        }

        /// <summary>
        /// The size the scene is laid out for, read from the engine itself: the pixel rect of a Screen Space - Overlay
        /// canvas, else of a camera that renders the whole Game view; null when there is neither. With a Game view open
        /// this is its render resolution; with none open the engine keeps the size of the last one (Screen.width/height
        /// read from Editor code are the size of the Game view's window instead, and cannot be used).
        /// </summary>
        public static Vector2Int? LaidOut()
        {
#if KENSEI_MCP_UGUI
            foreach (var canvas in Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!canvas.isActiveAndEnabled || !canvas.isRootCanvas || canvas.renderMode != RenderMode.ScreenSpaceOverlay || canvas.targetDisplay != 0) continue;
                var rect = canvas.pixelRect;
                if (rect.width >= 1 && rect.height >= 1) return new Vector2Int(Mathf.RoundToInt(rect.width), Mathf.RoundToInt(rect.height));
            }
#endif
            foreach (var camera in Camera.allCameras)
            {
                if (camera.targetTexture != null || camera.targetDisplay != 0 || camera.cameraType != CameraType.Game) continue;
                if (camera.rect != new Rect(0, 0, 1, 1) || camera.pixelWidth < 1 || camera.pixelHeight < 1) continue;
                return new Vector2Int(camera.pixelWidth, camera.pixelHeight);
            }
            return null;
        }

        /// <summary>Whether no Game view (or Device Simulator) window is open; false when that cannot be told.</summary>
        public static bool NoGameView()
        {
            try { return GameViewApi.MainView() == null; }
            catch (ToolException) { return false; }
        }
    }
}
