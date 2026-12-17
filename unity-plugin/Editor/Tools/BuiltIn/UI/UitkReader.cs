#if KENSEI_MCP_UITK
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// Maps a runtime panel's coordinates (points, origin top-left) to Game view pixels and back. The scale is measured
    /// by probing RuntimePanelUtils.ScreenToPanel, so every PanelSettings scale mode is covered without re-deriving it.
    /// </summary>
    internal readonly struct PanelMap
    {
        readonly Vector2 _origin; // panel position of screen (0,0)
        readonly Vector2 _scale;  // panel units per screen pixel
        readonly float _screenHeight;

        PanelMap(Vector2 origin, Vector2 scale, float screenHeight)
        {
            _origin = origin;
            _scale = scale;
            _screenHeight = screenHeight;
        }

        public static PanelMap For(IPanel panel, Vector2Int screen)
        {
            var origin = RuntimePanelUtils.ScreenToPanel(panel, Vector2.zero);
            var far = RuntimePanelUtils.ScreenToPanel(panel, new Vector2(1000, 1000));
            var scale = (far - origin) / 1000f;
            if (float.IsNaN(scale.x) || Mathf.Approximately(scale.x, 0)) scale.x = 1;
            if (float.IsNaN(scale.y) || Mathf.Approximately(scale.y, 0)) scale.y = 1;
            return new PanelMap(origin, scale, screen.y);
        }

        public float PixelsPerPoint => 1f / Mathf.Abs(_scale.x);

        // A negative vertical scale would mean ScreenToPanel takes bottom-left pixels; flip so both cases come out top-left.
        public Vector2 ToScreen(Vector2 panel)
        {
            var screen = new Vector2((panel.x - _origin.x) / _scale.x, (panel.y - _origin.y) / _scale.y);
            if (_scale.y < 0) screen.y = _screenHeight - screen.y;
            return screen;
        }

        public Vector2 ToPanel(Vector2 screen)
        {
            if (_scale.y < 0) screen.y = _screenHeight - screen.y;
            return new Vector2(_origin.x + screen.x * _scale.x, _origin.y + screen.y * _scale.y);
        }

        public UiRect ToScreen(Rect panel)
        {
            var a = ToScreen(panel.min);
            var b = ToScreen(panel.max);
            return UiRect.FromEdges(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
        }
    }

    /// <summary>
    /// Reads UI Toolkit runtime panels: every enabled UIDocument, walked through its logical children (what a UXML
    /// author sees; the inner parts of a ScrollView or a field are skipped).
    ///
    /// An element's id is "Document//path": the document's GameObject as the scene tools address it, then "#name" when
    /// the name is unique in the document, else the chain of steps down to it — from the document root or from the
    /// nearest ancestor with a unique name — where each step is "#name", "Type" or "Type[n]" (n-th sibling of that
    /// kind, from 0). The rows of a collection view (ListView, TreeView) are reached through its inner ScrollView,
    /// e.g. "#list/ScrollView/Label[1]": the n-th row that exists right now, so the id of a row changes as the list
    /// scrolls and recycles its rows.
    /// </summary>
    internal sealed class UitkReader
    {
        public const string Separator = "//";

        readonly UiSnapshot _snapshot;
        readonly bool _measureText;
        readonly Vector2Int _screen;
        readonly UiRect _screenBounds;
        readonly List<Document> _documents = new List<Document>();
        readonly Dictionary<VisualElement, UiElement> _elements = new Dictionary<VisualElement, UiElement>();
        readonly HashSet<VisualElement> _documentRoots = new HashSet<VisualElement>();

        sealed class Document
        {
            public UIDocument Component;
            public IPanel Panel;
            public PanelMap Map;
            public float Order;
            public string Prefix;
            public UiGroup Group;
            public Dictionary<string, int> Names;
        }

        UitkReader(UiSnapshot snapshot, bool measureText)
        {
            _snapshot = snapshot;
            _measureText = measureText;
            _screen = snapshot.Screen;
            _screenBounds = UiScreen.Bounds(_screen);
        }

        // ------------------------------------------------------------------ reading

        public static void Read(UiSnapshot snapshot, bool measureText, bool checkPointers)
        {
            var reader = new UitkReader(snapshot, measureText);
            var documents = Object.FindObjectsByType<UIDocument>(FindObjectsInactive.Exclude, FindObjectsSortMode.InstanceID)
                .Where(d => d.isActiveAndEnabled && d.rootVisualElement != null && d.rootVisualElement.panel != null)
                .OrderBy(d => Targets.PathOf(d.transform), StringComparer.Ordinal).ToList();
            foreach (var document in documents) reader._documentRoots.Add(document.rootVisualElement);
            foreach (var document in documents) reader.ReadDocument(document);
            if (checkPointers) reader.CheckPointers();
        }

        void ReadDocument(UIDocument component)
        {
            var root = component.rootVisualElement;
            var panel = root.panel;
            var settings = component.panelSettings;
            var document = new Document
            {
                Component = component,
                Panel = panel,
                Map = PanelMap.For(panel, _screen),
                Order = settings != null ? settings.sortingOrder : 0,
                Prefix = DocumentRef(component) + Separator,
                Group = new UiGroup(),
                Names = CountNames(root),
            };
            var notes = new List<string>();
            var bounds = panel.visualTree.worldBound;
            if (!float.IsNaN(bounds.width)) notes.Add($"panel {UiRect.Px(bounds.width)}x{UiRect.Px(bounds.height)} pt");
            if (!Mathf.Approximately(document.Map.PixelsPerPoint, 1)) notes.Add("scale " + document.Map.PixelsPerPoint.ToString("0.###", CultureInfo.InvariantCulture));
            if (document.Order != 0) notes.Add("order " + document.Order.ToString("0.##", CultureInfo.InvariantCulture));
            if (settings != null && settings.targetTexture != null) notes.Add($"renders to texture {settings.targetTexture.name}, not to the screen");
            document.Group.Header = $"UIDocument {Targets.ShownPath(component.gameObject)} #{component.gameObject.GetInstanceID()} " +
                                    $"({string.Join(", ", notes)}) — element ids: \"{document.Prefix}<path>\"";
            _snapshot.Groups.Add(document.Group);
            _documents.Add(document);
            if (!IsLaidOut(component, _screen))
            {
                document.Group.Stale = true;
                document.Group.Header += " — STALE: the panel is still laid out for another Game view size; its rects are not the current " +
                                         "ones and are left out of the audit. Play Mode, or a Game view that repaints, updates it";
            }

            if (settings != null && settings.renderMode == PanelRenderMode.WorldSpace)
            {
                document.Group.Header += " — world-space panel: not measured";
                return;
            }
            if (float.IsNaN(root.worldBound.width))
            {
                document.Group.Header += " — layout not computed yet (no frame was drawn)";
                return;
            }
            foreach (var child in LogicalChildren(root)) Walk(child, document, null, "", root, 1f);
        }

        // ------------------------------------------------------------------ keeping up with the Game view

        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // A runtime panel takes its scale and size from its PanelSettings when it updates, which in Edit Mode happens
        // only while the Game view draws. These are the two steps of that update that matter for reading: the new
        // scale and size, then the layout. Internal, so looked up once and done without when a version lacks them.
        static readonly MethodInfo ApplyPanelSettings = typeof(PanelSettings).GetMethod("ApplyPanelSettings", Internal, null, Type.EmptyTypes, null);

        /// <summary>
        /// Whether a screen panel fills the size the UI is laid out for (panel size in points × its scale). False after
        /// the Game view changed size and the panel has not updated since.
        /// </summary>
        internal static bool IsLaidOut(UIDocument document, Vector2Int screen)
        {
            var root = document.rootVisualElement;
            var panel = root?.panel;
            var settings = document.panelSettings;
            if (panel == null || settings == null || settings.targetTexture != null || settings.targetDisplay != 0) return true;
            if (settings.renderMode == PanelRenderMode.WorldSpace) return true;
            var bounds = panel.visualTree.worldBound;
            if (float.IsNaN(bounds.width) || float.IsNaN(bounds.height)) return true; // not laid out at all: said separately
            var size = bounds.size * PanelMap.For(panel, screen).PixelsPerPoint;
            return Mathf.Abs(size.x - screen.x) <= 2f && Mathf.Abs(size.y - screen.y) <= 2f;
        }

        /// <summary>
        /// Brings the panels that lag behind the Game view's size up to date, now: waiting does not do it in an Editor
        /// whose Game view is not drawing. Returns whether every panel is current.
        /// </summary>
        public static bool MakeLayoutCurrent(Vector2Int screen)
        {
            var current = true;
            foreach (var document in Object.FindObjectsByType<UIDocument>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!document.isActiveAndEnabled || document.rootVisualElement == null || IsLaidOut(document, screen)) continue;
                try
                {
                    ApplyPanelSettings?.Invoke(document.panelSettings, null);
                    var panel = document.rootVisualElement.panel;
                    panel?.GetType().GetMethod("ValidateLayout", Internal, null, Type.EmptyTypes, null)?.Invoke(panel, null);
                }
                catch (Exception e) when (e is TargetInvocationException || e is InvalidOperationException || e is ArgumentException)
                {
                    // Left stale: the reading marks it.
                }
                current &= IsLaidOut(document, screen);
            }
            return current;
        }

        /// <summary>The document's GameObject as a target the scene tools resolve: its path, or its id when the path cannot be spelled.</summary>
        static string DocumentRef(UIDocument document)
        {
            var go = document.gameObject;
            var path = Targets.DisplayPath(go);
            return Targets.ShownPath(go) == path && !path.Contains(Separator)
                ? path
                : go.GetInstanceID().ToString(CultureInfo.InvariantCulture);
        }

        IEnumerable<VisualElement> LogicalChildren(VisualElement element) => LogicalChildren(element, _documentRoots);

        static IEnumerable<VisualElement> LogicalChildren(VisualElement element, HashSet<VisualElement> documentRoots)
        {
            // A nested UIDocument attaches its root under its parent's: that subtree belongs to the nested document.
            foreach (var child in Content(element))
                if (!documentRoots.Contains(child)) yield return child;
        }

        /// <summary>
        /// The children the listing, the paths and their resolution all walk: the logical ones (what goes into the
        /// element's contentContainer). Collection views (ListView, TreeView, MultiColumnListView) have no content
        /// container, so Children() is empty for them; their rows are reached through the physical hierarchy.
        /// </summary>
        internal static IEnumerable<VisualElement> Content(VisualElement element) =>
            element.contentContainer == null ? element.hierarchy.Children() : element.Children();

        /// <summary>Everything below <paramref name="root"/> that the listing can reach (the parts of composite controls are not).</summary>
        static IEnumerable<VisualElement> Descendants(VisualElement root, HashSet<VisualElement> documentRoots)
        {
            var stack = new Stack<VisualElement>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var element = stack.Pop();
                if (element != root) yield return element;
                if (IsLeaf(element)) continue;
                foreach (var child in LogicalChildren(element, documentRoots).Reverse()) stack.Push(child);
            }
        }

        Dictionary<string, int> CountNames(VisualElement root)
        {
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var element in Descendants(root, _documentRoots))
            {
                if (string.IsNullOrEmpty(element.name)) continue;
                names.TryGetValue(element.name, out var count);
                names[element.name] = count + 1;
            }
            return names;
        }

        void Walk(VisualElement element, Document document, UiElement parent, string parentPath, VisualElement logicalParent, float opacity)
        {
            var style = element.resolvedStyle;
            if (style.display == DisplayStyle.None) return;
            opacity *= style.opacity;
            // A name that is unique in the document starts the path afresh: what is above it cannot change the id.
            var unique = !string.IsNullOrEmpty(element.name) && document.Names.TryGetValue(element.name, out var count) && count == 1;
            var path = unique ? "#" + element.name : parentPath + (parentPath.Length > 0 ? "/" : "") + Segment(element, logicalParent);
            var bound = element.worldBound;
            if (!float.IsNaN(bound.width) && !float.IsNaN(bound.x))
            {
                var rect = document.Map.ToScreen(bound);
                var text = (element as TextElement)?.text;
                var interactable = IsControl(element) && element.pickingMode == PickingMode.Position;
                var shown = style.visibility == Visibility.Visible && opacity > 0;
                var hasContent = interactable || !string.IsNullOrEmpty(text) || element is Image || HasBackground(style);
                if (shown && hasContent && !rect.IsEmpty)
                {
                    var listed = new UiElement
                    {
                        Id = document.Prefix + path,
                        Label = path,
                        Name = string.IsNullOrEmpty(element.name) ? TypeName(element) : element.name,
                        Kind = TypeName(element),
                        Rect = rect,
                        Text = text,
                        IsText = element is TextElement && !interactable,
                        Interactable = interactable,
                        Enabled = element.enabledInHierarchy,
                        Parent = parent,
                        Group = document.Group,
                        Source = element,
                    };
                    Clip(listed, element, document);
                    listed.HitArea = interactable ? rect : default;
                    Describe(listed, element);
                    if (_measureText && element is TextElement textElement) listed.TextProblem = TextProblem(textElement, document.Map);
                    document.Group.Elements.Add(listed);
                    _elements[element] = listed;
                    parent = listed;
                }
            }
            if (IsLeaf(element)) return;
            foreach (var child in LogicalChildren(element)) Walk(child, document, parent, path, element, opacity);
        }

        /// <summary>Cuts the rect by every ancestor that hides its overflow (a ScrollView's viewport among them) and by the screen.</summary>
        void Clip(UiElement listed, VisualElement element, Document document)
        {
            var visible = listed.Rect;
            for (var ancestor = element.hierarchy.parent; ancestor != null; ancestor = ancestor.hierarchy.parent)
            {
                if (ancestor is ScrollView) listed.Scrollable = true;
                if (!Clips(ancestor)) continue;
                var clip = document.Map.ToScreen(ancestor.worldBound);
                listed.Clip = listed.Clip.HasValue ? listed.Clip.Value.Intersect(clip) : clip;
                var cut = visible.Intersect(clip);
                if (cut.Area < visible.Area - 0.5f && listed.ClippedBy == null) listed.ClippedBy = DescribeElement(ancestor);
                visible = cut;
            }
            listed.Visible = visible.Intersect(_screenBounds);
        }

        // The resolved overflow is not public (resolvedStyle has no overflow); VisualElement.ShouldClip is what the
        // renderer itself asks. Without it, fall back to what can be seen from outside.
        static readonly MethodInfo ShouldClip = typeof(VisualElement).GetMethod("ShouldClip",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);

        /// <summary>Whether the element hides what overflows it (overflow: hidden, as a ScrollView's viewport does).</summary>
        internal static bool Clips(VisualElement element)
        {
            if (ShouldClip != null && ShouldClip.ReturnType == typeof(bool))
            {
                try { return (bool)ShouldClip.Invoke(element, null); }
                catch (Exception) { /* fall through */ }
            }
            if (element.hierarchy.parent is ScrollView scrollView && scrollView.contentViewport == element) return true;
            return element.style.overflow.keyword == StyleKeyword.Undefined && element.style.overflow.value == Overflow.Hidden;
        }

        // ------------------------------------------------------------------ describing

        /// <summary>
        /// UI Toolkit keeps no public list of an element's callbacks, so "interactable" is what the controls have in
        /// common: a Button, or anything focusable (fields, toggles, sliders, scroll views).
        /// </summary>
        static bool IsControl(VisualElement element) => element is Button || element.focusable;

        /// <summary>Composite controls whose children are their own parts, not content.</summary>
        static bool IsLeaf(VisualElement element)
        {
            if (element is Scroller) return true;
            for (var type = element.GetType(); type != null && type != typeof(VisualElement); type = type.BaseType)
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(BaseField<>)) return true;
            return false;
        }

        static bool HasBackground(IResolvedStyle style) =>
            style.backgroundColor.a > 0 || style.backgroundImage.texture != null || style.backgroundImage.sprite != null
            || style.backgroundImage.renderTexture != null || style.backgroundImage.vectorImage != null;

        static string TypeName(VisualElement element)
        {
            var name = element.GetType().Name;
            var tick = name.IndexOf('`');
            return tick < 0 ? name : name.Substring(0, tick);
        }

        static string Segment(VisualElement element, VisualElement logicalParent)
        {
            var named = !string.IsNullOrEmpty(element.name);
            var key = named ? "#" + element.name : TypeName(element);
            var index = 0;
            var same = 0;
            foreach (var sibling in Content(logicalParent))
            {
                var siblingKey = !string.IsNullOrEmpty(sibling.name) ? "#" + sibling.name : TypeName(sibling);
                if (siblingKey != key) continue;
                if (sibling == element) index = same;
                same++;
            }
            return same > 1 ? $"{key}[{index}]" : key;
        }

        static void Describe(UiElement listed, VisualElement element)
        {
            if (element is ScrollView scrollView)
            {
                var offset = scrollView.scrollOffset;
                listed.Value = $"scroll={UiRect.Px(offset.x)},{UiRect.Px(offset.y)}";
                return;
            }
            if (!IsLeaf(element)) return;
            var type = element.GetType();
            if (type.GetProperty("label")?.GetValue(element) is string label && label.Length > 0) listed.Text = label;
            object value;
            try { value = type.GetProperty("value")?.GetValue(element); }
            catch (Exception) { return; }
            switch (value)
            {
                case null: break;
                case bool flag:
                    listed.Value = flag ? "on" : "off";
                    break;
                case string text:
                    listed.Value = "value=" + UiTool.Quote(text);
                    break;
                case IFormattable number:
                    listed.Value = "value=" + number.ToString(value is float || value is double ? "0.###" : null, CultureInfo.InvariantCulture);
                    break;
                default:
                    listed.Value = "value=" + UiTool.Quote(value.ToString());
                    break;
            }
        }

        /// <summary>Whether the text fits the element's content box, measured the way layout measures it.</summary>
        static string TextProblem(TextElement element, PanelMap map)
        {
            if (string.IsNullOrEmpty(element.text)) return null;
            var content = element.contentRect.size;
            if (float.IsNaN(content.x) || content.x <= 0 || content.y <= 0) return null;
            var scale = map.PixelsPerPoint;
            var has = $"{UiRect.Px(content.x * scale)}x{UiRect.Px(content.y * scale)}";
            // By name: the pre-wrap values exist only in newer Unity versions.
            var whiteSpace = element.resolvedStyle.whiteSpace.ToString();
            var wraps = whiteSpace == "Normal" || whiteSpace == "PreWrap";
            Vector2 needs;
            try
            {
                needs = wraps
                    ? element.MeasureTextSize(element.text, content.x, VisualElement.MeasureMode.Exactly, 0, VisualElement.MeasureMode.Undefined)
                    : element.MeasureTextSize(element.text, 0, VisualElement.MeasureMode.Undefined, 0, VisualElement.MeasureMode.Undefined);
            }
            catch (Exception) { return null; }
            const float tolerance = 1f;
            var fits = needs.x <= content.x + tolerance && needs.y <= content.y + tolerance;
            if (fits && !element.isElided) return null;
            var effect = element.isElided ? "truncated with an ellipsis"
                : Clips(element) ? "cut off"
                : "spills outside its box";
            return $"needs {UiRect.Px(needs.x * scale)}x{UiRect.Px(needs.y * scale)}, has {has} ({effect})";
        }

        string DescribeElement(VisualElement element)
        {
            if (_elements.TryGetValue(element, out var listed)) return listed.Id;
            return string.IsNullOrEmpty(element.name) ? TypeName(element) : $"#{element.name} ({TypeName(element)})";
        }

        // ------------------------------------------------------------------ pointers

        void CheckPointers()
        {
            foreach (var pair in _elements)
            {
                var listed = pair.Value;
                if (!listed.Interactable || !listed.Enabled) continue;
                if (listed.Visible.IsEmpty)
                {
                    listed.Pointer = PointerState.NotVisible;
                    listed.PointerNote = listed.ClippedBy != null && !listed.Rect.Intersect(_screenBounds).IsEmpty
                        ? $"fully clipped by {listed.ClippedBy}"
                        : "off-screen";
                    continue;
                }
                var document = _documents.First(d => d.Group == listed.Group);
                Judge(listed, pair.Key, document);
            }
        }

        void Judge(UiElement listed, VisualElement element, Document document)
        {
            // Panels with a higher sorting order are picked first.
            foreach (var other in _documents)
            {
                if (other.Panel == document.Panel || other.Order <= document.Order) continue;
                var above = other.Panel.Pick(other.Map.ToPanel(listed.TapPoint));
                if (above == null) continue;
                SetTaker(listed, above, PointerState.Blocked, "blocked by ");
                return;
            }

            var picked = document.Panel.Pick(document.Map.ToPanel(listed.TapPoint));
            if (picked == null)
            {
                listed.Pointer = PointerState.NotHit;
                listed.PointerNote = "nothing is picked there (pickingMode Ignore?)";
            }
            else if (picked == element || IsInside(picked, element))
            {
                listed.Pointer = PointerState.Receives;
            }
            else if (IsInside(element, picked))
            {
                SetTaker(listed, picked, PointerState.NotHit, "not picked: the pointer goes to its ancestor ");
            }
            else
            {
                SetTaker(listed, picked, PointerState.Blocked, "blocked by ");
            }
        }

        void SetTaker(UiElement listed, VisualElement taker, PointerState state, string prefix)
        {
            UiElement takerElement = null;
            for (var e = taker; e != null && takerElement == null; e = e.hierarchy.parent) _elements.TryGetValue(e, out takerElement);
            listed.Pointer = state;
            listed.Blocker = takerElement;
            listed.BlockerSource = taker;
            listed.PointerNote = prefix + (takerElement != null ? takerElement.Id : DescribeElement(taker));
        }

        static bool IsInside(VisualElement element, VisualElement ancestor)
        {
            for (var e = element.hierarchy.parent; e != null; e = e.hierarchy.parent)
                if (e == ancestor) return true;
            return false;
        }

        // ------------------------------------------------------------------ addressing

        public static bool IsElementId(JToken target) =>
            target != null && target.Type == JTokenType.String && ((string)target).Contains(Separator);

        /// <summary>The element an id from get_ui names.</summary>
        /// <exception cref="ToolException">No such document or element; the message lists what is there.</exception>
        public static (UIDocument document, VisualElement element) Resolve(string id, string what = "target")
        {
            var split = id.IndexOf(Separator, StringComparison.Ordinal);
            var documentPart = id.Substring(0, split).Trim();
            var path = id.Substring(split + Separator.Length).Trim().Trim('/');
            if (documentPart.Length == 0) throw new InvalidParamsException($"'{what}': \"{id}\" has no document before \"{Separator}\"");
            var go = Targets.ResolveGameObject(documentPart, what);
            if (!go.TryGetComponent<UIDocument>(out var document)) throw new ToolException($"'{what}': {Targets.Describe(go)} has no UIDocument");
            var root = document.rootVisualElement;
            if (root == null || !document.isActiveAndEnabled) throw new ToolException($"'{what}': the UIDocument on {Targets.Describe(go)} is not active");
            if (path.Length == 0) return (document, root);

            // The path starts at the document root, or at an element whose name is unique in the document.
            var segments = path.Split('/');
            var current = root;
            var first = 0;
            if (segments[0].Length > 1 && segments[0][0] == '#' && segments[0].IndexOf('[') < 0)
            {
                var name = segments[0].Substring(1);
                var documentRoots = new HashSet<VisualElement>();
                foreach (var other in Object.FindObjectsByType<UIDocument>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if (other.rootVisualElement != null) documentRoots.Add(other.rootVisualElement);
                var matches = Descendants(root, documentRoots).Where(e => e.name == name).ToList();
                if (matches.Count == 1)
                {
                    current = matches[0];
                    first = 1;
                }
                else if (segments.Length == 1 && matches.Count > 1)
                {
                    throw new ToolException($"'{what}': {matches.Count} elements are named '{name}' in {Targets.Describe(go)}; use the full path get_ui prints for it");
                }
            }
            for (var i = first; i < segments.Length; i++)
            {
                var next = Child(current, segments[i]);
                if (next == null) throw NotFound(what, id, root, current, segments[i]);
                current = next;
            }
            return (document, current);
        }

        static VisualElement Child(VisualElement parent, string segment)
        {
            var index = 0;
            var bracket = segment.IndexOf('[');
            if (bracket > 0 && segment.EndsWith("]", StringComparison.Ordinal)
                && int.TryParse(segment.Substring(bracket + 1, segment.Length - bracket - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                index = parsed;
                segment = segment.Substring(0, bracket);
            }
            foreach (var child in Content(parent))
            {
                var key = !string.IsNullOrEmpty(child.name) ? "#" + child.name : TypeName(child);
                if (key == segment && index-- == 0) return child;
            }
            return null;
        }

        static ToolException NotFound(string what, string id, VisualElement root, VisualElement reached, string missing)
        {
            var children = Content(reached).Take(20)
                .Select(c => !string.IsNullOrEmpty(c.name) ? "#" + c.name : TypeName(c)).Distinct().ToList();
            var where = reached == root ? "the document root" : "the element reached so far";
            return new ToolException($"'{what}': no element '{missing}' for \"{id}\"; {where} has: " +
                                     (children.Count > 0 ? string.Join(", ", children) : "no children") + ". Take ids from get_ui");
        }

        /// <summary>Where a tap on the element lands right now (top-left pixels): the centre of its visible part.</summary>
        public static Vector2 TapPoint(UIDocument document, VisualElement element, Vector2Int screen, string id)
        {
            var panel = element.panel ?? throw new ToolException($"\"{id}\" is not attached to a panel");
            var bound = element.worldBound;
            if (float.IsNaN(bound.width) || element.resolvedStyle.display == DisplayStyle.None)
                throw new ToolException($"\"{id}\" is not laid out (hidden with display: none, or no frame was drawn yet)");
            var map = PanelMap.For(panel, screen);
            var rect = map.ToScreen(bound);
            var visible = rect.Intersect(UiScreen.Bounds(screen));
            for (var ancestor = element.hierarchy.parent; ancestor != null; ancestor = ancestor.hierarchy.parent)
                if (Clips(ancestor)) visible = visible.Intersect(map.ToScreen(ancestor.worldBound));
            if (visible.IsEmpty)
                throw new ToolException($"\"{id}\" has no visible part on screen (rect {rect}, Game view {screen.x}x{screen.y}): it is off-screen or clipped");
            return visible.Center;
        }
    }
}
#endif
