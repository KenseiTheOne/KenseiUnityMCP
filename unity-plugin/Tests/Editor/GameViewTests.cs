using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Kensei.UnityMcp.Tools;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tests
{
    /// <summary>
    /// get_game_view / set_game_view against the real Game view. The size list belongs to the user (one file for all
    /// projects), so saving it is suspended while a test runs and every entry a test adds is removed again: TearDown
    /// fails if the list or the selection differ from what SetUp saw. A cancelled run skips TearDown, so SetUp also
    /// clears what such a run left behind.
    /// </summary>
    public class GameViewTests
    {
        // Sizes nobody keeps in their list, so that the tests add them rather than find them.
        const int Width = 642, Height = 358;

        List<string> _sizesBefore;
        bool _hadView;
        bool _wasSimulator;
        int _selectedBefore;
        GameObject _camera;
        RenderStatsTests.ClosedViews _closed;

        // An entry made "by the user" under the tool's name, of a size the tests then ask the tool for.
        const int OwnWidth = 640, OwnHeight = 350;

        [SetUp]
        public void SetUp()
        {
            // A deadline rather than a switch, so that saving cannot stay off after a run that never reached TearDown.
            GameViewApi.SavingSuspendedUntilUtc = DateTime.UtcNow.AddMinutes(5);
            GameViewTool.ForgetPrevious();
            // So that the tests about opening a view run in batch mode; TearDown puts back what was open. A nested call
            // (the SetUp test) must not forget what the first one closed.
            var closed = RenderStatsTests.CloseViewsInBatchMode();
            if (closed.Any) _closed = closed;
            RemoveTestEntries();
            _sizesBefore = Names();
            var view = GameViewApi.MainView();
            _hadView = view != null;
            _wasSimulator = GameViewApi.IsSimulator(view);
            _selectedBefore = GameViewApi.IsGameView(view) ? GameViewApi.SelectedIndex(view) : -1;
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (_camera != null) Object.DestroyImmediate(_camera);
                GameViewTool.ForgetPrevious();
                var view = GameViewApi.MainView();
                if (view != null && GameViewApi.IsSimulator(view) != _wasSimulator)
                {
                    PlayModeWindow.SetViewType(_wasSimulator ? PlayModeWindow.PlayModeViewTypes.SimulatorView : PlayModeWindow.PlayModeViewTypes.GameView);
                    view = GameViewApi.MainView();
                }
                // Back to front, so the indices of the entries still to remove stay valid.
                for (var i = GameViewApi.Entries().Count - 1; i >= _sizesBefore.Count; i--) GameViewApi.RemoveCustom(i);
                // Unity's own null check, not "?.": a view that a test has closed is a destroyed object, not a null reference.
                if (!_hadView)
                {
                    if (view != null) view.Close();
                }
                else if (_selectedBefore >= 0 && GameViewApi.IsGameView(view)) GameViewApi.Select(view, _selectedBefore);

                Assert.That(Names(), Is.EqualTo(_sizesBefore), "the size list is as the test found it");
                if (_hadView && _selectedBefore >= 0)
                    Assert.That(GameViewApi.SelectedIndex(GameViewApi.MainView()), Is.EqualTo(_selectedBefore), "and so is the selection");
            }
            finally
            {
                // After the entries are back as they were: the reopened view goes to the index it had.
                RenderStatsTests.Reopen(_closed);
                _closed = default;
                GameViewApi.SavingSuspendedUntilUtc = default;
            }
        }

        /// <summary>The entries only these tests make: named as the tool names its own, in sizes nobody uses.</summary>
        static bool IsTestEntry(GameViewSizeEntry entry) =>
            entry.IsCustom && entry.BaseText == GameViewTool.AddedSizeName &&
            (entry.Kind == GameViewSizeKind.Fixed
                ? (entry.Width, entry.Height) == (Width, Height) || (entry.Width, entry.Height) == (Height, Width) || (entry.Width, entry.Height) == (OwnWidth, OwnHeight)
                : (entry.Width, entry.Height) == (7, 13));

        /// <summary>Removes what a cancelled run left in the list, keeping the Game view on the entry it shows.</summary>
        static void RemoveTestEntries()
        {
            var entries = GameViewApi.Entries();
            if (!entries.Any(IsTestEntry)) return;
            var view = GameViewApi.MainView();
            var selected = GameViewApi.IsGameView(view) ? GameViewApi.SelectedIndex(view) : -1;
            var shown = selected >= 0 && selected < entries.Count && !IsTestEntry(entries[selected]) ? entries[selected].DisplayText : null;
            for (var i = entries.Count - 1; i >= 0; i--)
                if (IsTestEntry(entries[i])) GameViewApi.RemoveCustom(i);
            if (!GameViewApi.IsGameView(view)) return;
            // An entry after a removed one has moved up; a view that showed a test entry goes back to the first one.
            GameViewApi.Select(view, shown == null ? 0 : Math.Max(0, GameViewApi.Entries().FindIndex(e => e.DisplayText == shown)));
        }

        static List<string> Names() => GameViewApi.Entries().Select(e => $"{e.DisplayText}|{e.Kind}|{e.Width}x{e.Height}|{e.IsCustom}").ToList();

        static IEnumerator Set(JObject arguments, Action<string> check = null) =>
            RenderStatsTests.Call("set_game_view", arguments, result =>
            {
                Assert.That(result.IsError, Is.False, RenderStatsTests.Text(result));
                check?.Invoke(RenderStatsTests.Text(result));
            });

        static string Get()
        {
            ToolRegistry.Discover(_ => { }).TryGet("get_game_view", out var tool);
            var task = tool.Invoke(tool.BindArguments(new JObject(), new ToolCall("test", false, DateTime.UtcNow)));
            Assert.That(task.IsCompleted && !task.IsFaulted, Is.True, task.Exception?.ToString());
            return RenderStatsTests.Text(task.Result);
        }

        static GameViewSizeEntry Selected()
        {
            var view = GameViewApi.MainView();
            Assert.That(GameViewApi.IsGameView(view), Is.True, "the active view is a Game view");
            return GameViewApi.Entries()[GameViewApi.SelectedIndex(view)];
        }

        /// <summary>Runs the tool with arguments it must refuse; gives the exception it ended with.</summary>
        static IEnumerator Refused(JObject arguments, Action<Exception> check)
        {
            ToolRegistry.Discover(_ => { }).TryGet("set_game_view", out var tool);
            return RenderStatsTests.Await(() => tool.Invoke(tool.BindArguments(arguments, new ToolCall("test", false, DateTime.UtcNow))),
                task => check(task.Exception?.InnerException));
        }

        // ------------------------------------------------------------------ pure parts

        [Test]
        public void TheInternalEditorApiIsWhereThisUnityVersionIsExpectedToHaveIt()
        {
            Assert.That(GameViewApi.MissingMembers(simulator: true), Is.Empty);
        }

        [Test]
        public void TheSizeListIsOnlySavedWhileItsFileIsAsThisEditorKnowsIt()
        {
            // The file is shared by every project and every running Editor; saving writes this Editor's whole copy.
            const long started = 1000;
            Assert.That(GameViewApi.SaveIsSafe(null, null, started), Is.True, "no file yet: nothing to lose");
            Assert.That(GameViewApi.SaveIsSafe(900, null, started), Is.True, "written before this Editor read it");
            Assert.That(GameViewApi.SaveIsSafe(started, null, started), Is.True);
            Assert.That(GameViewApi.SaveIsSafe(1100, null, started), Is.False, "written since, possibly by another Editor with entries this one lacks");
            Assert.That(GameViewApi.SaveIsSafe(1100, 1100, started), Is.True, "written since, but by this Editor's own save");
            Assert.That(GameViewApi.SaveIsSafe(1200, 1100, started), Is.False, "written by somebody after this Editor's save");
            Assert.That(GameViewApi.SaveIsSafe(900, 1100, started), Is.False, "replaced by another copy");
            Assert.That(GameViewApi.SaveIsSafe(null, 1100, started), Is.True, "deleted: nothing to lose");
        }

        [Test]
        public void ARunThatNeverReachedTearDownIsCleanedUpBySetUp()
        {
            // What a cancelled run leaves: its entries in the list (SetUp of this test has just run without them).
            var before = _sizesBefore.Count;
            var first = GameViewApi.AddCustom(GameViewSizeKind.Fixed, Width, Height, GameViewTool.AddedSizeName, out var sessionOnly);
            GameViewApi.AddCustom(GameViewSizeKind.Aspect, 7, 13, GameViewTool.AddedSizeName, out _);
            GameViewApi.AddCustom(GameViewSizeKind.Fixed, 644, 362, "Kx somebody else's", out _);
            Assert.That(sessionOnly, Is.False, "saving is suspended, not refused: the tool reports as usual");
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(before + 3));
            Assert.That(first, Is.EqualTo(before));

            SetUp();
            var entries = GameViewApi.Entries();
            Assert.That(entries.Count, Is.EqualTo(before + 1), "the test entries are gone");
            Assert.That(_sizesBefore.Count, Is.EqualTo(before + 1), "and SetUp took stock after removing them");
            Assert.That(entries.Any(IsTestEntry), Is.False);
            Assert.That(entries.Last().BaseText, Is.EqualTo("Kx somebody else's"), "an entry the tests do not make is not theirs to remove");
            Assert.That(GameViewApi.SavingSuspendedUntilUtc, Is.GreaterThan(DateTime.UtcNow), "and saving is suspended again, with a deadline");

            GameViewApi.RemoveCustom(entries.Count - 1);
            _sizesBefore = Names();
        }

        [Test]
        public void ToolsAreRegisteredAsAReadAndAWrite()
        {
            var registry = ToolRegistry.Discover(_ => { });
            registry.TryGet("get_game_view", out var get);
            registry.TryGet("set_game_view", out var set);
            Assert.That(get.ReadOnly, Is.True);
            Assert.That(get.InputSchema["properties"].Count(), Is.EqualTo(0));
            Assert.That(set.ReadOnly, Is.False);
            Assert.That(set.InputSchema["required"], Is.Null);
            Assert.That(((JObject)set.InputSchema["properties"]).Properties().Select(p => p.Name),
                Is.EqualTo(new[] { "width", "height", "preset", "aspect", "view", "device", "restore" }));
            Assert.That(set.InputSchema["properties"]["view"]["enum"].ToObject<string[]>(), Is.EqualTo(new[] { "game", "simulator" }));
            Assert.That(set.Description, Does.Contain("since the last restore").And.Contain("entries the tool added are removed unless one is still selected")
                .And.Contain("a Game view the tool opened is closed"), "restore is described as it works");
            Assert.That(set.Description, Does.Not.Contain("of this Editor session"));
        }

        [Test]
        public void AspectIsTwoPositiveNumbersOrFree()
        {
            (int, int)? Parse(string text) => GameViewTool.TryParseAspect(text, out var w, out var h) ? (w, h) : ((int, int)?)null;
            Assert.That(Parse("9:16"), Is.EqualTo((9, 16)));
            Assert.That(Parse(" 16 : 10 "), Is.EqualTo((16, 10)), "whole numbers are kept as typed, as Unity's own 16:10 entry");
            Assert.That(Parse("19.5:9"), Is.EqualTo((13, 6)), "decimals become the smallest whole-number ratio");
            Assert.That(Parse("2.3333:1"), Is.EqualTo((23333, 10000)));
            Assert.That(Parse("free"), Is.EqualTo((0, 0)));
            Assert.That(Parse("Free Aspect"), Is.EqualTo((0, 0)));
            foreach (var bad in new[] { "", "16x9", "16:9:1", "0:9", "-16:9", "a:b", "1e3:1", "1.23456:1", "100000:1" })
                Assert.That(Parse(bad), Is.Null, bad);
        }

        [Test]
        public void NamesMatchInFullThenByShortNameThenByAUniquePart()
        {
            var names = new List<string> { "16:9 Aspect", "16:10 Aspect", "Full HD (1920x1080)", "QHD (2560x1440)" };
            var shortNames = new List<string> { "", "", "Full HD", "QHD" };
            int Find(string query) => GameViewTool.FindByName(names, shortNames, query, "size", "Sizes");
            Assert.That(Find("full hd (1920X1080)"), Is.EqualTo(2));
            Assert.That(Find("qhd"), Is.EqualTo(3));
            Assert.That(Find("16:9"), Is.EqualTo(0));
            Assert.That(Find("2560"), Is.EqualTo(3));
            Assert.That(Assert.Throws<ToolException>(() => Find("Aspect")).Message,
                Is.EqualTo("Several sizes match 'Aspect': 16:9 Aspect; 16:10 Aspect"));
            Assert.That(Assert.Throws<ToolException>(() => Find("4K")).Message,
                Is.EqualTo("No size named '4K'. Sizes: 16:9 Aspect; 16:10 Aspect; Full HD (1920x1080); QHD (2560x1440)"));
            Assert.Throws<InvalidParamsException>(() => Find(" "));
        }

        [Test]
        public void AnExistingEntryOfTheSameSizeOrRatioIsFound()
        {
            var entries = new List<GameViewSizeEntry>
            {
                new GameViewSizeEntry(0, GameViewSizeKind.Aspect, 0, 0, "Free Aspect", "Free Aspect", false),
                new GameViewSizeEntry(1, GameViewSizeKind.Aspect, 16, 10, "", "16:10 Aspect", false),
                new GameViewSizeEntry(2, GameViewSizeKind.Fixed, 1920, 1080, "Full HD", "Full HD (1920x1080)", false),
                new GameViewSizeEntry(3, GameViewSizeKind.Aspect, 1920, 1080, "odd", "odd (1920:1080 Aspect)", true),
            };
            Assert.That(GameViewTool.FindFixed(entries, 1920, 1080), Is.EqualTo(2), "an aspect entry with the same numbers is not a resolution");
            Assert.That(GameViewTool.FindFixed(entries, 1080, 1920), Is.EqualTo(-1));
            Assert.That(GameViewTool.FindAspect(entries, 8, 5), Is.EqualTo(1), "the same ratio in other numbers");
            Assert.That(GameViewTool.FindAspect(entries, 16, 9), Is.EqualTo(3));
            Assert.That(GameViewTool.FindAspect(entries, 9, 16), Is.EqualTo(-1));
            Assert.That(GameViewTool.FindAspect(entries, 0, 0), Is.EqualTo(0));
        }

        // ------------------------------------------------------------------ the Game view

        [UnityTest]
        public IEnumerator SetsAFixedResolutionAndReadsItBack()
        {
            string reply = null;
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height }, text => reply = text);

            var lines = reply.Split('\n');
            Assert.That(lines[0], Does.EndWith($"Added 'MCP ({Width}x{Height})' to the {GameViewApi.GroupName} size list."), reply);
            Assert.That(lines[1], Does.Match($@"^Game view: {Width}×{Height}, size 'MCP \({Width}x{Height}\)' \(fixed resolution\), scale \d+(\.\d+)?x$"), reply);
            Assert.That(lines.Length, Is.EqualTo(2), "set_game_view answers with the state, not the whole list");
            Assert.That(GameScreen.Size, Is.EqualTo(new Vector2Int(Width, Height)), "in effect when the call returns");

            var selected = Selected();
            Assert.That((selected.Kind, selected.Width, selected.Height, selected.BaseText, selected.IsCustom),
                Is.EqualTo((GameViewSizeKind.Fixed, Width, Height, GameViewTool.AddedSizeName, true)));

            var state = Get().Split('\n');
            Assert.That(state[0], Is.EqualTo(lines[1]));
            Assert.That(state[1], Is.EqualTo($"Sizes of the {GameViewApi.GroupName} list (* = selected; set_game_view preset=<name>):"));
            Assert.That(state.Skip(2).Count(l => l.StartsWith("* ", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(state, Does.Contain($"* MCP ({Width}x{Height})"));
            Assert.That(state.Skip(2).Select(l => l.Substring(2)), Is.EqualTo(GameViewApi.Entries().Select(e => e.DisplayText)));
        }

        [UnityTest]
        public IEnumerator TheNextScreenshotHasTheNewSize()
        {
            // Outside Play Mode a Game view screenshot renders the main camera at the Game view's resolution.
            if (Camera.main == null) _camera = new GameObject("KxGameViewCamera", typeof(Camera)) { tag = "MainCamera" };
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height });
            yield return RenderStatsTests.Call("screenshot", new JObject { ["format"] = "png", ["maxSize"] = 2048 }, result =>
            {
                Assert.That(result.IsError, Is.False, RenderStatsTests.Text(result));
                Assert.That(RenderStatsTests.Text(result), Does.StartWith($"{Width}×{Height}, "));
                var image = result.ToJson()["content"].First(c => (string)c["type"] == "image");
                var texture = new Texture2D(2, 2);
                try
                {
                    Assert.That(texture.LoadImage(Convert.FromBase64String((string)image["data"])), Is.True);
                    Assert.That((texture.width, texture.height), Is.EqualTo((Width, Height)));
                }
                finally
                {
                    Object.DestroyImmediate(texture);
                }
            });
        }

        [UnityTest]
        public IEnumerator RepeatedCallsReuseTheEntryInsteadOfAddingDuplicates()
        {
            var countBefore = GameViewApi.Entries().Count;
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height });
            yield return Set(new JObject { ["width"] = Height, ["height"] = Width }, text => Assert.That(text, Does.Contain("Added 'MCP (")));
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height }, text =>
            {
                Assert.That(text, Does.Not.Contain("Added"));
                Assert.That(text, Does.StartWith($"Game view: {Width}×{Height}, size 'MCP ({Width}x{Height})'"));
            });
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height });

            var entries = GameViewApi.Entries();
            Assert.That(entries.Count, Is.EqualTo(countBefore + 2), "one entry per distinct size");
            Assert.That(entries.Count(e => e.Kind == GameViewSizeKind.Fixed && e.Width == Width && e.Height == Height), Is.EqualTo(1));

            // A size the list already has under another name is selected as it is.
            var known = entries.First(e => e.Kind == GameViewSizeKind.Fixed && e.BaseText != GameViewTool.AddedSizeName);
            yield return Set(new JObject { ["width"] = known.Width, ["height"] = known.Height }, text => Assert.That(text, Does.Not.Contain("Added")));
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(countBefore + 2));
            Assert.That(Selected().Index, Is.EqualTo(GameViewTool.FindFixed(entries, known.Width, known.Height)));
        }

        [UnityTest]
        public IEnumerator RestoreGoesBackToWhatWasSelectedBeforeTheFirstCallAndRemovesWhatWasAdded()
        {
            // Start from a known selection that is not the test size.
            yield return Set(new JObject { ["aspect"] = "free" });
            GameViewTool.ForgetPrevious();
            Assert.That(Selected().IsFreeAspect, Is.True);
            var count = GameViewApi.Entries().Count;

            yield return Set(new JObject { ["width"] = Width, ["height"] = Height });
            yield return Set(new JObject { ["width"] = Height, ["height"] = Width });
            Assert.That(GameScreen.Size, Is.EqualTo(new Vector2Int(Height, Width)));

            yield return Set(new JObject { ["restore"] = true }, text =>
            {
                Assert.That(text, Does.StartWith($"Restored. Removed 'MCP ({Width}x{Height})', 'MCP ({Height}x{Width})' from the {GameViewApi.GroupName} size list.\nGame view: "));
                Assert.That(text, Does.Contain("size 'Free Aspect' (fills the window)"));
            });
            Assert.That(Selected().IsFreeAspect, Is.True, "not the size of the call before last, but the one the user had");
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(count), "nothing of the tool's stays in the list");
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Is.EqualTo("Nothing to restore: set_game_view has not changed the Game view since the last restore")));
        }

        [UnityTest]
        public IEnumerator RestoreRemovesOnlyEntriesTheToolAddedItself()
        {
            yield return Set(new JObject { ["aspect"] = "free" });
            GameViewTool.ForgetPrevious();
            // The user's own entry, even named like the tool's: the tool selects it, and it is not the tool's to remove.
            GameViewApi.AddCustom(GameViewSizeKind.Fixed, OwnWidth, OwnHeight, GameViewTool.AddedSizeName, out _);
            yield return Set(new JObject { ["width"] = OwnWidth, ["height"] = OwnHeight }, text => Assert.That(text, Does.Not.Contain("Added")));
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height }, text => Assert.That(text, Does.Contain("Added")));

            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Does.StartWith($"Restored. Removed 'MCP ({Width}x{Height})' from the {GameViewApi.GroupName} size list.\n")));
            var entries = GameViewApi.Entries();
            Assert.That(GameViewTool.FindFixed(entries, OwnWidth, OwnHeight), Is.GreaterThanOrEqualTo(0));
            Assert.That(GameViewTool.FindFixed(entries, Width, Height), Is.EqualTo(-1));
            Assert.That(Selected().IsFreeAspect, Is.True);
        }

        [UnityTest]
        public IEnumerator AChangeMadeByHandBecomesWhatRestoreGoesBackTo()
        {
            yield return Set(new JObject { ["aspect"] = "free" });
            GameViewTool.ForgetPrevious();
            var count = GameViewApi.Entries().Count;
            var byHand = GameViewApi.Entries().First(e => e.Kind == GameViewSizeKind.Fixed && !e.IsCustom);

            // Between two calls of the tool the user picks another size in the dropdown: that is where restore goes.
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height });
            GameViewApi.Select(GameViewApi.MainView(), byHand.Index);
            yield return Set(new JObject { ["width"] = Height, ["height"] = Width });
            yield return Set(new JObject { ["restore"] = true }, text => Assert.That(text, Does.StartWith("Restored. Removed 'MCP (")));
            Assert.That(Selected().Index, Is.EqualTo(byHand.Index), "the size picked by hand, not the one from before the first call");
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(count), "entries added before the change by hand are removed all the same");

            // After the tool's last call the user picks a size: restore leaves it, and still takes the tool's entry away.
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height });
            GameViewApi.Select(GameViewApi.MainView(), GameViewTool.FindAspect(GameViewApi.Entries(), 0, 0));
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Does.StartWith("Nothing to restore: the view was changed by hand after the last set_game_view call and is left as it is. " +
                                                 $"Removed 'MCP ({Width}x{Height})' from the {GameViewApi.GroupName} size list.\nGame view: ")));
            Assert.That(Selected().IsFreeAspect, Is.True);
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(count));

            // An added entry the user has picked by hand is theirs: it stays, selected.
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height });
            yield return Set(new JObject { ["aspect"] = "free" });
            GameViewApi.Select(GameViewApi.MainView(), GameViewTool.FindFixed(GameViewApi.Entries(), Width, Height));
            yield return Set(new JObject { ["restore"] = true }, text => Assert.That(text, Does.StartWith("Nothing to restore: the view was changed by hand").And.Not.Contain("Removed")));
            var selected = Selected();
            Assert.That((selected.Width, selected.Height, selected.BaseText), Is.EqualTo((Width, Height, GameViewTool.AddedSizeName)));

            // It is still on the tool's record, though: once nothing uses it any more, a restore takes it out of the list.
            GameViewApi.Select(GameViewApi.MainView(), GameViewTool.FindAspect(GameViewApi.Entries(), 0, 0));
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Is.EqualTo("Nothing to restore: set_game_view has not changed the Game view since the last restore. " +
                                             $"Removed 'MCP ({Width}x{Height})' from the {GameViewApi.GroupName} size list.")));
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(count));
            Assert.That(Selected().IsFreeAspect, Is.True);
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Is.EqualTo("Nothing to restore: set_game_view has not changed the Game view since the last restore")));
        }

        [UnityTest]
        public IEnumerator AnEntryTheToolReusesStaysOnItsRecordOfAddedEntries()
        {
            yield return Set(new JObject { ["aspect"] = "free" });
            GameViewTool.ForgetPrevious();
            var count = GameViewApi.Entries().Count;
            var byHand = GameViewApi.Entries().First(e => e.Kind == GameViewSizeKind.Fixed && !e.IsCustom);

            // The tool adds an entry and moves on; the user picks a size by hand, which starts a new record of what to go
            // back to; then the tool selects its entry again, this time finding it in the list.
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height }, text => Assert.That(text, Does.Contain("Added")));
            yield return Set(new JObject { ["aspect"] = "free" });
            GameViewApi.Select(GameViewApi.MainView(), byHand.Index);
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height }, text => Assert.That(text, Does.Not.Contain("Added")));

            // Found or added, it is the tool's: restore removes it.
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Does.StartWith($"Restored. Removed 'MCP ({Width}x{Height})' from the {GameViewApi.GroupName} size list.\n")));
            Assert.That(Selected().Index, Is.EqualTo(byHand.Index));
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(count));
        }

        [UnityTest]
        public IEnumerator AViewClosedByHandDoesNotLeaveTheToolsEntryInTheList()
        {
            // Closing the views of an Editor somebody works in would rearrange their layout; in batch mode SetUp has closed them.
            if (_hadView) Assert.Ignore("a Game view is open: this test only runs in batch mode or an Editor without one");
            var count = GameViewApi.Entries().Count;
            // Read when the reply is checked: without a view the size is the last view's, which these calls change.
            string NotOpen() => "Game view: not open (set_game_view opens one). " + GameViewTool.NoViewSize();

            yield return Set(new JObject { ["width"] = Width, ["height"] = Height }, text =>
                Assert.That(text, Does.StartWith($"Opened a Game view. Added 'MCP ({Width}x{Height})'")));
            // The user closes the view. No view means no size in use: the size list can be tidied without a window.
            GameViewApi.MainView().Close();
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Is.EqualTo("Nothing to restore: the view was changed by hand after the last set_game_view call and is left as it is. " +
                                             $"Removed 'MCP ({Width}x{Height})' from the {GameViewApi.GroupName} size list.\n" + NotOpen())));
            Assert.That(GameViewApi.MainView() == null, Is.True, "nothing is opened to restore nothing");
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(count), "the entry did not stay behind without a record");

            // The same size again and a normal restore: the list ends as it began.
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height }, text =>
                Assert.That(text, Does.StartWith($"Opened a Game view. Added 'MCP ({Width}x{Height})'")));
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Is.EqualTo("Restored. Closed the Game view that set_game_view had opened. " +
                                             $"Removed 'MCP ({Width}x{Height})' from the {GameViewApi.GroupName} size list.\n" + NotOpen())));
            Assert.That(GameViewApi.MainView() == null, Is.True);
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(count));

            // Closed by hand and not restored in between: the next call takes the entry over, its restore removes it.
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height });
            GameViewApi.MainView().Close();
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height }, text =>
                Assert.That(text, Does.StartWith("Opened a Game view.\n"), "the entry is still there and is reused"));
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Does.StartWith($"Restored. Closed the Game view that set_game_view had opened. Removed 'MCP ({Width}x{Height})'")));
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(count));
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Is.EqualTo("Nothing to restore: set_game_view has not changed the Game view since the last restore")));
        }

        [UnityTest]
        public IEnumerator SelectsAnEntryByNameAndAnAspectRatio()
        {
            var entries = GameViewApi.Entries();
            var named = entries.First(e => e.Kind == GameViewSizeKind.Fixed && e.BaseText.Length > 0 && entries.Count(o => o.DisplayText == e.DisplayText) == 1);
            yield return Set(new JObject { ["preset"] = named.DisplayText.ToUpperInvariant() }, text => Assert.That(text, Does.Contain($"size '{named.DisplayText}' (fixed resolution)")));
            Assert.That(Selected().Index, Is.EqualTo(named.Index));
            Assert.That(GameScreen.Size, Is.EqualTo(new Vector2Int(named.Width, named.Height)));

            // 7:13 is in nobody's list; 14:26 is the same ratio.
            yield return Set(new JObject { ["aspect"] = "7:13" }, text =>
            {
                Assert.That(text, Does.Contain($"Added 'MCP (7:13 Aspect)' to the {GameViewApi.GroupName} size list."));
                Assert.That(text, Does.Contain("size 'MCP (7:13 Aspect)' (aspect ratio, resolution follows the window)"));
            });
            var size = GameScreen.Size;
            Assert.That(size.x * 13f / (size.y * 7f), Is.EqualTo(1f).Within(0.02f), $"{size} is 7:13");
            yield return Set(new JObject { ["aspect"] = "14:26" }, text => Assert.That(text, Does.Not.Contain("Added")));
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(entries.Count + 1));

            yield return Set(new JObject { ["aspect"] = "free" });
            Assert.That(Selected().IsFreeAspect, Is.True);
        }

        [UnityTest]
        public IEnumerator BadArgumentsChangeNothing()
        {
            yield return Set(new JObject { ["aspect"] = "free" });
            GameViewTool.ForgetPrevious();
            var count = GameViewApi.Entries().Count;
            foreach (var arguments in new[]
                     {
                         new JObject(),
                         new JObject { ["width"] = Width },
                         new JObject { ["width"] = Width, ["height"] = 5 },
                         new JObject { ["width"] = Width, ["height"] = Height, ["preset"] = "Full HD" },
                         new JObject { ["width"] = Width, ["height"] = Height, ["view"] = "simulator" },
                         new JObject { ["aspect"] = "wide" },
                         new JObject { ["device"] = "x", ["aspect"] = "9:16" },
                         new JObject { ["restore"] = true, ["preset"] = "Full HD" },
                     })
                yield return Refused(arguments, e => Assert.That(e, Is.InstanceOf<InvalidParamsException>(), arguments.ToString(Newtonsoft.Json.Formatting.None)));

            yield return Refused(new JObject { ["preset"] = "Kx no such size" }, e =>
            {
                Assert.That(e, Is.InstanceOf<ToolException>());
                Assert.That(e.Message, Does.StartWith($"No size named 'Kx no such size'. Sizes of the {GameViewApi.GroupName} list: Free Aspect; "));
            });
            // A device that does not exist is found out before the view is switched to the simulator.
            yield return Refused(new JObject { ["device"] = "Kx no such phone" }, e =>
            {
                Assert.That(e, Is.InstanceOf<ToolException>());
                Assert.That(e.Message, Does.StartWith("No device named 'Kx no such phone'. Devices: "));
            });
            Assert.That(GameViewApi.Entries().Count, Is.EqualTo(count));
            Assert.That(Selected().IsFreeAspect, Is.True, "still the Game view, with its selection");
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Does.StartWith("Nothing to restore: set_game_view has not changed"), "a refused call leaves nothing to undo"));
        }

        [UnityTest]
        public IEnumerator OpensAGameViewWhenNoneIsOpenAndRestoreClosesIt()
        {
            // Closing the views of an Editor somebody works in would rearrange their layout; in batch mode SetUp has closed them.
            if (_hadView) Assert.Ignore("a Game view is open: this test only runs in batch mode or an Editor without one");
            Assert.That(Get(), Does.StartWith("Game view: not open (set_game_view opens one). "));
            // What the tools use instead is said, and it is the size they really use.
            var size = GameScreen.Size;
            Assert.That(Get(), Does.Contain($"Until then screenshot, record_frames and get_ui use {size.x}×{size.y}: "));
            Assert.That(size, Is.EqualTo(UiScreen.Size), "get_ui measures in the same size");
            Assert.That(Get(), Does.Contain("\n  Free Aspect"), "the sizes are listed even so");

            // Names are checked before a view is opened for them.
            yield return Refused(new JObject { ["preset"] = "Kx no such size" }, e => Assert.That(e, Is.InstanceOf<ToolException>()));
            yield return Refused(new JObject { ["device"] = "Kx no such phone" }, e => Assert.That(e, Is.InstanceOf<ToolException>()));
            // "== null" is Unity's check: after a close MainView() gives the destroyed window, which is no null reference.
            Assert.That(GameViewApi.MainView() == null, Is.True, "a refused call opens nothing");

            yield return Set(new JObject { ["width"] = Width, ["height"] = Height }, text =>
                Assert.That(text, Does.StartWith($"Opened a Game view. Added 'MCP ({Width}x{Height})'")));
            Assert.That(GameViewApi.IsGameView(GameViewApi.MainView()), Is.True);
            Assert.That(GameScreen.Size, Is.EqualTo(new Vector2Int(Width, Height)));

            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Is.EqualTo("Restored. Closed the Game view that set_game_view had opened. " +
                                             $"Removed 'MCP ({Width}x{Height})' from the {GameViewApi.GroupName} size list.\n" +
                                             "Game view: not open (set_game_view opens one). " + GameViewTool.NoViewSize())));
            Assert.That(GameViewApi.MainView() == null, Is.True, "the view the tool opened is closed again");
            Assert.That(GameViewTool.FindFixed(GameViewApi.Entries(), Width, Height), Is.EqualTo(-1));
        }

        // ------------------------------------------------------------------ the Device Simulator

        [UnityTest]
        public IEnumerator SwitchesToTheDeviceSimulatorPicksADeviceAndRestoresBothViews()
        {
            yield return Set(new JObject { ["aspect"] = "free" });
            // What the simulator has selected to begin with.
            yield return Set(new JObject { ["view"] = "simulator" }, text => Assert.That(text, Does.StartWith("Switched to the Device Simulator.\nDevice Simulator: ")));
            var simulator = GameViewApi.MainView();
            Assert.That(GameViewApi.IsSimulator(simulator), Is.True);
            var devices = GameViewApi.Devices(simulator);
            Assert.That(devices.Count, Is.GreaterThan(1), "Unity ships generic devices");
            Assert.That(GameViewApi.KnownDevices(), Is.EqualTo(devices), "the names a device is checked against before the switch are the window's");
            var first = GameViewApi.DeviceIndex(simulator);
            var other = (first + 1) % devices.Count;
            yield return Set(new JObject { ["view"] = "game" });
            GameViewTool.ForgetPrevious();

            // A Game view user picks a device: one call switches and selects.
            yield return Set(new JObject { ["device"] = devices[other] }, text =>
            {
                var screen = GameViewApi.DeviceScreenSize(GameViewApi.MainView());
                Assert.That(text, Is.EqualTo($"Switched to the Device Simulator.\nDevice Simulator: {screen.x}×{screen.y}, device '{devices[other]}'"));
            });
            Assert.That(GameViewApi.DeviceIndex(GameViewApi.MainView()), Is.EqualTo(other));
            Assert.That(GameScreen.Size, Is.EqualTo(GameViewApi.DeviceScreenSize(GameViewApi.MainView())), "screenshots take the device's resolution");

            var state = Get().Split('\n');
            Assert.That(state[1], Is.EqualTo("Devices (* = selected; set_game_view device=<name>):"));
            Assert.That(state, Does.Contain("* " + devices[other]));
            Assert.That(state.Count(l => l.StartsWith("* ", StringComparison.Ordinal)), Is.EqualTo(1));

            yield return Refused(new JObject { ["device"] = "Kx no such phone" }, e =>
                Assert.That(e?.Message, Does.StartWith("No device named 'Kx no such phone'. Devices: ")));
            Assert.That(GameViewApi.DeviceIndex(GameViewApi.MainView()), Is.EqualTo(other));

            // Restore puts back the Game view, and the simulator's own device as well.
            yield return Set(new JObject { ["restore"] = true }, text => Assert.That(text, Does.StartWith("Restored. Switched to the Game view.\nGame view: ")));
            Assert.That(Selected().IsFreeAspect, Is.True, "the Game view comes back with its own selection");
            yield return Set(new JObject { ["view"] = "simulator" });
            Assert.That(GameViewApi.DeviceIndex(GameViewApi.MainView()), Is.EqualTo(first), "the device picked by the tool did not stay behind in the simulator");
            GameViewTool.ForgetPrevious();

            // A simulator user sets a Game view size: restore puts back the simulator, and the Game view's own size as well.
            yield return Set(new JObject { ["width"] = Width, ["height"] = Height }, text =>
                Assert.That(text, Does.StartWith($"Switched to the Game view. Added 'MCP ({Width}x{Height})'")));
            yield return Set(new JObject { ["restore"] = true }, text =>
                Assert.That(text, Does.StartWith($"Restored. Switched to the Device Simulator. Removed 'MCP ({Width}x{Height})' from the {GameViewApi.GroupName} size list.\nDevice Simulator: ")));
            Assert.That(GameViewApi.IsSimulator(GameViewApi.MainView()), Is.True);
            Assert.That(GameViewApi.DeviceIndex(GameViewApi.MainView()), Is.EqualTo(first));
            Assert.That(GameViewTool.FindFixed(GameViewApi.Entries(), Width, Height), Is.EqualTo(-1));
            yield return Set(new JObject { ["view"] = "game" });
            Assert.That(Selected().IsFreeAspect, Is.True, "the test size did not stay selected in the Game view");
        }
    }
}
