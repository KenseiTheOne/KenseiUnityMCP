using System.Linq;
using Kensei.UnityMcp.Tools;
using Kensei.UnityMcp.Tools.BuiltIn;
using NUnit.Framework;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace Kensei.UnityMcp.Tests
{
    public class BuiltInToolTests
    {
        [Test]
        public void RegistryExposesTheBuiltInTools()
        {
            var registry = ToolRegistry.Discover(_ => { });
            var own = typeof(ToolRegistry).Assembly;
            Assert.That(registry.Tools.Where(t => t.Method.DeclaringType.Assembly == own).Select(t => t.Name).OrderBy(n => n),
                Is.EqualTo(new[]
                {
                    "add_component", "cancel_job", "clear_logs", "close_prefab", "create_object", "destroy_object", "execute_menu_item", "find_assets",
                    "find_objects", "get_game_view", "get_hierarchy", "get_job", "get_logs", "get_object", "get_render_stats", "get_selection",
                    "get_ui", "instantiate_prefab", "modify_object", "open_prefab", "open_scene", "recompile", "record_frames", "remove_component",
                    "run_csharp", "run_tests", "save_assets", "save_prefab", "save_scene", "screenshot", "set_game_view", "set_parent",
                    "set_play_mode", "set_selection", "simulate_input", "wait_for",
                }));
            Assert.That(registry.Tools.Any(t => ToolRegistry.IsInTestFixture(t.Method.DeclaringType)), Is.False,
                "tools declared inside test fixtures are not registered");

            registry.TryGet("run_csharp", out var runCSharp);
            Assert.That(runCSharp.TimeoutMs, Is.EqualTo(120000));
            Assert.That(runCSharp.ReadOnly, Is.False);
            Assert.That(runCSharp.InputSchema["required"].ToObject<string[]>(), Is.EqualTo(new[] { "code" }));
            Assert.That((int)runCSharp.InputSchema["properties"]["timeoutMs"]["default"], Is.EqualTo(60000));

            registry.TryGet("execute_menu_item", out var menu);
            Assert.That(menu.TimeoutMs, Is.EqualTo(30000));
            Assert.That(menu.Description, Does.Contain("modal"));

            registry.TryGet("recompile", out var recompile);
            Assert.That(recompile.TimeoutMs, Is.EqualTo(300000));
            Assert.That(recompile.CarryOverReload, Is.True);
            Assert.That(recompile.InputSchema["properties"]["call"], Is.Null, "ToolCall must not leak into the schema");

            registry.TryGet("screenshot", out var screenshot);
            Assert.That(screenshot.ReadOnly, Is.True);
            Assert.That(screenshot.InputSchema["properties"]["view"]["enum"].ToObject<string[]>(),
                Is.EqualTo(new[] { "game", "scene", "camera" }));
            Assert.That(screenshot.InputSchema["properties"]["target"]["enum"].ToObject<string[]>(),
                Is.EqualTo(new[] { "game", "scene", "camera" }), "deprecated alias of view");
            Assert.That(screenshot.InputSchema["properties"]["camera"]["type"].ToObject<string[]>(), Is.EqualTo(new[] { "string", "integer" }));
            Assert.That(screenshot.InputSchema["properties"]["format"]["enum"].ToObject<string[]>(), Is.EqualTo(new[] { "jpg", "png" }));

            registry.TryGet("set_play_mode", out var playMode);
            Assert.That(playMode.InputSchema["required"].ToObject<string[]>(), Is.EqualTo(new[] { "state" }));
            Assert.That(playMode.InputSchema["properties"]["state"]["enum"].ToObject<string[]>(),
                Is.EqualTo(new[] { "play", "stop", "pause", "resume", "step" }));

            registry.TryGet("run_tests", out var runTests);
            Assert.That(runTests.InputSchema["properties"]["mode"]["enum"].ToObject<string[]>(), Is.EqualTo(new[] { "editMode", "playMode", "all" }));
            Assert.That((string)runTests.InputSchema["properties"]["mode"]["default"], Is.EqualTo("editMode"));
            Assert.That((string)runTests.InputSchema["properties"]["mode"]["description"], Does.Contain("includePlatforms leaves out Editor"));
            Assert.That(runTests.Description, Does.Contain("compile errors").And.Contain("playModeStartScene"));
            Assert.That((int)runTests.InputSchema["properties"]["timeoutSec"]["default"], Is.EqualTo(1800));
            Assert.That((int)runTests.InputSchema["properties"]["waitSec"]["default"], Is.EqualTo(0));
            Assert.That(runTests.InputSchema["required"], Is.Null);
            Assert.That(runTests.TimeoutMs, Is.EqualTo(30000));
            Assert.That(runTests.CarryOverReload, Is.True, "waitSec may span the reload of entering Play Mode");
            Assert.That(runTests.ReadOnly, Is.False);

            registry.TryGet("get_job", out var getJob);
            Assert.That(getJob.InputSchema["required"], Is.Null, "jobId is optional");
            Assert.That((int)getJob.InputSchema["properties"]["waitSec"]["default"], Is.EqualTo(20));
            Assert.That(getJob.ReadOnly, Is.True);
            Assert.That(getJob.CarryOverReload, Is.True);
            Assert.That(getJob.TimeoutMs, Is.EqualTo(45000));

            registry.TryGet("cancel_job", out var cancelJob);
            Assert.That(cancelJob.InputSchema["required"].ToObject<string[]>(), Is.EqualTo(new[] { "jobId" }));
            Assert.That(cancelJob.ReadOnly, Is.False);
            Assert.That(cancelJob.CarryOverReload, Is.True);
            Assert.That(cancelJob.TimeoutMs, Is.EqualTo(45000));

            registry.TryGet("get_logs", out var getLogs);
            Assert.That(getLogs.InputSchema["properties"]["level"]["enum"].ToObject<string[]>(),
                Is.EqualTo(new[] { "log", "warning", "error" }));
            Assert.That((string)getLogs.InputSchema["properties"]["level"]["default"], Is.EqualTo("log"));
        }

        [Test]
        public void FitWithinKeepsAspectRatio()
        {
            Assert.That(ImageScaling.FitWithin(3840, 2160, 1024), Is.EqualTo(new Vector2Int(1024, 576)));
            Assert.That(ImageScaling.FitWithin(1080, 1920, 1024), Is.EqualTo(new Vector2Int(576, 1024)));
            Assert.That(ImageScaling.FitWithin(800, 600, 1024), Is.EqualTo(new Vector2Int(800, 600)));
        }

        [Test]
        public void EstimatesTokensPer28PixelTile()
        {
            Assert.That(ImageScaling.EstimateTokens(1024, 576), Is.EqualTo(37 * 21));
            Assert.That(ImageScaling.EstimateTokens(28, 28), Is.EqualTo(1));
            Assert.That(ImageScaling.EstimateTokens(29, 28), Is.EqualTo(2));
        }

        [Test]
        public void DownscaleAveragesCoveredPixels()
        {
            var black = new Color32(0, 0, 0, 255);
            var white = new Color32(255, 255, 255, 255);
            // 4×2 source: left half black, right half white → 2×1.
            var source = new[] { black, black, white, white, black, black, white, white };
            var result = ImageScaling.Downscale(source, 4, 2, 2, 1);
            Assert.That(result, Is.EqualTo(new[] { black, white }));

            var mixed = ImageScaling.Downscale(new[] { black, white }, 2, 1, 1, 1);
            Assert.That(mixed[0].r, Is.EqualTo(127));
        }

        [Test]
        public void CompilerMessageLosesItsRepeatedLocation()
        {
            const string file = "Assets/Foo.cs";
            Assert.That(CompileTracker.WithoutLocation("Assets/Foo.cs(5,38): error CS0029: Cannot convert", file),
                Is.EqualTo("error CS0029: Cannot convert"));
            Assert.That(CompileTracker.WithoutLocation("error CS0029: Cannot convert", file), Is.EqualTo("error CS0029: Cannot convert"));
            Assert.That(CompileTracker.WithoutLocation("Assets/Other.cs(1,1): x", file), Is.EqualTo("Assets/Other.cs(1,1): x"));
        }

        [Test]
        public void SourceStampStartsAtTheEditorStartUnlessTheProjectDoesNotCompile()
        {
            var stamp = SourceStamp.FromJson(null);
            stamp.OnDomainLoaded(first: true, editorStartedMs: 1000, compilationFailed: false);
            Assert.That(stamp.CompiledAtMs, Is.EqualTo(1000));

            var broken = SourceStamp.FromJson(null);
            broken.OnDomainLoaded(first: true, editorStartedMs: 1000, compilationFailed: true);
            Assert.That(broken.CompiledAtMs, Is.EqualTo(0), "unknown: the loaded code is older than the sources");

            var later = SourceStamp.FromJson(stamp.ToJson());
            later.OnDomainLoaded(first: false, editorStartedMs: 9000, compilationFailed: false);
            Assert.That(later.CompiledAtMs, Is.EqualTo(1000), "a later domain keeps what it knows");
        }

        [Test]
        public void SourceStampMovesOnlyWhenTheCompiledCodeIsLoaded()
        {
            var stamp = new SourceStamp { CompiledAtMs = 1000 };

            // recompile: dated before its refresh, loaded by the domain reload that follows.
            stamp.BeginCheck(5000);
            stamp.OnCompilationStarted(5300);
            stamp.OnCompilationFinished(failed: false, compiledAssemblies: 2);
            Assert.That(stamp.CompiledAtMs, Is.EqualTo(1000), "the old assemblies are still loaded");
            stamp = SourceStamp.FromJson(stamp.ToJson());
            stamp.OnDomainLoaded(first: false, editorStartedMs: 0, compilationFailed: false);
            Assert.That(stamp.CompiledAtMs, Is.EqualTo(5000));

            // A failed compilation leaves the loaded assemblies as they were.
            stamp.BeginCheck(6000);
            stamp.OnCompilationStarted(6100);
            stamp.OnCompilationFinished(failed: true, compiledAssemblies: 1);
            stamp.OnDomainLoaded(first: false, editorStartedMs: 0, compilationFailed: true);
            Assert.That(stamp.CompiledAtMs, Is.EqualTo(5000));

            // Nothing to rebuild: the loaded assemblies already match, no reload follows.
            stamp.BeginCheck(7000);
            stamp.OnCompilationStarted(7050);
            stamp.OnCompilationFinished(failed: false, compiledAssemblies: 0);
            Assert.That(stamp.CompiledAtMs, Is.EqualTo(7000));

            // A compilation Unity started itself (Auto Refresh) is dated by its start, not by its end.
            stamp.OnCompilationStarted(20000);
            stamp.OnCompilationFinished(failed: false, compiledAssemblies: 0);
            Assert.That(stamp.CompiledAtMs, Is.EqualTo(20000));

            // A refresh that started no compilation dates nothing, also not a later compilation.
            stamp.BeginCheck(30000);
            stamp.CancelCheck();
            Assert.That(stamp.CompiledAtMs, Is.EqualTo(20000));
            stamp.OnCompilationStarted(40000);
            stamp.OnCompilationFinished(failed: false, compiledAssemblies: 0);
            Assert.That(stamp.CompiledAtMs, Is.EqualTo(40000));
        }

        [Test]
        public void SourceStampWaitsForAReloadThatIsStillDue()
        {
            var stamp = new SourceStamp { CompiledAtMs = 1000 };
            stamp.BeginCheck(5000);
            stamp.OnCompilationStarted(5100);
            stamp.OnCompilationFinished(failed: false, compiledAssemblies: 1);

            // The reload is held back (locked assemblies); a second pass rebuilds nothing but loads nothing either.
            stamp.BeginCheck(6000);
            stamp.OnCompilationStarted(6100);
            stamp.OnCompilationFinished(failed: false, compiledAssemblies: 0);
            Assert.That(stamp.CompiledAtMs, Is.EqualTo(1000));

            stamp.OnDomainLoaded(first: false, editorStartedMs: 0, compilationFailed: false);
            Assert.That(stamp.CompiledAtMs, Is.EqualTo(6000));
            Assert.That(stamp.PendingMs, Is.EqualTo(0));
        }

        [Test]
        public void SavePathStaysInsideTheProjectAndIsAnImage()
        {
            const string project = "/tmp/kx-project";
            Assert.That(ScreenshotTool.ResolveSavePath("Temp/shot.png", ImageFormat.Jpg, project), Is.EqualTo("/tmp/kx-project/Temp/shot.png"));
            Assert.That(ScreenshotTool.ResolveSavePath("Temp/shot", ImageFormat.Png, project), Is.EqualTo("/tmp/kx-project/Temp/shot.png"));
            Assert.That(ScreenshotTool.ResolveSavePath("Temp/../shot.JPEG", ImageFormat.Png, project), Is.EqualTo("/tmp/kx-project/shot.JPEG"));
            foreach (var bad in new[] { "/etc/x.png", "../x.png", "Temp/../../x.png", "../kx-project-other/x.png", "Assets/Main.unity", "x.webp", "Scripts/A.cs" })
                Assert.Throws<InvalidParamsException>(() => ScreenshotTool.ResolveSavePath(bad, ImageFormat.Jpg, project), bad);
        }

        [Test]
        public void ConsoleModeMapsToLogType()
        {
            Assert.That(ConsoleEntries.TypeOf(1 << 10), Is.EqualTo(LogType.Log));         // ScriptingLog
            Assert.That(ConsoleEntries.TypeOf(1 << 9), Is.EqualTo(LogType.Warning));      // ScriptingWarning
            Assert.That(ConsoleEntries.TypeOf(1 << 8), Is.EqualTo(LogType.Error));        // ScriptingError
            Assert.That(ConsoleEntries.TypeOf((1 << 17) | (1 << 8)), Is.EqualTo(LogType.Exception));
            Assert.That(ConsoleEntries.TypeOf(1 << 12), Is.EqualTo(LogType.Warning));     // ScriptCompileWarning
        }

        [Test]
        public void TestFilterSplitsNamesOrMatchesAGroup()
        {
            var byNames = RunTestsTool.BuildFilters("A.B.C|A.B.D", null, TestMode.EditMode);
            Assert.That(byNames.Single().testNames, Is.EqualTo(new[] { "A.B.C", "A.B.D" }));
            Assert.That(byNames.Single().testMode, Is.EqualTo(TestMode.EditMode));

            var single = RunTestsTool.BuildFilters("My.Namespace", "Fast", TestMode.EditMode);
            Assert.That(single.Length, Is.EqualTo(2));
            Assert.That(single[0].testNames, Is.EqualTo(new[] { "My.Namespace" }));
            Assert.That(single[1].groupNames, Is.EqualTo(new[] { "My\\.Namespace" }));
            Assert.That(single.All(f => f.categoryNames.Single() == "^Fast$"), Is.True);

            var all = RunTestsTool.BuildFilters(null, null, TestMode.EditMode).Single();
            Assert.That(all.testNames, Is.Null);
            Assert.That(all.groupNames, Is.Null);

            // The group regex is unanchored: a test's own name would also run Ns.Fix.SaveAll. A name of a test runs only it.
            var exact = RunTestsTool.BuildFilters("Ns.Fix.Save", "Fast", TestMode.PlayMode, n => n == "Ns.Fix.Save").Single();
            Assert.That(exact.testNames, Is.EqualTo(new[] { "Ns.Fix.Save" }));
            Assert.That(exact.groupNames, Is.Null);
            Assert.That(exact.categoryNames, Is.EqualTo(new[] { "^Fast$" }));
            Assert.That(exact.testMode, Is.EqualTo(TestMode.PlayMode));
            Assert.That(RunTestsTool.BuildFilters("Ns.Fix", null, TestMode.EditMode, n => n == "Ns.Fix.Save").Length, Is.EqualTo(2),
                "anything else keeps the substring match");
            Assert.That(RunTestsTool.BuildFilters("Ns.Fix.Save|Ns.Fix.Load", null, TestMode.EditMode, _ => throw new AssertionException("not asked"))
                .Single().testNames.Length, Is.EqualTo(2));
        }

        [Test]
        public void TestFilterEscapesAPipeInsideAName()
        {
            Assert.That(RunTestsTool.SplitNames(@"Fix.Check(""a\|b"")|Fix.Other"), Is.EqualTo(new[] { @"Fix.Check(""a|b"")", "Fix.Other" }));
            Assert.That(RunTestsTool.SplitNames(@"Fix.Check(""a\\"")|Fix.Other"), Is.EqualTo(new[] { @"Fix.Check(""a\"")", "Fix.Other" }));
            Assert.That(RunTestsTool.SplitNames(@"A.B\\|A.C"), Is.EqualTo(new[] { @"A.B\", "A.C" }), "an escaped backslash before the separator ends the name");
            Assert.That(RunTestsTool.SplitNames(@"Fix.Check(""a\n"")"), Is.EqualTo(new[] { @"Fix.Check(""a\n"")" }), "any other backslash stays");
            Assert.That(RunTestsTool.SplitNames(@" A.B | |A.C\"), Is.EqualTo(new[] { "A.B", @"A.C\" }), "a trailing backslash stays");

            // One escaped name is a single value: an exact name plus a group, the '|' regex-escaped in the group.
            var single = RunTestsTool.BuildFilters(@"Ns.Fix.Check(""a\|b"")", null, TestMode.EditMode);
            Assert.That(single.Length, Is.EqualTo(2));
            Assert.That(single[0].testNames, Is.EqualTo(new[] { @"Ns.Fix.Check(""a|b"")" }));
            Assert.That(single[1].groupNames, Is.EqualTo(new[] { @"Ns\.Fix\.Check\(""a\|b""\)" }));

            Assert.That(RunTestsTool.EscapeName(@"Fix.Check(""a|b"",""c\"")"), Is.EqualTo(@"Fix.Check(""a\|b"",""c\\"")"));
            foreach (var name in new[] { @"Fix.Check(""a|b"")", @"Fix.Check(""a\"")", @"Fix.Check(""\|"")", "A|", @"\", "Ns.Fix.Plain" })
            {
                var escaped = RunTestsTool.EscapeName(name);
                Assert.That(RunTestsTool.SplitNames(escaped), Is.EqualTo(new[] { name }), name);
                Assert.That(RunTestsTool.SplitNames(escaped + "|" + escaped), Is.EqualTo(new[] { name, name }), name);
            }
        }

        /// <summary>Fixtures for <see cref="TestNamesFindsTestMethodsByFullName"/>; never run (abstract, or no fixture).</summary>
        public abstract class NameFixtureBase
        {
            [Test] public void Inherited() { }
        }

        [Explicit("a fixture for a name lookup")]
        public class NameFixture : NameFixtureBase
        {
            [Test] public void Save() { }
            [TestCase(1)] public void Cases(int i) { }
            public void Helper() { }
        }

        [Test]
        public void TestNamesFindsTestMethodsByFullName()
        {
            var assemblies = new[] { typeof(BuiltInToolTests).Assembly };
            bool Named(string name) => TestNames.IsTestMethod(name, assemblies);
            Assert.That(Named("Kensei.UnityMcp.Tests.BuiltInToolTests.TestNamesFindsTestMethodsByFullName"), Is.True);
            Assert.That(Named("Kensei.UnityMcp.Tests.BuiltInToolTests+NameFixture.Save"), Is.True, "a nested fixture is Outer+Inner");
            Assert.That(Named("Kensei.UnityMcp.Tests.BuiltInToolTests+NameFixture.Cases"), Is.True, "a parameterized method");
            Assert.That(Named("Kensei.UnityMcp.Tests.BuiltInToolTests+NameFixture.Inherited"), Is.True, "a test of the base class");
            Assert.That(Named("Kensei.UnityMcp.Tests.BuiltInToolTests+NameFixtureBase.Inherited"), Is.False, "an abstract class is no fixture");
            Assert.That(Named("Kensei.UnityMcp.Tests.BuiltInToolTests+NameFixture.Helper"), Is.False, "not a test");
            Assert.That(Named("Kensei.UnityMcp.Tests.BuiltInToolTests+NameFixture.Sav"), Is.False);
            Assert.That(Named("Kensei.UnityMcp.Tests.BuiltInToolTests"), Is.False, "a fixture");
            Assert.That(Named("Kensei.UnityMcp.Tests"), Is.False, "a namespace");
            Assert.That(Named("Save"), Is.False);
            Assert.That(Named(""), Is.False);
            Assert.That(Named("Kensei.UnityMcp.Tests.BuiltInToolTests."), Is.False);
        }

        [Test]
        public void EachPartGetsItsOwnModeAndNoPlatform()
        {
            Assert.That(RunTestsTool.PartModes(TestRunMode.EditMode), Is.EqualTo(new[] { TestMode.EditMode }));
            Assert.That(RunTestsTool.PartModes(TestRunMode.PlayMode), Is.EqualTo(new[] { TestMode.PlayMode }));
            Assert.That(RunTestsTool.PartModes(TestRunMode.All), Is.EqualTo(new[] { TestMode.EditMode, TestMode.PlayMode }),
                "one Execute with both modes would skip the PlayMode tests");

            foreach (var mode in RunTestsTool.PartModes(TestRunMode.All))
            {
                var filters = RunTestsTool.BuildFilters("My.Namespace", null, mode);
                Assert.That(filters.Length, Is.EqualTo(2));
                Assert.That(filters.All(f => f.testMode == mode), Is.True);
                Assert.That(filters.All(f => f.targetPlatform == null), Is.True, "a target platform means a player build");
            }
        }

        [Test]
        public void PlayModeActionsThatBreakATestRunAreBlocked()
        {
            Assert.That(PlayModeTool.BlockedDuringTestRun(PlayModeAction.Play, false), Is.True);
            Assert.That(PlayModeTool.BlockedDuringTestRun(PlayModeAction.Stop, false), Is.True);
            Assert.That(PlayModeTool.BlockedDuringTestRun(PlayModeAction.Pause, false), Is.True);
            Assert.That(PlayModeTool.BlockedDuringTestRun(PlayModeAction.Resume, true), Is.False, "unpausing a paused run helps it");
            Assert.That(PlayModeTool.BlockedDuringTestRun(PlayModeAction.Step, true), Is.False, "a step of a paused run");
            Assert.That(PlayModeTool.BlockedDuringTestRun(PlayModeAction.Step, false), Is.True, "a step would pause a running run");
        }
    }
}
