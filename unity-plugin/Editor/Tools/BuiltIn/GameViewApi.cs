using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum GameViewSizeKind
    {
        Aspect,
        Fixed,
    }

    /// <summary>One entry of the Game view's size dropdown.</summary>
    internal readonly struct GameViewSizeEntry
    {
        public GameViewSizeEntry(int index, GameViewSizeKind kind, int width, int height, string baseText, string displayText, bool isCustom)
        {
            Index = index;
            Kind = kind;
            Width = width;
            Height = height;
            BaseText = baseText ?? "";
            DisplayText = displayText ?? "";
            IsCustom = isCustom;
        }

        public int Index { get; }
        public GameViewSizeKind Kind { get; }
        public int Width { get; }
        public int Height { get; }
        /// <summary>The name the user typed; empty for unnamed entries.</summary>
        public string BaseText { get; }
        /// <summary>What the dropdown shows, e.g. "Full HD (1920x1080)".</summary>
        public string DisplayText { get; }
        public bool IsCustom { get; }

        public bool IsFreeAspect => Kind == GameViewSizeKind.Aspect && Width == 0 && Height == 0;
    }

    /// <summary>
    /// The Game view's size list and selection, and the Device Simulator's device list. Unity has no public API for
    /// them, so the Editor's internal types are reached by reflection (members as of Unity 6000.3). Lookups are cached;
    /// a member that is gone fails the call with a message that names it.
    /// </summary>
    internal static class GameViewApi
    {
        const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        const string GameViewTypeName = "UnityEditor.GameView";
        const string SizesTypeName = "UnityEditor.GameViewSizes";
        const string GroupTypeName = "UnityEditor.GameViewSizeGroup";
        const string SizeTypeName = "UnityEditor.GameViewSize";
        const string SizeKindTypeName = "UnityEditor.GameViewSizeType";
        const string SimulatorTypeName = "UnityEditor.DeviceSimulation.SimulatorWindow";

        static readonly Dictionary<string, object> Cache = new Dictionary<string, object>();

        const string OwnSaveKey = "Kensei.UnityMcp.GameViewSizesSaved";

        /// <summary>
        /// Tests set this to a moment in the near future so that a test run never writes the user's size list file. A
        /// deadline rather than a switch: a cancelled run skips its TearDown, and a switch would stay off for good.
        /// </summary>
        internal static DateTime SavingSuspendedUntilUtc;

        // ---- windows ----

        /// <summary>The Game view or Device Simulator window that Play Mode renders to (the last focused one); null when none is open.</summary>
        public static EditorWindow MainView() =>
            Method("UnityEditor.PlayModeView", "GetMainPlayModeView").Invoke(null, null) as EditorWindow;

        public static bool IsGameView(EditorWindow view) => view != null && view.GetType().FullName == GameViewTypeName;

        public static bool IsSimulator(EditorWindow view) => view != null && view.GetType().FullName == SimulatorTypeName;

        /// <summary>Opens a Game view without giving it keyboard focus.</summary>
        public static EditorWindow OpenGameView() => EditorWindow.GetWindow(TypeOf(GameViewTypeName), false, null, false);

        // ---- Game view sizes ----

        public static int SelectedIndex(EditorWindow gameView) => (int)Property(GameViewTypeName, "selectedSizeIndex").GetValue(gameView);

        /// <summary>What picking an entry in the dropdown does: selects it and updates the render size at once.</summary>
        public static void Select(EditorWindow gameView, int index) =>
            Invoke(Method(GameViewTypeName, "SizeSelectionCallback", typeof(int), typeof(object)), gameView, index, null);

        public static float Scale(EditorWindow gameView) => ((Vector2)Property(GameViewTypeName, "zoomAreaScale").GetValue(gameView)).y;

        /// <summary>Name of the size list in use; Unity keeps one per platform family (Standalone, iOS, Android…).</summary>
        public static string GroupName => Property(SizesTypeName, "currentGroupType").GetValue(Sizes).ToString();

        public static List<GameViewSizeEntry> Entries()
        {
            var group = Group;
            var total = (int)Invoke(Method(GroupTypeName, "GetTotalCount"), group);
            var builtin = (int)Invoke(Method(GroupTypeName, "GetBuiltinCount"), group);
            var get = Method(GroupTypeName, "GetGameViewSize", typeof(int));
            var entries = new List<GameViewSizeEntry>(total);
            for (var i = 0; i < total; i++)
            {
                var size = Invoke(get, group, i);
                var kind = Property(SizeTypeName, "sizeType").GetValue(size).ToString() == "FixedResolution"
                    ? GameViewSizeKind.Fixed
                    : GameViewSizeKind.Aspect;
                entries.Add(new GameViewSizeEntry(i, kind,
                    (int)Property(SizeTypeName, "width").GetValue(size),
                    (int)Property(SizeTypeName, "height").GetValue(size),
                    (string)Property(SizeTypeName, "baseText").GetValue(size),
                    (string)Property(SizeTypeName, "displayText").GetValue(size),
                    i >= builtin));
            }
            return entries;
        }

        /// <summary>Appends a custom entry to the current list and returns its index.</summary>
        /// <param name="sessionOnly">The list could not be saved safely: the entry lives until this Editor quits.</param>
        public static int AddCustom(GameViewSizeKind kind, int width, int height, string name, out bool sessionOnly)
        {
            var kindName = kind == GameViewSizeKind.Fixed ? "FixedResolution" : "AspectRatio";
            object size;
            try
            {
                size = SizeConstructor().Invoke(new[] { Enum.Parse(TypeOf(SizeKindTypeName), kindName), width, height, name });
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                throw e.InnerException;
            }
            var group = Group;
            Invoke(Method(GroupTypeName, "AddCustomSize", TypeOf(SizeTypeName)), group, size);
            sessionOnly = !Save();
            return (int)Invoke(Method(GroupTypeName, "GetTotalCount"), group) - 1;
        }

        /// <summary>
        /// Removes a custom entry by its index in <see cref="Entries"/>. A selection of an entry after it then points at
        /// the next entry, as when the user removes one: the caller re-selects.
        /// </summary>
        public static void RemoveCustom(int index)
        {
            Invoke(Method(GroupTypeName, "RemoveCustomSize", typeof(int)), Group, index);
            Save();
        }

        static ConstructorInfo SizeConstructor() => Cached($"{SizeTypeName}(GameViewSizeType, int, int, string)",
            () => TypeOf(SizeTypeName).GetConstructor(Members, null, new[] { TypeOf(SizeKindTypeName), typeof(int), typeof(int), typeof(string) }, null));

        /// <summary>
        /// Writes the list to its file, unless that could lose somebody else's entries. The file is one per user for
        /// all projects, each running Editor holds its own copy from when it started, and saving writes that whole
        /// copy: entries another Editor saved in the meantime would be dropped. So the list is only saved while the
        /// file is as this Editor knows it: not written since the Editor started, or last written by this method.
        /// </summary>
        /// <returns>false when the save was skipped as unsafe.</returns>
        static bool Save()
        {
            if (DateTime.UtcNow < SavingSuspendedUntilUtc) return true;
            var path = Path.Combine(UnityEditorInternal.InternalEditorUtility.unityPreferencesFolder, "GameViewSizes.asset");
            var started = DateTime.UtcNow.AddSeconds(-EditorApplication.timeSinceStartup).Ticks;
            if (!SaveIsSafe(WriteTicks(path), OwnSaveTicks(), started)) return false;
            Invoke(Method(SizesTypeName, "SaveToHDD"), Sizes);
            // In SessionState: the mark has to outlive domain reloads, as the Editor's copy of the list does.
            SessionState.SetString(OwnSaveKey, WriteTicks(path)?.ToString(CultureInfo.InvariantCulture) ?? "");
            return true;
        }

        /// <param name="fileTicks">When the file was last written; null when there is none.</param>
        /// <param name="ownSaveTicks">The file's write time right after this Editor last saved it; null when it has not.</param>
        /// <param name="editorStartTicks">When this Editor started, which is before it read the file.</param>
        internal static bool SaveIsSafe(long? fileTicks, long? ownSaveTicks, long editorStartTicks)
        {
            if (fileTicks == null) return true;
            return ownSaveTicks != null ? fileTicks == ownSaveTicks : fileTicks <= editorStartTicks;
        }

        static long? WriteTicks(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : (long?)null;

        static long? OwnSaveTicks() =>
            long.TryParse(SessionState.GetString(OwnSaveKey, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks) ? ticks : (long?)null;

        static object Sizes =>
            Cached($"UnityEditor.ScriptableSingleton<{SizesTypeName}>.instance",
                () => typeof(ScriptableSingleton<>).MakeGenericType(TypeOf(SizesTypeName)).GetProperty("instance", Members)).GetValue(null);

        static object Group => Property(SizesTypeName, "currentGroup").GetValue(Sizes);

        // ---- Device Simulator ----

        /// <summary>Names of the simulator's devices, in its dropdown order.</summary>
        public static List<string> Devices(EditorWindow simulator) =>
            DeviceNames((Array)Property(SimulatorMainTypeName, "devices").GetValue(SimulatorMain(simulator)));

        /// <summary>
        /// The devices a simulator window would list, without one being open: the same loader call the window makes.
        /// Lets a device name be checked before the view is switched.
        /// </summary>
        public static List<string> KnownDevices() => DeviceNames((Array)Invoke(Method(DeviceLoaderTypeName, "LoadDevices"), null));

        static List<string> DeviceNames(Array devices)
        {
            var names = new List<string>();
            if (devices == null) return names;
            var info = Field("UnityEditor.DeviceSimulation.DeviceInfoAsset", "deviceInfo");
            var friendlyName = Field("UnityEditor.DeviceSimulation.DeviceInfo", "friendlyName");
            foreach (var device in devices) names.Add((string)friendlyName.GetValue(info.GetValue(device)) ?? "");
            return names;
        }

        public static int DeviceIndex(EditorWindow simulator) =>
            (int)Property(SimulatorMainTypeName, "deviceIndex").GetValue(SimulatorMain(simulator));

        /// <summary>What picking a device in the simulator's dropdown does.</summary>
        public static void SelectDevice(EditorWindow simulator, int index)
        {
            try
            {
                Property(SimulatorMainTypeName, "deviceIndex").SetValue(SimulatorMain(simulator), index);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                throw e.InnerException;
            }
        }

        /// <summary>The simulated screen's resolution; the window adopts it as its render size on its next repaint.</summary>
        public static Vector2Int DeviceScreenSize(EditorWindow simulator)
        {
            var size = (Vector2)Property(SimulatorMainTypeName, "targetSize").GetValue(SimulatorMain(simulator));
            return new Vector2Int((int)size.x, (int)size.y);
        }

        const string SimulatorMainTypeName = "UnityEditor.DeviceSimulation.DeviceSimulatorMain";
        const string DeviceLoaderTypeName = "UnityEditor.DeviceSimulation.DeviceLoader";

        static object SimulatorMain(EditorWindow simulator) =>
            Property(SimulatorTypeName, "main").GetValue(simulator)
            ?? throw new ToolException("The Device Simulator window is not initialized yet; try again");

        // ---- reflection ----

        static Type TypeOf(string fullName) => Cached(fullName, () =>
        {
            // The simulator lives in its own module; everything else is in UnityEditor.CoreModule.
            var type = typeof(EditorWindow).Assembly.GetType(fullName);
            if (type != null) return type;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!assembly.GetName().Name.StartsWith("UnityEditor", StringComparison.Ordinal)) continue;
                type = assembly.GetType(fullName);
                if (type != null) return type;
            }
            return null;
        });

        static MethodInfo Method(string typeName, string name, params Type[] parameters) =>
            Cached($"{typeName}.{name}({string.Join(", ", Array.ConvertAll(parameters, p => p.Name))})",
                () => TypeOf(typeName).GetMethod(name, Members, null, parameters, null));

        static PropertyInfo Property(string typeName, string name) =>
            Cached($"{typeName}.{name}", () => TypeOf(typeName).GetProperty(name, Members));

        static FieldInfo Field(string typeName, string name) =>
            Cached($"{typeName}.{name}", () => TypeOf(typeName).GetField(name, Members));

        static T Cached<T>(string what, Func<T> find) where T : class
        {
            if (Cache.TryGetValue(what, out var known)) return (T)known;
            var found = find() ?? throw new ToolException(
                $"Unity {Application.unityVersion} has no {what}: the internal Editor API behind get_game_view/set_game_view has changed");
            Cache[what] = found;
            return found;
        }

        static object Invoke(MethodInfo method, object target, params object[] arguments)
        {
            try
            {
                return method.Invoke(target, arguments);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                throw e.InnerException;
            }
        }

        /// <summary>Every member this class may look up, resolved now; the names of the missing ones. For tests.</summary>
        internal static List<string> MissingMembers(bool simulator)
        {
            var missing = new List<string>();
            void Try(Func<object> lookup)
            {
                try { lookup(); }
                catch (ToolException e) { missing.Add(e.Message); }
            }

            Try(() => Method("UnityEditor.PlayModeView", "GetMainPlayModeView"));
            Try(() => Property(GameViewTypeName, "selectedSizeIndex"));
            Try(() => Method(GameViewTypeName, "SizeSelectionCallback", typeof(int), typeof(object)));
            Try(() => Property(GameViewTypeName, "zoomAreaScale"));
            Try(() => Sizes);
            Try(() => Property(SizesTypeName, "currentGroupType"));
            Try(() => Property(SizesTypeName, "currentGroup"));
            Try(() => Method(SizesTypeName, "SaveToHDD"));
            Try(() => Method(GroupTypeName, "GetTotalCount"));
            Try(() => Method(GroupTypeName, "GetBuiltinCount"));
            Try(() => Method(GroupTypeName, "GetGameViewSize", typeof(int)));
            Try(() => Method(GroupTypeName, "AddCustomSize", TypeOf(SizeTypeName)));
            Try(() => Method(GroupTypeName, "RemoveCustomSize", typeof(int)));
            Try(SizeConstructor);
            foreach (var property in new[] { "sizeType", "width", "height", "baseText", "displayText" })
                Try(() => Property(SizeTypeName, property));
            if (!simulator) return missing;
            Try(() => Property(SimulatorTypeName, "main"));
            foreach (var property in new[] { "devices", "deviceIndex", "targetSize" })
                Try(() => Property(SimulatorMainTypeName, property));
            Try(() => Field("UnityEditor.DeviceSimulation.DeviceInfoAsset", "deviceInfo"));
            Try(() => Field("UnityEditor.DeviceSimulation.DeviceInfo", "friendlyName"));
            Try(() => Method(DeviceLoaderTypeName, "LoadDevices"));
            return missing;
        }
    }
}
