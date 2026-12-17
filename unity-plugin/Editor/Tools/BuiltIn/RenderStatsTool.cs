using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal static class RenderStatsTool
    {
        internal const int MaxFrames = 600;
        const int SampleBudgetMs = 20000;
        const int TickTimeoutMs = 5000;
        // A recorder reports the last completed frame, and the frame it was created in is only partly counted.
        const int WarmUpTicks = 2;

        const string EditorNote = "Editor numbers are relative: compare runs with each other, not with a device.";
        const string EditModeNote = "Edit Mode: the Game view was repainted every Editor tick; scripts and particles do not run and the " +
                                    "timings are the Editor's. Use Play Mode for game numbers.";
        const string UnfocusedNote = "The Editor is not focused and runs about 10 frames a second: frame ms shows that throttle, " +
                                     "player loop ms and the cpu/gpu rows show the work.";
        const string NothingDrawnNote = "Nothing was drawn: the Game view is probably hidden behind another tab, or no camera is enabled.";

        [UnityTool("get_render_stats",
            "Rendering, frame time and memory numbers sampled over several frames, as min / median / max per metric plus " +
            "the worst frame: draw calls, batches, SetPass calls, triangles, vertices, batching and shadow details, " +
            "frame / PlayerLoop / CPU / GPU time, GC allocation per frame, memory. A budget check after a VFX or UI " +
            "change: run it in Play Mode before and after and compare. In Edit Mode it repaints the Game view every Editor " +
            "tick and measures that instead. The numbers come from the Editor and are relative, not device numbers. Refused " +
            "while Play Mode is paused, also while another call (screenshot, record_frames, wait_for) has resumed a " +
            "paused game for its own frames.",
            ReadOnly = true, TimeoutMs = 30000)]
        static Task<string> GetRenderStats(
            [Description("How many frames to sample, 1-600. Sampling stops after 20 s with what it has.")]
            int frames = 30,
            [Description("Also list the 10 active ParticleSystems with the most particles: alive now, peak while sampling, " +
                         "Max Particles, and whether the material is lit and transparent (an overdraw hint).")]
            bool particleSystems = false) =>
            Sample(StatMetric.Defaults, frames, particleSystems, SampleBudgetMs);

        /// <param name="elapsedMs">The clock the time limit is measured with; a stopwatch unless a test brings its own.</param>
        internal static async Task<string> Sample(IReadOnlyList<StatMetric> metrics, int frames, bool particleSystems, int budgetMs,
            System.Func<long> elapsedMs = null)
        {
            if (frames < 1 || frames > MaxFrames) throw new InvalidParamsException($"frames must be between 1 and {MaxFrames}");
            var playing = EditorApplication.isPlaying;
            // A screenshot in flight un-pauses a paused game for a frame and pauses it again: sampling on top of that
            // would keep the game running past the paused frame for the whole sampling.
            if (playing && ScreenshotTool.ResumedForGrab)
                throw new ToolException("Play Mode is paused: another call (screenshot, record_frames or wait_for) has resumed it only for " +
                                        "its own frames and pauses it again when it ends. Once that call is done, resume Play Mode (set_play_mode resume) and call again");
            if (playing && EditorApplication.isPaused)
                throw new ToolException("Play Mode is paused, so no frames are rendered: resume it (set_play_mode resume) and call again");

            var notes = new List<string> { EditorNote };
            EditorWindow view = null;
            if (!playing)
            {
                notes.Add(EditModeNote);
                var repaintAll = false;
                try
                {
                    view = GameViewApi.MainView();
                }
                catch (ToolException e)
                {
                    // Without the internal API the Game view cannot be singled out: repaint everything instead.
                    repaintAll = true;
                    notes.Add($"All Editor views were repainted, not only the Game view ({e.Message}).");
                }
                if (view == null && !repaintAll)
                    throw new ToolException("No Game view is open, so nothing would be rendered in Edit Mode: open one (set_game_view does) or enter Play Mode");
            }

            if (elapsedMs == null)
            {
                var clock = Stopwatch.StartNew();
                elapsedMs = () => clock.ElapsedMilliseconds;
            }
            var particles = particleSystems ? new ParticleTracker() : null;
            var session = new RenderStatsSession(metrics, frames);
            var grabbing = false;
            string stopped = null;
            try
            {
                if (playing)
                {
                    // An unfocused Editor renders no Play Mode frames unless runInBackground is on (see the screenshot tool).
                    ScreenshotTool.BeginGrab(resume: false);
                    grabbing = true;
                }

                var warmUp = WarmUpTicks;
                var lastFrame = -1;
                var trailing = 0;
                while (true)
                {
                    // The frame timing counters report late: keep going until they have covered the last sampled frame.
                    var sampling = session.Frames < frames;
                    if (!sampling && trailing >= RenderStatsSession.FrameTimingLag) break;
                    if (elapsedMs() > budgetMs)
                    {
                        if (sampling) stopped = $"the {(budgetMs / 1000.0).ToString("0.#", CultureInfo.InvariantCulture)} s time limit was reached";
                        break;
                    }
                    if (!playing) Repaint(view);
                    await NextTick();

                    if (session.Disposed)
                    {
                        stopped = "a domain reload started";
                        break;
                    }
                    if (EditorApplication.isPlaying != playing)
                    {
                        stopped = playing ? "Play Mode ended" : "Play Mode started";
                        break;
                    }
                    if (playing && EditorApplication.isPaused)
                    {
                        stopped = "Play Mode was paused";
                        break;
                    }

                    // Play Mode counts game frames, and so does everything below, the counters' lag included: an Editor
                    // tick in which the game rendered no new frame is not one.
                    var frame = Time.frameCount;
                    if (playing && frame == lastFrame) continue;
                    lastFrame = frame;

                    session.Tick();
                    if (!sampling) trailing++;
                    else if (warmUp > 0) warmUp--;
                    else
                    {
                        session.Sample(frame);
                        particles?.Sample(session.Frames);
                    }
                }
            }
            finally
            {
                session.Dispose();
                if (grabbing) ScreenshotTool.EndGrab();
            }

            var data = session.Data();
            if (data.Frames == 0)
                throw new ToolException($"No frame could be sampled: {stopped ?? "no frames were rendered"}");
            if (stopped != null && data.Frames < frames) notes.Insert(0, $"Sampled {data.Frames} of {frames} frames: {stopped}.");

            if (!UnityEditorInternal.InternalEditorUtility.isApplicationActive) notes.Add(UnfocusedNote);
            if (NothingDrawn(data)) notes.Add(NothingDrawnNote);

            var size = GameScreen.Size;
            var seconds = (elapsedMs() / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
            var headline = $"Render stats: {(playing ? "Play Mode" : "Edit Mode")}, {ViewName()} {size.x}×{size.y}, {data.Frames} frames in {seconds} s";
            var report = RenderStatsReport.Format(headline, data, notes);
            return particles == null ? report : report + "\n" + particles.Report();
        }

        internal static bool NothingDrawn(RenderStatsData data)
        {
            for (var i = 0; i < data.Metrics.Count; i++)
                if (data.Metrics[i].StatNames.Contains("Draw Calls Count") && data.Values[i] != null)
                    return data.Values[i].All(v => v == 0);
            return false;
        }

        static string ViewName()
        {
            try
            {
                var view = GameViewApi.MainView();
                return view == null ? "no Game view open, size" : GameViewApi.IsSimulator(view) ? "Device Simulator" : "Game view";
            }
            catch (ToolException)
            {
                return "Game view";
            }
        }

        static void Repaint(EditorWindow gameView)
        {
            if (gameView != null) gameView.Repaint();
            else UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
        }

        /// <summary>Completes on the next Editor update (each wait gets its own gate: a waiter must not share state with a later one).</summary>
        static Task NextTick() => MainThread.WaitUntil(new TickGate().Passed, TickTimeoutMs);

        sealed class TickGate
        {
            bool _seen;

            // The first check runs at once, inside WaitUntil; the next one is the next update.
            public bool Passed()
            {
                if (_seen) return true;
                _seen = true;
                return false;
            }
        }

        /// <summary>Particle counts of the active systems while frames are sampled: an overdraw and particle budget hint.</summary>
        internal sealed class ParticleTracker
        {
#if KENSEI_MCP_PARTICLES
            const int Top = 10;
            // Looking for systems spawned meanwhile allocates, so it is not done every frame.
            const int RefreshEveryFrames = 5;

            readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
            ParticleSystem[] _systems;

            sealed class Entry
            {
                public ParticleSystem System;
                public string Path;
                public int Alive;
                public int Peak;
            }

            public void Sample(int frame)
            {
                if (_systems == null || frame % RefreshEveryFrames == 0)
                    _systems = Object.FindObjectsByType<ParticleSystem>(FindObjectsSortMode.None);
                foreach (var entry in _entries.Values) entry.Alive = 0;
                foreach (var system in _systems)
                {
                    if (system == null || !system.gameObject.activeInHierarchy) continue;
                    var id = system.GetInstanceID();
                    if (!_entries.TryGetValue(id, out var entry))
                        _entries[id] = entry = new Entry { System = system, Path = Targets.DisplayPath(system.gameObject) };
                    entry.Alive = system.particleCount;
                    if (entry.Alive > entry.Peak) entry.Peak = entry.Alive;
                }
            }

            public string Report()
            {
                if (_entries.Count == 0) return "Particle systems: none active";
                var top = _entries.Values.OrderByDescending(e => e.Peak).ThenBy(e => e.Path, System.StringComparer.Ordinal).Take(Top).ToList();
                var sb = new StringBuilder($"Particle systems: {_entries.Count} active, {_entries.Values.Sum(e => (long)e.Alive)} particles alive");
                sb.Append(_entries.Count > Top ? $"; top {Top} by peak:" : ":");
                foreach (var entry in top)
                {
                    sb.Append($"\n  {entry.Path}: alive {entry.Alive}, peak {entry.Peak}");
                    if (entry.System == null)
                    {
                        sb.Append(" (destroyed)");
                        continue;
                    }
                    sb.Append($", max {entry.System.main.maxParticles}, {DescribeMaterial(entry.System)}");
                }
                return sb.ToString();
            }
#else
            // ParticleSystem is a built-in module that a project can switch off; the plugin must compile without it.
            public void Sample(int frame)
            {
            }

            public string Report() => "Particle systems: the Particle System module (com.unity.modules.particlesystem) is not enabled in this project";
#endif
        }

#if KENSEI_MCP_PARTICLES
        internal static string DescribeMaterial(ParticleSystem system)
        {
            var renderer = system.GetComponent<ParticleSystemRenderer>();
            if (renderer == null || !renderer.enabled || renderer.renderMode == ParticleSystemRenderMode.None) return "not rendered";
            var material = renderer.sharedMaterial;
            if (material == null || material.shader == null) return "no material";
            var queue = material.renderQueue;
            var blend = queue > (int)RenderQueue.GeometryLast ? "transparent" : queue >= (int)RenderQueue.AlphaTest ? "cutout" : "opaque";
            return $"{(IsLit(material.shader) ? "lit" : "unlit")} {blend}, shader '{material.shader.name}'";
        }
#endif

        /// <summary>A guess from the shader: its name first, then whether it has a built-in pipeline lighting pass.</summary>
        internal static bool IsLit(Shader shader)
        {
            var name = shader.name;
            if (name.IndexOf("Unlit", System.StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (name.Contains("Lit") || name.Contains("Surface") || name.Contains("Diffuse") || name.Contains("Specular")) return true;
            var lightMode = new ShaderTagId("LightMode");
            for (var pass = 0; pass < shader.passCount; pass++)
            {
                // Unity reports the tag in upper case, whatever the shader source says.
                var mode = shader.FindPassTagValue(pass, lightMode).name.ToUpperInvariant();
                if (mode == "FORWARDBASE" || mode == "FORWARDADD" || mode == "DEFERRED" || mode == "VERTEX") return true;
            }
            return false;
        }
    }
}
