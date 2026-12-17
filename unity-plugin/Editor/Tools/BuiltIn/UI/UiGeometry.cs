using System;
using System.Globalization;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// An axis-aligned rectangle in Game view pixels with the origin in the top-left corner and y pointing down: the
    /// one convention get_ui prints and simulate_input takes.
    /// </summary>
    internal readonly struct UiRect
    {
        public UiRect(float x, float y, float w, float h)
        {
            X = x;
            Y = y;
            W = Math.Max(0, w);
            H = Math.Max(0, h);
        }

        public float X { get; }
        public float Y { get; }
        public float W { get; }
        public float H { get; }

        public float Right => X + W;
        public float Bottom => Y + H;
        public float Area => W * H;
        public bool IsEmpty => W <= 0 || H <= 0;
        public Vector2 Center => new Vector2(X + W / 2, Y + H / 2);

        public static UiRect FromEdges(float left, float top, float right, float bottom) =>
            new UiRect(left, top, right - left, bottom - top);

        public UiRect Intersect(UiRect other) => FromEdges(
            Math.Max(X, other.X), Math.Max(Y, other.Y), Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));

        public UiRect Union(UiRect other)
        {
            if (IsEmpty) return other;
            if (other.IsEmpty) return this;
            return FromEdges(Math.Min(X, other.X), Math.Min(Y, other.Y), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));
        }

        public bool Contains(Vector2 point) => point.x >= X && point.x <= Right && point.y >= Y && point.y <= Bottom;

        /// <summary>"x,y,w,h" in whole pixels.</summary>
        public override string ToString() => string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3}", Px(X), Px(Y), Px(W), Px(H));

        public string Size => string.Format(CultureInfo.InvariantCulture, "{0}x{1}", Px(W), Px(H));

        public static int Px(float value) => Mathf.RoundToInt(value);
    }

    /// <summary>The Game view as the UI tools see it: its render size and the two pixel conventions.</summary>
    internal static class UiScreen
    {
        public const string Convention = "x,y,w,h in Game view pixels, origin top-left, y down";

        /// <summary>
        /// The size the UI is laid out for: the one size the header, every rect, the audit and the tap points are
        /// measured in. It is <see cref="GameScreen.LaidOut"/> — what canvases and cameras really use — because with
        /// no Game view open Handles.GetMainGameViewSize falls back to a 640x480 default that cannot be mixed with
        /// canvas positions. Only when there is no canvas and no camera to ask does Handles answer. With no Game view
        /// open this is <see cref="GameScreen.Size"/>, so the rects match a camera screenshot.
        /// </summary>
        public static Vector2Int Size => GameScreen.LaidOut() ?? GameScreen.ViewSize();

        /// <summary>Whether no Game view (or Device Simulator) window is open; false when that cannot be told.</summary>
        public static bool NoGameView() => GameScreen.NoGameView();

        public static UiRect Bounds(Vector2Int size) => new UiRect(0, 0, size.x, size.y);

        /// <summary>Top-left pixels ↔ Unity screen space (origin bottom-left): the same flip both ways.</summary>
        public static Vector2 Flip(Vector2 point, Vector2Int size) => new Vector2(point.x, size.y - point.y);

        /// <summary>The bounding box of screen-space points (origin bottom-left) as a top-left rect.</summary>
        public static UiRect FromScreenPoints(Vector3[] points, int count, Vector2Int size)
        {
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (var i = 0; i < count; i++)
            {
                minX = Math.Min(minX, points[i].x);
                maxX = Math.Max(maxX, points[i].x);
                minY = Math.Min(minY, points[i].y);
                maxY = Math.Max(maxY, points[i].y);
            }
            return UiRect.FromEdges(minX, size.y - maxY, maxX, size.y - minY);
        }
    }
}
