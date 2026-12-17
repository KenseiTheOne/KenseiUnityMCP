using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// A grid of frames with a label on each, as one image: a whole recording for the price of one picture.
    /// Pixel arrays are Unity's (rows bottom-up); positions in <see cref="SheetLayout"/> count from the top-left
    /// corner, the way the sheet is read.
    /// </summary>
    internal static class ContactSheet
    {
        public const int Gap = 2;
        const int GlyphWidth = 5, GlyphHeight = 7, LabelPadding = 2;

        static readonly Color32 Background = new Color32(24, 24, 24, 255);
        static readonly Color32 LabelBack = new Color32(0, 0, 0, 255);
        static readonly Color32 LabelText = new Color32(255, 255, 255, 255);

        // 5×7 glyphs, rows top-down: all a label needs ("#12 0.40s").
        static readonly Dictionary<char, string> Glyphs = new Dictionary<char, string>
        {
            ['0'] = ".###." + "#...#" + "#..##" + "#.#.#" + "##..#" + "#...#" + ".###.",
            ['1'] = "..#.." + ".##.." + "..#.." + "..#.." + "..#.." + "..#.." + ".###.",
            ['2'] = ".###." + "#...#" + "....#" + "...#." + "..#.." + ".#..." + "#####",
            ['3'] = "#####" + "...#." + "..#.." + "...#." + "....#" + "#...#" + ".###.",
            ['4'] = "...#." + "..##." + ".#.#." + "#..#." + "#####" + "...#." + "...#.",
            ['5'] = "#####" + "#...." + "####." + "....#" + "....#" + "#...#" + ".###.",
            ['6'] = "..##." + ".#..." + "#...." + "####." + "#...#" + "#...#" + ".###.",
            ['7'] = "#####" + "....#" + "...#." + "..#.." + ".#..." + ".#..." + ".#...",
            ['8'] = ".###." + "#...#" + "#...#" + ".###." + "#...#" + "#...#" + ".###.",
            ['9'] = ".###." + "#...#" + "#...#" + ".####" + "....#" + "...#." + ".##..",
            ['.'] = "....." + "....." + "....." + "....." + "....." + ".##.." + ".##..",
            ['s'] = "....." + "....." + ".####" + "#...." + ".###." + "....#" + "####.",
            ['#'] = ".#.#." + ".#.#." + "#####" + ".#.#." + "#####" + ".#.#." + ".#.#.",
        };

        /// <summary>
        /// Which of <paramref name="frameCount"/> frames go on a sheet of at most <paramref name="sheetFrames"/>:
        /// evenly spaced, always with the first and the last.
        /// </summary>
        public static int[] SampleIndices(int frameCount, int sheetFrames)
        {
            var count = Math.Max(0, Math.Min(frameCount, sheetFrames));
            var indices = new int[count];
            for (var i = 0; i < count; i++)
                indices[i] = count == 1 ? 0 : (int)Math.Round(i * (frameCount - 1) / (double)(count - 1));
            return indices;
        }

        /// <param name="columns">0 picks one: up to 4 landscape frames in a row, up to 6 portrait ones.</param>
        /// <param name="maxSize">Longest side of the sheet in pixels; frames are never enlarged.</param>
        public static SheetLayout Arrange(int count, int frameWidth, int frameHeight, int columns, int maxSize)
        {
            if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
            if (columns <= 0) columns = frameWidth >= frameHeight ? 4 : 6;
            columns = Math.Min(columns, count);
            var rows = (count + columns - 1) / columns;
            var scale = Math.Min(1.0, Math.Min(
                (maxSize - Gap * (columns - 1)) / (double)(columns * frameWidth),
                (maxSize - Gap * (rows - 1)) / (double)(rows * frameHeight)));
            var cellWidth = Math.Max(1, (int)(frameWidth * scale));
            var cellHeight = Math.Max(1, (int)(frameHeight * scale));
            return new SheetLayout
            {
                Count = count,
                Columns = columns,
                Rows = rows,
                CellWidth = cellWidth,
                CellHeight = cellHeight,
                Width = columns * cellWidth + Gap * (columns - 1),
                Height = rows * cellHeight + Gap * (rows - 1),
            };
        }

        /// <param name="cells">Each already <see cref="SheetLayout.CellWidth"/>×<see cref="SheetLayout.CellHeight"/>.</param>
        /// <param name="labels">One per cell; a label wider than its cell is cut to its first word.</param>
        public static Color32[] Compose(SheetLayout layout, IReadOnlyList<Color32[]> cells, IReadOnlyList<string> labels)
        {
            var sheet = new Color32[layout.Width * layout.Height];
            for (var i = 0; i < sheet.Length; i++) sheet[i] = Background;

            var scale = LabelScale(layout.CellWidth);
            for (var i = 0; i < cells.Count; i++)
            {
                var origin = layout.CellOrigin(i);
                for (var y = 0; y < layout.CellHeight; y++)
                {
                    // Row y of the cell counts from its bottom; on the sheet that row is this far from the top.
                    var fromTop = origin.y + layout.CellHeight - 1 - y;
                    Array.Copy(cells[i], y * layout.CellWidth, sheet, (layout.Height - 1 - fromTop) * layout.Width + origin.x, layout.CellWidth);
                }

                var label = labels[i] ?? "";
                if (LabelWidth(label, scale) > layout.CellWidth) label = label.Split(' ')[0];
                if (LabelWidth(label, scale) > layout.CellWidth || LabelHeight(scale) > layout.CellHeight) continue;
                DrawLabel(sheet, layout.Width, layout.Height, origin.x, origin.y, label, scale);
            }
            return sheet;
        }

        /// <summary>Glyph pixels are this many sheet pixels wide: bigger cells get bigger labels.</summary>
        public static int LabelScale(int cellWidth) => Math.Max(1, Math.Min(3, cellWidth / 140));

        public static int LabelWidth(string text, int scale) => text.Length * (GlyphWidth + 1) * scale + (2 * LabelPadding - 1) * scale;

        public static int LabelHeight(int scale) => (GlyphHeight + 2 * LabelPadding) * scale;

        /// <summary>White text on a black box whose top-left corner is at (<paramref name="x"/>, <paramref name="top"/>).</summary>
        public static void DrawLabel(Color32[] sheet, int width, int height, int x, int top, string text, int scale)
        {
            Fill(sheet, width, height, x, top, LabelWidth(text, scale), LabelHeight(scale), LabelBack);
            for (var c = 0; c < text.Length; c++)
            {
                if (!Glyphs.TryGetValue(text[c], out var glyph)) continue; // a space, or a character with no glyph
                var glyphX = x + (LabelPadding + c * (GlyphWidth + 1)) * scale;
                var glyphTop = top + LabelPadding * scale;
                for (var row = 0; row < GlyphHeight; row++)
                for (var column = 0; column < GlyphWidth; column++)
                    if (glyph[row * GlyphWidth + column] == '#')
                        Fill(sheet, width, height, glyphX + column * scale, glyphTop + row * scale, scale, scale, LabelText);
            }
        }

        static void Fill(Color32[] sheet, int width, int height, int x, int top, int w, int h, Color32 color)
        {
            for (var fromTop = Math.Max(0, top); fromTop < Math.Min(height, top + h); fromTop++)
            {
                var row = (height - 1 - fromTop) * width;
                for (var column = Math.Max(0, x); column < Math.Min(width, x + w); column++) sheet[row + column] = color;
            }
        }
    }

    internal struct SheetLayout
    {
        public int Count, Columns, Rows, CellWidth, CellHeight, Width, Height;

        /// <summary>Top-left corner of cell <paramref name="index"/>, counted from the sheet's top-left corner.</summary>
        public Vector2Int CellOrigin(int index) => new Vector2Int(
            index % Columns * (CellWidth + ContactSheet.Gap),
            index / Columns * (CellHeight + ContactSheet.Gap));
    }
}
