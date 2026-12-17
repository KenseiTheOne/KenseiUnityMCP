#if KENSEI_MCP_UGUI
using System.Collections;
using System.Linq;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace Kensei.UnityMcp.Tests
{
    /// <summary>
    /// get_ui in Edit Mode: screen rects for the three canvas modes and a scaler, pointer checks from geometry, the
    /// filters, and each audit rule with a case that must be reported and one that must not.
    /// </summary>
    public class UiToolTests
    {
        UiTestKit _kit;

        [SetUp]
        public void SetUp() => _kit = new UiTestKit();

        [TearDown]
        public void TearDown() => _kit.Dispose();

        static JObject Audit(int minTouchSize = 1) => new JObject { ["audit"] = true, ["minTouchSize"] = minTouchSize };

        // ------------------------------------------------------------------ rects

        [Test]
        public void HeaderStatesTheGameViewSizeAndTheConvention()
        {
            var canvas = _kit.Canvas("HudCanvas");
            UiTestKit.Image(canvas, "Panel", 0, 0, 50, 50);
            var output = UiTestKit.GetUi();
            var screen = UiTestKit.Screen;
            Assert.That(output, Does.StartWith($"Game view {screen.x}x{screen.y} px, Edit Mode. Rects: x,y,w,h in Game view pixels, origin top-left, y down."));
            Assert.That(output, Does.Contain("1 elements, 0 interactable"));
            Assert.That(output, Does.Contain($"Canvas HudCanvas #{canvas.gameObject.GetInstanceID()} (overlay)"));
        }

        [Test]
        public void OverlayCanvasRectsAreMeasuredFromTheTopLeftCorner()
        {
            var canvas = _kit.Canvas("HudCanvas");
            var image = UiTestKit.Image(canvas, "Panel", 10, 20, 100, 50);
            var output = UiTestKit.GetUi();
            Assert.That(UiTestKit.RectOf(output, "Panel"), Is.EqualTo(new[] { 10, 20, 100, 50 }));
            Assert.That(UiTestKit.Line(output, "Panel"), Does.StartWith($"Panel #{image.gameObject.GetInstanceID()} Image 10,20,100,50"));

            // Anchored to the bottom-right corner: the rect ends at the Game view size.
            var corner = UiTestKit.Image(canvas, "Corner", 0, 0, 30, 40).rectTransform;
            corner.anchorMin = corner.anchorMax = corner.pivot = new Vector2(1, 0);
            corner.anchoredPosition = Vector2.zero;
            var screen = UiTestKit.Screen;
            Assert.That(UiTestKit.RectOf(UiTestKit.GetUi(), "Corner"), Is.EqualTo(new[] { screen.x - 30, screen.y - 40, 30, 40 }));
        }

        /// <summary>
        /// The header size, the rects, the audit and the tap points have one source: what the canvases are laid out
        /// for. That has to hold with no Game view open (the engine keeps the last size, Handles reports a 640x480
        /// default), right after one is opened, and right after its resolution changes (canvases follow a repaint
        /// later) — whatever state an earlier fixture left behind.
        /// </summary>
        [UnityTest]
        public IEnumerator SizeRectsAndTapPointsAgreeWhateverTheGameViewDoes()
        {
            if (!Application.isBatchMode) Assert.Ignore("closes, opens and resizes Game views: only where nobody's window layout is at stake");
            var hadView = GameViewApi.MainView() != null;
            var canvas = _kit.Canvas("ViewCanvas");
            var corner = UiTestKit.Button(canvas, "Corner", 0, 0, 30, 40);
            var cornerRect = (RectTransform)corner.transform;
            cornerRect.anchorMin = cornerRect.anchorMax = cornerRect.pivot = new Vector2(1, 0);
            cornerRect.anchoredPosition = Vector2.zero;
            UiTestKit.Button(canvas, "Top", 10, 10, 120, 40);

            string output = null;
            IEnumerator Check(string state, Vector2Int? expected)
            {
                yield return UiTestKit.GetUiAsync(Audit(), text => output = text);
                var screen = UiTestKit.Screen;
                if (expected.HasValue) Assert.That(screen, Is.EqualTo(expected.Value), state);
                Assert.That(canvas.pixelRect.size, Is.EqualTo(new Vector2(screen.x, screen.y)), $"{state}: the size is the one the canvas is laid out for");
                Assert.That(output, Does.StartWith($"Game view {screen.x}x{screen.y} px, Edit Mode."), state);
                Assert.That(output, Does.Not.Contain("still laid out for"), state);
                Assert.That(UiTestKit.RectOf(output, "Corner"), Is.EqualTo(new[] { screen.x - 30, screen.y - 40, 30, 40 }), state);
                Assert.That(UiTestKit.RectOf(output, "Top"), Is.EqualTo(new[] { 10, 10, 120, 40 }), state);
                Assert.That(UiTestKit.Line(output, "Top"), Does.EndWith("Button 10,10,120,40"), $"{state}: on screen and reachable");
                Assert.That(output, Does.Contain("Audit: no findings"), $"{state}: nothing is off-screen");
                Assert.That(UiTool.TapPoint("ViewCanvas/Corner", "target").point, Is.EqualTo(new Vector2(screen.x - 15, screen.y - 20)), state);
            }

            EditorWindow view = null;
            GameObject camera = null;
            var selected = -1;
            try
            {
                for (var open = GameViewApi.MainView(); open != null; open = GameViewApi.MainView()) open.Close();
                yield return null;
                yield return Check("no Game view", null);
                Assert.That(output, Does.Contain("No Game view is open"));
                // A camera picture is rendered at the same size, so get_ui's rects can be laid over it.
                var screen = UiTestKit.Screen;
                Assert.That(GameScreen.Size, Is.EqualTo(screen), "screenshot and record_frames use the size get_ui reports");
                Assert.That(GameViewTool.NoViewSize(), Does.Contain($" use {screen.x}×{screen.y}: the size the scene's canvases and cameras are laid out for"));
                camera = new GameObject("KxNoViewCamera", typeof(Camera)) { tag = "MainCamera" };
                var shot = FrameToolCalls.Start("screenshot", new JObject { ["maxSize"] = 8192, ["format"] = "png" });
                yield return FrameToolCalls.Finish(shot);
                Assert.That(FrameToolCalls.Text(shot.Result), Does.StartWith($"{screen.x}×{screen.y}, "), "the camera picture has get_ui's size");
                Object.DestroyImmediate(camera);

                view = GameViewApi.OpenGameView();
                yield return Check("a Game view just opened", null);
                Assert.That(output, Does.Not.Contain("No Game view is open"));
                Assert.That(UiTestKit.Screen, Is.EqualTo(Vector2Int.RoundToInt(Handles.GetMainGameViewSize())), "with a Game view open that is its render size");

                // A fixed resolution other than the current one: the canvases have not followed yet when get_ui is called.
                selected = GameViewApi.SelectedIndex(view);
                var current = UiTestKit.Screen;
                var other = GameViewApi.Entries().First(e => e.Kind == GameViewSizeKind.Fixed && (e.Width != current.x || e.Height != current.y));
                GameViewApi.Select(view, other.Index);
                yield return Check($"just resized to {other.DisplayText}", new Vector2Int(other.Width, other.Height));

                GameViewApi.Select(view, selected);
                yield return Check("resized back", current);
            }
            finally
            {
                if (camera != null) Object.DestroyImmediate(camera);
                if (view != null && selected >= 0) GameViewApi.Select(view, selected);
                if (!hadView)
                    for (var open = GameViewApi.MainView(); open != null; open = GameViewApi.MainView()) open.Close();
            }
        }

        [Test]
        public void CanvasScalerScalesRects()
        {
            var canvas = _kit.Canvas("ScaledCanvas");
            var scaler = canvas.gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 2;
            UiTestKit.Image(canvas, "Panel", 10, 20, 100, 50);
            Canvas.ForceUpdateCanvases();
            Assert.That(canvas.scaleFactor, Is.EqualTo(2f), "the scaler has been applied");
            var output = UiTestKit.GetUi();
            Assert.That(UiTestKit.RectOf(output, "Panel"), Is.EqualTo(new[] { 20, 40, 200, 100 }));
            Assert.That(output, Does.Contain("(overlay, scale 2)"));

            // Scale With Screen Size, matching width: a reference half as wide as the Game view doubles everything.
            var screen = UiTestKit.Screen;
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(screen.x / 4f, 100);
            scaler.matchWidthOrHeight = 0;
            scaler.enabled = false;
            scaler.enabled = true;
            Canvas.ForceUpdateCanvases();
            Assert.That(canvas.scaleFactor, Is.EqualTo(4f).Within(0.001f), "the scaler follows the Game view size");
            Assert.That(UiTestKit.RectOf(UiTestKit.GetUi(), "Panel"), Is.EqualTo(new[] { 40, 80, 400, 200 }));
        }

        [Test]
        public void ScreenSpaceCameraCanvasIsProjectedThroughItsCamera()
        {
            var camera = _kit.Camera("UiCamera");
            camera.orthographic = false;
            camera.transform.position = new Vector3(50, 60, -70);
            var canvas = _kit.Canvas("CameraCanvas", RenderMode.ScreenSpaceCamera);
            canvas.worldCamera = camera;
            canvas.planeDistance = 7;
            UiTestKit.Image(canvas, "Panel", 10, 20, 100, 50);
            Canvas.ForceUpdateCanvases();
            var output = UiTestKit.GetUi();
            Assert.That(UiTestKit.RectOf(output, "Panel"), Is.EqualTo(new[] { 10, 20, 100, 50 }));
            Assert.That(output, Does.Contain("(camera UiCamera)"));
        }

        [Test]
        public void WorldSpaceCanvasIsProjectedThroughItsEventCamera()
        {
            // An orthographic camera framed so that one world unit is one pixel, origin in the bottom-left corner.
            var screen = UiTestKit.Screen;
            var camera = _kit.Camera("WorldCamera");
            camera.orthographicSize = screen.y / 2f;
            camera.transform.position = new Vector3(screen.x / 2f, screen.y / 2f, -10);
            var canvas = _kit.Canvas("WorldCanvas", RenderMode.WorldSpace);
            canvas.worldCamera = camera;
            var rect = (RectTransform)canvas.transform;
            rect.pivot = Vector2.zero;
            rect.sizeDelta = new Vector2(200, 100);
            rect.position = new Vector3(100, 50, 0);
            UiTestKit.Image(canvas, "Panel", 10, 20, 60, 30);
            var output = UiTestKit.GetUi();
            // The canvas spans y 50..150 from the bottom, so its top edge is 150 px above the bottom of the view.
            Assert.That(UiTestKit.RectOf(output, "Panel"), Is.EqualTo(new[] { 110, screen.y - 150 + 20, 60, 30 }));
            Assert.That(output, Does.Contain("(world, seen by WorldCamera)"));

            // Half the size on screen once the canvas is scaled down.
            rect.localScale = new Vector3(0.5f, 0.5f, 1);
            Assert.That(UiTestKit.RectOf(UiTestKit.GetUi(), "Panel"), Is.EqualTo(new[] { 105, screen.y - 100 + 10, 30, 15 }));
        }

        // ------------------------------------------------------------------ elements

        [Test]
        public void ListsTypesTextStateAndNesting()
        {
            var canvas = _kit.Canvas("MenuCanvas");
            var panel = UiTestKit.Image(canvas, "Panel", 0, 0, 300, 300);
            var play = UiTestKit.Button(panel, "Play", 10, 10, 120, 40);
            UiTestKit.Text(play, "Label", "Start game", 0, 0, 120, 40);
            var buy = UiTestKit.Button(panel, "Buy", 10, 60, 120, 40);
            buy.interactable = false;
            var toggle = UiTestKit.Image(panel, "Sound", 10, 110, 40, 40).gameObject.AddComponent<Toggle>();
            toggle.isOn = true;
            var slider = UiTestKit.Image(panel, "Volume", 10, 160, 200, 40).gameObject.AddComponent<Slider>();
            slider.value = 0.25f;
            UiTestKit.Text(panel, "Title", "A title that is clearly longer than sixty characters, to be cut in the listing", 10, 210, 280, 80);
            UiTestKit.Image(panel, "Hidden", 150, 10, 20, 20).gameObject.SetActive(false);

            var output = UiTestKit.GetUi();
            Assert.That(output, Does.Contain("7 elements, 4 interactable"));
            Assert.That(UiTestKit.Line(output, "Play"), Does.Match(@"^Play #-?\d+ Button 10,10,120,40 ""Start game""$"), "a control takes the text inside it");
            Assert.That(UiTestKit.Line(output, "Label"), Does.Contain(" Text 10,10,120,40 \"Start game\""));
            Assert.That(UiTestKit.Line(output, "Buy"), Does.EndWith("Button 10,60,120,40 [disabled]"));
            Assert.That(UiTestKit.Line(output, "Sound"), Does.EndWith("Toggle 10,110,40,40 on"));
            Assert.That(UiTestKit.Line(output, "Volume"), Does.EndWith("Slider 10,160,200,40 value=0.25"));
            Assert.That(UiTestKit.Line(output, "Title"), Does.EndWith("\"A title that is clearly longer than sixty characters, to be …\""));
            Assert.That(output, Does.Not.Contain("Hidden"));

            var lines = output.Split('\n');
            Assert.That(lines.First(l => l.Contains("Panel #")), Does.StartWith("  Panel"), "elements are indented under their canvas");
            Assert.That(lines.First(l => l.Contains("Play #")), Does.StartWith("    Play"));
            Assert.That(lines.First(l => l.Contains("Label #")), Does.StartWith("      Label"));
        }

        [Test]
        public void ReportsWhatBlocksAControl()
        {
            var canvas = _kit.Canvas("PopupCanvas");
            var play = UiTestKit.Button(canvas, "Play", 10, 10, 120, 40);
            var free = UiTestKit.Button(canvas, "Free", 10, 100, 120, 40);
            var cover = UiTestKit.Image(canvas, "Cover", 0, 0, 200, 60);

            var output = UiTestKit.GetUi();
            Assert.That(UiTestKit.Line(output, "Play"), Does.EndWith($"[blocked by Cover #{cover.gameObject.GetInstanceID()}]"));
            Assert.That(UiTestKit.Line(output, "Free"), Does.EndWith("Button 10,100,120,40"), "nothing is over it");

            // Drawn before the button, the same image is behind it.
            cover.transform.SetAsFirstSibling();
            Assert.That(UiTestKit.Line(UiTestKit.GetUi(), "Play"), Does.EndWith("Button 10,10,120,40"));

            // On top again, but no longer a raycast target.
            cover.transform.SetAsLastSibling();
            cover.raycastTarget = false;
            Assert.That(UiTestKit.Line(UiTestKit.GetUi(), "Play"), Does.EndWith("Button 10,10,120,40"));

            // A canvas with a higher sorting order wins over hierarchy order.
            var top = _kit.Canvas("TopCanvas");
            top.sortingOrder = 5;
            var shade = UiTestKit.Image(top, "Shade", 0, 0, 200, 200);
            output = UiTestKit.GetUi();
            Assert.That(UiTestKit.Line(output, "Play"), Does.EndWith($"[blocked by Shade #{shade.gameObject.GetInstanceID()}]"));
            Assert.That(UiTestKit.Line(output, "Free"), Does.EndWith($"[blocked by Shade #{shade.gameObject.GetInstanceID()}]"));
            Assert.That(play.gameObject.activeSelf && free.gameObject.activeSelf, Is.True);
        }

        [Test]
        public void ReportsControlsThatNoPointerReaches()
        {
            var canvas = _kit.Canvas("NoRaycasterCanvas", raycaster: false);
            UiTestKit.Button(canvas, "Dead", 10, 10, 120, 40);
            var output = UiTestKit.GetUi();
            Assert.That(output, Does.Contain("no GraphicRaycaster: takes no pointer input"));
            Assert.That(UiTestKit.Line(output, "Dead"), Does.Contain($"[canvas NoRaycasterCanvas #{canvas.gameObject.GetInstanceID()} has no GraphicRaycaster]"));

            var live = _kit.Canvas("LiveCanvas");
            var ghost = UiTestKit.Button(live, "Ghost", 10, 100, 120, 40);
            ghost.GetComponent<Image>().raycastTarget = false;
            var background = UiTestKit.Image(live, "Background", 0, 0, 300, 300);
            background.transform.SetAsFirstSibling();
            output = UiTestKit.GetUi();
            Assert.That(UiTestKit.Line(output, "Ghost"),
                Does.EndWith($"[not a raycast target here: the pointer goes to Background #{background.gameObject.GetInstanceID()}]"));

            var screen = UiTestKit.Screen;
            UiTestKit.Button(live, "Away", screen.x + 50, 10, 120, 40);
            Assert.That(UiTestKit.Line(UiTestKit.GetUi(), "Away"), Does.EndWith("[off-screen]"));
        }

        [Test]
        public void ChildGraphicsCountAsTheirControl()
        {
            var canvas = _kit.Canvas("IconCanvas");
            var button = UiTestKit.Button(canvas, "Icon", 10, 10, 100, 100);
            // The centre of the button is covered by its own child: the press still bubbles up to the button.
            UiTestKit.Image(button, "Glyph", 20, 20, 60, 60);
            Assert.That(UiTestKit.Line(UiTestKit.GetUi(), "Icon"), Does.EndWith("Button 10,10,100,100"));
        }

        [Test]
        public void ANestedCanvasThatIsDisabledHidesWhatIsUnderIt()
        {
            var canvas = _kit.Canvas("PanelCanvas");
            UiTestKit.Button(canvas, "Fire", 10, 10, 120, 40);
            // The usual way to hide a panel: its own Canvas, switched off, on a GameObject that stays active.
            var popup = UiTestKit.Image(canvas, "Popup", 0, 0, 300, 300);
            var nested = popup.gameObject.AddComponent<Canvas>();
            popup.gameObject.AddComponent<GraphicRaycaster>();
            var close = UiTestKit.Button(popup, "Close", 10, 10, 120, 40);
            nested.enabled = false;

            var output = UiTestKit.GetUi(Audit());
            Assert.That(output, Does.Contain("1 elements, 1 interactable").And.Not.Contain("Close #").And.Not.Contain("Popup #"));
            Assert.That(UiTestKit.Line(output, "Fire"), Does.EndWith("Button 10,10,120,40"), "nothing hidden blocks it");
            Assert.That(output, Does.Contain("Audit: no findings"));
            Assert.That(() => UiTool.TapPoint("PanelCanvas/Popup/Close", "target"),
                Throws.TypeOf<ToolException>().With.Message.Contains($"is under canvas Popup #{popup.gameObject.GetInstanceID()}, whose Canvas component is disabled"));

            // An enabled canvas further down is drawn again.
            var inner = UiTestKit.Image(popup, "Inner", 200, 200, 80, 80);
            inner.gameObject.AddComponent<Canvas>();
            output = UiTestKit.GetUi();
            Assert.That(output, Does.Contain("Inner #").And.Not.Contain("Close #"));

            // Shown: the panel is listed and now does cover the button.
            nested.enabled = true;
            output = UiTestKit.GetUi();
            Assert.That(output, Does.Contain("Close #").And.Contain("Popup #"));
            Assert.That(UiTestKit.Line(output, "Fire"), Does.Contain("[blocked by "));
            Assert.That(UiTool.TapPoint("PanelCanvas/Popup/Close", "target").point, Is.EqualTo(new Vector2(70, 30)));
            Assert.That(close.isActiveAndEnabled, Is.True);
        }

        [Test]
        public void StockControlsWithoutAGraphicOnTheirRootAreNotInvisible()
        {
            var canvas = _kit.Canvas("StockCanvas");
            var resources = new DefaultControls.Resources();
            void Add(GameObject control, float x, float y)
            {
                var rect = (RectTransform)control.transform;
                rect.SetParent(canvas.transform, false);
                rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
                rect.anchoredPosition = new Vector2(x, -y);
            }
            Add(DefaultControls.CreateSlider(resources), 10, 10);
            Add(DefaultControls.CreateToggle(resources), 10, 50);
            Add(DefaultControls.CreateButton(resources), 10, 90);
            Add(DefaultControls.CreateScrollView(resources), 200, 10);
            // A button on an empty parent, drawn by a child.
            var bare = UiTestKit.Rect(canvas, "Bare", 10, 140, 100, 40).gameObject.AddComponent<Button>();
            UiTestKit.Image(bare, "Face", 0, 0, 100, 40);
            // Transparent on purpose is still worth a flag.
            UiTestKit.Button(canvas, "Hotspot", 10, 200, 100, 40).GetComponent<Image>().color = Color.clear;
            Canvas.ForceUpdateCanvases();

            var output = UiTestKit.GetUi();
            foreach (var name in new[] { "Slider", "Toggle", "Button", "Scroll View", "Bare" })
            {
                var line = UiTestKit.Line(output, name);
                Assert.That(line, Does.Not.Contain("[invisible]"), line);
                Assert.That(line, Does.Not.Contain("[blocked").And.Not.Contain("raycast"), "a stock control takes the pointer through its children: " + line);
            }
            Assert.That(UiTestKit.Line(output, "Slider"), Does.Match(@"^Slider #-?\d+ Slider 10,10,160,20 value=0$"));
            Assert.That(UiTestKit.Line(output, "Toggle"), Does.Contain(" Toggle 10,50,160,20 ").And.EndWith(" on"));
            Assert.That(UiTestKit.Line(output, "Scroll View"), Does.Contain(" ScrollRect 200,10,200,200"));
            Assert.That(UiTestKit.Line(output, "Hotspot"), Does.EndWith("[invisible]"));
        }

        [Test]
        public void ScrollbarsThatARunningScrollViewHidesAreNotRead()
        {
            var canvas = _kit.Canvas("ScrollCanvas");
            var view = DefaultControls.CreateScrollView(new DefaultControls.Resources());
            var rect = (RectTransform)view.transform;
            rect.SetParent(canvas.transform, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
            rect.anchoredPosition = new Vector2(10, -10);
            var scroll = view.GetComponent<ScrollRect>();
            scroll.horizontal = false;
            // A row that reaches down to where the horizontal bar is drawn outside Play Mode.
            UiTestKit.Button(scroll.content, "Item4", 10, 150, 140, 40);
            Canvas.ForceUpdateCanvases();
            Assert.That(scroll.horizontalScrollbar.gameObject.activeInHierarchy, Is.True, "outside Play Mode the bar is there");

            // Vertical: the stock content (300) is taller than the view (200), so that bar stays; horizontal is switched off.
            var output = UiTestKit.GetUi(Audit());
            Assert.That(output, Does.Not.Contain("Scrollbar Horizontal").And.Contain("Scrollbar Vertical #"));
            Assert.That(UiTestKit.Findings(output, "overlap"), Is.Empty, "a bar the game never shows overlaps nothing");
            Assert.That(scroll.horizontalScrollbar.gameObject.activeSelf, Is.True, "reading changes nothing");

            // Switched on but hiding itself, with content no wider than the view: still not there in the game.
            scroll.horizontal = true;
            Assert.That(UiTestKit.GetUi(), Does.Not.Contain("Scrollbar Horizontal"));

            // Content wider than the view: now the game shows it, and so does the reading (overlap included).
            scroll.content.sizeDelta = new Vector2(200, scroll.content.sizeDelta.y);
            output = UiTestKit.GetUi(Audit());
            Assert.That(output, Does.Contain("Scrollbar Horizontal #"));
            Assert.That(UiTestKit.Findings(output, "overlap"), Has.Some.Contain("Item4 #").And.Some.Contain("Scrollbar Horizontal #"));

            // A permanent bar is hidden only with its axis.
            scroll.content.sizeDelta = new Vector2(0, scroll.content.sizeDelta.y);
            scroll.horizontalScrollbarVisibility = ScrollRect.ScrollbarVisibility.Permanent;
            Assert.That(UiTestKit.GetUi(), Does.Contain("Scrollbar Horizontal #"));
            scroll.horizontal = false;
            Assert.That(UiTestKit.GetUi(), Does.Not.Contain("Scrollbar Horizontal"));

            Assert.That(UguiReader.ScrollbarIsHidden(true, ScrollRect.ScrollbarVisibility.AutoHide, 300, 200), Is.False);
            Assert.That(UguiReader.ScrollbarIsHidden(true, ScrollRect.ScrollbarVisibility.AutoHideAndExpandViewport, 200, 200), Is.True);
            Assert.That(UguiReader.ScrollbarIsHidden(false, ScrollRect.ScrollbarVisibility.AutoHide, 300, 200), Is.True);
            Assert.That(UguiReader.ScrollbarIsHidden(true, ScrollRect.ScrollbarVisibility.Permanent, 100, 200), Is.False);
            Assert.That(UguiReader.ScrollbarIsHidden(false, ScrollRect.ScrollbarVisibility.Permanent, 300, 200), Is.True);
        }

        [UnityTest]
        public IEnumerator ACanvasThatCannotBeBroughtUpToDateIsMarkedStaleAndKeptOutOfTheAudit()
        {
            // What a windowed Editor that is not drawing shows after the Game view changed size: Unity has resized the
            // canvas rect at once, with the scale factor of the old size. Rect × scale agrees with the pixel rect, and
            // every position inside is wrong. Normally get_ui makes the scaler run (the resize test covers that); here
            // the scale is changed behind the scaler's back, which it does not notice, to get a canvas that stays stale.
            var screen = UiTestKit.Screen;
            var canvas = _kit.Canvas("ScaledCanvas");
            var scaler = canvas.gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(screen.x / 2f, screen.y / 2f);
            UiTestKit.Button(canvas, "BtnOk", 10, 30, 40, 15);
            // On screen at the right scale, far outside at the stale one.
            UiTestKit.Button(canvas, "Edge", screen.x / 2f - 50, 10, 40, 15);
            Canvas.ForceUpdateCanvases();
            Assert.That(canvas.scaleFactor, Is.EqualTo(2f).Within(0.001f));
            var output = UiTestKit.GetUi(Audit());
            Assert.That(UiTestKit.RectOf(output, "BtnOk"), Is.EqualTo(new[] { 20, 60, 80, 30 }));
            Assert.That(output, Does.Contain("(overlay, scale 2)").And.Not.Contain("STALE").And.Contain("Audit: no findings"));

            canvas.scaleFactor = 4;
            var canvasRect = ((RectTransform)canvas.transform).rect.size;
            Assert.That(canvasRect.x * canvas.scaleFactor, Is.EqualTo(screen.x).Within(1f), "the stale state: the canvas rect fits the screen at the wrong scale");
            Assert.That(UguiReader.LayoutIsCurrent(), Is.False, "and it is recognised from the scaler's settings");

            yield return UiTestKit.GetUiAsync(Audit(), text => output = text);
            Assert.That(output, Does.Contain("scale 4, STALE: still laid out for another Game view size"), output);
            Assert.That(UiTestKit.Line(output, "Edge"), Does.EndWith("[off-screen]"), "listed as it is laid out");
            Assert.That(output, Does.Contain("Left out of the audit: 1 canvas(es)/document(s)"));
            Assert.That(output, Does.Contain("Audit: no findings"), "none of its positions are findings");

            // Once the scaler has run again, everything is as before.
            scaler.enabled = false;
            scaler.enabled = true;
            output = UiTestKit.GetUi(Audit());
            Assert.That(UiTestKit.RectOf(output, "BtnOk"), Is.EqualTo(new[] { 20, 60, 80, 30 }));
            Assert.That(output, Does.Not.Contain("STALE").And.Not.Contain("Left out of the audit").And.Contain("Audit: no findings"));

            // What the scaler computes, for each of its modes.
            scaler.referenceResolution = new Vector2(800, 600);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0;
            Assert.That(UguiReader.ExpectedScale(scaler, new Vector2(1600, 600)), Is.EqualTo(2f).Within(0.0001f));
            scaler.matchWidthOrHeight = 1;
            Assert.That(UguiReader.ExpectedScale(scaler, new Vector2(1600, 600)), Is.EqualTo(1f).Within(0.0001f));
            scaler.matchWidthOrHeight = 0.5f;
            Assert.That(UguiReader.ExpectedScale(scaler, new Vector2(1600, 600)), Is.EqualTo(Mathf.Sqrt(2f)).Within(0.0001f), "half way is the geometric mean");
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
            Assert.That(UguiReader.ExpectedScale(scaler, new Vector2(1600, 600)), Is.EqualTo(1f).Within(0.0001f));
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Shrink;
            Assert.That(UguiReader.ExpectedScale(scaler, new Vector2(1600, 600)), Is.EqualTo(2f).Within(0.0001f));
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 3;
            Assert.That(UguiReader.ExpectedScale(scaler, new Vector2(1600, 600)), Is.EqualTo(3f));
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPhysicalSize;
            Assert.That(UguiReader.ExpectedScale(scaler, new Vector2(1600, 600)), Is.Null, "depends on the screen's DPI");
        }

        // ------------------------------------------------------------------ filters

        [Test]
        public void FiltersNarrowTheListing()
        {
            var canvas = _kit.Canvas("FilterCanvas");
            var left = UiTestKit.Image(canvas, "LeftPanel", 0, 0, 200, 300);
            var right = UiTestKit.Image(canvas, "RightPanel", 200, 0, 200, 300);
            var ok = UiTestKit.Button(left, "OkButton", 10, 10, 100, 40);
            UiTestKit.Text(ok, "OkLabel", "Confirm", 0, 0, 100, 40);
            UiTestKit.Button(right, "CancelButton", 10, 10, 100, 40);
            UiTestKit.Text(right, "Note", "Nothing to confirm here", 10, 60, 180, 40);

            var interactable = UiTestKit.GetUi(new JObject { ["interactableOnly"] = true });
            Assert.That(interactable, Does.Contain("6 elements, 2 interactable; 2 listed"));
            Assert.That(interactable, Does.Contain("OkButton #").And.Contain("CancelButton #").And.Not.Contain("LeftPanel #").And.Not.Contain("Note #"));
            Assert.That(UiTestKit.Line(interactable, "OkButton"), Does.EndWith("\"Confirm\""), "the label survives without its Text line");
            Assert.That(interactable.Split('\n').First(l => l.Contains("OkButton #")), Does.StartWith("  OkButton"), "no indentation for parents that are not listed");

            var byPath = UiTestKit.GetUi(new JObject { ["root"] = "FilterCanvas/RightPanel" });
            Assert.That(byPath, Does.Contain("3 elements, 1 interactable"));
            Assert.That(byPath, Does.Contain("RightPanel #").And.Contain("CancelButton #").And.Contain("Note #").And.Not.Contain("OkButton"));
            var byId = UiTestKit.GetUi(new JObject { ["root"] = left.gameObject.GetInstanceID() });
            Assert.That(byId, Does.Contain("OkButton #").And.Not.Contain("CancelButton"));

            var byName = UiTestKit.GetUi(new JObject { ["nameFilter"] = "button" });
            Assert.That(byName, Does.Contain("OkButton #").And.Contain("CancelButton #").And.Not.Contain("Note #"));
            var byText = UiTestKit.GetUi(new JObject { ["nameFilter"] = "confirm" });
            Assert.That(byText, Does.Contain("OkButton #").And.Contain("OkLabel #").And.Contain("Note #").And.Not.Contain("CancelButton"), "text matches too");
            var byGlob = UiTestKit.GetUi(new JObject { ["nameFilter"] = "*Panel" });
            Assert.That(byGlob, Does.Contain("LeftPanel #").And.Contain("RightPanel #").And.Not.Contain("OkButton"));

            var limited = UiTestKit.GetUi(new JObject { ["limit"] = 2 });
            Assert.That(limited, Does.Contain("6 elements, 2 interactable; 2 listed"));
            Assert.That(limited, Does.Contain("… 4 more (raise limit"));
            Assert.That(limited, Does.Contain("LeftPanel #").And.Contain("OkButton #").And.Not.Contain("RightPanel #"));

            var none = UiTestKit.GetUi(new JObject { ["nameFilter"] = "NoSuchThing" });
            Assert.That(none, Does.Contain("6 elements, 2 interactable; 0 listed").And.Not.Contain("Canvas FilterCanvas"));
        }

        [Test]
        public void RejectsBadArguments()
        {
            Assert.That(() => UiTestKit.Invoke("get_ui", new JObject { ["limit"] = 0 }), Throws.TypeOf<InvalidParamsException>());
            Assert.That(() => UiTestKit.Invoke("get_ui", new JObject { ["root"] = "NoSuchCanvas/Panel" }),
                Throws.TypeOf<ToolException>().With.Message.Contains("No object 'NoSuchCanvas/Panel'"));
        }

        // ------------------------------------------------------------------ audit

        [Test]
        public void AuditOfACleanScreenHasNoFindings()
        {
            var canvas = _kit.Canvas("CleanCanvas");
            var button = UiTestKit.Button(canvas, "Play", 10, 10, 200, 150);
            UiTestKit.Text(button, "Label", "Play", 0, 0, 200, 150);
            var output = UiTestKit.GetUi(Audit(0));
            Assert.That(output, Does.Contain("Audit: no findings"));
        }

        [Test]
        public void AuditReportsOverlappingControlsButNotNestingOrLayering()
        {
            var canvas = _kit.Canvas("OverlapCanvas");
            var a = UiTestKit.Button(canvas, "A", 0, 0, 100, 100);
            var b = UiTestKit.Button(canvas, "B", 60, 0, 100, 100);
            // Nested: a button inside a row that is itself a button.
            var row = UiTestKit.Button(canvas, "Row", 0, 200, 300, 60);
            UiTestKit.Button(row, "RowDelete", 240, 10, 40, 40);
            // Layered: a small button wholly inside a sibling surface.
            UiTestKit.Button(canvas, "Surface", 0, 300, 300, 150);
            UiTestKit.Button(canvas, "Floating", 250, 310, 40, 40);
            // Touching edges only.
            UiTestKit.Button(canvas, "C", 400, 0, 100, 50);
            UiTestKit.Button(canvas, "D", 500, 0, 100, 50);

            var findings = UiTestKit.Findings(UiTestKit.GetUi(Audit()), "overlap");
            Assert.That(findings, Has.Count.EqualTo(1), string.Join("\n", findings));
            Assert.That(findings[0], Is.EqualTo(
                $"A #{a.gameObject.GetInstanceID()} Button × B #{b.gameObject.GetInstanceID()} Button: share 40x100 px at 60,0 = 40% of A"));
        }

        [Test]
        public void AuditDoesNotCallACoveredControlAnOverlap()
        {
            var canvas = _kit.Canvas("CoveredCanvas");
            UiTestKit.Button(canvas, "Under", 0, 0, 100, 100);
            var over = UiTestKit.Button(canvas, "Over", 20, 20, 100, 100);
            var output = UiTestKit.GetUi(Audit());
            Assert.That(UiTestKit.Findings(output, "overlap"), Is.Empty);
            var unreachable = UiTestKit.Findings(output, "unreachable");
            Assert.That(unreachable, Has.Count.EqualTo(1));
            Assert.That(unreachable[0], Does.StartWith("Under #").And.Contain($"Button at 50,50: blocked by Over #{over.gameObject.GetInstanceID()}"));
        }

        [Test]
        public void AuditReportsOffScreenControlsAndTexts()
        {
            var screen = UiTestKit.Screen;
            var canvas = _kit.Canvas("EdgeCanvas");
            UiTestKit.Button(canvas, "Half", screen.x - 50, 10, 100, 40);
            UiTestKit.Button(canvas, "Gone", -500, 10, 100, 40);
            UiTestKit.Text(canvas, "Caption", "Caption", 10, screen.y - 10, 100, 40);
            UiTestKit.Button(canvas, "Inside", 10, 100, 100, 40);
            // A background bleeding over the edges is how aspect-fill works.
            UiTestKit.Image(canvas, "Backdrop", -100, -100, screen.x + 200, screen.y + 200).transform.SetAsFirstSibling();

            var findings = UiTestKit.Findings(UiTestKit.GetUi(Audit()), "off-screen");
            Assert.That(findings, Has.Count.EqualTo(3), string.Join("\n", findings));
            Assert.That(findings.Single(f => f.StartsWith("Half #")), Does.Contain($"50% outside, rect {screen.x - 50},10,100,40 (50 px past the right edge)"));
            Assert.That(findings.Single(f => f.StartsWith("Gone #")), Does.Contain($"fully outside, rect -500,10,100,40, Game view {screen.x}x{screen.y}"));
            Assert.That(findings.Single(f => f.StartsWith("Caption #")), Does.Contain("75% outside").And.Contain("30 px past the bottom"));
        }

        [Test]
        public void AuditReportsMaskClippingButNotScrolling()
        {
            var canvas = _kit.Canvas("MaskCanvas");
            var frame = UiTestKit.Image(canvas, "Frame", 0, 0, 100, 100);
            frame.gameObject.AddComponent<RectMask2D>();
            UiTestKit.Button(frame, "Cut", 50, 10, 100, 40);
            UiTestKit.Button(frame, "Whole", 10, 55, 80, 40);
            // An avatar cropped by its mask is a design, not a defect.
            UiTestKit.Image(frame, "Avatar", -20, -20, 140, 140).transform.SetAsFirstSibling();

            // A scroll view cuts its content by design.
            var viewport = UiTestKit.Image(canvas, "Viewport", 200, 0, 100, 100);
            viewport.gameObject.AddComponent<RectMask2D>();
            var content = UiTestKit.Rect(viewport, "Content", 0, 0, 100, 400);
            var scroll = viewport.gameObject.AddComponent<ScrollRect>();
            scroll.content = content;
            scroll.viewport = viewport.rectTransform;
            UiTestKit.Button(content, "Item", 0, 80, 100, 40);

            var output = UiTestKit.GetUi(Audit());
            var findings = UiTestKit.Findings(output, "clipped");
            Assert.That(findings, Has.Count.EqualTo(1), string.Join("\n", findings));
            Assert.That(findings[0], Does.StartWith("Cut #").And.Contain($"50% hidden by Frame #{frame.gameObject.GetInstanceID()}, rect 50,10,100,40, visible 50,10,50,40"));
            Assert.That(UiTestKit.Findings(output, "off-screen"), Is.Empty);
        }

        [Test]
        public void AScrollViewReachesOnlyAsFarAsItsViewport()
        {
            var canvas = _kit.Canvas("ListCanvas");
            // A list 100 px high whose content runs on for 400 px, and a tab bar well below the list.
            var viewport = UiTestKit.Image(canvas, "List", 0, 0, 200, 100);
            viewport.gameObject.AddComponent<RectMask2D>();
            var content = UiTestKit.Rect(viewport, "Content", 0, 0, 200, 400);
            UiTestKit.Image(content, "Rows", 0, 0, 200, 400);
            var scroll = viewport.gameObject.AddComponent<ScrollRect>();
            scroll.content = content;
            scroll.viewport = viewport.rectTransform;
            UiTestKit.Button(canvas, "Tab", 100, 300, 200, 60);

            var list = UiTool.Read(false).Elements().Single(e => e.Name == "List");
            Assert.That(list.HitArea.ToString(), Is.EqualTo("0,0,200,100"), "rows count only where the viewport shows them");
            Assert.That(list.Pointer, Is.EqualTo(PointerState.Receives));

            var output = UiTestKit.GetUi(Audit());
            Assert.That(UiTestKit.Findings(output, "overlap"), Is.Empty, "the hidden part of the content overlaps nothing");
            Assert.That(output, Does.Contain("Audit: no findings"));

            // The same content without a mask really does lie over the tab bar.
            Object.DestroyImmediate(viewport.GetComponent<RectMask2D>());
            list = UiTool.Read(false).Elements().Single(e => e.Name == "List");
            Assert.That(list.HitArea.ToString(), Is.EqualTo("0,0,200,400"));
        }

        [Test]
        public void AControlCoveredByItsOwnChildIsNotAnAuditFinding()
        {
            var canvas = _kit.Canvas("CarouselCanvas");
            var outer = UiTestKit.Image(canvas, "Page", 0, 0, 300, 200);
            var outerContent = UiTestKit.Rect(outer, "Content", 0, 0, 300, 600);
            var outerScroll = outer.gameObject.AddComponent<ScrollRect>();
            outerScroll.content = outerContent;
            // A carousel in the middle of the page takes every pointer event the page could.
            var carousel = UiTestKit.Image(outerContent, "Carousel", 50, 50, 200, 100);
            var carouselContent = UiTestKit.Rect(carousel, "Content", 0, 0, 800, 100);
            carousel.gameObject.AddComponent<ScrollRect>().content = carouselContent;

            var output = UiTestKit.GetUi(Audit());
            Assert.That(UiTestKit.Line(output, "Page"), Does.EndWith($"[blocked by Carousel #{carousel.gameObject.GetInstanceID()}]"), "the listing says where the pointer goes");
            Assert.That(UiTestKit.Findings(output, "unreachable"), Is.Empty, "nesting is not a defect");

            // Something that is not inside it is.
            var cover = UiTestKit.Image(canvas, "Cover", 100, 50, 100, 100);
            var unreachable = UiTestKit.Findings(UiTestKit.GetUi(Audit()), "unreachable");
            Assert.That(unreachable, Has.Count.EqualTo(2), string.Join("\n", unreachable));
            Assert.That(unreachable, Has.All.Contain($"blocked by Cover #{cover.gameObject.GetInstanceID()}"));
        }

        [Test]
        public void AuditReportsTextThatDoesNotFit()
        {
            var canvas = _kit.Canvas("TextCanvas");
            UiTestKit.Text(canvas, "Fits", "OK", 10, 10, 200, 40);
            var spills = UiTestKit.Text(canvas, "Spills", "A sentence that cannot possibly fit into forty pixels", 10, 60, 40, 30);
            spills.horizontalOverflow = HorizontalWrapMode.Overflow;
            var cut = UiTestKit.Text(canvas, "Cut", "Line one\nLine two\nLine three\nLine four", 10, 100, 200, 20);
            cut.horizontalOverflow = HorizontalWrapMode.Wrap;
            cut.verticalOverflow = VerticalWrapMode.Truncate;
            var bestFit = UiTestKit.Text(canvas, "Shrinks", "Shrinks to fit", 10, 140, 60, 30);
            bestFit.resizeTextForBestFit = true;
            bestFit.resizeTextMinSize = 2;
            bestFit.resizeTextMaxSize = 40;
            bestFit.fontSize = 40;
            Canvas.ForceUpdateCanvases();

            var findings = UiTestKit.Findings(UiTestKit.GetUi(Audit()), "text does not fit");
            Assert.That(findings, Has.Count.EqualTo(2), string.Join("\n", findings));
            Assert.That(findings.Single(f => f.StartsWith("Spills #")), Does.Match(@"needs \d{3}x\d+, has 40x30 \(spills outside its rect\)"));
            Assert.That(findings.Single(f => f.StartsWith("Cut #")), Does.Match(@"needs 200x\d+, has 200x20 \(lines are cut off\)"));
        }

        [Test]
        public void AuditReportsSmallTouchTargets()
        {
            var canvas = _kit.Canvas("TouchCanvas");
            var tiny = UiTestKit.Button(canvas, "Tiny", 10, 10, 24, 24);
            UiTestKit.Button(canvas, "Thin", 10, 50, 200, 20);
            UiTestKit.Button(canvas, "Big", 10, 100, 200, 100);
            // A small icon with a larger invisible hit area around it.
            var padded = UiTestKit.Button(canvas, "Padded", 300, 10, 24, 24);
            padded.GetComponent<Image>().raycastPadding = new Vector4(-30, -30, -30, -30);

            var findings = UiTestKit.Findings(UiTestKit.GetUi(Audit(60)), "touch target under 60 px");
            Assert.That(findings, Is.EquivalentTo(new[]
            {
                $"Tiny #{tiny.gameObject.GetInstanceID()} Button: hit area 24x24 px",
                $"Thin #{canvas.transform.Find("Thin").gameObject.GetInstanceID()} Button: hit area 200x20 px",
            }));

            var screen = UiTestKit.Screen;
            var auto = Mathf.RoundToInt(Mathf.Min(screen.x, screen.y) * 44f / 390f);
            Assert.That(UiAudit.AutoTouchSize(new Vector2Int(1080, 1920)), Is.EqualTo(122));
            Assert.That(UiTestKit.GetUi(Audit(0)), Does.Contain($"touch target under {auto} px (auto: 44 pt on a 390 pt wide phone)"));
        }

        [Test]
        public void AuditReportsInvisibleGraphicsThatBlockRaycasts()
        {
            var canvas = _kit.Canvas("GhostCanvas");
            var play = UiTestKit.Button(canvas, "Play", 10, 10, 120, 40);
            var shade = UiTestKit.Image(canvas, "Shade", 0, 0, 200, 60);
            shade.color = new Color(0, 0, 0, 0);
            // Transparent on purpose: the hit area of a control.
            var hotspot = UiTestKit.Button(canvas, "Hotspot", 300, 10, 100, 100);
            hotspot.GetComponent<Image>().color = Color.clear;
            // Transparent and not a raycast target: harmless.
            var spacer = UiTestKit.Image(canvas, "Spacer", 0, 200, 100, 100);
            spacer.color = Color.clear;
            spacer.raycastTarget = false;

            var output = UiTestKit.GetUi(Audit());
            var findings = UiTestKit.Findings(output, "invisible blocker");
            Assert.That(findings, Has.Count.EqualTo(1), string.Join("\n", findings));
            Assert.That(findings[0], Is.EqualTo(
                $"Shade #{shade.gameObject.GetInstanceID()}: alpha 0, raycastTarget on, no pointer handler, rect 0,0,200,60; blocks Play #{play.gameObject.GetInstanceID()}"));
            Assert.That(UiTestKit.Line(output, "Hotspot"), Does.EndWith("[invisible]"));
            Assert.That(output, Does.Not.Contain("Spacer #"));
        }

        [Test]
        public void AuditReportsAHiddenCanvasGroupThatStillTakesInput()
        {
            var canvas = _kit.Canvas("GroupCanvas");
            var popup = UiTestKit.Image(canvas, "Popup", 0, 0, 300, 200);
            var group = popup.gameObject.AddComponent<CanvasGroup>();
            group.alpha = 0;
            UiTestKit.Button(popup, "Close", 10, 10, 100, 40);

            var output = UiTestKit.GetUi(Audit());
            var findings = UiTestKit.Findings(output, "invisible blocker");
            Assert.That(findings, Has.Count.EqualTo(1), string.Join("\n", findings));
            Assert.That(findings[0], Is.EqualTo(
                $"Popup #{popup.gameObject.GetInstanceID()}: CanvasGroup at alpha 0 with blocksRaycasts on: 2 invisible raycast target(s) over 0,0,300,200"));
            Assert.That(output, Does.Contain("0 elements, 0 interactable"), "nothing of a hidden panel is listed");

            // Hidden properly: it no longer takes input.
            group.blocksRaycasts = false;
            Assert.That(UiTestKit.Findings(UiTestKit.GetUi(Audit()), "invisible blocker"), Is.Empty);
        }

        [Test]
        public void AuditHonoursRoot()
        {
            var canvas = _kit.Canvas("ScopeCanvas");
            var left = UiTestKit.Rect(canvas, "Left", 0, 0, 200, 200);
            var right = UiTestKit.Rect(canvas, "Right", 300, 0, 200, 200);
            UiTestKit.Button(left, "SmallLeft", 0, 0, 10, 10);
            UiTestKit.Button(right, "SmallRight", 0, 0, 10, 10);
            var args = Audit(40);
            args["root"] = "ScopeCanvas/Left";
            var findings = UiTestKit.Findings(UiTestKit.GetUi(args), "touch target");
            Assert.That(findings, Has.Count.EqualTo(1));
            Assert.That(findings[0], Does.StartWith("SmallLeft #"));
        }

        // ------------------------------------------------------------------ tap points

        [Test]
        public void TapPointIsTheCentreOfTheVisiblePart()
        {
            var screen = UiTestKit.Screen;
            var canvas = _kit.Canvas("TapCanvas");
            var whole = UiTestKit.Button(canvas, "Whole", 10, 20, 100, 40);
            Assert.That(UiTool.TapPoint("TapCanvas/Whole", "target"), Is.EqualTo((new Vector2(60, 40), $"Whole #{whole.gameObject.GetInstanceID()}")));
            Assert.That(UiTool.TapPoint(whole.gameObject.GetInstanceID(), "target").point, Is.EqualTo(new Vector2(60, 40)));

            // Half past the right edge: the tap goes to the half that is on screen.
            UiTestKit.Button(canvas, "Edge", screen.x - 50, 100, 100, 40);
            Assert.That(UiTool.TapPoint("TapCanvas/Edge", "target").point, Is.EqualTo(new Vector2(screen.x - 25, 120)));

            // Cut by a mask: the centre of what the mask leaves.
            var frame = UiTestKit.Image(canvas, "Frame", 200, 200, 100, 100);
            frame.gameObject.AddComponent<RectMask2D>();
            UiTestKit.Button(frame, "Cut", 60, 10, 100, 40);
            UiTestKit.Button(frame, "Gone", 150, 10, 100, 40);
            Assert.That(UiTool.TapPoint("TapCanvas/Frame/Cut", "target").point, Is.EqualTo(new Vector2(280, 230)));
            Assert.That(() => UiTool.TapPoint("TapCanvas/Frame/Gone", "target"),
                Throws.TypeOf<ToolException>().With.Message.Contains("has no visible part on screen (rect 350,210,100,40"));
            Assert.That(() => UiTool.TapPoint("TapCanvas/Nope", "target"), Throws.TypeOf<ToolException>().With.Message.Contains("No object 'TapCanvas/Nope'"));
        }

        [Test]
        public void ASceneObjectIsTappedWhereTheMainCameraSeesIt()
        {
            var screen = UiTestKit.Screen;
            // The scene's own main camera steps aside for the test and gets its tag back.
            var others = Object.FindObjectsByType<Camera>(FindObjectsSortMode.None).Where(c => c.CompareTag("MainCamera")).ToList();
            try
            {
                foreach (var other in others) other.tag = "Untagged";
                var camera = _kit.Camera("TapCamera");
                camera.tag = "MainCamera";
                camera.orthographicSize = screen.y / 2f;
                camera.transform.position = new Vector3(screen.x / 2f, screen.y / 2f, -10);
                var enemy = _kit.Track(new GameObject("TapEnemy"));
                enemy.transform.position = new Vector3(100, 30, 0);
                var point = UiTool.TapPoint("TapEnemy", "target").point;
                Assert.That(point.x, Is.EqualTo(100f).Within(0.01f));
                Assert.That(point.y, Is.EqualTo(screen.y - 30f).Within(0.01f));

                enemy.transform.position = new Vector3(-500, 30, 0);
                Assert.That(() => UiTool.TapPoint("TapEnemy", "target"), Throws.TypeOf<ToolException>().With.Message.Contains("is not on screen for TapCamera"));
            }
            finally
            {
                foreach (var other in others) other.tag = "MainCamera";
            }
        }

        [Test]
        public void TextMeshProFitCountsMarginsOnce()
        {
            // TMP lays lines out in the rect less its margins, and its preferred size already includes them.
            Assert.That(TmpText.WrapWidth(new Vector2(200, 50), new Vector4(10, 5, 10, 5)), Is.EqualTo(180f));
            Assert.That(TmpText.WrapWidth(new Vector2(10, 50), new Vector4(10, 0, 10, 0)), Is.EqualTo(1f), "never a width TMP reads as unbounded");

            // A wrapped label that fills its rect up to the margins fits.
            Assert.That(TmpText.Fit(new Vector2(200, 50), new Vector2(180, 48), true, false, false, false, "Overflow"), Is.Null);
            Assert.That(TmpText.Fit(new Vector2(200, 50), new Vector2(200, 50), false, false, false, false, "Overflow"), Is.Null);
            Assert.That(TmpText.Fit(new Vector2(200, 50), new Vector2(200.5f, 50.9f), false, false, false, false, "Overflow"), Is.Null, "within a unit");

            // Too tall once wrapped; too wide on one line.
            Assert.That(TmpText.Fit(new Vector2(200, 50), new Vector2(200, 96), true, false, false, false, "Overflow"),
                Is.EqualTo((new Vector2(200, 96), "spills outside its rect")));
            Assert.That(TmpText.Fit(new Vector2(200, 50), new Vector2(340, 24), false, false, false, false, "Ellipsis"),
                Is.EqualTo((new Vector2(340, 24), "cut, overflow mode Ellipsis")));

            // TMP's own verdict after layout comes first; auto-sizing has no fixed preferred size.
            Assert.That(TmpText.Fit(new Vector2(200, 50), new Vector2(180, 48), true, true, false, false, "Truncate").Value.effect,
                Is.EqualTo("truncated, overflow mode Truncate"));
            Assert.That(TmpText.Fit(new Vector2(200, 50), new Vector2(180, 48), true, false, true, false, "Overflow").Value.effect,
                Is.EqualTo("spills outside its rect"));
            Assert.That(TmpText.Fit(new Vector2(200, 50), new Vector2(900, 300), false, false, false, true, "Overflow"), Is.Null);
        }

        [Test]
        public void TextMeshProMembersResolve()
        {
            // TextMeshPro is read through reflection; this is what tells us when a version renames what we read.
            if (TmpText.TextType == null) Assert.Ignore("TextMeshPro is not in this project");
            Assert.That(TmpText.MissingMembers(), Is.Empty);
        }
    }
}
#endif
