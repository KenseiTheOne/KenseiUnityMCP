#if KENSEI_MCP_UITK
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
#if KENSEI_MCP_UGUI
using UnityEngine.EventSystems;
#endif
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace Kensei.UnityMcp.Tests
{
    /// <summary>
    /// get_ui and simulate_input on UI Toolkit runtime panels. A panel lays itself out in the player loop, so these run
    /// in Play Mode (entered from an EditMode test); documents are built in code, without UXML or a theme, with every
    /// element placed absolutely so that expected rects are plain numbers.
    /// </summary>
    public class UiToolkitToolTests
    {
        static readonly List<string> Received = new List<string>();

        // Set by the last line of the scenario: a nested enumerator that was not run would otherwise pass as "no failures".
        static bool _scenarioDone;

        // In the Editor, creating a PanelSettings writes a default theme asset into the project when there is none. What
        // was there before the test is remembered across the domain reload, and what the test added is deleted.
        const string ThemeFolder = "Assets/UI Toolkit";
        const string ThemeSubfolder = ThemeFolder + "/UnityThemes";
        const string ThemeFile = ThemeSubfolder + "/UnityDefaultRuntimeTheme.tss";
        const string ThemeStateKey = "Kensei.UnityMcp.Tests.ThemeAssetsBefore";

        [SetUp]
        public void RememberThemeAssets() =>
            SessionState.SetString(ThemeStateKey, string.Join("|", new[] { ThemeFolder, ThemeSubfolder, ThemeFile }.Where(Exists)));

        static bool Exists(string path) => System.IO.Directory.Exists(path) || System.IO.File.Exists(path);

        [UnityTearDown]
        public IEnumerator LeavePlayModeAndCleanUp()
        {
            if (EditorApplication.isPlaying) yield return new ExitPlayMode();
            var before = SessionState.GetString(ThemeStateKey, null);
            SessionState.EraseString(ThemeStateKey);
            if (before == null) yield break;
            var existed = before.Split('|');
            // The outermost path that was not there takes everything below it along.
            foreach (var path in new[] { ThemeFolder, ThemeSubfolder, ThemeFile })
            {
                if (existed.Contains(path) || !Exists(path)) continue;
                AssetDatabase.DeleteAsset(path);
                break;
            }
        }

        static T Place<T>(VisualElement parent, T element, string name, float x, float y, float w, float h) where T : VisualElement
        {
            element.name = name;
            element.style.position = Position.Absolute;
            element.style.left = x;
            element.style.top = y;
            element.style.width = w;
            element.style.height = h;
            // No theme is loaded: a control's own margins, borders and padding would shift the numbers.
            element.style.marginLeft = element.style.marginTop = element.style.marginRight = element.style.marginBottom = 0;
            parent.Add(element);
            return element;
        }

        static UIDocument Document(string name, int sortingOrder = 0)
        {
            var settings = ScriptableObject.CreateInstance<PanelSettings>();
            settings.name = name + "Settings";
            settings.scaleMode = PanelScaleMode.ConstantPixelSize;
            settings.scale = 1;
            settings.sortingOrder = sortingOrder;
            var document = new GameObject(name).AddComponent<UIDocument>();
            document.panelSettings = settings;
            return document;
        }

        static IEnumerator WaitForLayout(UIDocument document)
        {
            var clock = Stopwatch.StartNew();
            while (float.IsNaN(document.rootVisualElement.worldBound.width) && clock.ElapsedMilliseconds < 5000) yield return null;
            yield return null;
            yield return null;
        }

        /// <summary>get_ui in Play Mode: it reads inside a game frame, so the call has to be waited for.</summary>
        static IEnumerator GetUiAsync(JObject args, System.Action<string> use)
        {
            var task = UiToolInvoker.Invoke("get_ui", args);
            using (MainThread.KeepAwake())
            {
                var clock = Stopwatch.StartNew();
                while (!task.IsCompleted && clock.ElapsedMilliseconds < 20000) yield return null;
            }
            Assert.That(task.IsCompleted && !task.IsFaulted, Is.True, task.Exception?.ToString());
            use(UiToolInvoker.Text(task.Result));
        }

        static string GetUi(JObject args = null)
        {
            var task = UiToolInvoker.Invoke("get_ui", args);
            Assert.That(task.IsCompleted && !task.IsFaulted, Is.True, task.Exception?.ToString());
            return UiToolInvoker.Text(task.Result);
        }

        static string Line(string output, string start)
        {
            var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(start + " "));
            Assert.That(line, Is.Not.Null, $"no line starting with '{start}' in:\n{output}");
            return line;
        }

        static IEnumerator Simulate(string json, System.Action<bool, string> check)
        {
            var task = UiToolInvoker.Invoke("simulate_input", JObject.Parse(json));
            using (MainThread.KeepAwake())
            {
                var clock = Stopwatch.StartNew();
                while (!task.IsCompleted && clock.ElapsedMilliseconds < 60000) yield return null;
            }
            Assert.That(task.IsCompleted && !task.IsFaulted, Is.True, task.Exception?.ToString());
            check(task.Result.IsError, UiToolInvoker.Text(task.Result));
        }

        [UnityTest]
        public IEnumerator ReadsADocumentInEditMode()
        {
            LogAssert.ignoreFailingMessages = true;
            var document = Document("EditMenu");
            var settings = document.panelSettings;
            try
            {
                Place(document.rootVisualElement, new Button { text = "Go" }, "go", 10, 20, 100, 40);
                yield return WaitForLayout(document);
                var output = GetUi();
                Assert.That(output, Does.Contain("Edit Mode").And.Contain("element ids: \"EditMenu//<path>\""));
                Assert.That(Line(output, "#go"), Is.EqualTo("#go Button 10,20,100,40 \"Go\""));
            }
            finally
            {
                Object.DestroyImmediate(document.gameObject);
                Object.DestroyImmediate(settings);
            }
        }

        [UnityTest]
        public IEnumerator ReadsAndDrivesADocument()
        {
            // UI Toolkit warns that a PanelSettings without a theme will not look right; looks do not matter here.
            LogAssert.ignoreFailingMessages = true;
            yield return new EnterPlayMode();
            LogAssert.ignoreFailingMessages = true;
            yield return DocumentScenario();
            Assert.That(_scenarioDone, Is.True, "the scenario ran to its end");
            yield return new ExitPlayMode();
        }

#if KENSEI_MCP_UGUI
        /// <summary>
        /// The live sequence that went wrong: read, change the Game view's size, read again, in Edit Mode. Canvases with
        /// a CanvasScaler and UI Toolkit panels follow a new size only when the Game view draws. A batch-mode Editor
        /// gets there on its next ticks, which is why waiting looked like enough here; a windowed Editor that is
        /// unfocused or covered does not draw, and stayed on the old layout for minutes. So the second read is made
        /// with no Editor tick in between and has to answer at once, laid out for the new size.
        /// </summary>
        [UnityTest]
        public IEnumerator AResizeBetweenTwoReadsLeavesNothingStale()
        {
            if (!Application.isBatchMode) Assert.Ignore("opens, resizes and closes Game views: only where nobody's window layout is at stake");
            LogAssert.ignoreFailingMessages = true;
            var hadView = GameViewApi.MainView() != null;
            var view = GameViewApi.OpenGameView();
            var selected = GameViewApi.SelectedIndex(view);

            var canvas = new GameObject("StaleCanvas", typeof(RectTransform), typeof(Canvas), typeof(UnityEngine.UI.GraphicRaycaster)).GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = canvas.gameObject.AddComponent<UnityEngine.UI.CanvasScaler>();
            scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1080, 1920);
            scaler.matchWidthOrHeight = 0;
            UiTestKit.Button(canvas, "BtnOk", 100, 300, 400, 150);

            var document = Document("StaleDoc");
            var settings = document.panelSettings;
            settings.scaleMode = PanelScaleMode.ScaleWithScreenSize;
            settings.referenceResolution = new Vector2Int(1080, 1920);
            settings.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
            settings.match = 0;
            Place(document.rootVisualElement, new Button { text = "Go" }, "uitk-button", 100, 300, 400, 150);

            // Both buttons sit at 100,300 400x150 in a 1080-wide reference, so both are at that times width/1080 on screen.
            void Check(string state, Vector2Int? expected)
            {
                var task = UiToolInvoker.Invoke("get_ui", new JObject { ["audit"] = true, ["minTouchSize"] = 1 });
                Assert.That(task.IsCompleted && !task.IsFaulted, Is.True, $"{state}: get_ui answers without waiting for the Editor to tick or draw");
                var output = UiToolInvoker.Text(task.Result);
                var screen = UiScreen.Size;
                if (expected.HasValue) Assert.That(screen, Is.EqualTo(expected.Value), state);
                var scale = screen.x / 1080f;
                Assert.That(output, Does.StartWith($"Game view {screen.x}x{screen.y} px, Edit Mode."), state);
                Assert.That(output, Does.Not.Contain("STALE").And.Not.Contain("[off-screen]"), $"{state}:\n{output}");
                Assert.That(canvas.scaleFactor, Is.EqualTo(scale).Within(0.002f), $"{state}: the canvas scaler has run for this size");
                foreach (var name in new[] { "BtnOk", "#uitk-button" })
                {
                    var rect = UiTestKit.RectOf(output, name);
                    var wanted = new[] { 100 * scale, 300 * scale, 400 * scale, 150 * scale };
                    for (var i = 0; i < 4; i++) Assert.That(rect[i], Is.EqualTo(wanted[i]).Within(1.01f), $"{state}: {name} rect[{i}] in\n{output}");
                }
                Assert.That(output, Does.Contain("Audit: no findings"), $"{state}:\n{output}");
            }

            try
            {
                yield return WaitForLayout(document);
                Check("settled", null);
                var first = UiScreen.Size;

                var other = GameViewApi.Entries().First(e => e.Kind == GameViewSizeKind.Fixed && e.Width != first.x && e.Width * 9 == e.Height * 16);
                GameViewApi.Select(view, other.Index);
                Assert.That(UguiReader.LayoutIsCurrent(), Is.False, "the canvas is still scaled for the old size");
                Assert.That(UitkReader.IsLaidOut(document, UiScreen.Size), Is.False, "and so is the panel");
                Check($"just resized to {other.DisplayText}", new Vector2Int(other.Width, other.Height));
                Assert.That(UguiReader.LayoutIsCurrent() && UitkReader.IsLaidOut(document, UiScreen.Size), Is.True);

                GameViewApi.Select(view, selected);
                Check("just resized back", first);

                for (var open = GameViewApi.MainView(); open != null; open = GameViewApi.MainView()) open.Close();
                view = null;
                Check("Game view just closed", null);
            }
            finally
            {
                if (view != null) GameViewApi.Select(view, selected);
                Object.DestroyImmediate(canvas.gameObject);
                Object.DestroyImmediate(document.gameObject);
                Object.DestroyImmediate(settings);
                if (hadView) GameViewApi.OpenGameView();
                else for (var open = GameViewApi.MainView(); open != null; open = GameViewApi.MainView()) open.Close();
            }
        }

        [UnityTest]
        public IEnumerator DrivesADocumentThroughTheEventSystem()
        {
            LogAssert.ignoreFailingMessages = true;
            yield return new EnterPlayMode();
            LogAssert.ignoreFailingMessages = true;
            yield return EventSystemScenario();
            Assert.That(_scenarioDone, Is.True, "the scenario ran to its end");
            yield return new ExitPlayMode();
        }

        /// <summary>
        /// With an EventSystem in the scene a panel takes its input as a raycast hit, through its PanelEventHandler: the
        /// UI events path reaches it like any uGUI object, and the pointer ids it is given must stay in the range the
        /// panel reads as fingers however long the sequence is.
        /// </summary>
        static IEnumerator EventSystemScenario()
        {
            _scenarioDone = false;
            Received.Clear();
            new GameObject("EventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
            var document = Document("Menu");
            var root = document.rootVisualElement;
            Place(root, new Button(() => Received.Add("play")) { text = "Play" }, "play", 20, 30, 120, 40);
            Place(root, new Button(() => Received.Add("quit")) { text = "Quit" }, "quit", 20, 100, 120, 40);
            yield return WaitForLayout(document);
            // The EventSystem picks its input module and the panel registers its raycaster over the first frames.
            for (var i = 0; i < 5; i++) yield return null;

            string ui = null;
            yield return GetUiAsync(null, text => ui = text);
            Assert.That(Line(ui, "#play"), Is.EqualTo("#play Button 20,30,120,40 \"Play\""), "the EventSystem's raycast lands on the panel");

            yield return Simulate("{\"action\":\"tap\",\"target\":\"Menu//#play\",\"via\":\"uiEvents\"}", (isError, text) =>
            {
                Assert.That(isError, Is.False, text);
                Assert.That(text, Does.Contain("1. tap Menu//#play at 80,50 → ").And.Contain("(PanelEventHandler)"), text);
            });
            Assert.That(Received, Is.EqualTo(new[] { "play" }));

            // Fourteen taps with key steps between them: step numbers run to 28, pointer ids must not.
            Received.Clear();
            var steps = string.Join(",", Enumerable.Range(0, 14).Select(i =>
                "{\"action\":\"key\",\"key\":\"f5\",\"frames\":1},{\"action\":\"tap\",\"target\":\"Menu//#" + (i % 2 == 0 ? "play" : "quit") + "\",\"frames\":1}"));
            yield return Simulate("{\"action\":\"sequence\",\"via\":\"uiEvents\",\"steps\":[" + steps + "]}", (isError, text) => Assert.That(isError, Is.False, text));
            Assert.That(Received, Is.EqualTo(Enumerable.Range(0, 14).Select(i => i % 2 == 0 ? "play" : "quit")));
            _scenarioDone = true;
        }
#endif

        // In its own method: a test's closure does not survive the domain reload of EnterPlayMode.
        static IEnumerator DocumentScenario()
        {
            _scenarioDone = false;
            Received.Clear();

            var document = Document("Menu");
            var root = document.rootVisualElement;
            var panel = Place(root, new VisualElement(), "panel", 20, 30, 400, 300);
            panel.style.backgroundColor = Color.gray;
            var play = Place(panel, new Button(() => Received.Add("play")) { text = "Play" }, "play", 10, 20, 120, 40);
            Place(panel, new Label("Settings"), "title", 10, 80, 200, 30);
            var sound = Place(panel, new Toggle("Sound") { value = true }, "sound", 10, 120, 200, 30);
            var first = Place(panel, new Button(() => Received.Add("first")) { text = "One" }, "", 10, 170, 60, 30);
            Place(panel, new Button(() => Received.Add("second")) { text = "Two" }, "", 80, 170, 60, 30);
            var covered = Place(panel, new Button(() => Received.Add("covered")) { text = "Hidden" }, "covered", 10, 220, 120, 40);
            var cover = Place(panel, new VisualElement(), "cover", 0, 210, 200, 60);
            cover.style.backgroundColor = new Color(0, 0, 0, 0.5f);
            var disabled = Place(panel, new Button { text = "Off" }, "off", 250, 20, 100, 40);
            disabled.SetEnabled(false);
            Place(panel, new VisualElement(), "empty", 300, 100, 20, 20);
            var items = new List<string> { "Alpha", "Beta", "Gamma" };
            Place(panel, new ListView(items, 20, () => new Label(), (element, index) => ((Label)element).text = items[index]), "rows", 230, 140, 150, 120);
            yield return WaitForLayout(document);
            // A collection view makes its rows once it has a size.
            for (var i = 0; i < 10; i++) yield return null;

            string output = null;
            yield return GetUiAsync(null, text => output = text);
            var id = document.gameObject.GetInstanceID();
            Assert.That(output, Does.Contain($"UIDocument Menu #{id} (").And.Contain("element ids: \"Menu//<path>\""));
            Assert.That(Line(output, "#panel"), Is.EqualTo("#panel VisualElement 20,30,400,300"));
            Assert.That(Line(output, "#play"), Is.EqualTo("#play Button 30,50,120,40 \"Play\""));
            Assert.That(Line(output, "#title"), Is.EqualTo("#title Label 30,110,200,30 \"Settings\""));
            Assert.That(Line(output, "#sound"), Is.EqualTo("#sound Toggle 30,150,200,30 \"Sound\" on"));
            Assert.That(Line(output, "#panel/Button[0]"), Is.EqualTo("#panel/Button[0] Button 30,200,60,30 \"One\""), "unnamed elements are addressed by position");
            Assert.That(Line(output, "#panel/Button[1]"), Does.Contain("Button 100,200,60,30 \"Two\""));
            Assert.That(Line(output, "#off"), Does.EndWith("\"Off\" [disabled]"));
            Assert.That(Line(output, "#covered"), Does.EndWith("[blocked by Menu//#cover]"));
            Assert.That(output, Does.Not.Contain("#empty"), "an element that shows nothing is not listed");
            Assert.That(output.Split('\n').First(l => l.Contains("#play ")), Does.StartWith("    #play"), "indented under its panel");

            // The rows of a collection view are listed, and the path printed for one leads back to it. (A ListView has
            // no content container, so its logical children are empty: the rows hang in its physical hierarchy.)
            string rows = null;
            yield return GetUiAsync(new JObject { ["root"] = "Menu//#rows" }, text => rows = text);
            Assert.That(rows, Does.Contain("\"Alpha\"").And.Contain("\"Beta\"").And.Contain("\"Gamma\""), rows);
            var betaLine = rows.Split('\n').Select(l => l.Trim()).First(l => l.Contains(" Label ") && l.Contains("\"Beta\""));
            var betaPath = betaLine.Substring(0, betaLine.IndexOf(" Label ", System.StringComparison.Ordinal));
            Assert.That(betaPath, Does.StartWith("#rows/"), betaLine);
            Assert.That((UitkReader.Resolve("Menu//" + betaPath).element as Label)?.text, Is.EqualTo("Beta"), betaPath);
            Assert.That(UitkReader.Content(new VisualElement { name = "plain" }), Is.Empty);

            // Filters and the audit work on document elements too.
            string scoped = null, byDocument = null, audit = null;
            yield return GetUiAsync(new JObject { ["root"] = "Menu//#panel", ["interactableOnly"] = true, ["nameFilter"] = "play" }, text => scoped = text);
            Assert.That(scoped, Does.Contain("#play Button").And.Not.Contain("#title").And.Not.Contain("#covered"));
            yield return GetUiAsync(new JObject { ["root"] = "Menu", ["interactableOnly"] = true }, text => byDocument = text);
            Assert.That(byDocument, Does.Contain("#play Button").And.Contain("#sound Toggle"));
            yield return GetUiAsync(new JObject { ["audit"] = true, ["minTouchSize"] = 35 }, text => audit = text);
            Assert.That(audit, Does.Contain("Menu//#covered Button at 90,270: blocked by Menu//#cover"));
            Assert.That(audit, Does.Contain("Menu//#panel/Button[0] Button: hit area 60x30 px"));
            Assert.That(audit, Does.Not.Contain("Menu//#play Button: hit area"));

            // Ids resolve back to the centre of the element.
            Assert.That(UiTool.TapPoint("Menu//#play", "target"), Is.EqualTo((new Vector2(90, 70), "Menu//#play")));
            Assert.That(UiTool.TapPoint("Menu//#panel/Button[1]", "target").point, Is.EqualTo(new Vector2(130, 215)));
            Assert.That(UitkReader.Resolve("Menu//#panel/Button[0]").element, Is.SameAs(first));
            Assert.That(() => UiTool.TapPoint("Menu//#nope", "target"), Throws.TypeOf<ToolException>().With.Message.Contains("no element '#nope'"));
            Assert.That(() => UiTool.TapPoint("Nowhere//#play", "target"), Throws.TypeOf<ToolException>().With.Message.Contains("No object 'Nowhere'"));

            // Without an EventSystem, the UI events path sends pointer events to the panel itself.
            yield return Simulate("{\"action\":\"tap\",\"target\":\"Menu//#play\",\"via\":\"uiEvents\"}", (isError, text) =>
            {
                Assert.That(isError, Is.False, text);
                Assert.That(text, Does.Contain("1. tap Menu//#play at 90,70 → #play (Button) (UI Toolkit)"));
            });
            Assert.That(Received, Is.EqualTo(new[] { "play" }));

            yield return Simulate("{\"action\":\"tap\",\"target\":\"Menu//#panel/Button[1]\",\"via\":\"uiEvents\"}", (isError, text) => Assert.That(isError, Is.False, text));
            Assert.That(Received, Is.EqualTo(new[] { "play", "second" }));

            // A covered button does not get the tap; the result says what did.
            yield return Simulate("{\"action\":\"tap\",\"target\":\"Menu//#covered\",\"via\":\"uiEvents\"}", (isError, text) =>
                Assert.That(text, Does.Contain("→ #cover (VisualElement) (UI Toolkit)")));
            Assert.That(Received, Has.Count.EqualTo(2));
            Assert.That(sound.value && covered.enabledSelf && play.enabledSelf, Is.True);

#if KENSEI_MCP_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            // Through the Input System, a document reads the virtual touchscreen like any other pointer.
            Received.Clear();
            yield return Simulate("{\"action\":\"tap\",\"target\":\"Menu//#play\"}", (isError, text) =>
            {
                Assert.That(isError, Is.False, text);
                Assert.That(text, Does.StartWith("simulate_input via Input System (virtual Touchscreen)"));
                Assert.That(text, Does.Contain("1. tap Menu//#play at 90,70 → #play (Button) (UI Toolkit)"));
            });
            Assert.That(Received, Is.EqualTo(new[] { "play" }));
#endif
            _scenarioDone = true;
        }
    }
}
#endif
