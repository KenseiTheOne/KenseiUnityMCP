using System;
using System.Collections.Generic;
using System.Linq;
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
    /// Input delivered as UI events, for projects without the Input System (or when asked for): the pointer is raycast
    /// through the EventSystem and the handlers under it are called with ExecuteEvents, in the order
    /// StandaloneInputModule calls them for a touch. UI Toolkit panels take part through their PanelEventHandler, like
    /// any other raycast hit; without an EventSystem they get pointer events sent to the panel.
    ///
    /// Nothing but UI hears this: the legacy Input class (Input.GetMouseButton, GetKey, touches), the Input System's
    /// devices and physics callbacks such as OnMouseDown have no way in.
    /// </summary>
    internal sealed class UiEventsBackend : IInputBackend
    {
        const string KeyLimit = "on this path a key reaches only UI (submit/cancel on the selected uGUI object, key events on UI Toolkit panels); " +
                                "game code polling Input.GetKey or the Input System sees nothing";

        readonly Dictionary<int, IPointer> _pointers = new Dictionary<int, IPointer>();
        readonly HashSet<string> _held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly List<string> _notes = new List<string>();

        interface IPointer
        {
            void Move(Vector2 screen);
            string Up(Vector2 screen);
        }

        public string Name => "UI events (ExecuteEvents; reaches UI handlers only, not Input.* or Input System polling)";
        public IReadOnlyList<string> Notes => _notes;
        public IReadOnlyCollection<string> HeldKeys => _held;

        void NoteOnce(string note)
        {
            if (!_notes.Contains(note)) _notes.Add(note);
        }

        public string PointerDown(int pointer, Vector2 position)
        {
            var size = UiScreen.Size;
            var screen = UiScreen.Flip(position, size);
#if KENSEI_MCP_UGUI
            var eventSystem = EventSystem.current;
            if (eventSystem != null && eventSystem.isActiveAndEnabled)
            {
                var ugui = new UguiPointer(eventSystem, pointer);
                _pointers[pointer] = ugui;
                return ugui.Down(screen);
            }
#endif
#if KENSEI_MCP_UITK
            var panel = PanelPointer.At(position, size);
            if (panel != null)
            {
                _pointers[pointer] = panel;
                return panel.Down(screen);
            }
            NoteOnce("No active EventSystem: uGUI gets no pointer events (real input would not reach it either).");
#else
            NoteOnce("No active EventSystem: nothing takes pointer events.");
#endif
            return null;
        }

        public void PointerMove(int pointer, Vector2 position)
        {
            if (_pointers.TryGetValue(pointer, out var route)) route.Move(UiScreen.Flip(position, UiScreen.Size));
        }

        public string PointerUp(int pointer, Vector2 position)
        {
            if (!_pointers.TryGetValue(pointer, out var route)) return null;
            _pointers.Remove(pointer);
            return route.Up(UiScreen.Flip(position, UiScreen.Size));
        }

        public void ReleasePointers()
        {
            foreach (var pair in _pointers.ToList())
            {
                try { pair.Value.Up(new Vector2(-1, -1)); }
                catch (Exception e) { Debug.LogException(e); }
            }
            _pointers.Clear();
        }

        public string KeyDown(string key)
        {
            var code = KeyNames.ToKeyCode(key);
            _held.Add(key);
            NoteOnce("Keys: " + KeyLimit + ".");
            var received = new List<string>();
#if KENSEI_MCP_UGUI
            var eventSystem = EventSystem.current;
            var selected = eventSystem != null ? eventSystem.currentSelectedGameObject : null;
            if (selected != null && (code == KeyCode.Return || code == KeyCode.KeypadEnter || code == KeyCode.Space)
                && ExecuteEvents.Execute(selected, new BaseEventData(eventSystem), ExecuteEvents.submitHandler))
                received.Add($"submit → {UiProbe.Name(selected)}");
            if (selected != null && code == KeyCode.Escape && ExecuteEvents.Execute(selected, new BaseEventData(eventSystem), ExecuteEvents.cancelHandler))
                received.Add($"cancel → {UiProbe.Name(selected)}");
#endif
#if KENSEI_MCP_UITK
            var panels = PanelPointer.SendKey(code, true);
            if (panels > 0) received.Add($"KeyDownEvent → {panels} UI Toolkit panel(s)");
#endif
            return received.Count > 0 ? string.Join(", ", received) : "no UI took it";
        }

        public string KeyUp(string key)
        {
            var code = KeyNames.ToKeyCode(key);
            _held.Remove(key);
#if KENSEI_MCP_UITK
            PanelPointer.SendKey(code, false);
#endif
            return null;
        }

#if KENSEI_MCP_UGUI
        /// <summary>One touch, driven through the same handlers and bookkeeping as StandaloneInputModule.ProcessTouchPress and ProcessDrag.</summary>
        sealed class UguiPointer : IPointer
        {
            readonly EventSystem _eventSystem;
            readonly PointerEventData _data;
            readonly List<RaycastResult> _results = new List<RaycastResult>();

            public UguiPointer(EventSystem eventSystem, int id)
            {
                _eventSystem = eventSystem;
                _data = new PointerEventData(eventSystem) { pointerId = id, button = PointerEventData.InputButton.Left };
            }

            GameObject Raycast(Vector2 screen)
            {
                _data.position = screen;
                _results.Clear();
                _eventSystem.RaycastAll(_data, _results);
                var first = _results.FirstOrDefault(r => r.gameObject != null);
                _data.pointerCurrentRaycast = first;
                return first.gameObject;
            }

            public string Down(Vector2 screen)
            {
                _data.delta = Vector2.zero;
                var over = Raycast(screen);
                _data.eligibleForClick = true;
                _data.dragging = false;
                _data.useDragThreshold = true;
                _data.pressPosition = screen;
                _data.pointerPressRaycast = _data.pointerCurrentRaycast;

                // A press elsewhere takes the selection away, as it does for a real pointer (an input field loses focus).
                var selectHandler = ExecuteEvents.GetEventHandler<ISelectHandler>(over);
                if (selectHandler != _eventSystem.currentSelectedGameObject) _eventSystem.SetSelectedGameObject(null, _data);

                Hover(over);
                if (over == null) return null;

                var pressed = ExecuteEvents.ExecuteHierarchy(over, _data, ExecuteEvents.pointerDownHandler);
                var click = ExecuteEvents.GetEventHandler<IPointerClickHandler>(over);
                if (pressed == null) pressed = click;
                _data.clickCount = 1;
                _data.clickTime = Time.unscaledTime;
                _data.pointerPress = pressed;
                _data.rawPointerPress = over;
                _data.pointerClick = click;
                _data.pointerDrag = ExecuteEvents.GetEventHandler<IDragHandler>(over);
                if (_data.pointerDrag != null) ExecuteEvents.Execute(_data.pointerDrag, _data, ExecuteEvents.initializePotentialDrag);

                var taker = pressed != null ? pressed : _data.pointerDrag;
                if (taker == null) return $"{UiProbe.Name(over)} (no pointer handler on it or above it)";
                return taker == over ? UiProbe.Describe(taker) : $"{UiProbe.Describe(taker)} via {UiProbe.Name(over)}";
            }

            public void Move(Vector2 screen)
            {
                _data.delta = screen - _data.position;
                Hover(Raycast(screen));

                if (_data.pointerDrag == null) return;
                if (!_data.dragging)
                {
                    var threshold = _eventSystem.pixelDragThreshold;
                    if (_data.useDragThreshold && (_data.pressPosition - screen).sqrMagnitude < threshold * threshold) return;
                    ExecuteEvents.Execute(_data.pointerDrag, _data, ExecuteEvents.beginDragHandler);
                    _data.dragging = true;
                }
                // Once a drag starts on another object, the pressed one is let go without a click.
                if (_data.pointerPress != _data.pointerDrag)
                {
                    ExecuteEvents.Execute(_data.pointerPress, _data, ExecuteEvents.pointerUpHandler);
                    _data.eligibleForClick = false;
                    _data.pointerPress = null;
                    _data.rawPointerPress = null;
                }
                ExecuteEvents.Execute(_data.pointerDrag, _data, ExecuteEvents.dragHandler);
            }

            public string Up(Vector2 screen)
            {
                // A negative position is the "let go wherever it is" of an aborted run.
                var over = screen.x < 0 ? _data.pointerCurrentRaycast.gameObject : Raycast(screen);
                var outcome = new List<string>();
                ExecuteEvents.Execute(_data.pointerPress, _data, ExecuteEvents.pointerUpHandler);
                var click = ExecuteEvents.GetEventHandler<IPointerClickHandler>(over);
                if (_data.pointerClick != null && _data.pointerClick == click && _data.eligibleForClick)
                {
                    ExecuteEvents.Execute(_data.pointerClick, _data, ExecuteEvents.pointerClickHandler);
                    outcome.Add($"click → {UiProbe.Name(_data.pointerClick)}");
                }
                else if (_data.pointerClick != null && !_data.dragging)
                {
                    outcome.Add(over == null ? "no click: released over nothing" : $"no click: released over {UiProbe.Name(over)}");
                }
                if (_data.pointerDrag != null && _data.dragging)
                {
                    ExecuteEvents.ExecuteHierarchy(over, _data, ExecuteEvents.dropHandler);
                    outcome.Add($"dragged {UiProbe.Name(_data.pointerDrag)}");
                }
                else if (_data.pointerDrag != null && _data.pointerClick == null)
                {
                    outcome.Add("no drag: the pointer moved less than the EventSystem's drag threshold");
                }
                _data.eligibleForClick = false;
                _data.pointerPress = null;
                _data.rawPointerPress = null;
                _data.pointerClick = null;
                if (_data.pointerDrag != null && _data.dragging) ExecuteEvents.Execute(_data.pointerDrag, _data, ExecuteEvents.endDragHandler);
                _data.dragging = false;
                _data.pointerDrag = null;
                Hover(null);
                return outcome.Count > 0 ? string.Join(", ", outcome) : null;
            }

            /// <summary>Pointer enter/exit for what the pointer is over now: the object and its ancestors.</summary>
            void Hover(GameObject over)
            {
                var chain = new List<GameObject>();
                for (var t = over != null ? over.transform : null; t != null; t = t.parent) chain.Add(t.gameObject);
                for (var i = _data.hovered.Count - 1; i >= 0; i--)
                {
                    var hovered = _data.hovered[i];
                    if (hovered != null && chain.Contains(hovered)) continue;
                    if (hovered != null) ExecuteEvents.Execute(hovered, _data, ExecuteEvents.pointerExitHandler);
                    _data.hovered.RemoveAt(i);
                }
                foreach (var entered in chain)
                {
                    if (_data.hovered.Contains(entered)) continue;
                    ExecuteEvents.Execute(entered, _data, ExecuteEvents.pointerEnterHandler);
                    _data.hovered.Add(entered);
                }
                _data.pointerEnter = over;
            }
        }
#endif

#if KENSEI_MCP_UITK
        /// <summary>A pointer on a UI Toolkit panel when no EventSystem routes input to it: pointer events sent to the panel itself.</summary>
        sealed class PanelPointer : IPointer
        {
            readonly IPanel _panel;
            readonly PanelMap _map;
            readonly Vector2Int _size;
            readonly string _hit;
            Vector2 _last;       // panel position of the previous event, for its delta
            Vector2 _lastScreen;

            PanelPointer(IPanel panel, PanelMap map, Vector2Int size, string hit)
            {
                _panel = panel;
                _map = map;
                _size = size;
                _hit = hit;
            }

            /// <summary>The topmost screen panel that picks an element at <paramref name="position"/> (top-left pixels), or null.</summary>
            public static PanelPointer At(Vector2 position, Vector2Int size)
            {
                var found = UiProbe.PanelAt(position, size);
                return found.HasValue ? new PanelPointer(found.Value.panel, found.Value.map, size, found.Value.name) : null;
            }

            public string Down(Vector2 screen)
            {
                Send<PointerDownEvent>(EventType.MouseDown, screen);
                return _hit;
            }

            public void Move(Vector2 screen) => Send<PointerMoveEvent>(EventType.MouseDrag, screen);

            public string Up(Vector2 screen)
            {
                Send<PointerUpEvent>(EventType.MouseUp, screen.x < 0 ? _lastScreen : screen);
                return null;
            }

            void Send<T>(EventType type, Vector2 screen) where T : PointerEventBase<T>, new()
            {
                var position = _map.ToPanel(UiScreen.Flip(screen, _size));
                var source = new Event { type = type, mousePosition = position, delta = position - _last, button = 0, clickCount = 1 };
                _last = position;
                _lastScreen = screen;
                using (var pointerEvent = PointerEventBase<T>.GetPooled(source)) _panel.visualTree.SendEvent(pointerEvent);
            }

            /// <summary>Sends a key event to every screen panel; the panel routes it to its focused element. Returns how many panels got it.</summary>
            public static int SendKey(KeyCode code, bool down)
            {
                var count = 0;
                foreach (var (panel, _) in UiProbe.ScreenPanels())
                {
                    if (down)
                    {
                        using (var keyEvent = KeyDownEvent.GetPooled('\0', code, EventModifiers.None)) panel.visualTree.SendEvent(keyEvent);
                    }
                    else
                    {
                        using (var keyEvent = KeyUpEvent.GetPooled('\0', code, EventModifiers.None)) panel.visualTree.SendEvent(keyEvent);
                    }
                    count++;
                }
                return count;
            }
        }
#endif
    }

    /// <summary>Names objects in input results, and says what a pointer at a position would land on.</summary>
    internal static class UiProbe
    {
        public static string Name(GameObject go) => go == null ? "nothing" : $"{Targets.ShownName(go.transform)} #{go.GetInstanceID()}";

#if KENSEI_MCP_UITK
        /// <summary>Every screen-space runtime panel with its sorting order (world-space panels have no screen position to send to).</summary>
        public static IEnumerable<(IPanel panel, float order)> ScreenPanels()
        {
            var seen = new HashSet<IPanel>();
            foreach (var document in UnityEngine.Object.FindObjectsByType<UIDocument>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                var panel = document.isActiveAndEnabled && document.rootVisualElement != null ? document.rootVisualElement.panel : null;
                if (panel == null || !seen.Add(panel)) continue;
                var settings = document.panelSettings;
                if (settings != null && settings.renderMode == PanelRenderMode.WorldSpace) continue;
                yield return (panel, settings != null ? settings.sortingOrder : 0);
            }
        }

        /// <summary>The topmost screen panel that picks an element at <paramref name="position"/> (top-left pixels), and that element's name.</summary>
        public static (IPanel panel, PanelMap map, string name)? PanelAt(Vector2 position, Vector2Int size)
        {
            foreach (var (panel, _) in ScreenPanels().OrderByDescending(p => p.order))
            {
                var map = PanelMap.For(panel, size);
                var picked = panel.Pick(map.ToPanel(position));
                if (picked == null) continue;
                var name = string.IsNullOrEmpty(picked.name) ? picked.GetType().Name : $"#{picked.name} ({picked.GetType().Name})";
                return (panel, map, name + " (UI Toolkit)");
            }
            return null;
        }
#endif

#if KENSEI_MCP_UGUI
        /// <summary>The object with the component that makes it a control: "Play #12 (Button)".</summary>
        public static string Describe(GameObject go)
        {
            foreach (var behaviour in go.GetComponents<MonoBehaviour>())
                if (behaviour != null && behaviour.enabled && behaviour is IEventSystemHandler && !(behaviour is UnityEngine.UI.Graphic))
                    return $"{Name(go)} ({behaviour.GetType().Name})";
            return Name(go);
        }

        /// <summary>
        /// What the EventSystem's raycast finds at a screen position (origin bottom-left) and which object takes a press
        /// there; null when nothing is hit or there is no EventSystem. For paths that inject input without seeing where it lands.
        /// </summary>
        public static string Under(Vector2 screen)
        {
            var eventSystem = EventSystem.current;
            if (eventSystem == null || !eventSystem.isActiveAndEnabled) return null;
            var results = new List<RaycastResult>();
            eventSystem.RaycastAll(new PointerEventData(eventSystem) { position = screen }, results);
            var over = results.FirstOrDefault(r => r.gameObject != null).gameObject;
            if (over == null) return null;
            var taker = ExecuteEvents.GetEventHandler<IPointerDownHandler>(over);
            if (taker == null) taker = ExecuteEvents.GetEventHandler<IPointerClickHandler>(over);
            if (taker == null) taker = ExecuteEvents.GetEventHandler<IDragHandler>(over);
            if (taker == null) return $"{Name(over)} (no pointer handler on it or above it)";
            return taker == over ? Describe(taker) : $"{Describe(taker)} via {Name(over)}";
        }
#endif
    }

    /// <summary>
    /// Key names as the tool takes them: the Input System's Key names or UnityEngine.KeyCode names, case-insensitive,
    /// plus the everyday spellings ("enter", "esc", "up", "ctrl", "1").
    /// </summary>
    internal static class KeyNames
    {
        // Canonical lower-case name → (Input System Key name, KeyCode name).
        static readonly Dictionary<string, (string key, string code)> Aliases = new Dictionary<string, (string, string)>
        {
            ["enter"] = ("Enter", "Return"), ["return"] = ("Enter", "Return"),
            ["esc"] = ("Escape", "Escape"), ["escape"] = ("Escape", "Escape"),
            ["up"] = ("UpArrow", "UpArrow"), ["down"] = ("DownArrow", "DownArrow"),
            ["left"] = ("LeftArrow", "LeftArrow"), ["right"] = ("RightArrow", "RightArrow"),
            ["ctrl"] = ("LeftCtrl", "LeftControl"), ["control"] = ("LeftCtrl", "LeftControl"),
            ["leftctrl"] = ("LeftCtrl", "LeftControl"), ["leftcontrol"] = ("LeftCtrl", "LeftControl"),
            ["rightctrl"] = ("RightCtrl", "RightControl"), ["rightcontrol"] = ("RightCtrl", "RightControl"),
            ["shift"] = ("LeftShift", "LeftShift"), ["alt"] = ("LeftAlt", "LeftAlt"),
            ["del"] = ("Delete", "Delete"), ["ins"] = ("Insert", "Insert"),
            ["backquote"] = ("Backquote", "BackQuote"), ["quote"] = ("Quote", "Quote"),
            ["minus"] = ("Minus", "Minus"), ["equals"] = ("Equals", "Equals"),
            ["capslock"] = ("CapsLock", "CapsLock"), ["numpadenter"] = ("NumpadEnter", "KeypadEnter"), ["keypadenter"] = ("NumpadEnter", "KeypadEnter"),
        };

        static string Canonical(string name) => (name ?? "").Trim().Replace(" ", "").Replace("_", "").Replace("-", "").ToLowerInvariant();

        /// <summary>The spelling to try against an enum: an alias, a digit ("1" → Digit1 / Alpha1), or the name as given.</summary>
        static string Spelling(string name, bool inputSystem)
        {
            var canonical = Canonical(name);
            if (canonical.Length == 0) throw new InvalidParamsException("'key' must not be empty");
            if (Aliases.TryGetValue(canonical, out var alias)) return inputSystem ? alias.key : alias.code;
            var digit = canonical.Length == 1 && char.IsDigit(canonical[0]) ? canonical
                : canonical.Length == 6 && (canonical.StartsWith("digit", StringComparison.Ordinal) || canonical.StartsWith("alpha", StringComparison.Ordinal)) && char.IsDigit(canonical[5]) ? canonical.Substring(5)
                : null;
            if (digit != null) return (inputSystem ? "Digit" : "Alpha") + digit;
            return canonical;
        }

        /// <exception cref="InvalidParamsException">Not a key name.</exception>
        public static KeyCode ToKeyCode(string name)
        {
            var spelling = Spelling(name, false);
            // Enum.TryParse would also take a number ("12" is KeyCode.Clear): only names are keys here.
            if (!char.IsDigit(spelling[0]) && Enum.TryParse(spelling, true, out KeyCode code) && Enum.IsDefined(typeof(KeyCode), code) && code != KeyCode.None)
                return code;
            throw Unknown(name);
        }

        /// <summary>The value of the Input System's Key enum (given as <paramref name="keyType"/>, which this assembly may not reference).</summary>
        public static object ToInputSystemKey(string name, Type keyType)
        {
            var spelling = Spelling(name, true);
            foreach (var member in Enum.GetNames(keyType))
                if (string.Equals(member, spelling, StringComparison.OrdinalIgnoreCase) && member != "None")
                    return Enum.Parse(keyType, member);
            throw Unknown(name);
        }

        static InvalidParamsException Unknown(string name) =>
            new InvalidParamsException($"unknown key '{name}'; use names such as space, enter, escape, tab, a, 1, f5, leftArrow, leftShift");
    }
}
