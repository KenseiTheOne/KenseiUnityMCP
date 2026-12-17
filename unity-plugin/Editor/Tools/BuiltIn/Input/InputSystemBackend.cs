#if KENSEI_MCP_INPUT_SYSTEM
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
#if KENSEI_MCP_UGUI
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
#endif
using TouchPhase = UnityEngine.InputSystem.TouchPhase;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// Input through the Input System: state events queued on virtual devices (a Touchscreen or a Mouse, and a
    /// Keyboard), the way the package's own InputTestFixture drives its tests. The events go through the normal update,
    /// so everything that reads the Input System sees them: actions and PlayerInput, direct device polling,
    /// EnhancedTouch, uGUI through InputSystemUIInputModule and UI Toolkit.
    ///
    /// It cannot reach the legacy Input class (Input.GetMouseButton, GetKey, touches) or a uGUI EventSystem that still
    /// runs StandaloneInputModule.
    ///
    /// An unfocused Editor routes pointer and keyboard events to its own windows, not to the game, and resets devices
    /// that cannot run in the background. While the backend lives, two Input System settings are overridden so that
    /// the game gets the input regardless of focus; they are restored when it is disposed, when Play Mode ends, and
    /// after a domain reload (the saved values ride in SessionState).
    /// </summary>
    internal sealed class InputSystemBackend : IInputBackend, IDisposable
    {
        const string DevicePrefix = "KenseiMcp";
        const string SettingsKey = "Kensei.UnityMcp.InputSettingsOverride";

        /// <summary>Whether the project runs the Input System (Player Settings → Active Input Handling: Input System or Both).</summary>
        public static readonly bool Active =
#if ENABLE_INPUT_SYSTEM
            true;
#else
            false;
#endif

        readonly bool _mouse;
        readonly Dictionary<int, Vector2> _pointers = new Dictionary<int, Vector2>();
        readonly Dictionary<string, Key> _held = new Dictionary<string, Key>(StringComparer.OrdinalIgnoreCase);
        readonly List<string> _notes = new List<string>();
        // What was "current" before the virtual devices took over, to hand back in Dispose.
        readonly Pointer _previousPointer;
        readonly Mouse _previousMouse;
        readonly Touchscreen _previousTouchscreen;
        readonly Keyboard _previousKeyboard;
        // Pointers also delivered straight to UI Toolkit panels, see PanelsIgnoreDevices.
        readonly UiEventsBackend _panels = new UiEventsBackend();
        readonly HashSet<int> _direct = new HashSet<int>();
        Touchscreen _touchscreen;
        Mouse _virtualMouse;
        Keyboard _keyboard;
        bool _disposed;

        public InputSystemBackend(bool mouse)
        {
            _mouse = mouse;
            _previousPointer = Pointer.current;
            _previousMouse = Mouse.current;
            _previousTouchscreen = Touchscreen.current;
            _previousKeyboard = Keyboard.current;
            OverrideSettings();
#if KENSEI_MCP_UGUI
            var eventSystem = EventSystem.current;
            var module = eventSystem != null ? eventSystem.GetComponent<BaseInputModule>() : null;
            if (module != null && !(module is InputSystemUIInputModule))
                _notes.Add($"The EventSystem runs {module.GetType().Name}, which does not read Input System devices: uGUI will not react to this input. Use via=uiEvents for the UI.");
#endif
        }

        public string Name => _mouse ? "Input System (virtual Mouse)" : "Input System (virtual Touchscreen)";
        public IReadOnlyList<string> Notes => _notes;
        public IReadOnlyCollection<string> HeldKeys => _held.Keys;
        public bool UsesMouse => _mouse;

        // ------------------------------------------------------------------ pointers

        public string PointerDown(int pointer, Vector2 position)
        {
            var screen = UiScreen.Flip(position, UiScreen.Size);
            if (_mouse)
            {
                if (_pointers.Count > 0) throw new InvalidOperationException("a mouse is one pointer: steps that overlap need pointer=touch");
                _virtualMouse ??= InputSystem.AddDevice<Mouse>(DevicePrefix + "Mouse");
                InputSystem.QueueStateEvent(_virtualMouse, new MouseState { position = screen }.WithButton(MouseButton.Left));
            }
            else
            {
                _touchscreen ??= InputSystem.AddDevice<Touchscreen>(DevicePrefix + "Touchscreen");
                InputSystem.QueueStateEvent(_touchscreen, new TouchState { touchId = pointer, phase = TouchPhase.Began, position = screen, pressure = 1 });
            }
            _pointers[pointer] = screen;
            if (PanelsIgnoreDevices())
            {
                var panelHit = _panels.PointerDown(pointer, position);
                if (panelHit != null)
                {
                    _direct.Add(pointer);
                    const string note = "UI Toolkit without an EventSystem ignores device input while the Editor is unfocused: " +
                                        "the pointer events were also sent straight to its panel.";
                    if (!_notes.Contains(note)) _notes.Add(note);
                    return panelHit;
                }
            }
            // The input is on its way through the Input System; what it lands on is read from the same raycast the UI
            // module will do. No UI there is not a miss: game code gets the touch all the same.
            return Under(position, screen) ?? "no UI under it (game code reading the Input System still gets it)";
        }

        /// <summary>
        /// A scene without an EventSystem leaves UI Toolkit panels to their built-in event system, which drops all device
        /// input while the application has no focus (as desktop players do). Nothing public changes that, so in that
        /// one case the panel gets its pointer events directly, next to the queued device events for game code.
        /// </summary>
        static bool PanelsIgnoreDevices()
        {
#if KENSEI_MCP_UITK
            if (Application.isFocused) return false;
#if KENSEI_MCP_UGUI
            var eventSystem = EventSystem.current;
            if (eventSystem != null && eventSystem.isActiveAndEnabled) return false;
#endif
            return true;
#else
            return false;
#endif
        }

        static string Under(Vector2 position, Vector2 screen)
        {
            string under = null;
#if KENSEI_MCP_UGUI
            under = UiProbe.Under(screen);
#endif
#if KENSEI_MCP_UITK
            under ??= UiProbe.PanelAt(position, UiScreen.Size)?.name;
#endif
            return under;
        }

        public void PointerMove(int pointer, Vector2 position)
        {
            if (!_pointers.TryGetValue(pointer, out var last)) return;
            var screen = UiScreen.Flip(position, UiScreen.Size);
            if (_mouse)
                InputSystem.QueueStateEvent(_virtualMouse, new MouseState { position = screen, delta = screen - last }.WithButton(MouseButton.Left));
            else
                InputSystem.QueueStateEvent(_touchscreen, new TouchState { touchId = pointer, phase = TouchPhase.Moved, position = screen, delta = screen - last, pressure = 1 });
            _pointers[pointer] = screen;
            if (_direct.Contains(pointer)) _panels.PointerMove(pointer, position);
        }

        public string PointerUp(int pointer, Vector2 position)
        {
            if (!_pointers.ContainsKey(pointer)) return null;
            Lift(pointer, UiScreen.Flip(position, UiScreen.Size));
            return _direct.Remove(pointer) ? _panels.PointerUp(pointer, position) : null;
        }

        void Lift(int pointer, Vector2 screen)
        {
            if (_mouse) InputSystem.QueueStateEvent(_virtualMouse, new MouseState { position = screen });
            else InputSystem.QueueStateEvent(_touchscreen, new TouchState { touchId = pointer, phase = TouchPhase.Ended, position = screen });
            _pointers.Remove(pointer);
        }

        public void ReleasePointers()
        {
            foreach (var pair in _pointers.ToList()) Lift(pair.Key, pair.Value);
            _panels.ReleasePointers();
            _direct.Clear();
        }

        // ------------------------------------------------------------------ keys

        public string KeyDown(string key)
        {
            var value = (Key)KeyNames.ToInputSystemKey(key, typeof(Key));
            _held[key] = value;
            QueueKeys();
            return null;
        }

        public string KeyUp(string key)
        {
            KeyNames.ToInputSystemKey(key, typeof(Key));
            if (!_held.Remove(key)) return "was not held";
            QueueKeys();
            return null;
        }

        void QueueKeys()
        {
            _keyboard ??= InputSystem.AddDevice<Keyboard>(DevicePrefix + "Keyboard");
            InputSystem.QueueStateEvent(_keyboard, new KeyboardState(_held.Values.Distinct().ToArray()));
        }

        // ------------------------------------------------------------------ lifetime

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _pointers.Clear();
            _held.Clear();
            RemoveVirtualDevices();
            // Removing a device that was "current" leaves Keyboard.current, Pointer.current and friends null until real
            // input arrives; game code that reads them without a null check would start throwing. A virtual Touchscreen
            // or Mouse also became Pointer.current, so the pointer that was current goes last (on a desktop Editor
            // that is the real mouse, even when the run used touch).
            MakeCurrent(_previousTouchscreen);
            MakeCurrent(_previousMouse);
            MakeCurrent(_previousPointer);
            MakeCurrent(_previousKeyboard);
            RestoreSettings();
        }

        static void MakeCurrent(InputDevice device)
        {
            if (device != null && device.added) device.MakeCurrent();
        }

        static void RemoveVirtualDevices()
        {
            foreach (var device in InputSystem.devices.ToArray())
                if (device.name.StartsWith(DevicePrefix, StringComparison.Ordinal))
                    InputSystem.RemoveDevice(device);
        }

        static void OverrideSettings()
        {
            var settings = InputSystem.settings;
            if (settings == null) return;
            if (SessionState.GetString(SettingsKey, "").Length == 0)
                SessionState.SetString(SettingsKey, $"{(int)settings.backgroundBehavior}|{(int)settings.editorInputBehaviorInPlayMode}");
            settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
        }

        static void RestoreSettings()
        {
            var saved = SessionState.GetString(SettingsKey, "").Split('|');
            SessionState.EraseString(SettingsKey);
            var settings = InputSystem.settings;
            if (settings == null || saved.Length != 2 || !int.TryParse(saved[0], out var background) || !int.TryParse(saved[1], out var editor)) return;
            settings.backgroundBehavior = (InputSettings.BackgroundBehavior)background;
            settings.editorInputBehaviorInPlayMode = (InputSettings.EditorInputBehaviorInPlayMode)editor;
        }

        /// <summary>Main thread, on domain load: undoes what a run cut short by a domain reload left behind.</summary>
        internal static void RestoreAfterReload()
        {
            if (SessionState.GetString(SettingsKey, "").Length == 0) return;
            RemoveVirtualDevices();
            RestoreSettings();
        }
    }
}
#endif
