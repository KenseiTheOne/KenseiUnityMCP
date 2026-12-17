using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Kensei.UnityMcp.Tools;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.Profiling;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tests
{
    /// <summary>
    /// get_render_stats in Edit Mode: the Game view is repainted every Editor tick and the profiler counters are read
    /// across those ticks. Test objects live far from the origin, where no camera of the open scene sees them.
    /// </summary>
    public class RenderStatsTests
    {
        static readonly Vector3 Far = new Vector3(5000, 5000, 5000);

        readonly List<Object> _created = new List<Object>();
        bool _openedGameView;
        ClosedViews _closed;

        [SetUp]
        public void SetUp()
        {
            // So that the tests which need an Editor without a Game view run in batch mode; TearDown puts back what was open.
            _closed = CloseViewsInBatchMode();
            _openedGameView = GameViewApi.MainView() == null;
            if (_openedGameView) GameViewApi.OpenGameView();
            var camera = Create(new GameObject("KxStatsCamera", typeof(Camera))).GetComponent<Camera>();
            camera.transform.position = Far + new Vector3(0, 0, -10);
            camera.clearFlags = CameraClearFlags.SolidColor;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var obj in _created)
                if (obj != null) Object.DestroyImmediate(obj);
            _created.Clear();
            if (_openedGameView) CloseGameViews();
            Reopen(_closed);
            _closed = default;
            Assert.That(RenderStatsSession.LiveRecorders, Is.EqualTo(0), "a test left profiler recorders behind");
        }

        /// <summary>What <see cref="CloseViewsInBatchMode"/> closed, for <see cref="Reopen"/>.</summary>
        internal struct ClosedViews
        {
            public bool Any, Simulator;
            public int Selected;
        }

        /// <summary>
        /// Batch mode only (there nobody's layout is at stake): closes the Game view that earlier Play Mode tests left
        /// open, so that tests about an Editor without one can run. Later fixtures may count on that view, hence <see cref="Reopen"/>.
        /// </summary>
        internal static ClosedViews CloseViewsInBatchMode()
        {
            var closed = new ClosedViews { Selected = -1 };
            if (!Application.isBatchMode) return closed;
            var view = GameViewApi.MainView();
            // Unity's own null check throughout: a closed window is a destroyed object, not a null reference.
            if (view == null) return closed;
            closed.Any = true;
            closed.Simulator = GameViewApi.IsSimulator(view);
            if (GameViewApi.IsGameView(view)) closed.Selected = GameViewApi.SelectedIndex(view);
            CloseGameViews();
            return closed;
        }

        /// <summary>Opens a view of the kind that was closed, on the size it had; it will not be where or as large as it was.</summary>
        internal static void Reopen(ClosedViews closed)
        {
            if (!closed.Any || GameViewApi.MainView() != null) return;
            var view = GameViewApi.OpenGameView();
            if (closed.Selected >= 0 && closed.Selected < GameViewApi.Entries().Count) GameViewApi.Select(view, closed.Selected);
            if (closed.Simulator) PlayModeWindow.SetViewType(PlayModeWindow.PlayModeViewTypes.SimulatorView);
        }

        T Create<T>(T obj) where T : Object
        {
            _created.Add(obj);
            return obj;
        }

        void AddCubes(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var cube = Create(GameObject.CreatePrimitive(PrimitiveType.Cube));
                cube.name = "KxStatsCube";
                cube.transform.position = Far + new Vector3(i % 4 - 1.5f, i / 4 - 1.5f, 0);
                cube.transform.localScale = Vector3.one * 0.5f;
                // Shadow passes would draw the cubes again.
                cube.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.Off;
            }
        }

        static void CloseGameViews()
        {
            for (var view = GameViewApi.MainView(); view != null; view = GameViewApi.MainView()) view.Close();
        }

        /// <summary>Runs <paramref name="start"/> while the Editor keeps ticking, as the dispatcher does for a tool call.</summary>
        internal static IEnumerator Await<T>(Func<Task<T>> start, Action<Task<T>> check, Action whileRunning = null)
        {
            Task<T> task;
            using (MainThread.KeepAwake())
            {
                task = start();
                var clock = Stopwatch.StartNew();
                var ticks = 0;
                while (!task.IsCompleted && clock.ElapsedMilliseconds < 60000)
                {
                    yield return null;
                    if (++ticks == 4) whileRunning?.Invoke();
                }
            }
            Assert.That(task.IsCompleted, Is.True, "the call did not finish");
            check(task);
        }

        internal static IEnumerator Call(string tool, JObject arguments, Action<ToolResult> check)
        {
            ToolRegistry.Discover(_ => { }).TryGet(tool, out var descriptor);
            Assert.That(descriptor, Is.Not.Null, tool);
            var call = new ToolCall("test", false, DateTime.UtcNow);
            return Await(() => descriptor.Invoke(descriptor.BindArguments(arguments, call)), task =>
            {
                Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
                check(task.Result);
            });
        }

        internal static string Text(ToolResult result) => (string)result.ToJson()["content"].Last(c => (string)c["type"] == "text")["text"];

        /// <summary>min, median and max of a table row; the row may be labelled "label (N frames)".</summary>
        internal static double[] Row(string report, string label)
        {
            var row = new Regex("^" + Regex.Escape(label) + @"(?: \(\d+ frames\))? +(\d.*)$");
            var cells = report.Split('\n').Select(l => row.Match(l)).FirstOrDefault(m => m.Success);
            Assert.That(cells, Is.Not.Null, $"no '{label}' row in:\n{report}");
            return Regex.Matches(cells.Groups[1].Value, @"\d+(\.\d+)?").Cast<Match>()
                .Select(m => double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture)).Take(3).ToArray();
        }

        [Test]
        public void RowHelperReadsTheThreeCellsWhateverTheLabelSuffix()
        {
            const string report = "H\n                     min  median   max\ngpu ms (11 frames)  0.46    0.54  1.85\ngpu                    1       2     3\nmem              1.5 MB  2.0 MB  3 GB";
            Assert.That(Row(report, "gpu ms"), Is.EqualTo(new[] { 0.46, 0.54, 1.85 }), "the frame count of the label is not a cell");
            Assert.That(Row(report, "gpu"), Is.EqualTo(new[] { 1.0, 2.0, 3.0 }), "a label is matched whole");
            Assert.That(Row(report, "mem"), Is.EqualTo(new[] { 1.5, 2.0, 3.0 }));
        }

        // ------------------------------------------------------------------ report

        static readonly StatMetric DrawCalls = new StatMetric("draw calls", StatUnit.Count, ProfilerCategory.Render, StatFlags.WorstFrameContext, "Draw Calls Count");
        static readonly StatMetric Loop = new StatMetric("player loop ms", StatUnit.Time, ProfilerCategory.Internal, StatFlags.RanksFrames, "PlayerLoop");
        static readonly StatMetric Shadows = new StatMetric("shadow casters", StatUnit.Count, ProfilerCategory.Render, StatFlags.Detail, "Shadow Casters Count");
        static readonly StatMetric Gpu = new StatMetric("gpu ms", StatUnit.Time, ProfilerCategory.Render, StatFlags.FrameTiming, "GPU Frame Time");
        static readonly StatMetric Alloc = new StatMetric("gc alloc per frame", StatUnit.Bytes, ProfilerCategory.Memory, StatFlags.WorstFrameContext, "GC Allocated In Frame");
        static readonly StatMetric Missing = new StatMetric("no such thing", StatUnit.Count, ProfilerCategory.Render, StatFlags.None, "Kx No Such Counter");

        [Test]
        public void ReportHasMinMedianMaxPerMetricAndNamesTheWorstFrame()
        {
            var data = new RenderStatsData(
                new[] { DrawCalls, Loop, Shadows, Gpu, Alloc, Missing },
                new[]
                {
                    new double[] { 3, 3, 6, 3 },
                    new double[] { 1e6, 2e6, 5.5e6, 1.25e6 },
                    new double[] { 0, 0, 0, 0 },
                    new double[] { 0, 0, 2e6, 4e6 },
                    new double[] { 100, 2048, 3 * 1024 * 1024, 100 },
                    null,
                },
                new[] { 40, 41, 42, 43 });

            var report = RenderStatsReport.Format("Render stats: test", data, new[] { "A note." });
            Assert.That(report, Is.EqualTo(string.Join("\n",
                "Render stats: test",
                "                      min  median     max",
                "draw calls              3       3       6",
                "player loop ms       1.00    1.25    5.50",
                "gpu ms (2 frames)    2.00    2.00    4.00",
                "gc alloc per frame  100 B   100 B  3.0 MB",
                "Worst frame: #3 of 4 (Time.frameCount 42), player loop ms 5.50; draw calls 6, gc alloc per frame 3.0 MB",
                "0 in every frame: shadow casters",
                "Not available here: no such thing",
                "A note.")));
        }

        [Test]
        public void ReportOmitsTheWorstFrameWhenNothingRanksFrames()
        {
            var data = new RenderStatsData(new[] { DrawCalls, Gpu }, new[] { new double[] { 1, 2 }, new double[] { 0, 0 } }, new[] { 1, 2 });
            var report = RenderStatsReport.Format("H", data, new string[0]);
            Assert.That(report, Does.Not.Contain("Worst frame"));
            Assert.That(report, Does.Contain("Not available here: gpu ms"), "a frame timing counter that never reported is not shown as 0");

            // Time.frameCount names a frame only where it counts them: in Play Mode.
            var editMode = new RenderStatsData(new[] { Loop }, new[] { new double[] { 1e6, 3e6, 2e6 } }, new[] { 7, 7, 8 });
            Assert.That(RenderStatsReport.Format("H", editMode, new string[0]), Does.EndWith("\nWorst frame: #2 of 3, player loop ms 3.00"));
        }

        [Test]
        public void LateCountersAreMatchedToTheFrameTheyDescribe()
        {
            // One reading per frame; the reading of frame n says what frame n - lag cost. Readings 0-1 are warm-up
            // frames, 2-5 the four sampled frames, 6-9 the frames it takes the counter to report the last of them.
            var readings = new double[] { 900, 901, 902, 903, 10, 11, 12, 13, 904, 905 };
            Assert.That(RenderStatsSession.MatchLate(readings, new[] { 2, 3, 4, 5 }, 2), Is.EqualTo(new double[] { 10, 11, 12, 13 }));
            Assert.That(RenderStatsSession.MatchLate(readings, new[] { 2, 3, 4, 5 }, 0), Is.EqualTo(new double[] { 902, 903, 10, 11 }),
                "without the lag every value would be two frames off");
            Assert.That(RenderStatsSession.MatchLate(readings, new[] { 2, 3, 4, 5 }, 4), Is.EqualTo(new double[] { 12, 13, 904, 905 }));

            // Sampling cut short: the frames whose reading never came are "no data", and so is everything of an empty run.
            Assert.That(RenderStatsSession.MatchLate(readings, new[] { 6, 7, 8, 9 }, 2), Is.EqualTo(new double[] { 904, 905, 0, 0 }));
            Assert.That(RenderStatsSession.MatchLate(new double[0], new[] { 0 }, 4), Is.EqualTo(new double[] { 0 }));
            Assert.That(RenderStatsSession.MatchLate(readings, new int[0], 4), Is.Empty);

            // Samples need not be consecutive readings (Play Mode skips nothing, but a frame may be left out).
            Assert.That(RenderStatsSession.MatchLate(readings, new[] { 0, 3 }, RenderStatsSession.FrameTimingLag), Is.EqualTo(new double[] { 10, 13 }));
        }

        [Test]
        public void AllZeroDrawCallsMeanTheGameViewDidNotDraw()
        {
            RenderStatsData Data(params double[] drawCalls) =>
                new RenderStatsData(new[] { Loop, DrawCalls }, new[] { new double[drawCalls.Length], drawCalls }, new int[drawCalls.Length]);
            Assert.That(RenderStatsTool.NothingDrawn(Data(0, 0, 0)), Is.True, "a Game view hidden behind another tab");
            Assert.That(RenderStatsTool.NothingDrawn(Data(0, 4, 0)), Is.False);
            Assert.That(RenderStatsTool.NothingDrawn(new RenderStatsData(new[] { DrawCalls }, new double[][] { null }, new int[2])), Is.False,
                "no draw call counter, no verdict");
        }

        [Test]
        public void ValuesAreShortButExactWhereBudgetsNeedIt()
        {
            Assert.That(RenderStatsReport.FormatValue(99999, StatUnit.Count), Is.EqualTo("99999"));
            Assert.That(RenderStatsReport.FormatValue(123456, StatUnit.Count), Is.EqualTo("123.5k"));
            Assert.That(RenderStatsReport.FormatValue(2_500_000, StatUnit.Count), Is.EqualTo("2.50M"));
            Assert.That(RenderStatsReport.FormatValue(1023, StatUnit.Bytes), Is.EqualTo("1023 B"));
            Assert.That(RenderStatsReport.FormatValue(1536, StatUnit.Bytes), Is.EqualTo("1.5 KB"));
            Assert.That(RenderStatsReport.FormatValue(3.5 * 1024 * 1024 * 1024, StatUnit.Bytes), Is.EqualTo("3.50 GB"));
            Assert.That(RenderStatsReport.FormatValue(16_666_667, StatUnit.Time), Is.EqualTo("16.67"));
            Assert.That(RenderStatsReport.FormatValue(250_000_000, StatUnit.Time), Is.EqualTo("250.0"));
            Assert.That(RenderStatsReport.FormatValue(99_996_000, StatUnit.Time), Is.EqualTo("100.0"));
        }

        [Test]
        public void ToolIsReadOnlyWithAFrameCountAndAParticleSwitch()
        {
            ToolRegistry.Discover(_ => { }).TryGet("get_render_stats", out var tool);
            Assert.That(tool.ReadOnly, Is.True, "a call cut short by a domain reload is retried by the bridge");
            Assert.That(tool.TimeoutMs, Is.EqualTo(30000));
            Assert.That(tool.InputSchema["required"], Is.Null);
            Assert.That((int)tool.InputSchema["properties"]["frames"]["default"], Is.EqualTo(30));
            Assert.That((bool)tool.InputSchema["properties"]["particleSystems"]["default"], Is.False);
            Assert.That(tool.Description, Does.Contain("relative, not device numbers"));
        }

        // ------------------------------------------------------------------ sampling

        [UnityTest]
        public IEnumerator SamplesAKnownSceneAndReleasesItsRecorders()
        {
            AddCubes(4);
            string first = null, second = null;
            var liveWhileSampling = 0;
            yield return Await(() => RenderStatsTool.Sample(StatMetric.Defaults, 12, false, 20000),
                task => first = task.Result, () => liveWhileSampling = RenderStatsSession.LiveRecorders);
            Assert.That(liveWhileSampling, Is.GreaterThan(10), "recorders are live while frames are sampled");
            Assert.That(RenderStatsSession.LiveRecorders, Is.EqualTo(0), "and released when the call ends");

            Assert.That(first, Does.Match(@"^Render stats: Edit Mode, Game view \d+×\d+, 12 frames in \d+\.\d s\n"), first);
            Assert.That(first.Split('\n')[1], Does.Match(@"^\s+min\s+median\s+max$"));
            Assert.That(first, Does.Contain("\nEditor numbers are relative").And.Contain("\nEdit Mode: "));
            Assert.That(first, Does.Match(@"\nWorst frame: #\d+ of 12(, | \(Time\.frameCount \d+\), )player loop ms \d"), first);
            foreach (var label in new[] { "draw calls", "batches", "setpass calls", "triangles", "vertices", "frame ms", "player loop ms",
                         "gc alloc per frame", "gc used mem", "total used mem" })
                Assert.That(Row(first, label).Length, Is.EqualTo(3), label);
            Assert.That(first, Does.Not.Contain("Not available here: draw calls"));
            Assert.That(Row(first, "draw calls")[1], Is.InRange(1, 50), first);
            Assert.That(Row(first, "triangles")[1], Is.GreaterThanOrEqualTo(4 * 12), first);
            Assert.That(Row(first, "total used mem")[1], Is.GreaterThan(1), first);

            // The frame timing counters are matched to the sampled frames, not read late: a frame's main thread time
            // cannot be longer than the frame (the slow frames of the test setup just before would be).
            Assert.That(Row(first, "cpu main thread ms")[2], Is.LessThanOrEqualTo(Row(first, "frame ms")[2] + 1), first);

            AddCubes(3);
            yield return Await(() => RenderStatsTool.Sample(StatMetric.Defaults, 12, false, 20000), task => second = task.Result);
            // A cube is 12 triangles and 24 vertices each time it is drawn (once per pass: depth, colour), so three more
            // cubes add a whole number of 36 triangles, whatever else is in the scene.
            var triangles = Row(second, "triangles")[1] - Row(first, "triangles")[1];
            Assert.That(triangles, Is.InRange(36, 4 * 36), first + "\n---\n" + second);
            Assert.That(triangles % 36, Is.EqualTo(0), first + "\n---\n" + second);
            Assert.That(Row(second, "vertices")[1] - Row(first, "vertices")[1], Is.EqualTo(triangles * 2), first + "\n---\n" + second);
        }

        [UnityTest]
        public IEnumerator ACounterThisUnityLacksIsReportedAndTheRestStillSampled()
        {
            yield return Await(() => RenderStatsTool.Sample(new[] { DrawCalls, Missing }, 6, false, 20000), task =>
            {
                Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
                Assert.That(task.Result, Does.Contain("\nNot available here: no such thing\n"));
                Assert.That(Row(task.Result, "draw calls").Length, Is.EqualTo(3));
                Assert.That(task.Result, Does.Not.Contain("\nno such thing "));
            }, () => Assert.That(RenderStatsSession.LiveRecorders, Is.EqualTo(1), "only the counter that exists has a recorder"));
        }

        [UnityTest]
        public IEnumerator ACallWhoseRecordersAreReleasedUnderItReportsWhatItHad()
        {
            // What the session's reload hook does to a call in flight (that the hook is really called on a reload is
            // RenderStatsReloadTests' business). In a real reload the call is abandoned; here it gets to finish.
            yield return Await(() => RenderStatsTool.Sample(StatMetric.Defaults, RenderStatsTool.MaxFrames, false, 20000), task =>
                {
                    Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
                    Assert.That(task.Result, Does.Match(@"\nSampled \d+ of 600 frames: a domain reload started\.\n"), task.Result);
                },
                () =>
                {
                    Assert.That(RenderStatsSession.LiveRecorders, Is.GreaterThan(0));
                    RenderStatsSession.DisposeAll();
                    Assert.That(RenderStatsSession.LiveRecorders, Is.EqualTo(0));
                });
        }

        [UnityTest]
        public IEnumerator StopsAtTheTimeLimitWithWhatItHas()
        {
            // The test's own clock: it passes the limit when it is asked the ninth time, that is after eight Editor
            // ticks, whatever they took. Two of them are warm-up, six are sampled.
            var asked = 0;
            yield return Await(() => RenderStatsTool.Sample(new[] { DrawCalls }, RenderStatsTool.MaxFrames, false, 20000, () => asked++ < 8 ? 0 : 20001), task =>
            {
                Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
                Assert.That(task.Result, Does.StartWith("Render stats: Edit Mode, ").And.Contain(", 6 frames in 20.0 s\n"), task.Result);
                Assert.That(task.Result, Does.Contain("\nSampled 6 of 600 frames: the 20 s time limit was reached.\n"), task.Result);
            });
        }

        [UnityTest]
        public IEnumerator TheTimeLimitDoesNotCutTheFramesAlreadySampled()
        {
            // The limit passes while the late counters are still awaited: the frames are all there, so nothing is said.
            var asked = 0;
            yield return Await(() => RenderStatsTool.Sample(new[] { DrawCalls }, 3, false, 20000, () => asked++ < 6 ? 0 : 20001), task =>
            {
                Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
                Assert.That(task.Result, Does.Contain(", 3 frames in ").And.Not.Contain("time limit"), task.Result);
            });
        }

        [UnityTest]
        public IEnumerator EditModeWithoutAGameViewIsAnErrorThatSaysWhatToDo()
        {
            // Closing the views of an Editor somebody works in would rearrange their layout; in batch mode SetUp has closed them.
            if (!_openedGameView) Assert.Ignore("a Game view was open before the test: this test only runs in batch mode or an Editor without one");
            CloseGameViews();
            _openedGameView = false;
            yield return Await(() => RenderStatsTool.Sample(new[] { DrawCalls }, 3, false, 20000), task =>
            {
                Assert.That(task.Exception?.InnerException, Is.InstanceOf<ToolException>());
                Assert.That(task.Exception.InnerException.Message, Does.Contain("No Game view is open").And.Contain("set_game_view"));
            });
        }

        [Test]
        public void FrameCountIsValidated()
        {
            foreach (var frames in new[] { 0, -1, RenderStatsTool.MaxFrames + 1 })
            {
                var task = RenderStatsTool.Sample(StatMetric.Defaults, frames, false, 20000);
                Assert.That(task.Exception?.InnerException, Is.InstanceOf<InvalidParamsException>(), frames.ToString());
            }
        }

        [UnityTest]
        public IEnumerator ToolRunsThroughTheRegistry() =>
            Call("get_render_stats", new JObject { ["frames"] = 2 }, result =>
            {
                Assert.That(result.IsError, Is.False, Text(result));
                Assert.That(Text(result), Does.StartWith("Render stats: Edit Mode, Game view ").And.Contain(", 2 frames in "));
                Assert.That(Text(result), Does.Not.Contain("Particle systems"));
            });

        // ------------------------------------------------------------------ particle systems

