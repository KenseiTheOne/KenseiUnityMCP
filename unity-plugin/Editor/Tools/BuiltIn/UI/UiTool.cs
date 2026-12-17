using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
#if KENSEI_MCP_UGUI
using UnityEngine.EventSystems;
#endif
#if KENSEI_MCP_UITK
using UnityEngine.UIElements;
#endif

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// get_ui: the screen as structure. uGUI and UI Toolkit are optional for a project, so each reader is compiled only
    /// when its package is there (asmdef versionDefines); without one, the reply says so.
    /// </summary>
    internal static class UiTool
    {
        const int MaxText = 60;

        /// <summary>How long get_ui waits for a game frame to read in (Play Mode), before reading without one.</summary>
        const int FrameTimeoutMs = 2000;

        /// <summary>How long get_ui waits for canvases to follow a Game view that has just changed size (Edit Mode).</summary>
        const int LayoutTimeoutMs = 500;

        public const string UguiMissing = "uGUI (com.unity.ugui) is not installed in this project";
        public const string UitkMissing = "the UI Toolkit module (com.unity.modules.uielements) is disabled in this project";

        [UnityTool("get_ui",
            "Read the screen as structure instead of pixels: the visible UI elements of every active uGUI Canvas (overlay, " +
            "camera and world space) and every UI Toolkit UIDocument, in Edit Mode and Play Mode. One line per element, " +
            "indented by nesting: name #instanceId (uGUI; the id or a hierarchy path addresses it in the scene tools and " +
            "simulate_input) or its path in the document (UI Toolkit; the id is \"Document//path\" as the document header " +
            "shows), type, rect, \"text\", value (on/off, value=, scroll=) and flags: [disabled], [invisible], and why a " +
            "pointer pressed at the centre of its visible part would not reach it: [blocked by <element>], [not a raycast " +
            "target here: the pointer goes to <element>], [no raycast target …], [no raycast reaches it …], [canvas <name> has no GraphicRaycaster], " +
            "[off-screen], [fully clipped by <mask>]; for UI Toolkit also [nothing is picked there …] and [not picked: the " +
            "pointer goes to its ancestor <element>]. Objects under a nested Canvas whose component is disabled are not " +
            "listed. Rects are x,y,w,h in Game view pixels with the origin in the TOP-LEFT corner, y " +
            "down — the convention simulate_input takes. The size in the header is the one the UI is laid out for: the " +
            "Game view's render resolution (not its window size), in Edit Mode too; with no Game view open it is the last " +
            "one's (a camera screenshot is rendered at the same size), and the reply says so; a canvas or document that could not be brought up to date after a size " +
            "change is marked STALE and left out of the audit. Pointer checks use the running EventSystem in Play Mode (the reading is made " +
            "inside the next game frame) and the same rules computed from geometry in Edit Mode or while paused (2D/3D " +
            "blocking objects are not modelled there); in Play Mode, if no game frame comes within 2 s (paused meanwhile, or stuck) it " +
            "reads from geometry as well, and the reply says so. " +
            "audit=true adds measured findings: unreachable controls, overlapping controls, off-screen or mask-clipped " +
            "controls and texts, text that does not fit its rect, touch targets below minTouchSize, and invisible " +
            "graphics that swallow input.",
            ReadOnly = true)]
        static async Task<string> GetUi(
            [Description("Only elements that take pointer input (buttons, toggles, sliders, input fields, scroll views, custom pointer handlers), enabled or not; each with its label text.")]
            bool interactableOnly = false,
            [Description("Only this element and what is inside it: a GameObject (instance id or hierarchy path, as in the scene tools) or a UI Toolkit id \"Document//path\"."), JsonTypes("string", "integer")]
            JToken root = null,
            [Description("Only elements whose name or text matches: a case-insensitive substring, or a glob with * and ? matching the whole name or text.")]
            string nameFilter = null,
            [Description("Maximum number of elements listed.")]
            int limit = 200,
            [Description("Append the audit findings, each with element ids and the measured numbers. Rules: unreachable = an enabled control " +
                         "whose tap point is taken by something else; overlap = two reachable controls, neither inside the other in the " +
                         "hierarchy, sharing 10-95% of the smaller one's area (a control wholly inside another is layering, not a defect); " +
                         "off-screen / clipped = a control or text with 2% or more of its rect outside the Game view or cut by a Mask / " +
                         "RectMask2D / overflow:hidden ancestor (content of scroll views is exempt, images are exempt); text = preferred " +
                         "size larger than the rect, or reported truncated; touch = hit area smaller than minTouchSize on either side; " +
                         "invisible blocker = a raycast target with alpha 0 and no pointer handler, or a CanvasGroup at alpha 0 that still blocks raycasts.")]
            bool audit = false,
            [Description("Audit: smallest acceptable touch target in Game view pixels, applied to width and height. 0 = auto: 44 pt on a 390 pt " +
                         "wide phone scaled to the Game view's short side (122 px at 1080x1920).")]
            int minTouchSize = 0)
        {
            if (limit < 1 || limit > 5000) throw new InvalidParamsException("limit must be between 1 and 5000");
            if (minTouchSize < 0 || minTouchSize > 4096) throw new InvalidParamsException("minTouchSize must be between 0 and 4096");

            var inRoot = root == null ? null : RootFilter(root);
            var matches = HierarchyTools.NameMatcher(nameFilter);
            string Render(bool inGameLoop) => Print(Read(audit, inGameLoop), inRoot, matches, interactableOnly, limit, audit, minTouchSize);

            if (EditorApplication.isPlaying && !EditorApplication.isPaused)
            {
                // The EventSystem's raycasts are only right inside a game frame (see GameFrame).
                var (ran, text) = await GameFrame.Run(() => Render(true), FrameTimeoutMs);
                if (ran) return text;
            }
            else if (!EditorApplication.isPlaying)
            {
                // After the Game view changed size (or was opened or closed) canvases and panels keep their old layout
                // until the view draws again, which an unfocused or covered Editor may not do for minutes: bring them
                // up to date here. What still lags is marked stale in the reply and kept out of the audit.
#if KENSEI_MCP_UGUI
                if (!UguiReader.MakeLayoutCurrent())
                {
                    // A canvas without a scaler follows on an Editor tick or two.
                    using (MainThread.KeepAwake()) await MainThread.WaitUntil(UguiReader.LayoutIsCurrent, LayoutTimeoutMs);
                }
#endif
#if KENSEI_MCP_UITK
                UitkReader.MakeLayoutCurrent(UiScreen.Size);
#endif
            }
            return Render(false);
        }

        static string Print(UiSnapshot snapshot, Func<object, bool> inRoot, Func<string, bool> matches, bool interactableOnly, int limit, bool audit, int minTouchSize)
        {
            var shown = new HashSet<UiElement>();
            var total = 0;
            var interactable = 0;
            var matched = 0;
            foreach (var element in snapshot.Elements())
            {
                if (inRoot != null && !inRoot(element.Source)) continue;
                total++;
                if (element.Interactable) interactable++;
                if (interactableOnly && !element.Interactable) continue;
                if (matches != null && !matches(element.Name) && !(element.Text != null && matches(element.Text))) continue;
                if (matched++ < limit) shown.Add(element);
            }

            var sb = new StringBuilder();
            var size = snapshot.Screen;
            sb.Append($"Game view {size.x}x{size.y} px, {(EditorApplication.isPlaying ? "Play Mode" : "Edit Mode")}. Rects: {UiScreen.Convention}. ");
            sb.Append($"{total} elements, {interactable} interactable");
            if (matched != total || matched > limit) sb.Append($"; {Math.Min(matched, limit)} listed");
            sb.AppendLine();
            foreach (var note in snapshot.Notes) sb.AppendLine(note);

            foreach (var group in snapshot.Groups)
            {
                var lines = group.Elements.Where(shown.Contains).ToList();
                // A canvas or document without matches is noise once a filter is on.
                if (lines.Count == 0 && (inRoot != null || matches != null || interactableOnly || matched > limit)) continue;
                sb.AppendLine(group.Header);
                foreach (var element in lines) sb.Append(' ', 2 * (1 + ShownDepth(element, shown))).AppendLine(Line(element));
            }
            if (snapshot.Groups.Count == 0) sb.AppendLine("No active Canvas or UIDocument.");
            if (matched > limit) sb.AppendLine($"… {matched - limit} more (raise limit, or narrow with root, nameFilter or interactableOnly)");

            if (audit) UiAudit.Write(sb, snapshot, inRoot, minTouchSize);
            return sb.ToString().TrimEnd();
        }

        /// <summary>One read of everything on screen, with pointer checks; <paramref name="measureText"/> adds text-fit measurements.</summary>
        /// <param name="inGameLoop">Called from inside a game frame: only there are the EventSystem's raycasts trusted.</param>
        internal static UiSnapshot Read(bool measureText, bool inGameLoop = false)
        {
            var snapshot = new UiSnapshot { Screen = UiScreen.Size };
            if (UiScreen.NoGameView())
                snapshot.Notes.Add("No Game view is open: the size is the one the UI is laid out for (the last Game view's). set_game_view opens one.");
            if (Application.isPlaying && !inGameLoop)
                snapshot.Notes.Add("The game produced no frame (paused?): pointer checks are computed from geometry, without the EventSystem.");
#if KENSEI_MCP_UGUI
            UguiReader.Read(snapshot, measureText, true, inGameLoop);
#else
            snapshot.Notes.Add($"uGUI canvases are not read: {UguiMissing}.");
#endif
#if KENSEI_MCP_UITK
            UitkReader.Read(snapshot, measureText, true);
#else
            snapshot.Notes.Add($"UI Toolkit documents are not read: {UitkMissing}.");
#endif
            if (inGameLoop) CrossCheck(snapshot);
            LabelControls(snapshot);
            return snapshot;
        }

        /// <summary>
        /// In Play Mode the EventSystem also raycasts UI Toolkit panels, so its answer covers both systems: a document
        /// element that its panel would pick may still sit under a uGUI graphic. Inside a game frame only.
        /// </summary>
        static void CrossCheck(UiSnapshot snapshot)
        {
#if KENSEI_MCP_UGUI && KENSEI_MCP_UITK
            var eventSystem = EventSystem.current;
            if (eventSystem == null || !eventSystem.isActiveAndEnabled) return;
            var results = new List<RaycastResult>();
            foreach (var element in snapshot.Elements())
            {
                if (element.Pointer != PointerState.Receives || !(element.Source is VisualElement)) continue;
                results.Clear();
                eventSystem.RaycastAll(new PointerEventData(eventSystem) { position = UiScreen.Flip(element.TapPoint, snapshot.Screen) }, results);
                var top = results.FirstOrDefault(r => r.gameObject != null).gameObject;
                if (top == null || top.GetComponent<PanelRaycaster>() != null) continue;
                element.Pointer = PointerState.Blocked;
                element.BlockerSource = top;
                element.PointerNote = $"blocked by uGUI {Targets.ShownName(top.transform)} #{top.GetInstanceID()}";
            }
#endif
        }

        /// <summary>A control without text of its own is known by the first text inside it.</summary>
        static void LabelControls(UiSnapshot snapshot)
        {
            foreach (var element in snapshot.Elements())
            {
                if (string.IsNullOrEmpty(element.Text) || element.Interactable) continue;
                for (var parent = element.Parent; parent != null; parent = parent.Parent)
                {
                    if (!parent.Interactable) continue;
                    if (string.IsNullOrEmpty(parent.Text)) parent.Text = element.Text;
                    break;
                }
            }
        }

        static int ShownDepth(UiElement element, HashSet<UiElement> shown)
        {
            var depth = 0;
            for (var parent = element.Parent; parent != null; parent = parent.Parent)
                if (shown.Contains(parent)) depth++;
            return depth;
        }

        static string Line(UiElement element)
        {
            var sb = new StringBuilder(element.Label);
            if (element.Id.StartsWith("#", StringComparison.Ordinal)) sb.Append(' ').Append(element.Id);
            sb.Append(' ').Append(element.Kind).Append(' ').Append(element.Rect);
            if (!string.IsNullOrEmpty(element.Text)) sb.Append(' ').Append(Quote(element.Text));
            if (element.Value != null) sb.Append(' ').Append(element.Value);
            if (!element.Enabled) sb.Append(" [disabled]");
            if (element.Invisible) sb.Append(" [invisible]");
            if (element.Pointer != PointerState.Unknown && element.Pointer != PointerState.Receives) sb.Append(" [").Append(element.PointerNote).Append(']');
            return sb.ToString();
        }

        /// <summary>Text on one line in quotes, cut to a length that keeps a listing readable.</summary>
        internal static string Quote(string text)
        {
            text = text.Replace("\r", "").Replace("\n", "\\n").Replace("\"", "'");
            return text.Length <= MaxText ? $"\"{text}\"" : $"\"{text.Substring(0, MaxText)}…\"";
        }

        // ------------------------------------------------------------------ addressing

        /// <summary>Whether a GameObject or VisualElement is the root or inside it.</summary>
        static Func<object, bool> RootFilter(JToken root)
        {
#if KENSEI_MCP_UITK
            if (UitkReader.IsElementId(root))
            {
                var (_, rootElement) = UitkReader.Resolve((string)root, "root");
                return source => source is VisualElement element && (element == rootElement || IsInside(element, rootElement));
            }
#endif
            var go = Targets.ResolveGameObject(root, "root");
#if KENSEI_MCP_UITK
            // A document's GameObject stands for everything in the document.
            var documentRoot = go.TryGetComponent<UIDocument>(out var document) ? document.rootVisualElement : null;
            return source => source is GameObject child ? child.transform.IsChildOf(go.transform)
                : documentRoot != null && source is VisualElement element && (element == documentRoot || IsInside(element, documentRoot));
#else
            return source => source is GameObject child && child.transform.IsChildOf(go.transform);
#endif
        }

#if KENSEI_MCP_UITK
        static bool IsInside(VisualElement element, VisualElement ancestor)
        {
            for (var e = element.hierarchy.parent; e != null; e = e.hierarchy.parent)
                if (e == ancestor) return true;
            return false;
        }
#endif

        /// <summary>
        /// Where a pointer aimed at <paramref name="target"/> lands right now, in top-left Game view pixels: the centre of
        /// the visible part of a uGUI element (instance id or hierarchy path) or of a UI Toolkit element
        /// ("Document//path"); for any other scene object, the centre of its renderer bounds (else its position) as the
        /// main camera sees it.
        /// </summary>
        /// <exception cref="ToolException">Unknown target, or nothing of it is on screen.</exception>
        internal static (Vector2 point, string label) TapPoint(JToken target, string what)
        {
            var screen = UiScreen.Size;
#if KENSEI_MCP_UITK
            if (UitkReader.IsElementId(target))
            {
                var id = ((string)target).Trim();
                var (document, element) = UitkReader.Resolve(id, what);
                return (UitkReader.TapPoint(document, element, screen, id), id);
            }
#endif
            var go = Targets.ResolveGameObject(target, what);
            var label = $"{Targets.ShownName(go.transform)} #{go.GetInstanceID()}";
#if KENSEI_MCP_UGUI
            if (go.transform is RectTransform && go.GetComponentInParent<Canvas>() != null) return (UguiReader.TapPoint(go, screen), label);
#endif
            return (WorldTapPoint(go, screen), label);
        }

        static Vector2 WorldTapPoint(GameObject go, Vector2Int screen)
        {
            if (!go.activeInHierarchy) throw new ToolException($"{Targets.Describe(go)} is inactive");
            var camera = Camera.main;
            if (camera == null) throw new ToolException($"{Targets.Describe(go)} is not a UI element, and there is no MainCamera to project it through; pass x and y");
            // Renderer only: colliders live in the physics modules, which a project may have switched off.
            var center = go.TryGetComponent<Renderer>(out var renderer) ? renderer.bounds.center : go.transform.position;
            var point = camera.WorldToScreenPoint(center);
            var topLeft = UiScreen.Flip(point, screen);
            if (point.z <= 0 || !UiScreen.Bounds(screen).Contains(topLeft))
                throw new ToolException($"{Targets.Describe(go)} is not on screen for {camera.name} (it projects to {UiRect.Px(topLeft.x)},{UiRect.Px(topLeft.y)})");
            return topLeft;
        }
    }
}
