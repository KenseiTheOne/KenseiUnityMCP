#if KENSEI_MCP_UGUI
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// Reads uGUI: every active root Canvas in the loaded scenes (DontDestroyOnLoad included), walked in hierarchy
    /// order, which is also draw order inside a canvas.
    ///
    /// Screen rects come from the RectTransform's world corners. A Screen Space - Overlay canvas (and a Screen Space -
    /// Camera one without a camera) is laid out so that world units are screen pixels, CanvasScaler included; any other
    /// canvas is projected through its event camera.
    /// </summary>
    internal sealed class UguiReader
    {
        readonly UiSnapshot _snapshot;
        readonly bool _measureText;
        readonly Vector2Int _screen;
        readonly UiRect _screenBounds;
        readonly List<Raycastable> _raycastables = new List<Raycastable>();
        readonly Dictionary<GameObject, UiElement> _elements = new Dictionary<GameObject, UiElement>();
        readonly Dictionary<Canvas, RaycasterInfo> _raycasters = new Dictionary<Canvas, RaycasterInfo>();
        readonly Dictionary<GameObject, UiBlocker> _hiddenGroups = new Dictionary<GameObject, UiBlocker>();
        readonly List<Component> _components = new List<Component>();
        readonly Vector3[] _corners = new Vector3[4];
        readonly List<RaycastResult> _results = new List<RaycastResult>();
        readonly HashSet<GameObject> _hiddenScrollbars = ScrollbarsHiddenInPlay();
        int _filterFailures;

        UguiReader(UiSnapshot snapshot, bool measureText)
        {
            _snapshot = snapshot;
            _measureText = measureText;
            _screen = snapshot.Screen;
            _screenBounds = UiScreen.Bounds(_screen);
        }

        /// <summary>A raycast-target graphic as the pointer sees it.</summary>
        sealed class Raycastable
        {
            public Graphic Graphic;
            public RaycasterInfo Raycaster;
            public Camera Camera;
            public UiRect Bounds; // padded, unclipped: a quick reject before the exact test
            public int Order;
            public int Index;
        }

        /// <summary>What EventSystem's raycast sorting reads from a GraphicRaycaster, looked up once per canvas.</summary>
        sealed class RaycasterInfo
        {
            public GraphicRaycaster Module;
            public BaseRaycaster Root;
            public Camera Camera;
            public float CameraDepth;
            public int SortOrderPriority;
            public int RenderOrderPriority;
            public int SortingLayer;
            public int SortingOrder;
        }

        struct Frame
        {
            public Canvas Root;
            public Camera Camera;
            public Canvas Canvas;
            public UiGroup Group;
            public UiElement Parent;
            public UiElement Owner;
            public bool HasClip;
            public UiRect Clip;
            public string ClipBy;

            // The masks between Owner and here: what they leave of a descendant graphic is where it takes pointers for Owner.
            public bool HasOwnerClip;
            public UiRect OwnerClip;

            // Under a nested Canvas whose component is disabled (the usual way to hide a panel): not drawn, takes no input.
            public bool CanvasDisabled;
            public float Alpha;
            public GameObject HiddenBy;
            public bool GroupInteractable;
            public bool GroupBlocks;
            public Transform ScrollContent;
            public bool Scrollable;
        }

        // ------------------------------------------------------------------ reading

        /// <param name="measureText">Also measure whether texts fit their rects (for the audit).</param>
        /// <param name="checkPointers">Also raycast each interactable element's tap point.</param>
        /// <param name="inGameLoop">Called from inside a game frame, where the EventSystem's raycast can be trusted.</param>
        public static void Read(UiSnapshot snapshot, bool measureText, bool checkPointers, bool inGameLoop = false)
        {
            var reader = new UguiReader(snapshot, measureText);
            var canvases = Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.InstanceID);
            Array.Sort(canvases, CompareByHierarchy);
            var interactable = false;
            foreach (var canvas in canvases)
            {
                if (!canvas.isActiveAndEnabled || !canvas.isRootCanvas || (canvas.hideFlags & HideFlags.HideInHierarchy) != 0) continue;
                var group = reader.ReadCanvas(canvas);
                snapshot.Groups.Add(group);
                foreach (var element in group.Elements) interactable |= element.Interactable;
            }
            if (interactable && Application.isPlaying && EventSystem.current == null)
                snapshot.Notes.Add("No active EventSystem: uGUI gets no pointer input.");
            if (checkPointers) reader.CheckPointers(inGameLoop);
        }

        /// <summary>
        /// Whether every screen-space canvas is laid out for the size the engine now renders at. After the Game view
        /// changes size (or one is opened) the canvas's pixel rect is new at once, but its RectTransform — and with it
        /// every position below — follows only when the canvases are next updated.
        /// </summary>
        public static bool LayoutIsCurrent()
        {
            foreach (var canvas in Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                if (canvas.isActiveAndEnabled && canvas.isRootCanvas && !IsLaidOut(canvas)) return false;
            return true;
        }

        /// <summary>
        /// Brings canvases that lag behind the Game view's size up to date, now. Waiting does not do it: a CanvasScaler
        /// recomputes its scale only when canvases are about to be drawn, and an Editor window that is unfocused or
        /// covered may not draw for minutes. Canvas.ForceUpdateCanvases raises the same events a draw does (the scaler
        /// listens to them, and setting the scale re-lays the canvas out). Returns whether everything is current.
        /// </summary>
        public static bool MakeLayoutCurrent()
        {
            if (LayoutIsCurrent()) return true;
            Canvas.ForceUpdateCanvases();
            return LayoutIsCurrent();
        }

        static bool IsLaidOut(Canvas canvas)
        {
            if (canvas.renderMode == RenderMode.WorldSpace) return true;
            // The scale first: Unity resizes the canvas rect for a new Game view size at once but with the old scale
            // factor, so rect × scale agrees with the pixel rect while every position inside is still the old one.
            if (canvas.targetDisplay == 0 && canvas.TryGetComponent<CanvasScaler>(out var scaler) && scaler.isActiveAndEnabled)
            {
                var expected = ExpectedScale(scaler, canvas.renderingDisplaySize);
                if (expected.HasValue && Mathf.Abs(expected.Value - canvas.scaleFactor) > 0.001f * Mathf.Max(1f, expected.Value)) return false;
            }
            if (canvas.renderMode == RenderMode.ScreenSpaceCamera && canvas.worldCamera != null) return true;
            var laidOut = ((RectTransform)canvas.transform).rect.size * canvas.scaleFactor;
            var now = canvas.pixelRect.size;
            return Mathf.Abs(laidOut.x - now.x) <= 1f && Mathf.Abs(laidOut.y - now.y) <= 1f;
        }

        /// <summary>
        /// The scale factor a stock CanvasScaler gives its canvas for a screen size (CanvasScaler.HandleScaleWithScreenSize
        /// and HandleConstantPixelSize); null where it cannot be told from here: Constant Physical Size depends on the
        /// screen's DPI, and a subclass may do anything.
        /// </summary>
        internal static float? ExpectedScale(CanvasScaler scaler, Vector2 screen)
        {
            if (scaler.GetType() != typeof(CanvasScaler)) return null;
            switch (scaler.uiScaleMode)
            {
                case CanvasScaler.ScaleMode.ConstantPixelSize:
                    return scaler.scaleFactor;
                case CanvasScaler.ScaleMode.ScaleWithScreenSize:
                    var reference = scaler.referenceResolution;
                    if (reference.x <= 0 || reference.y <= 0 || screen.x <= 0 || screen.y <= 0) return null;
                    var width = screen.x / reference.x;
                    var height = screen.y / reference.y;
                    switch (scaler.screenMatchMode)
                    {
                        case CanvasScaler.ScreenMatchMode.Expand: return Mathf.Min(width, height);
                        case CanvasScaler.ScreenMatchMode.Shrink: return Mathf.Max(width, height);
                        default:
                            // The scaler blends in log space, so that matching half way is the geometric mean.
                            return Mathf.Pow(2f, Mathf.Lerp(Mathf.Log(width, 2f), Mathf.Log(height, 2f), scaler.matchWidthOrHeight));
                    }
                default:
                    return null;
            }
        }

        /// <summary>
        /// Outside Play Mode a ScrollRect shows both scrollbars whatever the content is; once the game runs it hides
        /// those it does not need. A bar that will be hidden is not on the screen the player gets, so it is not read
        /// either (it would otherwise lie over the last row of the content and be reported as an overlap).
        /// </summary>
        static HashSet<GameObject> ScrollbarsHiddenInPlay()
        {
            var hidden = new HashSet<GameObject>();
            if (Application.isPlaying) return hidden;
            var corners = new Vector3[4];
            foreach (var scroll in Object.FindObjectsByType<ScrollRect>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!scroll.isActiveAndEnabled || scroll.content == null) continue;
                var view = scroll.viewport != null ? scroll.viewport : (RectTransform)scroll.transform;
                // The content's size as the view sees it, the way ScrollRect measures its bounds.
                scroll.content.GetWorldCorners(corners);
                var bounds = new Bounds(view.InverseTransformPoint(corners[0]), Vector3.zero);
                for (var i = 1; i < 4; i++) bounds.Encapsulate(view.InverseTransformPoint(corners[i]));
                var viewSize = view.rect.size;
                if (scroll.horizontalScrollbar != null && ScrollbarIsHidden(scroll.horizontal, scroll.horizontalScrollbarVisibility, bounds.size.x, viewSize.x))
                    hidden.Add(scroll.horizontalScrollbar.gameObject);
                if (scroll.verticalScrollbar != null && ScrollbarIsHidden(scroll.vertical, scroll.verticalScrollbarVisibility, bounds.size.y, viewSize.y))
                    hidden.Add(scroll.verticalScrollbar.gameObject);
            }
            return hidden;
        }

        /// <summary>
        /// Whether a running ScrollRect keeps the bar of an axis hidden: the axis is switched off, or the bar hides
        /// itself (any visibility but Permanent) and the content does not exceed the view on that axis.
        /// </summary>
        internal static bool ScrollbarIsHidden(bool axisEnabled, ScrollRect.ScrollbarVisibility visibility, float contentSize, float viewSize) =>
            !axisEnabled || (visibility != ScrollRect.ScrollbarVisibility.Permanent && contentSize <= viewSize + 0.01f);

        static int CompareByHierarchy(Canvas a, Canvas b)
        {
            var sceneOrder = string.CompareOrdinal(a.gameObject.scene.path ?? "", b.gameObject.scene.path ?? "");
            if (sceneOrder != 0) return sceneOrder;
            var rootOrder = a.transform.root.GetSiblingIndex().CompareTo(b.transform.root.GetSiblingIndex());
            return rootOrder != 0 ? rootOrder : string.CompareOrdinal(Targets.PathOf(a.transform), Targets.PathOf(b.transform));
        }

        UiGroup ReadCanvas(Canvas canvas)
        {
            var group = new UiGroup();
            var camera = EventCamera(canvas);
            var notes = new List<string> { ModeLabel(canvas, camera) };
            if (canvas.sortingOrder != 0) notes.Add($"order {canvas.sortingOrder}");
            if (!Mathf.Approximately(canvas.scaleFactor, 1)) notes.Add("scale " + canvas.scaleFactor.ToString("0.###", CultureInfo.InvariantCulture));
            if (canvas.targetDisplay != 0) notes.Add($"display {canvas.targetDisplay + 1}");
            if (RaycasterOf(canvas) == null) notes.Add("no GraphicRaycaster: takes no pointer input");
            if (!IsLaidOut(canvas))
            {
                group.Stale = true;
                notes.Add($"STALE: still laid out for another Game view size (scale {canvas.scaleFactor.ToString("0.###", CultureInfo.InvariantCulture)}); " +
                          "its rects are not the current ones and are left out of the audit. A screenshot or Play Mode redraws it");
            }
            group.Header = $"Canvas {Targets.ShownPath(canvas.gameObject)} #{canvas.gameObject.GetInstanceID()} ({string.Join(", ", notes)})";

            if (canvas.renderMode == RenderMode.WorldSpace && camera == null)
            {
                group.Header += " — no event camera and no MainCamera: rects unknown";
                return group;
            }
            var frame = new Frame
            {
                Root = canvas, Camera = camera, Canvas = canvas, Group = group, Alpha = 1, GroupInteractable = true, GroupBlocks = true,
            };
            Walk(canvas.transform, frame);
            return group;
        }

        static string ModeLabel(Canvas canvas, Camera camera)
        {
            switch (canvas.renderMode)
            {
                case RenderMode.ScreenSpaceOverlay: return "overlay";
                case RenderMode.ScreenSpaceCamera:
                    return camera != null ? $"camera {camera.name}" : "camera, none set: drawn as overlay";
                default: return camera != null ? $"world, seen by {camera.name}" : "world";
            }
        }

        /// <summary>The camera a pointer is projected through, as GraphicRaycaster.eventCamera defines it.</summary>
        internal static Camera EventCamera(Canvas canvas)
        {
            var root = canvas.rootCanvas;
            if (root.renderMode == RenderMode.ScreenSpaceOverlay) return null;
            if (root.renderMode == RenderMode.ScreenSpaceCamera && root.worldCamera == null) return null;
            return root.worldCamera != null ? root.worldCamera : Camera.main;
        }

        void Walk(Transform t, Frame frame)
        {
            var go = t.gameObject;
            if (!go.activeInHierarchy || _hiddenScrollbars.Contains(go)) return;

            go.GetComponents(_components);
            Graphic graphic = null;
            Selectable selectable = null;
            ScrollRect scrollRect = null;
            MonoBehaviour handler = null;
            Component text = null;
            var clips = false;
            var showsMaskGraphic = true;
            foreach (var component in _components)
            {
                switch (component)
                {
                    case CanvasGroup canvasGroup when canvasGroup.enabled:
                        if (canvasGroup.ignoreParentGroups)
                        {
                            frame.Alpha = 1;
                            frame.HiddenBy = null;
                            frame.GroupInteractable = frame.GroupBlocks = true;
                        }
                        frame.Alpha *= canvasGroup.alpha;
                        if (frame.Alpha <= 0 && frame.HiddenBy == null) frame.HiddenBy = go;
                        frame.GroupInteractable &= canvasGroup.interactable;
                        frame.GroupBlocks &= canvasGroup.blocksRaycasts;
                        break;
                    case Canvas nested when nested != frame.Root:
                        // A disabled nested canvas hides everything below it, down to the next enabled canvas.
                        frame.CanvasDisabled = !nested.enabled;
                        if (!nested.enabled) break;
                        frame.Canvas = nested;
                        // Masks do not clip across a canvas with its own sorting.
                        if (nested.overrideSorting) frame.HasClip = frame.HasOwnerClip = false;
                        break;
                    case Graphic g when g.enabled:
                        graphic = g;
                        if (g is Text || TmpText.Is(g)) text = g;
                        break;
                    case Selectable s when s.enabled:
                        selectable = s;
                        break;
                    case ScrollRect s when s.enabled:
                        scrollRect = s;
                        break;
                    case RectMask2D mask when mask.enabled:
                        clips = true;
                        break;
                    case Mask mask when mask.enabled:
                        clips = true;
                        showsMaskGraphic = mask.showMaskGraphic;
                        break;
                }
                if (handler == null && component is MonoBehaviour behaviour && behaviour.enabled && IsPointerHandler(behaviour)) handler = behaviour;
            }
            if (t == frame.ScrollContent) frame.Scrollable = true;

            var rectTransform = t as RectTransform;
            if (rectTransform != null && !frame.CanvasDisabled && Project(rectTransform, Vector4.zero, frame.Camera, out var rect))
            {
                var interactable = handler != null;
                var visibleGraphic = graphic != null && showsMaskGraphic && frame.Alpha * graphic.color.a > 0
                                     && (text == null || !string.IsNullOrEmpty(TextOf(text)));
                UiElement element = null;
                if (!rect.IsEmpty && (visibleGraphic || (interactable && frame.Alpha > 0)))
                {
                    element = new UiElement
                    {
                        Id = "#" + go.GetInstanceID().ToString(CultureInfo.InvariantCulture),
                        Label = Targets.ShownName(t),
                        Name = go.name,
                        Kind = KindOf(selectable, scrollRect, handler, graphic, text),
                        Rect = rect,
                        Visible = Clip(rect, frame).Intersect(_screenBounds),
                        Clip = frame.HasClip ? frame.Clip : (UiRect?)null,
                        Interactable = interactable,
                        Enabled = selectable == null || (selectable.interactable && frame.GroupInteractable),
                        // Only a graphic of its own that shows nothing makes a control invisible: stock sliders, toggles
                        // and scroll views have none on their root and are drawn by their children.
                        Invisible = graphic != null && !visibleGraphic,
                        Parent = frame.Parent,
                        Group = frame.Group,
                        Scrollable = frame.Scrollable,
                        Source = go,
                    };
                    if (frame.HasClip && Clip(rect, frame).Area < rect.Area - 0.5f) element.ClippedBy = frame.ClipBy;
                    if (text != null)
                    {
                        element.IsText = true;
                        element.Text = TextOf(text);
                        if (_measureText) element.TextProblem = TextProblem(text, rectTransform, rect);
                    }
                    Describe(element, selectable, scrollRect, handler);
                    frame.Group.Elements.Add(element);
                    _elements[go] = element;
                    frame.Parent = element;
                    if (interactable)
                    {
                        frame.Owner = element;
                        frame.HasOwnerClip = false;
                    }
                }

                if (graphic != null && graphic.raycastTarget && frame.GroupBlocks) AddRaycastable(graphic, rectTransform, frame, go);
                if (clips)
                {
                    frame.Clip = Clip(rect, frame);
                    frame.HasClip = true;
                    frame.ClipBy = $"{Targets.ShownName(t)} #{go.GetInstanceID()}";
                    frame.OwnerClip = frame.HasOwnerClip ? frame.OwnerClip.Intersect(rect) : rect;
                    frame.HasOwnerClip = true;
                }
            }
            if (scrollRect != null && scrollRect.content != null) frame.ScrollContent = scrollRect.content;

            for (var i = 0; i < t.childCount; i++) Walk(t.GetChild(i), frame);
        }

        static UiRect Clip(UiRect rect, Frame frame) => frame.HasClip ? rect.Intersect(frame.Clip) : rect;

        void AddRaycastable(Graphic graphic, RectTransform rectTransform, Frame frame, GameObject go)
        {
            var raycaster = RaycasterOf(frame.Canvas);
            if (raycaster == null) return;
            if (!Project(rectTransform, graphic.raycastPadding, frame.Camera, out var bounds) || bounds.IsEmpty) return;
            _raycastables.Add(new Raycastable
            {
                Graphic = graphic, Raycaster = raycaster, Camera = frame.Camera, Bounds = bounds, Order = _raycastables.Count, Index = _raycastables.Count,
            });

            // A scroll view's rows count for its hit area only as far as its own viewport shows them.
            if (frame.Owner != null) frame.Owner.HitArea = frame.Owner.HitArea.Union(frame.HasOwnerClip ? bounds.Intersect(frame.OwnerClip) : bounds);
            var reachable = Clip(bounds, frame).Intersect(_screenBounds);
            if (reachable.IsEmpty) return;

            if (frame.HiddenBy != null)
            {
                // One finding per hidden panel, not one per graphic in it.
                if (!_hiddenGroups.TryGetValue(frame.HiddenBy, out var hidden))
                {
                    hidden = new UiBlocker
                    {
                        Ref = $"{Targets.ShownName(frame.HiddenBy.transform)} #{frame.HiddenBy.GetInstanceID()}",
                        Source = frame.HiddenBy,
                        IsHiddenGroup = true,
                    };
                    _hiddenGroups[frame.HiddenBy] = hidden;
                    frame.Group.InvisibleBlockers.Add(hidden);
                }
                hidden.Rect = hidden.Rect.Union(reachable);
                hidden.Count++;
            }
            else if (frame.Alpha * graphic.color.a <= 0 && frame.Owner == null)
            {
                frame.Group.InvisibleBlockers.Add(new UiBlocker
                {
                    Ref = $"{Targets.ShownName(go.transform)} #{go.GetInstanceID()}", Rect = reachable, Source = go, Count = 1,
                });
            }
        }

        RaycasterInfo RaycasterOf(Canvas canvas)
        {
            if (_raycasters.TryGetValue(canvas, out var info)) return info;
            var module = canvas.GetComponent<GraphicRaycaster>();
            if (module != null && module.isActiveAndEnabled)
            {
                var camera = module.eventCamera;
                info = new RaycasterInfo
                {
                    Module = module,
                    Root = module.rootRaycaster,
                    Camera = camera,
                    CameraDepth = camera != null ? camera.depth : 0,
                    SortOrderPriority = module.sortOrderPriority,
                    RenderOrderPriority = module.renderOrderPriority,
                    SortingLayer = canvas.sortingLayerID,
                    SortingOrder = canvas.sortingOrder,
                };
            }
            _raycasters[canvas] = info;
            return info;
        }

        /// <summary>
        /// The rect on screen (top-left origin), shrunk by <paramref name="padding"/> (left, bottom, right, top, as
        /// Graphic.raycastPadding); false when a corner is behind the camera.
        /// </summary>
        bool Project(RectTransform rectTransform, Vector4 padding, Camera camera, out UiRect rect) =>
            Project(rectTransform, padding, camera, _screen, _corners, out rect);

        internal static bool Project(RectTransform rectTransform, Vector4 padding, Camera camera, Vector2Int screen, Vector3[] corners, out UiRect rect)
        {
            var local = rectTransform.rect;
            var xMin = local.xMin + padding.x;
            var yMin = local.yMin + padding.y;
            var xMax = local.xMax - padding.z;
            var yMax = local.yMax - padding.w;
            corners[0] = new Vector3(xMin, yMin);
            corners[1] = new Vector3(xMin, yMax);
            corners[2] = new Vector3(xMax, yMax);
            corners[3] = new Vector3(xMax, yMin);
            for (var i = 0; i < 4; i++)
            {
                var world = rectTransform.TransformPoint(corners[i]);
                if (camera == null)
                {
                    corners[i] = world;
                    continue;
                }
                corners[i] = camera.WorldToScreenPoint(world);
                if (corners[i].z <= 0)
                {
                    rect = default;
                    return false;
                }
            }
            rect = UiScreen.FromScreenPoints(corners, 4, screen);
            return true;
        }

        // ------------------------------------------------------------------ describing

        static bool IsPointerHandler(MonoBehaviour behaviour) =>
            behaviour is IPointerClickHandler || behaviour is IPointerDownHandler || behaviour is IPointerUpHandler
            || behaviour is IDragHandler || behaviour is IBeginDragHandler || behaviour is IScrollHandler;

        static string KindOf(Selectable selectable, ScrollRect scrollRect, MonoBehaviour handler, Graphic graphic, Component text)
        {
            if (selectable != null) return ControlName(selectable.GetType());
            if (scrollRect != null) return "ScrollRect";
            if (handler != null && !(handler is Graphic)) return ControlName(handler.GetType());
            if (text != null) return "Text";
            return graphic != null ? graphic.GetType().Name : "Element";
        }

        // TMP_InputField and TMP_Dropdown are the same controls to a reader.
        static string ControlName(Type type) => type.Name.StartsWith("TMP_", StringComparison.Ordinal) ? type.Name.Substring(4) : type.Name;

        static void Describe(UiElement element, Selectable selectable, ScrollRect scrollRect, MonoBehaviour handler)
        {
            switch (selectable)
            {
                case Toggle toggle:
                    element.Value = toggle.isOn ? "on" : "off";
                    break;
                case Slider slider:
                    element.Value = "value=" + Number(slider.value);
                    break;
                case Scrollbar scrollbar:
                    element.Value = "value=" + Number(scrollbar.value);
                    break;
                case InputField input:
                    element.Text = input.text;
                    break;
                case Dropdown dropdown when dropdown.value >= 0 && dropdown.value < dropdown.options.Count:
                    element.Text = dropdown.options[dropdown.value].text;
                    break;
                default:
                    if (selectable != null && selectable.GetType().Name == "TMP_InputField") element.Text = TmpText.StringProperty(selectable, "text");
                    break;
            }
            if (scrollRect != null)
            {
                var position = scrollRect.normalizedPosition;
                element.Value = $"scroll={Number(position.x)},{Number(position.y)}";
            }
        }

        static string Number(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        static string TextOf(Component text) => text is Text legacy ? legacy.text : TmpText.StringProperty(text, "text");

        /// <summary>What the text needs against what its rect gives, in screen pixels, or null when it fits.</summary>
        static string TextProblem(Component text, RectTransform rectTransform, UiRect rect)
        {
            var size = rectTransform.rect.size;
            if (size.x <= 0 || size.y <= 0) return null;
            var problem = text is Text legacy ? LegacyTextProblem(legacy, size) : TmpText.Problem(text, size);
            if (problem == null) return null;
            // Preferred sizes are in the RectTransform's units; the report is in pixels like every other number.
            var scale = new Vector2(rect.W / size.x, rect.H / size.y);
            var needs = new Vector2(problem.Value.needs.x * scale.x, problem.Value.needs.y * scale.y);
            return $"needs {UiRect.Px(needs.x)}x{UiRect.Px(needs.y)}, has {rect.Size} ({problem.Value.effect})";
        }

        static (Vector2 needs, string effect)? LegacyTextProblem(Text text, Vector2 size)
        {
            if (string.IsNullOrEmpty(text.text) || text.font == null) return null;
            var generator = text.cachedTextGeneratorForLayout;
            var unit = text.pixelsPerUnit;
            var wraps = text.horizontalOverflow == HorizontalWrapMode.Wrap;
            var settings = text.GetGenerationSettings(wraps ? new Vector2(size.x, 0) : Vector2.zero);
            if (text.resizeTextForBestFit)
            {
                // Best Fit shrinks the font down to its minimum: only what does not fit even then is a problem.
                settings.resizeTextForBestFit = false;
                settings.fontSize = text.resizeTextMinSize;
            }
            var width = wraps ? size.x : generator.GetPreferredWidth(text.text, settings) / unit;
            var height = generator.GetPreferredHeight(text.text, settings) / unit;
            const float tolerance = 1f;
            var tooTall = height > size.y + tolerance;
            var tooWide = width > size.x + tolerance;
            if (!tooTall && !tooWide) return null;
            var cut = tooTall && text.verticalOverflow == VerticalWrapMode.Truncate;
            return (new Vector2(width, height), cut ? "lines are cut off" : "spills outside its rect");
        }

        // ------------------------------------------------------------------ pointers

        void CheckPointers(bool inGameLoop)
        {
            // From Editor code, between frames, Screen is the Game view's window and the raycasters would test against that.
            var eventSystem = inGameLoop ? EventSystem.current : null;
            var real = eventSystem != null && eventSystem.isActiveAndEnabled;
            var hits = new List<GameObject>();
            foreach (var element in _elements.Values)
            {
                if (!element.Interactable || !element.Enabled) continue;
                if (element.Visible.IsEmpty)
                {
                    element.Pointer = PointerState.NotVisible;
                    element.PointerNote = element.ClippedBy != null && !element.Rect.Intersect(_screenBounds).IsEmpty
                        ? $"fully clipped by {element.ClippedBy}"
                        : "off-screen";
                    continue;
                }
                var point = UiScreen.Flip(element.TapPoint, _screen);
                hits.Clear();
                if (real) RaycastReal(eventSystem, point, hits);
                else RaycastGeometric(point, hits);
                Judge(element, hits);
            }
        }

        void Judge(UiElement element, List<GameObject> hits)
        {
            var go = (GameObject)element.Source;
            if (hits.Count == 0)
            {
                element.Pointer = PointerState.NotHit;
                element.PointerNote = WhyNotHit(element, go);
                return;
            }
            if (Receives(go, hits[0]))
            {
                element.Pointer = PointerState.Receives;
                return;
            }
            var taker = hits[0];
            _elements.TryGetValue(taker, out var takerElement);
            // The events bubble up from the hit graphic to the first handler: name that one when it is listed.
            for (var t = taker.transform; takerElement == null && t != null; t = t.parent) _elements.TryGetValue(t.gameObject, out takerElement);
            element.Blocker = takerElement;
            element.BlockerSource = taker;
            var name = $"{Targets.ShownName(taker.transform)} #{taker.GetInstanceID()}";
            var reached = false;
            for (var i = 1; i < hits.Count && !reached; i++) reached = Receives(go, hits[i]);
            element.Pointer = reached ? PointerState.Blocked : PointerState.NotHit;
            element.PointerNote = reached ? $"blocked by {name}" : $"not a raycast target here: the pointer goes to {name}";
        }

        /// <summary>Whether a pointer on <paramref name="hit"/> reaches a handler on <paramref name="element"/> (events bubble up to the first handler of each kind).</summary>
        static bool Receives(GameObject element, GameObject hit)
        {
            if (hit == null || !hit.transform.IsChildOf(element.transform)) return false;
            return ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit) == element
                   || ExecuteEvents.GetEventHandler<IPointerDownHandler>(hit) == element
                   || ExecuteEvents.GetEventHandler<IDragHandler>(hit) == element
                   || ExecuteEvents.GetEventHandler<IBeginDragHandler>(hit) == element
                   || ExecuteEvents.GetEventHandler<IPointerUpHandler>(hit) == element
                   || ExecuteEvents.GetEventHandler<IScrollHandler>(hit) == element;
        }

        string WhyNotHit(UiElement element, GameObject go)
        {
            if (!element.HitArea.IsEmpty) return "no raycast reaches it (a raycast filter, or a camera that does not see it)";
            var canvas = go.GetComponentInParent<Canvas>();
            if (canvas != null && RaycasterOf(canvas) == null)
                return $"canvas {Targets.ShownName(canvas.transform)} #{canvas.gameObject.GetInstanceID()} has no GraphicRaycaster";
            return "no raycast target (no graphic with raycastTarget, or a CanvasGroup with blocksRaycasts off)";
        }

        void RaycastReal(EventSystem eventSystem, Vector2 point, List<GameObject> hits)
        {
            var data = new PointerEventData(eventSystem) { position = point };
            _results.Clear();
            eventSystem.RaycastAll(data, _results);
            foreach (var result in _results)
                if (result.gameObject != null) hits.Add(result.gameObject);
        }

        /// <summary>
        /// What EventSystem.RaycastAll would return for the canvases, computed from geometry: usable in Edit Mode, where
        /// there is no running EventSystem and canvases may not have been drawn yet (GraphicRaycaster skips graphics
        /// without a draw depth). Draw order inside a canvas is hierarchy order. Not modelled: 2D/3D blocking objects
        /// and raycasters other than GraphicRaycaster.
        /// </summary>
        void RaycastGeometric(Vector2 point, List<GameObject> hits)
        {
            var topLeft = UiScreen.Flip(point, _screen);
            var found = new List<(Raycastable target, float distance)>();
            foreach (var target in _raycastables)
            {
                if (!target.Bounds.Contains(topLeft)) continue;
                var graphic = target.Graphic;
                if (graphic == null || graphic.canvasRenderer.cull) continue;
                var camera = target.Raycaster.Camera;
                if (!RectTransformUtility.RectangleContainsScreenPoint(graphic.rectTransform, point, camera, graphic.raycastPadding)) continue;
                if (!PassesFilters(graphic, point, camera)) continue;
                float distance = 0;
                if (camera != null && graphic.canvas.rootCanvas.renderMode != RenderMode.ScreenSpaceOverlay)
                {
                    var ray = camera.ScreenPointToRay(point);
                    var forward = graphic.transform.forward;
                    distance = Vector3.Dot(forward, graphic.transform.position - ray.origin) / Vector3.Dot(forward, ray.direction);
                    if (distance < 0) continue;
                }
                found.Add((target, distance));
            }
            found.Sort(CompareHits);
            foreach (var (target, _) in found) hits.Add(target.Graphic.gameObject);
        }

        /// <summary>
        /// Graphic.Raycast asks every ICanvasRaycastFilter above the graphic, project scripts among them. In Edit Mode
        /// their Awake has not run, so one may throw: that must not fail the whole reading. The graphic then counts as
        /// hit, and the reply says so.
        /// </summary>
        bool PassesFilters(Graphic graphic, Vector2 point, Camera camera)
        {
            try
            {
                return graphic.Raycast(point, camera);
            }
            catch (Exception e)
            {
                var note = $"A raycast filter above {Targets.ShownName(graphic.transform)} #{graphic.gameObject.GetInstanceID()} threw " +
                           $"{e.GetType().Name} outside Play Mode; graphics it guards are treated as hit.";
                if (_filterFailures++ == 0) _snapshot.Notes.Add(note);
                return true;
            }
        }

        /// <summary>EventSystem.RaycastComparer, with hierarchy order standing in for the draw depth.</summary>
        static int CompareHits((Raycastable target, float distance) left, (Raycastable target, float distance) right)
        {
            var a = left.target.Raycaster;
            var b = right.target.Raycaster;
            if (a != b)
            {
                if (a.Camera != null && b.Camera != null && a.CameraDepth != b.CameraDepth) return a.CameraDepth < b.CameraDepth ? 1 : -1;
                if (a.SortOrderPriority != b.SortOrderPriority) return b.SortOrderPriority.CompareTo(a.SortOrderPriority);
                if (a.RenderOrderPriority != b.RenderOrderPriority) return b.RenderOrderPriority.CompareTo(a.RenderOrderPriority);
            }
            if (a.SortingLayer != b.SortingLayer)
                return SortingLayer.GetLayerValueFromID(b.SortingLayer).CompareTo(SortingLayer.GetLayerValueFromID(a.SortingLayer));
            if (a.SortingOrder != b.SortingOrder) return b.SortingOrder.CompareTo(a.SortingOrder);
            if (left.target.Order != right.target.Order && a.Root == b.Root) return right.target.Order.CompareTo(left.target.Order);
            if (left.distance != right.distance) return left.distance.CompareTo(right.distance);
            return left.target.Index.CompareTo(right.target.Index);
        }

        // ------------------------------------------------------------------ one element

        /// <summary>
        /// Where a tap on <paramref name="go"/> lands right now (top-left pixels): the centre of the part of its rect
        /// that masks and the screen leave visible.
        /// </summary>
        /// <exception cref="ToolException">Not under an active canvas, or nothing of it is on screen.</exception>
        public static Vector2 TapPoint(GameObject go, Vector2Int screen)
        {
            var rectTransform = go.transform as RectTransform;
            var canvas = go.GetComponentInParent<Canvas>();
            if (rectTransform == null || canvas == null)
                throw new ToolException($"{Targets.Describe(go)} is not a UI element (no RectTransform under a Canvas)");
            if (!go.activeInHierarchy) throw new ToolException($"{Targets.Describe(go)} is inactive");
            if (!canvas.enabled)
                throw new ToolException($"{Targets.Describe(go)} is under canvas {Targets.ShownName(canvas.transform)} #{canvas.gameObject.GetInstanceID()}, " +
                                        "whose Canvas component is disabled: it is not drawn and takes no input");
            var camera = EventCamera(canvas);
            if (canvas.rootCanvas.renderMode == RenderMode.WorldSpace && camera == null)
                throw new ToolException($"{Targets.Describe(go)}: its world-space canvas has no event camera and there is no MainCamera");
            var corners = new Vector3[4];
            if (!Project(rectTransform, Vector4.zero, camera, screen, corners, out var rect))
                throw new ToolException($"{Targets.Describe(go)} is behind the camera");

            var visible = rect.Intersect(UiScreen.Bounds(screen));
            for (var t = go.transform.parent; t != null; t = t.parent)
            {
                var nested = t.GetComponent<Canvas>();
                if (nested != null && nested.enabled && nested.overrideSorting) break;
                var masks = (t.TryGetComponent<RectMask2D>(out var rectMask) && rectMask.enabled) || (t.TryGetComponent<Mask>(out var mask) && mask.enabled);
                if (masks && t is RectTransform maskRect && Project(maskRect, Vector4.zero, camera, screen, corners, out var clip))
                    visible = visible.Intersect(clip);
            }
            if (visible.IsEmpty)
                throw new ToolException($"{Targets.Describe(go)} has no visible part on screen (rect {rect}, Game view {screen.x}x{screen.y}): it is off-screen or clipped by a mask");
            return visible.Center;
        }
    }
}
#endif