#if KENSEI_MCP_PARTICLES
        [UnityTest]
        public IEnumerator ListsParticleSystemsWithTheirCountsAndMaterial()
        {
            var material = Create(new Material(Shader.Find("Particles/Standard Unlit")) { name = "KxSparks", renderQueue = (int)RenderQueue.Transparent });
            var parent = Create(new GameObject("KxVfx"));
            parent.transform.position = Far;
            var busy = NewParticleSystem(parent, "Sparks", material, 500);
            busy.Emit(25);
            var idle = NewParticleSystem(parent, "Smoke", null, 64);
            Assert.That(busy.particleCount, Is.EqualTo(25), "particles emitted in Edit Mode stay alive");

            yield return Await(() => RenderStatsTool.Sample(new[] { DrawCalls }, 6, true, 20000), task =>
            {
                Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
                var lines = task.Result.Split('\n');
                var start = Array.FindIndex(lines, l => l.StartsWith("Particle systems:", StringComparison.Ordinal));
                Assert.That(start, Is.GreaterThan(0), task.Result);
                Assert.That(lines[start], Is.EqualTo("Particle systems: 2 active, 25 particles alive:"));
                Assert.That(lines[start + 1], Is.EqualTo("  KxVfx/Sparks: alive 25, peak 25, max 500, unlit transparent, shader 'Particles/Standard Unlit'"));
                Assert.That(lines[start + 2], Is.EqualTo("  KxVfx/Smoke: alive 0, peak 0, max 64, no material"));
            });
            Assert.That(idle != null, Is.True, "the idle system is listed although it has no particles");
        }

        ParticleSystem NewParticleSystem(GameObject parent, string name, Material material, int maxParticles)
        {
            var go = Create(new GameObject(name, typeof(ParticleSystem)));
            go.transform.SetParent(parent.transform, false);
            var system = go.GetComponent<ParticleSystem>();
            system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var main = system.main;
            main.maxParticles = maxParticles;
            main.playOnAwake = false;
            go.GetComponent<ParticleSystemRenderer>().sharedMaterial = material;
            return system;
        }

        [Test]
        public void LitIsGuessedFromTheShader()
        {
            foreach (var (shader, lit) in new[]
                     {
                         ("Particles/Standard Unlit", false), ("Particles/Standard Surface", true), ("Unlit/Color", false),
                         ("Standard", true), ("Sprites/Default", false), ("Legacy Shaders/Particles/Additive", false),
                         ("Legacy Shaders/Particles/VertexLit Blended", true),
                     })
            {
                var found = Shader.Find(shader);
                Assert.That(found, Is.Not.Null, shader);
                Assert.That(RenderStatsTool.IsLit(found), Is.EqualTo(lit), shader);
            }
        }
