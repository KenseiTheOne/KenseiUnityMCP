#if KENSEI_MCP_UGUI
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Kensei.UnityMcp.Tools;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UI;

namespace Kensei.UnityMcp.Tests
{
    /// <summary>
    /// Builds small uGUI scenes for the UI tool tests and calls the tools the way the dispatcher does. Elements are
    /// placed by their top-left corner in canvas units, so expected screen rects are plain arithmetic.
    /// </summary>
    internal sealed class UiTestKit
    {
        readonly List<Object> _created = new List<Object>();

        public static Vector2Int Screen => UiScreen.Size;

        public void Dispose()
        {
            foreach (var obj in _created)
                if (obj != null) Object.DestroyImmediate(obj);
            _created.Clear();
        }

        public T Track<T>(T obj) where T : Object
        {
            _created.Add(obj);
            return obj;
        }

        public Canvas Canvas(string name, RenderMode mode = RenderMode.ScreenSpaceOverlay, bool raycaster = true)
        {
            var go = Track(new GameObject(name, typeof(RectTransform), typeof(Canvas)));
            var canvas = go.GetComponent<Canvas>();
            canvas.renderMode = mode;
            if (raycaster) go.AddComponent<GraphicRaycaster>();
            return canvas;
        }

        public Camera Camera(string name)
        {
            var camera = Track(new GameObject(name, typeof(Camera))).GetComponent<Camera>();
            camera.orthographic = true;
            return camera;
        }

        /// <summary>A child placed <paramref name="x"/>, <paramref name="y"/> from the parent's top-left corner.</summary>
        public static RectTransform Rect(Component parent, string name, float x, float y, float w, float h)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var rect = (RectTransform)go.transform;
            rect.SetParent(parent.transform, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
            rect.anchoredPosition = new Vector2(x, -y);
            rect.sizeDelta = new Vector2(w, h);
            return rect;
        }

        public static Image Image(Component parent, string name, float x, float y, float w, float h) =>
            Rect(parent, name, x, y, w, h).gameObject.AddComponent<Image>();

        public static Button Button(Component parent, string name, float x, float y, float w, float h)
        {
            var image = Image(parent, name, x, y, w, h);
            var button = image.gameObject.AddComponent<Button>();
            button.targetGraphic = image;
            return button;
        }

        public static Text Text(Component parent, string name, string content, float x, float y, float w, float h)
        {
            var text = Rect(parent, name, x, y, w, h).gameObject.AddComponent<Text>();
            text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            text.fontSize = 14;
            text.text = content;
            text.raycastTarget = false;
            return text;
        }

        // ------------------------------------------------------------------ calling tools

        public static Task<ToolResult> Invoke(string tool, JObject args)
        {
            Assert.That(ToolRegistry.Discover(_ => { }).TryGet(tool, out var found), Is.True, $"tool {tool} is registered");
            return found.Invoke(found.BindArguments(args ?? new JObject(), new ToolCall("test", false, System.DateTime.UtcNow)));
        }

        public static string TextOf(ToolResult result) => (string)result.ToJson()["content"][0]["text"];

        /// <summary>get_ui in Edit Mode with a settled layout, where it answers at once.</summary>
        public static string GetUi(JObject args = null)
        {
            var task = Invoke("get_ui", args);
            Assert.That(task.IsCompleted, Is.True, "get_ui answers at once in Edit Mode when the canvases are laid out for the current size");
            Assert.That(task.Result.IsError, Is.False, TextOf(task.Result));
            return TextOf(task.Result);
        }

        /// <summary>get_ui where it has to wait: in Play Mode (it reads inside a game frame) or right after the Game view changed.</summary>
        public static IEnumerator GetUiAsync(JObject args, System.Action<string> use)
        {
            Task<ToolResult> task;
            using (MainThread.KeepAwake())
            {
                task = Invoke("get_ui", args);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (!task.IsCompleted && clock.ElapsedMilliseconds < 20000) yield return null;
            }
            Assert.That(task.IsCompleted, Is.True, "get_ui did not finish");
            Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
            Assert.That(task.Result.IsError, Is.False, TextOf(task.Result));
            use(TextOf(task.Result));
        }

        /// <summary>The list line of the element with this name.</summary>
        public static string Line(string output, string name)
        {
            var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(name + " #") || l.StartsWith(name + " "));
            Assert.That(line, Is.Not.Null, $"no line for '{name}' in:\n{output}");
            return line;
        }

        /// <summary>The x,y,w,h printed on the element's line.</summary>
        public static int[] RectOf(string output, string name)
        {
            var match = Regex.Match(Line(output, name), @" (-?\d+),(-?\d+),(\d+),(\d+)");
            Assert.That(match.Success, Is.True, $"no rect on the line of '{name}'");
            return Enumerable.Range(1, 4).Select(i => int.Parse(match.Groups[i].Value)).ToArray();
        }

        /// <summary>The findings under an audit section whose title starts with <paramref name="rule"/>.</summary>
        public static List<string> Findings(string output, string rule)
        {
            var lines = output.Split('\n');
            var start = System.Array.FindIndex(lines, l => l.StartsWith(rule));
            var findings = new List<string>();
            for (var i = start + 1; start >= 0 && i < lines.Length && lines[i].StartsWith("  "); i++) findings.Add(lines[i].Trim());
            return findings;
        }
    }
}
#endif
