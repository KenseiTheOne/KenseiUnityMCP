using System;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal static class ImageScaling
    {
        /// <summary>Largest size with the same aspect ratio whose long side is at most <paramref name="maxSize"/>.</summary>
        public static Vector2Int FitWithin(int width, int height, int maxSize)
        {
            var longSide = Math.Max(width, height);
            if (longSide <= maxSize) return new Vector2Int(width, height);
            var scale = (double)maxSize / longSide;
            return new Vector2Int(
                Math.Max(1, (int)Math.Round(width * scale)),
                Math.Max(1, (int)Math.Round(height * scale)));
        }

        /// <summary>Claude's image token estimate: one token per 28×28 tile.</summary>
        public static int EstimateTokens(int width, int height) =>
            (int)(Math.Ceiling(width / 28.0) * Math.Ceiling(height / 28.0));

        /// <summary>Box-filter downscale (each target pixel averages the source pixels it covers).</summary>
        public static Color32[] Downscale(Color32[] source, int sourceWidth, int sourceHeight, int width, int height)
        {
            var result = new Color32[width * height];
            for (var y = 0; y < height; y++)
            {
                var y0 = (int)((long)y * sourceHeight / height);
                var y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * sourceHeight / height));
                for (var x = 0; x < width; x++)
                {
                    var x0 = (int)((long)x * sourceWidth / width);
                    var x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * sourceWidth / width));
                    long r = 0, g = 0, b = 0, a = 0;
                    for (var sy = y0; sy < y1; sy++)
                    {
                        var row = sy * sourceWidth;
                        for (var sx = x0; sx < x1; sx++)
                        {
                            var c = source[row + sx];
                            r += c.r;
                            g += c.g;
                            b += c.b;
                            a += c.a;
                        }
                    }
                    var n = (y1 - y0) * (x1 - x0);
                    result[y * width + x] = new Color32((byte)(r / n), (byte)(g / n), (byte)(b / n), (byte)(a / n));
                }
            }
            return result;
        }
    }
}