#endif
    }

    /// <summary>
    /// The one thing the other tests cannot show: that a real domain reload releases the recorders of a call in flight.
    /// The test reloads the domain itself, so it keeps nothing in fields and reads what happened from SessionState.
    /// </summary>
    public class RenderStatsReloadTests
    {
        const string BeforeKey = "Kensei.UnityMcp.Tests.RecordersBeforeReload";
        const string AtReloadKey = "Kensei.UnityMcp.Tests.RecordersAtReload";

        [UnityTest]
        public IEnumerator ADomainReloadReleasesTheRecordersOfACallInFlight()
        {
            SessionState.EraseInt(AtReloadKey);
            // Never disposed here: it stands for the session of a call that the reload abandons mid-await.
            var session = new RenderStatsSession(StatMetric.Defaults, 4);
            SessionState.SetInt(BeforeKey, session.Disposed ? 0 : RenderStatsSession.LiveRecorders);
            // Subscribed after the session's own hook (its class is initialized by now), so it runs after that hook
            // and records what it left behind.
            AssemblyReloadEvents.beforeAssemblyReload += RecordLiveRecorders;
            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            var before = SessionState.GetInt(BeforeKey, -1);
            var atReload = SessionState.GetInt(AtReloadKey, -1);
            SessionState.EraseInt(BeforeKey);
            SessionState.EraseInt(AtReloadKey);
            Assert.That(before, Is.GreaterThan(0), "recorders were live when the reload was requested");
            Assert.That(atReload, Is.EqualTo(0), "and released by the time the domain was unloaded (-1: the reload never reached the test's own hook)");
        }

        static void RecordLiveRecorders() => SessionState.SetInt(AtReloadKey, RenderStatsSession.LiveRecorders);
    }

    /// <summary>
    /// get_render_stats in Play Mode, entered without a domain reload so that the test's own state survives. Batch mode
    /// has no Game view, so nothing is asserted about what was drawn: the tests are about which frames are sampled.
    /// </summary>
    public class RenderStatsPlayModeTests
    {
        EnterPlayModeOptions _savedOptions;
        bool _savedOptionsEnabled;
        GameObject _camera;

        [SetUp]
        public void SetUp()
        {
            _savedOptions = EditorSettings.enterPlayModeOptions;
            _savedOptionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload;
            _camera = new GameObject("KxStatsPlayCamera", typeof(Camera));
        }

        [TearDown]
        public void TearDown()
        {
            // A failed test may still be in Play Mode: leave it, so the next test starts clean.
            if (EditorApplication.isPlaying)
            {
                EditorApplication.isPaused = false;
                EditorApplication.isPlaying = false;
            }
            EditorSettings.enterPlayModeOptions = _savedOptions;
            EditorSettings.enterPlayModeOptionsEnabled = _savedOptionsEnabled;
            if (_camera != null) Object.DestroyImmediate(_camera);
            Assert.That(RenderStatsSession.LiveRecorders, Is.EqualTo(0), "a test left profiler recorders behind");
        }

        [UnityTest]
        public IEnumerator SamplesGameFramesAndNamesTheWorstByItsFrameCount()
        {
            yield return new EnterPlayMode();
            Assert.That(EditorApplication.isPlaying, Is.True);
            var runInBackground = Application.runInBackground;
            var firstFrame = Time.frameCount;
            string report = null;
            yield return RenderStatsTests.Await(() => RenderStatsTool.Sample(StatMetric.Defaults, 10, false, 20000), task =>
            {
                Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
                report = task.Result;
            });

            Assert.That(report, Does.Match(@"^Render stats: Play Mode, [\w ,]+ \d+×\d+, 10 frames in \d+\.\d s\n"), report);
            Assert.That(report, Does.Not.Contain("\nEdit Mode: "), report);
            Assert.That(RenderStatsTests.Row(report, "player loop ms").Length, Is.EqualTo(3), report);
            Assert.That(RenderStatsTests.Row(report, "frame ms")[0], Is.GreaterThan(0), report);

            // Ten game frames were sampled, after the warm-up ones and before the ones the late counters needed.
            var worst = Regex.Match(report, @"\nWorst frame: #(\d+) of 10 \(Time\.frameCount (\d+)\), player loop ms ");
            Assert.That(worst.Success, Is.True, report);
            var frame = int.Parse(worst.Groups[2].Value) - int.Parse(worst.Groups[1].Value);
            Assert.That(frame, Is.GreaterThan(firstFrame), "frames are counted from after the call started");
            Assert.That(Time.frameCount, Is.GreaterThanOrEqualTo(frame + 10 + RenderStatsSession.FrameTimingLag), report);

            Assert.That(Application.runInBackground, Is.EqualTo(runInBackground), "the override that keeps frames coming is undone");
            Assert.That(RenderStatsSession.LiveRecorders, Is.EqualTo(0));
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator APausedGameIsRefusedAlsoWhileAScreenshotHasResumedIt()
        {
            yield return new EnterPlayMode();
            EditorApplication.isPaused = true;
            yield return null;
            Assert.That(EditorApplication.isPaused, Is.True);

            var refused = RenderStatsTool.Sample(StatMetric.Defaults, 5, false, 20000);
            Assert.That(refused.Exception?.InnerException, Is.InstanceOf<ToolException>());
            Assert.That(refused.Exception.InnerException.Message, Does.StartWith("Play Mode is paused"));

            // A screenshot resumes the game for the frame it grabs and pauses it again. A call that arrives meanwhile
            // sees a running game; if it sampled, the game would run on past the paused frame for all its frames.
            ScreenshotTool.BeginGrab();
            try
            {
                Assert.That(EditorApplication.isPaused, Is.False, "the grab has resumed the game");
                Assert.That(ScreenshotTool.ResumedForGrab, Is.True);
                var frame = Time.frameCount;
                refused = RenderStatsTool.Sample(StatMetric.Defaults, 5, false, 20000);
                Assert.That(refused.Exception?.InnerException, Is.InstanceOf<ToolException>(), "still paused as far as the caller is concerned");
                Assert.That(refused.Exception.InnerException.Message, Does.StartWith("Play Mode is paused: another call (screenshot, record_frames or wait_for) has resumed it"));
                Assert.That(Time.frameCount, Is.EqualTo(frame));
            }
            finally
            {
                ScreenshotTool.EndGrab();
            }
            Assert.That(EditorApplication.isPaused, Is.True, "the grab pauses the game again");
            Assert.That(ScreenshotTool.ResumedForGrab, Is.False);
            Assert.That(RenderStatsSession.LiveRecorders, Is.EqualTo(0));

            EditorApplication.isPaused = false;
            yield return new ExitPlayMode();
        }
    }
}
