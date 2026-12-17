using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum GameViewKind
    {
        Game,
        Simulator,
    }

    internal static class GameViewTool
    {
        /// <summary>Name of the size entries this tool adds; the dropdown shows them as "MCP (1080x1920)".</summary>
        internal const string AddedSizeName = "MCP";

        const string PreviousKey = "Kensei.UnityMcp.GameViewPrevious";
        const string NothingToRestore = "Nothing to restore: set_game_view has not changed the Game view since the last restore";
        const int MinFixedSide = 10; // Unity clamps a fixed resolution to 10 px and up
        const int MaxAspectTerm = 99999;
        const int MaxListed = 80;
        const int SimulatorRepaintTimeoutMs = 2000;
        const int PlayFramesTimeoutMs = 500;

        [UnityTool("get_game_view",
            "What the Game view renders at: resolution in pixels, the selected entry of its size list, the zoom scale, " +
            "whether the Device Simulator is the active view instead, and the sizes (or simulator devices) that " +
            "set_game_view can select. Screenshots of the Game view come out at this resolution. With no Game view open it " +
            "says so, and gives the size that screenshot, record_frames and get_ui use instead.",
            ReadOnly = true)]
        static string GetGameView() => Describe(GameViewApi.MainView(), true);

        [UnityTool("set_game_view",
            "Make the Game view render at a target phone's resolution or aspect, so that screenshot and UI checks do not " +
            "depend on the window's size: a fixed resolution (width + height), an entry of the size list by name (preset), " +
            "or an aspect ratio; or switch to the Device Simulator and pick a device. Opens a Game view if none is open. " +
            "A fixed resolution or aspect that is not in the list is added to the Editor's size list as \"MCP (WxH)\" " +
            "and reused by later calls. restore=true undoes it: back to the view, size and device selected before the " +
            "first set_game_view call since the last restore (or since they were last changed by hand), the entries the " +
            "tool added are removed unless one is still selected, and a Game view the tool opened is closed. Returns the " +
            "resulting state; get_game_view lists the sizes and devices.")]
        static async Task<string> SetGameView(
            [Description("Fixed resolution: width in pixels (with height).")]
            int? width = null,
            [Description("Fixed resolution: height in pixels (with width).")]
            int? height = null,
            [Description("An existing entry of the size list by name, e.g. \"Full HD\" or \"16:9 Aspect\"; a unique part of the name is enough.")]
            string preset = null,
            [Description("Aspect ratio \"W:H\", e.g. \"9:16\" or \"19.5:9\", or \"free\"; the resolution then follows the Game view window's size.")]
            string aspect = null,
            [Description("Switch the active view between the Game view and the Device Simulator.")]
            GameViewKind? view = null,
            [Description("Device Simulator device by name (a unique part is enough); switches to the simulator.")]
            string device = null,
            [Description("Undo set_game_view: the view, size and device from before the first call since the last restore come back, added entries are removed.")]
            bool restore = false)
        {
            var wantsFixed = width != null || height != null;
            var sizeArguments = (wantsFixed ? 1 : 0) + (preset != null ? 1 : 0) + (aspect != null ? 1 : 0);
            if (restore)
            {
                if (sizeArguments > 0 || view != null || device != null)
                    throw new InvalidParamsException("restore cannot be combined with other arguments");
                return await Restore();
            }
            if (sizeArguments > 1) throw new InvalidParamsException("pass only one of width+height, preset or aspect");
            if (wantsFixed && (width == null || height == null)) throw new InvalidParamsException("width and height go together");
            if (device != null && (sizeArguments > 0 || view == GameViewKind.Game))
                throw new InvalidParamsException("device picks a Device Simulator device: it cannot be combined with a Game view size or view=game");
            if (sizeArguments > 0 && view == GameViewKind.Simulator)
                throw new InvalidParamsException("width+height, preset and aspect are Game view sizes: with view=simulator pass device");
            if (sizeArguments == 0 && view == null && device == null)
                throw new InvalidParamsException("nothing to change: pass width+height, preset, aspect, view, device or restore (get_game_view shows the current state)");

            // Arguments are checked before anything changes.
            var maxSide = Mathf.Max(SystemInfo.maxTextureSize, 1024);
            if (wantsFixed && (width < MinFixedSide || height < MinFixedSide || width > maxSide || height > maxSide))
                throw new InvalidParamsException($"width and height must be between {MinFixedSide} and {maxSide}");
            int aspectWidth = 0, aspectHeight = 0;
            if (aspect != null && !TryParseAspect(aspect, out aspectWidth, out aspectHeight))
                throw new InvalidParamsException($"aspect must be \"W:H\" with positive numbers (e.g. \"9:16\", \"19.5:9\") or \"free\", got \"{aspect}\"");

            // Names are resolved before anything changes: a wrong preset or device leaves the Editor exactly as it was.
            var main = GameViewApi.MainView();
            var target = device != null ? GameViewKind.Simulator : sizeArguments > 0 ? GameViewKind.Game : view.Value;
            if (sizeArguments > 0 && main != null && !GameViewApi.IsGameView(main) && !GameViewApi.IsSimulator(main))
                throw new ToolException($"The active Play Mode view is a {main.GetType().Name}, not a Game view: it has no size list");
            var sizeIndex = -1;
            if (sizeArguments > 0)
            {
                var entries = GameViewApi.Entries();
                sizeIndex = wantsFixed ? FindFixed(entries, width.Value, height.Value)
                    : aspect != null ? FindAspect(entries, aspectWidth, aspectHeight)
                    : FindPreset(entries, preset);
            }
            string deviceName = null;
            if (device != null)
            {
                var known = GameViewApi.IsSimulator(main) ? GameViewApi.Devices(main) : GameViewApi.KnownDevices();
                deviceName = known[FindByName(known, null, device, "device", "Devices")];
            }

            // What restore goes back to is stored before the first change, so a call that fails half-way can be undone
            // too; "busy" marks the state in between, which must not be taken for a change made by hand.
            var previous = PreviousFor(main);
            previous["busy"] = true;
            Store(previous);

            var notes = new List<string>();
            if (main == null)
            {
                main = GameViewApi.OpenGameView();
                notes.Add("Opened a Game view.");
            }
            main = SwitchTo(target, main, notes);

            if (sizeArguments > 0)
            {
                // The Game view's own selection is only known once it is the active view (it may have been the simulator).
                if (previous["size"] == null && Snapshot(main)["size"] is JObject selectedBefore) previous["size"] = selectedBefore;
                if (sizeIndex < 0)
                {
                    sizeIndex = GameViewApi.AddCustom(wantsFixed ? GameViewSizeKind.Fixed : GameViewSizeKind.Aspect,
                        wantsFixed ? width.Value : aspectWidth, wantsFixed ? height.Value : aspectHeight, AddedSizeName, out var sessionOnly);
                    var added = GameViewApi.Entries()[sizeIndex];
                    ((JArray)previous["added"]).Add(Identity(added));
                    notes.Add(sessionOnly
                        ? $"Added '{added.DisplayText}' to the {GameViewApi.GroupName} size list until this Editor quits: the list's file " +
                          "was changed after this Editor started (by another Editor or by hand), so it was not saved over."
                        : $"Added '{added.DisplayText}' to the {GameViewApi.GroupName} size list.");
                }
                Store(previous);
                GameViewApi.Select(main, sizeIndex);
            }
            else if (deviceName != null)
            {
                var devices = GameViewApi.Devices(main);
                var index = devices.IndexOf(deviceName);
                if (index < 0) throw new ToolException($"The Device Simulator window does not list the device '{deviceName}'");
                if (previous["device"] == null && Snapshot(main)["device"] is JToken deviceBefore) previous["device"] = deviceBefore;
                Store(previous);
                if (index != GameViewApi.DeviceIndex(main)) GameViewApi.SelectDevice(main, index);
            }

            await Apply(main, notes);
            if (wantsFixed)
            {
                var actual = GameScreen.Size;
                if (actual.x != width || actual.y != height) notes.Add($"Unity renders it at {actual.x}×{actual.y}, not the requested {width}×{height}.");
            }
            // What the tool left selected: a different state at the next call means the user has changed it by hand.
            previous["last"] = Snapshot(GameViewApi.MainView());
            previous.Remove("busy");
            Store(previous);
            return Result(notes, main);
        }

        static async Task<string> Restore()
        {
            var previous = LoadPrevious();
            if (previous == null) return NothingToRestore;

            var notes = new List<string>();
            var main = GameViewApi.MainView();
            // Entries are recorded for one platform's list; after a build target switch another list is in use.
            var sameList = (string)previous["group"] == GameViewApi.GroupName;
            var opened = (bool?)previous["opened"] == true;
            // The size list needs no window. Which entry is in use does: with no Play Mode view open none is; with the
            // simulator in front the Game view's selection cannot be seen, and its entries wait for a later restore.
            var canRemove = sameList && (main == null || GameViewApi.IsGameView(main));

            if (IsLeftover(previous))
            {
                if (canRemove) RemoveAdded(previous, main, notes);
                Finish(previous);
                return notes.Count == 0 ? NothingToRestore : $"{NothingToRestore}. {string.Join(" ", notes)}";
            }

            if (ChangedByHand(previous, Snapshot(main)) || (main == null && !opened))
            {
                // The user's own later choice stays; only the entries the tool added go.
                if (canRemove) RemoveAdded(previous, main, notes);
                Finish(previous);
                notes.Insert(0, "Nothing to restore: the view was changed by hand after the last set_game_view call and is left as it is.");
                return Result(notes, main);
            }

            if (opened)
            {
                if (sameList) RemoveAdded(previous, null, notes);
                if (main != null)
                {
                    main.Close();
                    notes.Insert(0, "Closed the Game view that set_game_view had opened.");
                }
                Finish(previous);
                notes.Insert(0, "Restored.");
                return Result(notes, null);
            }

            var original = Enum.TryParse((string)previous["view"], out GameViewKind kind) ? kind : GameViewKind.Game;
            var startedIn = KindOf(main);
            var hasAdded = sameList && previous["added"] is JArray added && added.Count > 0;
            // Both views get their selection back, whichever is active now; the original view comes last, so it ends up shown.
            foreach (var half in original == GameViewKind.Simulator
                         ? new[] { GameViewKind.Game, GameViewKind.Simulator }
                         : new[] { GameViewKind.Simulator, GameViewKind.Game })
            {
                if (half == GameViewKind.Game)
                {
                    var size = previous["size"] as JObject;
                    if (size == null && !hasAdded) continue; // the Game view was not touched
                    main = SwitchTo(GameViewKind.Game, main, null);
                    if (!GameViewApi.IsGameView(main)) continue;
                    if (size != null)
                    {
                        var index = sameList ? GameViewApi.Entries().FindIndex(e => JToken.DeepEquals(Identity(e), size)) : -1;
                        if (index >= 0) GameViewApi.Select(main, index);
                        else notes.Add($"The size selected before ('{(string)size["name"]}' {(int)size["width"]}x{(int)size["height"]}) is no longer in the list; the selection is unchanged.");
                    }
                    if (hasAdded) RemoveAdded(previous, main, notes);
                }
                else
                {
                    var deviceBefore = (string)previous["device"];
                    if (deviceBefore == null) continue; // no device was picked
                    main = SwitchTo(GameViewKind.Simulator, main, null);
                    var index = GameViewApi.Devices(main).IndexOf(deviceBefore);
                    if (index < 0) notes.Add($"The device selected before ('{deviceBefore}') is no longer in the list; the device is unchanged.");
                    else if (index != GameViewApi.DeviceIndex(main)) GameViewApi.SelectDevice(main, index);
                }
            }
            main = SwitchTo(original, main, null);
            if (KindOf(main) != startedIn) notes.Insert(0, $"Switched to the {Name(original)}.");

            Finish(previous);
            notes.Insert(0, "Restored.");
            await Apply(main, notes);
            return Result(notes, main);
        }

        /// <summary>
        /// Removes the entries recorded as added by the tool, except the one <paramref name="gameView"/> has selected
        /// (null: no view is open, so none is in use). An entry is only removed if the tool's record of adding it
        /// matches. The record keeps the entry that stayed, so that a later restore can still remove it.
        /// </summary>
        static void RemoveAdded(JObject previous, EditorWindow gameView, List<string> notes)
        {
            if (!(previous["added"] is JArray recorded) || recorded.Count == 0) return;
            var pending = recorded.Select(a => a).ToList();
            var kept = new JArray();
            var entries = GameViewApi.Entries();
            var selected = gameView == null ? null : Snapshot(gameView)["size"];
            var removed = new List<string>();
            // Back to front, so the indices of the entries still to look at stay valid.
            for (var i = entries.Count - 1; i >= 0 && pending.Count > 0; i--)
            {
                if (!entries[i].IsCustom) continue;
                var identity = Identity(entries[i]);
                var record = pending.FindIndex(a => JToken.DeepEquals(a, identity));
                if (record < 0) continue;
                pending.RemoveAt(record);
                if (selected != null && JToken.DeepEquals(selected, identity))
                {
                    kept.Add(identity);
                    continue;
                }
                GameViewApi.RemoveCustom(i);
                removed.Insert(0, $"'{entries[i].DisplayText}'");
            }
            // What is still pending is no longer in the list (removed by hand): nothing to keep a record of.
            previous["added"] = kept;
            if (removed.Count == 0) return;
            if (selected != null)
            {
                // Entries after a removed one moved up: point the selection at the same entry again.
                var index = GameViewApi.Entries().FindIndex(e => JToken.DeepEquals(Identity(e), selected));
                if (index >= 0 && index != GameViewApi.SelectedIndex(gameView)) GameViewApi.Select(gameView, index);
            }
            notes.Add($"Removed {string.Join(", ", removed)} from the {GameViewApi.GroupName} size list.");
        }

        /// <summary>
        /// Ends a record after a restore. Entries the tool added that are still in the list (one is in use, or they
        /// could not be looked at) stay on record as a leftover, with nothing else to restore: forgetting them would
        /// leave them in the user's list for good, and a later call that reuses one would not know it is the tool's.
        /// </summary>
        static void Finish(JObject previous)
        {
            if (previous["added"] is JArray left && left.Count > 0)
                Store(new JObject { ["group"] = previous["group"], ["added"] = left });
            else
                SessionState.EraseString(PreviousKey);
        }

        /// <summary>A record that only lists entries still to remove (see <see cref="Finish"/>): there is no state to go back to.</summary>
        static bool IsLeftover(JObject previous) => previous["view"] == null;

        /// <summary>
        /// The record of what restore goes back to: the stored one, or a new one taken from the current state when
        /// there is none or when the user has changed the view by hand since the tool's last call (that later choice
        /// is then what restore should return to). Entries the tool added stay on record either way.
        /// </summary>
        static JObject PreviousFor(EditorWindow main)
        {
            var now = Snapshot(main);
            var previous = LoadPrevious();
            if (previous != null && (string)previous["group"] != GameViewApi.GroupName) previous = null;
            if (previous != null && !IsLeftover(previous) && !ChangedByHand(previous, now))
            {
                if (!(previous["added"] is JArray)) previous["added"] = new JArray();
                return previous;
            }

            var fresh = new JObject
            {
                ["view"] = main == null ? GameViewKind.Game.ToString() : KindOf(main).ToString(),
                // No view at all: the tool is about to open one, and restore closes it again.
                ["opened"] = main == null,
                ["group"] = GameViewApi.GroupName,
                ["added"] = previous?["added"] as JArray ?? new JArray(),
            };
            if (now["size"] != null) fresh["size"] = now["size"];
            if (now["device"] != null) fresh["device"] = now["device"];
            return fresh;
        }

        static bool ChangedByHand(JObject previous, JObject now) =>
            previous["busy"] == null && previous["last"] is JObject last && !JToken.DeepEquals(last, now);

        /// <summary>The active view and what it has selected, in a form that survives entries being added and removed.</summary>
        static JObject Snapshot(EditorWindow view)
        {
            var state = new JObject
            {
                ["view"] = view == null ? "None" : GameViewApi.IsGameView(view) || GameViewApi.IsSimulator(view) ? KindOf(view).ToString() : view.GetType().Name,
            };
            if (GameViewApi.IsGameView(view))
            {
                var entries = GameViewApi.Entries();
                var selected = GameViewApi.SelectedIndex(view);
                if (selected >= 0 && selected < entries.Count) state["size"] = Identity(entries[selected]);
            }
            else if (GameViewApi.IsSimulator(view))
            {
                var devices = GameViewApi.Devices(view);
                var current = GameViewApi.DeviceIndex(view);
                if (current >= 0 && current < devices.Count) state["device"] = devices[current];
            }
            return state;
        }

        static void Store(JObject previous) => SessionState.SetString(PreviousKey, previous.ToString(Newtonsoft.Json.Formatting.None));

        /// <summary>Forgets what <c>restore</c> would go back to. For tests.</summary>
        internal static void ForgetPrevious() => SessionState.EraseString(PreviousKey);

        static JObject LoadPrevious()
        {
            var text = SessionState.GetString(PreviousKey, "");
            if (text.Length == 0) return null;
            try { return JObject.Parse(text); }
            catch (Newtonsoft.Json.JsonException) { return null; }
        }

        // An entry is remembered by what it is, not by its index: indices shift when entries are added or removed.
        static JObject Identity(GameViewSizeEntry entry) => new JObject
        {
            ["kind"] = entry.Kind.ToString(),
            ["width"] = entry.Width,
            ["height"] = entry.Height,
            ["name"] = entry.BaseText,
        };

        static GameViewKind KindOf(EditorWindow view) => GameViewApi.IsSimulator(view) ? GameViewKind.Simulator : GameViewKind.Game;

        static EditorWindow SwitchTo(GameViewKind target, EditorWindow main, List<string> notes)
        {
            if (KindOf(main) == target) return main;
            try
            {
                // Replaces the window in place, keeping its dock position, as the view's own Game/Simulator dropdown does.
                PlayModeWindow.SetViewType(target == GameViewKind.Simulator
                    ? PlayModeWindow.PlayModeViewTypes.SimulatorView
                    : PlayModeWindow.PlayModeViewTypes.GameView);
            }
            catch (Exception e) when (!(e is ToolException))
            {
                throw new ToolException($"Could not switch to the {Name(target)}: {e.Message}");
            }
            var switched = GameViewApi.MainView();
            if (switched == null || KindOf(switched) != target) throw new ToolException($"Unity did not switch to the {Name(target)}");
            notes?.Add($"Switched to the {Name(target)}.");
            return switched;
        }

        static string Name(GameViewKind kind) => kind == GameViewKind.Simulator ? "Device Simulator" : "Game view";

        /// <summary>Returns once the view renders at what was just selected, so that the next screenshot has that size.</summary>
        static async Task Apply(EditorWindow view, List<string> notes)
        {
            view.Repaint();
            if (GameViewApi.IsSimulator(view))
            {
                // The simulator takes the device's resolution over as its render size when it repaints.
                var expected = GameViewApi.DeviceScreenSize(view);
                if (!await MainThread.WaitUntil(() => view == null || GameScreen.Size == expected, SimulatorRepaintTimeoutMs))
                    notes.Add($"The simulator window has not repainted yet (is it hidden behind another tab?): it still renders at the old size, not {expected.x}×{expected.y}.");
            }
            if (EditorApplication.isPlaying && !EditorApplication.isPaused)
            {
                // Give Play Mode a frame at the new size; when no frames run (unfocused Editor) the repaint alone has to do.
                var from = Time.frameCount;
                await MainThread.WaitUntil(() => Time.frameCount >= from + 2, PlayFramesTimeoutMs);
            }
        }

        static string Result(List<string> notes, EditorWindow main)
        {
            // A view swap destroys the old window.
            var state = Describe(main != null ? main : GameViewApi.MainView(), false);
            return notes.Count == 0 ? state : string.Join(" ", notes) + "\n" + state;
        }

        static string Describe(EditorWindow view, bool list)
        {
            var sb = new StringBuilder();
            if (view == null)
            {
                sb.Append("Game view: not open (set_game_view opens one). ").Append(NoViewSize());
                if (list) AppendSizes(sb, GameViewApi.Entries(), -1);
                return sb.ToString();
            }

            var size = GameScreen.Size;
            if (GameViewApi.IsSimulator(view))
            {
                var devices = GameViewApi.Devices(view);
                var current = GameViewApi.DeviceIndex(view);
                var name = current >= 0 && current < devices.Count ? devices[current] : "?";
                sb.Append($"Device Simulator: {size.x}×{size.y}, device '{name}'");
                if (!list) return sb.ToString();
                sb.Append("\nDevices (* = selected; set_game_view device=<name>):");
                AppendList(sb, devices, current);
                sb.Append("\nThe Game view's size list is not used while the simulator is the active view (set_game_view view=game switches back).");
                return sb.ToString();
            }
            if (!GameViewApi.IsGameView(view))
                return sb.Append($"Play Mode view '{view.GetType().Name}': {size.x}×{size.y} (neither a Game view nor the Device Simulator)").ToString();

            var entries = GameViewApi.Entries();
            var selected = GameViewApi.SelectedIndex(view);
            sb.Append($"Game view: {size.x}×{size.y}");
            if (selected >= 0 && selected < entries.Count)
            {
                var entry = entries[selected];
                var kind = entry.Kind == GameViewSizeKind.Fixed ? "fixed resolution"
                    : entry.IsFreeAspect ? "fills the window"
                    : "aspect ratio, resolution follows the window";
                sb.Append($", size '{entry.DisplayText}' ({kind})");
            }
            sb.Append($", scale {GameViewApi.Scale(view).ToString("0.##", CultureInfo.InvariantCulture)}x");
            if (list) AppendSizes(sb, entries, selected);
            return sb.ToString();
        }

        /// <summary>With no view open: the size screenshots and get_ui fall back to, and where it comes from.</summary>
        internal static string NoViewSize()
        {
            var size = GameScreen.Size;
            return GameScreen.LaidOut() != null
                ? $"Until then screenshot, record_frames and get_ui use {size.x}×{size.y}: the size the scene's canvases and cameras are laid out for (the last Game view's)"
                : $"Until then screenshot, record_frames and get_ui use {size.x}×{size.y}: Unity's default, as no canvas or camera gives a size";
        }

        static void AppendSizes(StringBuilder sb, List<GameViewSizeEntry> entries, int selected)
        {
            sb.Append($"\nSizes of the {GameViewApi.GroupName} list (* = selected; set_game_view preset=<name>):");
            AppendList(sb, entries.Select(e => e.DisplayText).ToList(), selected);
        }

        static void AppendList(StringBuilder sb, List<string> names, int selected)
        {
            for (var i = 0; i < names.Count && i < MaxListed; i++)
                sb.Append(i == selected ? "\n* " : "\n  ").Append(names[i]);
            if (names.Count <= MaxListed) return;
            sb.Append($"\n  … {names.Count - MaxListed} more");
            if (selected >= MaxListed) sb.Append($"\n* {names[selected]}");
        }

        /// <summary>Index of a fixed-resolution entry of exactly this size (whatever its name), or -1.</summary>
        internal static int FindFixed(List<GameViewSizeEntry> entries, int width, int height) =>
            entries.FindIndex(e => e.Kind == GameViewSizeKind.Fixed && e.Width == width && e.Height == height);

        /// <summary>Index of an entry with this aspect ratio (0:0 is Free Aspect), or -1.</summary>
        internal static int FindAspect(List<GameViewSizeEntry> entries, int width, int height)
        {
            if (width == 0 && height == 0)
            {
                var free = entries.FindIndex(e => e.IsFreeAspect);
                return free >= 0 ? free : throw new ToolException("The size list has no Free Aspect entry");
            }
            return entries.FindIndex(e => e.Kind == GameViewSizeKind.Aspect && !e.IsFreeAspect && (long)e.Width * height == (long)e.Height * width);
        }

        static int FindPreset(List<GameViewSizeEntry> entries, string preset) =>
            FindByName(entries.Select(e => e.DisplayText).ToList(), entries.Select(e => e.BaseText).ToList(), preset,
                "size", $"Sizes of the {GameViewApi.GroupName} list");

        /// <summary>
        /// The entry called <paramref name="query"/>: its full name, else its short name, else the only entry that
        /// contains it (case-insensitive). Fails with the available names otherwise.
        /// </summary>
        internal static int FindByName(List<string> names, List<string> shortNames, string query, string what, string listTitle)
        {
            query = (query ?? "").Trim();
            if (query.Length == 0) throw new InvalidParamsException($"{what} name is empty");
            var exact = names.FindIndex(n => string.Equals(n, query, StringComparison.OrdinalIgnoreCase));
            if (exact < 0 && shortNames != null) exact = shortNames.FindIndex(n => string.Equals(n, query, StringComparison.OrdinalIgnoreCase));
            if (exact >= 0) return exact;

            var partial = Enumerable.Range(0, names.Count).Where(i => names[i].IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (partial.Count == 1) return partial[0];
            if (partial.Count > 1)
                throw new ToolException($"Several {what}s match '{query}': {string.Join("; ", partial.Take(MaxListed).Select(i => names[i]))}");
            var listed = string.Join("; ", names.Take(MaxListed)) + (names.Count > MaxListed ? $"; … {names.Count - MaxListed} more" : "");
            throw new ToolException($"No {what} named '{query}'. {listTitle}: {listed}");
        }

        /// <summary>"W:H" with positive numbers (decimals are scaled to whole numbers), or "free" as 0:0.</summary>
        internal static bool TryParseAspect(string text, out int width, out int height)
        {
            width = height = 0;
            text = (text ?? "").Trim();
            if (text.Equals("free", StringComparison.OrdinalIgnoreCase) || text.Equals("free aspect", StringComparison.OrdinalIgnoreCase)) return true;
            var parts = text.Split(':');
            if (parts.Length != 2) return false;
            const NumberStyles style = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
            if (!decimal.TryParse(parts[0], style, CultureInfo.InvariantCulture, out var w) ||
                !decimal.TryParse(parts[1], style, CultureInfo.InvariantCulture, out var h)) return false;
            if (w <= 0 || h <= 0 || w > MaxAspectTerm || h > MaxAspectTerm) return false;

            // Unity stores whole numbers: 19.5:9 becomes 39:18, then 13:6.
            var scaled = false;
            for (var i = 0; i < 4 && (w != decimal.Truncate(w) || h != decimal.Truncate(h)); i++)
            {
                w *= 10;
                h *= 10;
                scaled = true;
            }
            if (w != decimal.Truncate(w) || h != decimal.Truncate(h)) return false;
            if (scaled)
            {
                var divisor = Gcd((long)w, (long)h);
                w /= divisor;
                h /= divisor;
            }
            if (w > MaxAspectTerm || h > MaxAspectTerm) return false;
            width = (int)w;
            height = (int)h;
            return true;
        }

        static long Gcd(long a, long b)
        {
            while (b != 0) (a, b) = (b, a % b);
            return a;
        }
    }
}
