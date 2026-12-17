#!/usr/bin/env node
// Live e2e for M5: run_tests as a background job, get_job, cancel_job, PlayMode runs.
// Runs against TestProject~ through the bridge and records every check as PASS/FAIL; it does not stop at the first
// failure. Scenarios 1–14, 19 and 20 run twice: with a domain reload on entering Play Mode (the project default) and
// without (DisableDomainReload|DisableSceneReload, switched with run_csharp and always switched back).
//
// Usage: npm run build && node scripts/explore-playmode.mjs
//   EXPLORE_VERBOSE=1        show bridge stderr
//   EXPLORE_ONLY=1,2,12      run only these scenarios (scenario numbers used in this script), plus setup/cleanup
//   EXPLORE_CONFIGS=reload   only one configuration: reload | noreload (default both)
//
// Fixtures live in Assets/KenseiPlayModeE2E (removed at the end). The Editor is left in Edit Mode with a clean compile,
// the Enter Play Mode Options as they were, playModeStartScene null, and no Assets/InitTestScene*.unity. Ctrl+C runs the same cleanup (press it
// again to quit at once); a run that still finds other Enter Play Mode Options on disk or in memory refuses to start.
import { AsyncLocalStorage } from 'node:async_hooks';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as sleep } from 'node:timers/promises';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { getDefaultEnvironment, StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';

const bridgeDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repo = path.resolve(bridgeDir, '..');
const project = path.join(repo, 'TestProject~');
const kpRel = 'Assets/KenseiPlayModeE2E';
const kpDir = path.join(project, kpRel);
const editorSettings = path.join(project, 'ProjectSettings', 'EditorSettings.asset');
const sceneTemplateSettings = path.join(project, 'ProjectSettings', 'SceneTemplateSettings.json');
const verbose = !!process.env.EXPLORE_VERBOSE;
const only = process.env.EXPLORE_ONLY ? new Set(process.env.EXPLORE_ONLY.split(',').map((s) => s.trim())) : null;
const configs = process.env.EXPLORE_CONFIGS ? process.env.EXPLORE_CONFIGS.split(',') : ['reload', 'noreload'];

const t0 = Date.now();
const elapsed = () => `${((Date.now() - t0) / 1000).toFixed(1)}s`.padStart(7);
const results = [];

// ---------------------------------------------------------------- fixtures

const RUNTIME_ASMDEF = JSON.stringify({
  name: 'Kensei.E2E.Runtime',
  references: ['UnityEngine.TestRunner'],
  includePlatforms: [],
  overrideReferences: true,
  precompiledReferences: ['nunit.framework.dll'],
  autoReferenced: false,
  defineConstraints: ['UNITY_INCLUDE_TESTS'],
}, null, 2);

const PREFAB = `${kpRel}/KPPrefab.prefab`;
const SCENE = `${kpRel}/KPScene.unity`;

// Scenario 25: failing cases per part (more than TestReport.MaxFailures = 50) and the message length (more than
// TestReport.MaxMessageChars = 2048).
const MANY = 60;
const MANY_CHARS = 5000;
const MAX_FAILURES = 50;
const MAX_MESSAGE_CHARS = 2048;

// Scenario 23: a script with a compile error, in an assembly of its own so the fixture assemblies stay loaded.
const BROKEN_DIR = `${kpRel}/Broken`;
const BROKEN_ASMDEF = '{ "name": "Kensei.E2E.Broken" }';
const BROKEN_SRC = 'namespace KenseiE2EBroken { class KBroken { int x = "broken"; } }\n';

// The long [Explicit] tests live outside Kensei.E2E: a group filter runs the [Explicit] tests of its group.
const RUNTIME_SRC = `using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Kensei.E2E
{
    public class KPTests
    {
        [Test]
        public void Pass()
        {
            Debug.Log("KP-PASS ran");
            Assert.AreEqual(2, 1 + 1);
        }

        [Test]
        public void Fail()
        {
            Assert.AreEqual(1, 2, "KP deliberate failure");
        }

        [UnityTest]
        public IEnumerator Frames()
        {
            for (var i = 0; i < 10; i++)
            {
                Assert.IsTrue(Application.isPlaying);
                yield return null;
            }
        }

        [Test, Ignore("KP ignored")]
        public void Ignored() { }

        [Test, Explicit("only on request")]
        public void ExplicitOnly() => Assert.Pass();

        [Test, Category("KPCat")]
        public void InCategory() => Assert.Pass();

        [UnityTest]
        public IEnumerator LogsError()
        {
            LogAssert.Expect(LogType.Error, "KP logged error");
            Debug.LogError("KP logged error");
            yield return null;
        }

        // Frames of Play Mode in 2 s of real time (scenario 11: an unfocused Editor).
        [UnityTest]
        public IEnumerator FrameRate()
        {
            var f0 = Time.frameCount;
            var until = Time.realtimeSinceStartup + 2f;
            while (Time.realtimeSinceStartup < until) yield return null;
            Debug.Log("KP-FRAMES " + (Time.frameCount - f0));
        }
    }
}

namespace KenseiE2ELong
{
    public class KPLong
    {
        // About 12 s of real time: long enough to pause, stop or call other tools during it.
        [UnityTest, Explicit("only on request")]
        public IEnumerator Ticker()
        {
            var until = Time.realtimeSinceStartup + 12f;
            while (Time.realtimeSinceStartup < until) yield return null;
        }

        [UnityTest, Explicit("only on request"), Timeout(400000)]
        public IEnumerator Slow120()
        {
            var until = Time.realtimeSinceStartup + 120f;
            while (Time.realtimeSinceStartup < until) yield return null;
        }
    }
}

namespace KenseiE2EExact
{
    // Scenario 2: a single filter value that is a test's full name runs only that test, not the sibling whose name
    // starts with it (the group regex is unanchored). [Explicit], so runs of other scenarios only count them skipped.
    public class KPExact
    {
        [Test, Explicit("only on request")]
        public void Pass() => Assert.Pass();

        [Test, Explicit("only on request")]
        public void PassLonger() => Assert.Pass();

        // A case whose name has the filter separator in it: filter writes it as \\| (Piped("a\\|b")).
        [Explicit("only on request"), TestCase("a|b"), TestCase("a")]
        public void Piped(string s) => Assert.Pass();
    }
}

namespace KenseiE2EMany
{
    // Scenario 25: more failures than a part keeps, each with a message longer than the cut.
    public class KPMany
    {
        static IEnumerable Cases() { for (var i = 0; i < ${MANY}; i++) yield return i; }

        [Test, Explicit("only on request"), TestCaseSource(nameof(Cases))]
        public void Fails(int i) => Assert.Fail("KM-P" + i + " " + new string('m', ${MANY_CHARS}));
    }
}
`;
const KP_FAIL_LINE = RUNTIME_SRC.split('\n').findIndex((l) => l.includes('KP deliberate failure')) + 1;

const EDITOR_ASMDEF = JSON.stringify({
  name: 'Kensei.E2E.Editor',
  references: ['UnityEngine.TestRunner', 'UnityEditor.TestRunner'],
  includePlatforms: ['Editor'],
  overrideReferences: true,
  precompiledReferences: ['nunit.framework.dll'],
  autoReferenced: false,
  defineConstraints: ['UNITY_INCLUDE_TESTS'],
}, null, 2);

const EDITOR_SRC = `using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Kensei.E2E
{
    public class KETests
    {
        [Test]
        public void Pass() => Assert.AreEqual(2, 1 + 1);

        [Test]
        public void Fail()
        {
            Assert.AreEqual(1, 2, "KE deliberate failure");
        }
    }

    // Counts Play Mode entries in SessionState: the witness that a run entered Play Mode, with or without a reload.
    // Also counts RunStarted of every run (scenario 14: a cancel that came before it landed in phase starting).
    [InitializeOnLoad]
    static class KPPlayCounter
    {
        static KPPlayCounter()
        {
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.EnteredPlayMode) SessionState.SetInt("KP.playEnters", SessionState.GetInt("KP.playEnters", 0) + 1);
            };
            UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.RegisterTestCallback(new RunCounter());
        }

        sealed class RunCounter : UnityEditor.TestTools.TestRunner.Api.ICallbacks
        {
            public void RunStarted(UnityEditor.TestTools.TestRunner.Api.ITestAdaptor testsToRun) =>
                SessionState.SetInt("KP.runStarts", SessionState.GetInt("KP.runStarts", 0) + 1);
            public void RunFinished(UnityEditor.TestTools.TestRunner.Api.ITestResultAdaptor result) { }
            public void TestStarted(UnityEditor.TestTools.TestRunner.Api.ITestAdaptor test) { }
            public void TestFinished(UnityEditor.TestTools.TestRunner.Api.ITestResultAdaptor result) { }
        }
    }
}

namespace KenseiE2ELong
{
    public class KELong
    {
        [UnityTest, Explicit("only on request"), Timeout(400000)]
        public IEnumerator Slow120()
        {
            var until = System.DateTime.UtcNow.AddSeconds(120);
            while (System.DateTime.UtcNow < until) yield return null;
        }

        // Holds the main thread in one step (scenario 18).
        [Test, Explicit("only on request"), Timeout(400000)]
        public void Sleep50() => System.Threading.Thread.Sleep(50000);
    }
}

namespace KenseiE2EMany
{
    // Scenario 25: more failures than a part keeps, each with a message longer than the cut.
    public class KEMany
    {
        static IEnumerable Cases() { for (var i = 0; i < ${MANY}; i++) yield return i; }

        [Test, Explicit("only on request"), TestCaseSource(nameof(Cases))]
        public void Fails(int i) => Assert.Fail("KM-E" + i + " " + new string('m', ${MANY_CHARS}));
    }
}

namespace KenseiE2EBreak
{
    // Scenarios 23b and 24b: the EditMode part of mode=all leaves Play Mode unable to start.
    public class KEBreak
    {
        [Test, Explicit("only on request")]
        public void WriteBrokenScript()
        {
            System.IO.Directory.CreateDirectory("${BROKEN_DIR}");
            System.IO.File.WriteAllText("${BROKEN_DIR}/Kensei.E2E.Broken.asmdef", @"${BROKEN_ASMDEF.replace(/"/g, '""')}");
            System.IO.File.WriteAllText("${BROKEN_DIR}/KBroken.cs", @"${BROKEN_SRC.replace(/"/g, '""')}");
            AssetDatabase.Refresh();
        }

        [Test, Explicit("only on request")]
        public void SetStartScene()
        {
            UnityEditor.SceneManagement.EditorSceneManager.playModeStartScene = AssetDatabase.LoadAssetAtPath<SceneAsset>("${SCENE}");
            Assert.IsNotNull(UnityEditor.SceneManagement.EditorSceneManager.playModeStartScene);
        }
    }
}
`;

function write(file, content) {
  mkdirSync(path.dirname(file), { recursive: true });
  writeFileSync(file, content);
}

function removeKp() {
  rmSync(kpDir, { recursive: true, force: true });
  rmSync(`${kpDir}.meta`, { force: true });
}

const bootstrapScenes = () => readdirSync(path.join(project, 'Assets')).filter((f) => /^InitTestScene.*\.unity(\.meta)?$/.test(f));

// ---------------------------------------------------------------- MCP client plumbing

function startBridge(label = 'bridge') {
  const log = [];
  const transport = new StdioClientTransport({
    command: process.execPath,
    args: [path.join(bridgeDir, 'dist', 'index.js')],
    cwd: project,
    env: { ...getDefaultEnvironment(), ...(process.env.KENSEI_UNITY_MCP_HOME ? { KENSEI_UNITY_MCP_HOME: process.env.KENSEI_UNITY_MCP_HOME } : {}) },
    stderr: 'pipe',
  });
  transport.stderr?.on('data', (d) => {
    for (const l of String(d).split('\n').filter(Boolean)) {
      log.push({ at: Date.now(), line: l });
      if (verbose) console.log(`        [${label}] ${l}`);
    }
  });
  const client = new Client({ name: `kensei-explore-playmode-${label}`, version: '0.1.0' });
  return { client, transport, log, connect: () => client.connect(transport) };
}

const main = startBridge();
const client = main.client;

const textOf = (r) => (r.content ?? []).filter((c) => c.type === 'text').map((c) => c.text).join('\n');
const firstLine = (s) => String(s).split('\n').find((l) => l.trim()) ?? '';
const short = (s, n = 160) => {
  const one = String(s).replace(/\s*\n\s*/g, ' ⏎ ');
  return one.length > n ? `${one.slice(0, n)}…` : one;
};
const LOST = /result unknown/;

// Ctrl+C / SIGTERM: the scenarios stop calling Unity, and the same cleanup as at the end runs before exiting. Only
// calls made inside the cleanup (tracked through the async context) still go out.
let interrupted = false;
let cleaningUp = false;
const cleanupContext = new AsyncLocalStorage();

/** Calls a tool; a thrown protocol error becomes { thrown } so checks can inspect it. */
async function call(name, args = {}, { timeout = 330_000, c = client } = {}) {
  if (interrupted && !cleanupContext.getStore()) throw new Error('interrupted');
  const started = Date.now();
  try {
    const r = await c.callTool({ name, arguments: args }, undefined, { timeout });
    return { ...r, text: textOf(r), ms: Date.now() - started };
  } catch (e) {
    return { thrown: e, isError: true, content: [], text: `THROWN: ${e.message}`, ms: Date.now() - started };
  }
}

let cfg = '';
function check(name, ok, detail = '') {
  // The checks of scenario 5 ("after any job") run inside the other scenarios.
  results.push({ name: `[${cfg}] ${name}`, ok: !!ok, detail, cfg, scenario: current && name.includes('→ after:') ? '5' : current });
  console.log(`${elapsed()} ${ok ? 'PASS' : 'FAIL'} [${cfg}] ${name}${detail ? ` — ${short(detail, 300)}` : ''}`);
  return !!ok;
}

function note(name, detail) {
  results.push({ name: `[${cfg}] ${name}`, ok: true, note: true, detail, cfg, scenario: current });
  console.log(`${elapsed()} NOTE [${cfg}] ${name} — ${short(detail, 400)}`);
}

let current = '';
async function scenario(id, title, fn) {
  if (interrupted || (only && !only.has(String(id)))) return;
  current = String(id);
  console.log(`${elapsed()} ===== [${cfg}] ${id}. ${title}`);
  try {
    await fn();
  } catch (e) {
    check(`${id}: scenario crashed`, false, e.stack ?? String(e));
  }
  try {
    await stopForeignJob();
    await ensureEditMode();
  } catch (e) {
    check(`${id}: could not get back to Edit Mode`, false, e.stack ?? String(e));
  }
  current = '';
}

// ---------------------------------------------------------------- Unity helpers

async function ping(c = client) {
  const r = await call('status', {}, { c });
  const m = /^Ping: (.*)$/m.exec(r.text);
  return m ? JSON.parse(m[1]) : undefined;
}

async function waitReady(ms = 120_000) {
  const r = await call('wait_ready', { timeoutMs: ms });
  if (r.isError) throw new Error(`wait_ready failed: ${r.text}`);
  return r;
}

const csharp = (code) => call('run_csharp', { code });
const resultOf = (r) => /^Result: ([\s\S]*?)(?:\nLogs:|\nCompile:)/.exec(r.text)?.[1];

const header = (text) => {
  try {
    const h = JSON.parse(firstLine(text));
    return h && typeof h === 'object' ? h : undefined;
  } catch {
    return undefined;
  }
};

/** Two answers of one finished job: equal but for finishedAgoSec, which grows with every call. */
const withoutAgo = (text) => String(text).replace(/,"finishedAgoSec":[\d.]+/, '');

/** Polls get_job until the job has a final status. Counts polls, "main thread busy" timeouts and lost calls. */
async function pollJob(jobId, { c = client, maxMs = 600_000 } = {}) {
  const started = Date.now();
  const out = { polls: 0, busyTimeouts: 0, lost: 0, odd: [] };
  while (Date.now() - started < maxMs) {
    const r = await call('get_job', { jobId, waitSec: 20 }, { c, timeout: 120_000 });
    out.polls++;
    const h = header(r.text);
    if (!h) {
      if (LOST.test(r.text)) out.lost++;
      else if (/timed out/.test(r.text) && /main thread busy/.test(r.text)) out.busyTimeouts++;
      else out.odd.push(r.text);
      if (out.odd.length > 5) break;
      continue;
    }
    if (h.status !== 'running') return { ...out, header: h, text: r.text, isError: !!r.isError, ms: Date.now() - started, r };
  }
  return { ...out, header: undefined, text: `no final status after ${out.polls} polls: ${out.odd.join(' | ')}`, isError: true };
}

/**
 * run_tests, then get_job until the end. The start must answer within 2 s with a JSON {jobId}; a lost get_job is
 * a failure, a "main thread busy" timeout only where the caller allows it.
 */
async function runJob(args, { label = JSON.stringify(args), allowBusy = false, c = client } = {}) {
  const start = await call('run_tests', args, { c });
  const h = header(start.text);
  if (start.isError || !h?.jobId) {
    check(`${label}: run_tests starts a job`, false, `${start.ms} ms: ${start.text}`);
    return { started: false, start, text: start.text };
  }
  check(`${label}: run_tests answers at once with {jobId, status:"running"}`, start.ms < 2000 && h.status === 'running' && /^t[0-9a-f]{8}$/.test(h.jobId),
    `${start.ms} ms: ${firstLine(start.text)}`);
  const res = await pollJob(h.jobId, { c });
  check(`${label}: polled to the end, no lost call`, res.header && res.lost === 0 && res.odd.length === 0 && (allowBusy || res.busyTimeouts === 0),
    `${res.polls} polls, ${res.busyTimeouts} busy timeouts, ${res.lost} lost${res.odd.length ? `, odd: ${res.odd.join(' | ')}` : ''}`);
  return { ...res, started: true, start, jobId: h.jobId };
}

/** Waits (polling get_job waitSec=0) until the job is in one of the phases, or finished. */
async function waitPhase(jobId, phases, ms = 60_000) {
  const started = Date.now();
  let h;
  while (Date.now() - started < ms) {
    const r = await call('get_job', { jobId, waitSec: 0 });
    h = header(r.text);
    if (h && (h.status !== 'running' || phases.includes(h.phase))) return h;
    await sleep(300);
  }
  return h;
}

/** A job left running (by an earlier failure or another client) blocks set_play_mode: cancel it first. */
async function stopForeignJob() {
  const r = await call('get_job', { waitSec: 0 });
  const h = header(r.text);
  if (h?.status !== 'running') return;
  console.log(`${elapsed()} (cancelling the running job ${h.jobId})`);
  await call('cancel_job', { jobId: h.jobId });
  await pollJob(h.jobId);
}

async function ensureEditMode() {
  await stopForeignJob();
  const p = await ping();
  if (p?.isPlaying) await call('set_play_mode', { state: 'stop' });
  await waitReady();
}

const playEnters = async () => Number(resultOf(await csharp('return SessionState.GetInt("KP.playEnters", 0);')));

const ENV_CODE = `return Application.runInBackground + " " + EditorPrefs.GetInt("InteractionMode", -1) + " " + EditorPrefs.GetInt("ApplicationIdleTime", -1);`;
const RUNNER_CODE = `var t = typeof(UnityEditor.TestTools.TestRunner.Api.TestRunnerApi);
var active = t.GetMethod("IsRunActive", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).Invoke(null, null);
var er = t.Assembly.GetType("UnityEditor.TestTools.TestRunner.EditModeRunner");
var f = er.GetField("RunningTests", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
var n = 0;
foreach (var o in Resources.FindObjectsOfTypeAll(er)) if ((bool)f.GetValue(o)) n++;
return "active=" + active + " runningRunners=" + n;`;

const stripIds = (text) => text.replace(/ #-?\d+/g, '');
const baseline = {};

async function takeSnapshot() {
  baseline.hierarchy = stripIds((await call('get_hierarchy', {})).text);
  baseline.env = resultOf(await csharp(ENV_CODE));
}

/** Scenario 5: what must hold after any job. */
async function afterJob(label) {
  await waitReady();
  const p = await ping();
  check(`${label} → after: not in Play Mode`, p && !p.isPlaying && !p.isPaused, JSON.stringify(p));
  const left = bootstrapScenes();
  check(`${label} → after: no Assets/InitTestScene*.unity`, left.length === 0, left.join(', '));
  const h = stripIds((await call('get_hierarchy', {})).text);
  check(`${label} → after: hierarchy as before (names, order, components)`, h === baseline.hierarchy, `${short(h, 300)} | before: ${short(baseline.hierarchy, 300)}`);
  const env = resultOf(await csharp(ENV_CODE));
  check(`${label} → after: runInBackground, InteractionMode, ApplicationIdleTime restored`, env === baseline.env, `${env} (before ${baseline.env})`);
}

async function epoch() {
  await waitReady();
  return (await ping())?.epoch;
}

async function lastSeq() {
  return Number(/last seq: (\d+)/.exec((await call('get_logs', { limit: 1 })).text)?.[1] ?? NaN);
}

const isBusy = (r) => r.isError && /\[busy\]|in progress/.test(r.text);

// ---------------------------------------------------------------- Enter Play Mode Options

function settingsOnDisk() {
  const s = readFileSync(editorSettings, 'utf8');
  return { enabled: /m_EnterPlayModeOptionsEnabled: (\d+)/.exec(s)?.[1], options: /m_EnterPlayModeOptions: (\d+)/.exec(s)?.[1] };
}

const gitStatus = (p) => execFileSync('git', ['status', '--short', '--', p], { cwd: repo, encoding: 'utf8' }).trim();

/** The Test Framework's bootstrap scene creates ProjectSettings/SceneTemplateSettings.json; remove it if it is new. */
function dropSceneTemplateSettings() {
  if (hadSceneTemplateSettings || !existsSync(sceneTemplateSettings)) return;
  rmSync(sceneTemplateSettings);
  console.log(`${elapsed()} ok   removed the generated ProjectSettings/SceneTemplateSettings.json`);
}

async function setReload(on) {
  const code = on
    ? 'EditorSettings.enterPlayModeOptionsEnabled = true; EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.None; AssetDatabase.SaveAssets(); return (int)EditorSettings.enterPlayModeOptions;'
    : 'EditorSettings.enterPlayModeOptionsEnabled = true; EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload; return (int)EditorSettings.enterPlayModeOptions;';
  const r = await csharp(code);
  if (r.isError) throw new Error(`could not set Enter Play Mode Options: ${r.text}`);
  return resultOf(r);
}

async function restoreReload() {
  await setReload(true);
  dropSceneTemplateSettings();
  const disk = settingsOnDisk();
  const git = gitStatus('TestProject~/ProjectSettings');
  const ok = disk.enabled === '1' && disk.options === '0' && git === '';
  console.log(`${elapsed()} ${ok ? 'ok  ' : 'FAIL'} Enter Play Mode Options restored: file ${JSON.stringify(disk)}, git status ProjectSettings: '${git}'`);
  return ok;
}

// ---------------------------------------------------------------- scenarios

const reloads = () => cfg === 'reload';
const reloadNote = () => (reloads() ? 'Play Mode with domain reload' : 'Play Mode without domain reload');

async function s1() {
  const e0 = await epoch();
  const mark = await lastSeq();
  const r = await runJob({ mode: 'playMode' }, { label: '1 playMode all' });
  const e1 = await epoch();
  check('1: status failed, isError', r.header?.status === 'failed' && r.isError, firstLine(r.text));
  check('1: "PlayMode — FAILED: n passed, 1 failed, k skipped"', /PlayMode — FAILED: [1-9]\d* passed, 1 failed, [1-9]\d* skipped/.test(r.text), short(r.text, 400));
  check('1: the failure with its message and KPTests.cs:<line>', r.text.includes('✗ Kensei.E2E.KPTests.Fail') && r.text.includes('KP deliberate failure') &&
    new RegExp(`KPTests\\.cs:${KP_FAIL_LINE}|KenseiPlayModeE2E.*\\.cs:${KP_FAIL_LINE}`).test(r.text), short(r.text, 600));
  check('1: stack paths relative to the project (Assets/…), no absolute project root', !r.text.includes(`${project}/`) &&
    new RegExp(`in ${kpRel}/Runtime/KPTests\\.cs:${KP_FAIL_LINE}`).test(r.text), short(r.text, 600));
  check('1: [Explicit] tests not run', !/ExplicitOnly|Ticker|Slow120/.test(r.text) && r.header?.counts?.passed === 5, JSON.stringify(r.header?.counts));
  check(`1: note "${reloadNote()}" matches the epoch (${e0} → ${e1})`, r.text.includes(reloadNote()) && (reloads() ? e1 > e0 : e1 === e0), firstLine(r.text.split('\n\n')[1] ?? ''));
  const logs = await call('get_logs', { since: mark, limit: 500, filter: 'KP-PASS ran' });
  const n = (logs.text.match(/KP-PASS ran/g) ?? []).length;
  check('1: the run happened once (KP-PASS logged once)', n === 1, `${n}× in get_logs`);
  await afterJob('1');
}

async function s2() {
  let r = await runJob({ mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass' }, { label: '2 exact name' });
  check('2: exact name → PASSED 1 passed', r.header?.status === 'passed' && /PlayMode — PASSED: 1 passed, 0 failed, 0 skipped/.test(r.text), short(r.text, 300));
  check('2: the header names the filter, and how long ago the job finished', r.header?.filter === 'Kensei.E2E.KPTests.Pass' && r.header?.category === undefined &&
    typeof r.header?.finishedAgoSec === 'number' && r.header.finishedAgoSec >= 0 && r.header.finishedAgoSec < 30, firstLine(r.text));
  await sleep(1500);
  const later = await call('get_job', { waitSec: 0 });
  const lh = header(later.text);
  check('2: get_job without jobId → that job, finishedAgoSec grown, the rest the same', lh?.jobId === r.jobId && lh.finishedAgoSec >= r.header.finishedAgoSec + 1 &&
    withoutAgo(later.text) === withoutAgo(r.text), `${firstLine(r.text)} | ${firstLine(later.text)}`);
  // KPExact.Pass and its sibling KPExact.PassLonger (both [Explicit]): the name runs one, a group runs both.
  r = await runJob({ mode: 'playMode', filter: 'KenseiE2EExact.KPExact.Pass' }, { label: '2 exact name with a longer sibling' });
  check('2: a single exact name with a longer sibling → only that test (1 passed)', r.header?.status === 'passed' && r.header?.counts?.passed === 1 &&
    /PlayMode — PASSED: 1 passed, 0 failed, 0 skipped/.test(r.text), short(r.text, 300));
  r = await runJob({ mode: 'playMode', filter: 'KenseiE2EExact.KPExact.Pas' }, { label: '2 part of a name' });
  check('2: a value that is no test name keeps the substring match → both (2 passed)', r.header?.counts?.passed === 2, short(r.text, 300));
  // KPExact.Piped("a|b"): \| is a '|' inside a name; unescaped, the name falls apart and nothing matches.
  r = await runJob({ mode: 'playMode', filter: 'KenseiE2EExact.KPExact.Piped("a\\|b")' }, { label: '2 escaped | in a name' });
  check('2: an escaped | inside a case name → only that case (1 passed)', r.header?.status === 'passed' && r.header?.counts?.passed === 1 &&
    /PlayMode — PASSED: 1 passed, 0 failed, 0 skipped/.test(r.text), short(r.text, 300));
  r = await runJob({ mode: 'playMode', filter: 'KenseiE2EExact.KPExact.Piped("a\\|b")|KenseiE2EExact.KPExact.Pass' }, { label: '2 escaped | among names' });
  check('2: an escaped | among two names → 2 passed', r.header?.counts?.passed === 2 && r.header?.counts?.failed === 0, short(r.text, 300));
  r = await runJob({ mode: 'playMode', filter: 'KenseiE2EExact.KPExact.Piped("a|b")' }, { label: '2 unescaped | in a name' });
  check('2: the same name unescaped → two names, nothing matched', r.header?.status === 'passed' && /No PlayMode tests matched/.test(r.text), short(r.text, 300));
  r = await runJob({ mode: 'playMode', filter: 'Kensei.E2E.KPTests' }, { label: '2 group' });
  check('2: group → the failure, and [Explicit] ExplicitOnly runs too', r.header?.status === 'failed' && r.header?.counts?.failed === 1 && r.header?.counts?.passed === 6,
    `${JSON.stringify(r.header?.counts)} ${firstLine(r.text.split('\n\n')[1] ?? '')}`);
  r = await runJob({ mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass|Kensei.E2E.KPTests.InCategory' }, { label: '2 two names' });
  check('2: two names with | → 2 passed', /PlayMode — PASSED: 2 passed, 0 failed/.test(r.text), short(r.text, 300));
  r = await runJob({ mode: 'playMode', category: 'KPCat' }, { label: '2 category' });
  check('2: category → 1 passed', /PlayMode — PASSED: 1 passed, 0 failed/.test(r.text), short(r.text, 300));
  check('2: the header names the category, no filter field', r.header?.category === 'KPCat' && !('filter' in (r.header ?? {})), firstLine(r.text));

  const enters0 = await playEnters();
  const e0 = await epoch();
  r = await runJob({ mode: 'playMode', filter: 'NoSuchTestXYZ' }, { label: '2 nothing matched' });
  const enters1 = await playEnters();
  const e1 = await epoch();
  check('2: nothing matched (playMode) → passed, "No PlayMode tests matched" + hint', r.header?.status === 'passed' && !r.isError &&
    /No PlayMode tests matched \(EditMode tests need mode=editMode or mode=all; tests in an assembly whose includePlatforms leaves out Editor are not loaded in the Editor and run in no mode\)/.test(r.text), short(r.text, 300));
  check('2: … and Play Mode was entered anyway', enters1 === enters0 + 1, `Play Mode entries ${enters0} → ${enters1}, epoch ${e0} → ${e1}`);

  r = await runJob({ filter: 'Kensei.E2E.KPTests.Pass' }, { label: '2 PlayMode test without mode' });
  check('2: PlayMode test without mode → "No EditMode tests matched (PlayMode tests need mode=playMode…)"',
    /No EditMode tests matched \(PlayMode tests need mode=playMode or mode=all; tests in an assembly whose includePlatforms leaves out Editor are not loaded in the Editor and run in no mode\)/.test(r.text), short(r.text, 300));
  r = await runJob({ mode: 'playMode', filter: 'Kensei.E2E.KETests.Pass' }, { label: '2 EditMode test with playMode' });
  check('2: EditMode test with playMode → "No PlayMode tests matched (EditMode tests need mode=editMode…)"',
    /No PlayMode tests matched \(EditMode tests need mode=editMode or mode=all; tests in an assembly whose includePlatforms leaves out Editor are not loaded in the Editor and run in no mode\)/.test(r.text), short(r.text, 300));
  await afterJob('2');
}

async function s3() {
  const enters0 = await playEnters();
  const r = await runJob({ mode: 'all', filter: 'Kensei.E2E' }, { label: '3 all' });
  const enters1 = await playEnters();
  const body = r.text.split('\n\n').slice(1).join('\n\n');
  check('3: all → failed, isError', r.header?.status === 'failed' && r.isError, firstLine(r.text));
  check('3: total line, then EditMode and PlayMode lines', /^FAILED: \d+ passed, 2 failed, \d+ skipped \(wall [\d.]+ s\)\nEditMode — FAILED: 1 passed, 1 failed, \d+ skipped in [\d.]+ s\nPlayMode — FAILED: 6 passed, 1 failed, \d+ skipped in [\d.]+ s/.test(body), short(body, 400));
  check('3: header counts are the sum', r.header?.counts?.passed === 7 && r.header?.counts?.failed === 2, JSON.stringify(r.header?.counts));
  check('3: failures with the mode prefix', body.includes('✗ [EditMode] Kensei.E2E.KETests.Fail') && body.includes('KE deliberate failure') &&
    body.includes('✗ [PlayMode] Kensei.E2E.KPTests.Fail'), short(body, 600));
  check('3: the PlayMode part ran despite the failed EditMode test', enters1 === enters0 + 1 && body.includes(reloadNote()), `entries ${enters0} → ${enters1}`);
  await afterJob('3');
}

async function s4() {
  const enters0 = await playEnters();
  const a = await runJob({ mode: 'editMode', filter: 'Kensei.E2E.KETests' }, { label: '4 editMode' });
  const b = await runJob({ filter: 'Kensei.E2E.KETests' }, { label: '4 no mode' });
  const enters1 = await playEnters();
  for (const [name, r] of [['mode=editMode', a], ['no mode', b]]) {
    check(`4: ${name} → "EditMode — FAILED: 1 passed, 1 failed" with the failure`, r.header?.status === 'failed' && r.isError &&
      /EditMode — FAILED: 1 passed, 1 failed, 0 skipped in [\d.]+ s \(wall [\d.]+ s\)/.test(r.text) && r.text.includes('KE deliberate failure'), short(r.text, 300));
  }
  check('4: no Play Mode entered', enters1 === enters0, `entries ${enters0} → ${enters1}`);
  check('4: no Play Mode note in an EditMode result', !/Play Mode with/.test(a.text + b.text));
}

async function s6() {
  // (a) get_job right after the start, across the reload of entering Play Mode.
  const e0 = await epoch();
  const from6a = main.log.length;
  const start = await call('run_tests', { mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass|Kensei.E2E.KPTests.FrameRate' });
  const id = header(start.text)?.jobId;
  const connects0 = main.log.filter((l) => /connected to/.test(l.line)).length;
  const g = await call('get_job', { jobId: id, waitSec: 20 }, { timeout: 120_000 });
  const connects1 = main.log.filter((l) => /connected to/.test(l.line)).length;
  const h = header(g.text);
  check('6a: get_job right after the start answers (no "result unknown", no timeout)', !!h && !LOST.test(g.text), `${g.ms} ms: ${firstLine(g.text)}`);
  // The reload as the bridge saw it (socket close → reconnect), as in 6b; none without a domain reload.
  const lostAt = main.log.slice(from6a).find((l) => /reloading the domain|connection to Unity lost/.test(l.line))?.at;
  const backAt = lostAt && main.log.slice(from6a).find((l) => l.at >= lostAt && /connected to/.test(l.line))?.at;
  const reload6a = lostAt && backAt ? backAt - lostAt : 0;
  check('6a: … within max(20 s, reload) + 2 s', g.ms <= Math.max(20_000, reload6a) + 2_000, `${g.ms} ms, reload ${reload6a} ms`);
  if (reloads()) check('6a: the domain reloaded during that call', connects1 > connects0, `bridge reconnects during the call: ${connects1 - connects0}`);
  else check('6a: no reconnect without a domain reload', connects1 === connects0, `reconnects: ${connects1 - connects0}`);
  note('6a: get_job duration', `${g.ms} ms, status ${h?.status}, epoch before ${e0}`);
  if (h?.status === 'running') await pollJob(id);

  // (b) get_job sent inside the reload window: right after the bridge saw the socket close.
  if (!reloads()) {
    note('6b: skipped', 'no domain reload in this configuration, so there is no reload window');
    return;
  }
  const from = main.log.length;
  const s = await call('run_tests', { mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass' });
  const jid = header(s.text)?.jobId;
  let seenAt;
  for (let i = 0; i < 400 && !seenAt; i++) {
    seenAt = main.log.slice(from).find((l) => /reloading the domain|connection to Unity lost/.test(l.line))?.at;
    if (!seenAt) await sleep(25);
  }
  if (!check('6b: saw the reload window open', !!seenAt)) return;
  const sent = Date.now();
  const g2 = await call('get_job', { jobId: jid, waitSec: 20 }, { timeout: 120_000 });
  const connectedAt = main.log.slice(from).find((l) => /connected to/.test(l.line))?.at;
  const reloadMs = connectedAt ? connectedAt - seenAt : NaN;
  const restMs = connectedAt ? connectedAt - sent : NaN;
  const h2 = header(g2.text);
  check('6b: get_job sent during the reload answers', !!h2 && !LOST.test(g2.text), `${g2.ms} ms: ${firstLine(g2.text)}`);
  check('6b: … within rest of the reload + 20 s + 2 s', g2.ms <= restMs + 22_000, `call ${g2.ms} ms, rest of reload ${restMs} ms`);
  note('6b: measurement for Risk 1', `reload ${reloadMs} ms (socket close → reconnect), get_job sent ${sent - seenAt} ms into it, answered after ${g2.ms} ms, status ${h2?.status}`);
  if (h2?.status === 'running') await pollJob(jid);
}

async function s7() {
  const last = header((await call('get_job', { waitSec: 0 })).text)?.jobId;
  let r = await call('create_object', { name: 'KPDirt' });
  check('7: create_object dirties the scene', !r.isError, r.text);
  r = await call('run_tests', { mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass' });
  let p = await ping();
  check('7: dirty scene → synchronous refusal naming the scene, no job', r.isError && !header(r.text) && /unsaved changes: \(untitled\)/.test(r.text) && r.ms < 2000,
    `${r.ms} ms: ${r.text}`);
  check('7: … no modal dialog (ping responsive, Edit Mode)', p && !p.isPlaying && p.msSinceUpdate < 2000, JSON.stringify(p));
  r = await csharp(`UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.DefaultGameObjects, UnityEditor.SceneManagement.NewSceneMode.Single);
return UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty;`);
  check('7: rollback: a fresh default scene, clean', resultOf(r) === 'false', r.text);
  await takeSnapshot();

  r = await call('open_prefab', { asset: PREFAB });
  check('7: open_prefab KPPrefab', !r.isError, r.text);
  r = await csharp(`var stage = UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage();
var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
typeof(UnityEditor.SceneManagement.PrefabStage).GetField("m_TemporarilyDisableAutoSave", flags).SetValue(stage, true);
return (bool)typeof(UnityEditor.SceneManagement.PrefabStage).GetProperty("temporarilyDisableAutoSave", flags).GetValue(stage);`);
  check('7: Prefab Mode auto-save switched off for this stage', resultOf(r) === 'true', r.text);
  const before = readFileSync(path.join(project, PREFAB), 'utf8');
  r = await call('create_object', { name: 'KPDirtChild' });
  check('7: create_object in Prefab Mode', !r.isError && /KPPrefab\/KPDirtChild/.test(r.text), r.text);
  check('7: … not auto-saved', readFileSync(path.join(project, PREFAB), 'utf8') === before);
  r = await call('run_tests', { mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass' });
  p = await ping();
  check('7: dirty Prefab Mode → refusal naming the prefab, no job', r.isError && !header(r.text) && r.text.includes(`Prefab Mode has unsaved changes in ${PREFAB}`), `${r.ms} ms: ${r.text}`);
  check('7: … no modal dialog', p && !p.isPlaying && p.msSinceUpdate < 2000, JSON.stringify(p));
  r = await call('close_prefab', { discard: true });
  check('7: rollback: close_prefab discard=true', !r.isError, r.text);
  check('7: prefab on disk unchanged', readFileSync(path.join(project, PREFAB), 'utf8') === before);
  const g = await call('get_job', { waitSec: 0 });
  check('7: no job was created by the refusals', header(g.text)?.jobId === last && header(g.text)?.status !== 'running', `${firstLine(g.text)} (before: ${last})`);
}

async function s8() {
  const play = await call('set_play_mode', { state: 'play' });
  check('8: entered Play Mode', !play.isError, play.text);
  for (const mode of ['playMode', 'editMode', 'all']) {
    const r = await call('run_tests', { mode, filter: 'Kensei.E2E.KPTests.Pass' });
    check(`8: run_tests ${mode} in Play Mode → "Exit Play Mode first"`, r.isError && /Exit Play Mode first/.test(r.text), r.text);
  }
  await call('set_play_mode', { state: 'stop' });
}

async function s9() {
  const start = await call('run_tests', { mode: 'playMode', filter: 'KenseiE2ELong.KPLong.Ticker' });
  const id = header(start.text)?.jobId;
  const h = await waitPhase(id, ['running']);
  check('9: the run reached phase running', h?.phase === 'running', JSON.stringify(h));
  check('9: totalTests counts the tests the filter selected, not the whole assembly', h?.totalTests === 1, JSON.stringify(h));
  const busy = [
    ['run_tests', { mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass' }],
    ['set_play_mode', { state: 'stop' }],
    ['set_play_mode', { state: 'pause' }],
    ['set_play_mode', { state: 'play' }],
    ['recompile', {}],
    ['open_scene', { path: SCENE }],
    ['open_prefab', { asset: PREFAB }],
  ];
  for (const [name, args] of busy) {
    const r = await call(name, args);
    check(`9: ${name} ${JSON.stringify(args)} → busy with the jobId`, isBusy(r) && r.text.includes(id), r.text);
  }
  const resume = await call('set_play_mode', { state: 'resume' });
  check('9: set_play_mode resume → not busy', !isBusy(resume), `${resume.isError ? 'isError ' : ''}${resume.text}`);
  const st = await call('status');
  check('9: bridge status shows the job (Diagnosis and Ping.testJob)', st.text.includes(`test job ${id} running (playMode, running)`) &&
    st.text.includes(`"testJob":{"jobId":"${id}","mode":"playMode","phase":"running"}`), st.text.split('\n').filter((l) => /Diagnosis|Ping/.test(l)).join(' | '));
  const res = await pollJob(id);
  check('9: the run still finishes, passed', res.header?.status === 'passed' && /PlayMode — PASSED: 1 passed/.test(res.text), short(res.text, 300));
  const after = await call('status');
  check('9: after the job, status shows none', !/test job t|"testJob"/.test(after.text), after.text.split('\n').find((l) => l.startsWith('Diagnosis')));
  await afterJob('9');
}

async function s10() {
  const start = await call('run_tests', { mode: 'playMode', filter: 'KenseiE2ELong.KPLong.Ticker' });
  const id = header(start.text)?.jobId;
  const h = await waitPhase(id, ['running']);
  check('10: phase running before the user stops Play Mode', h?.phase === 'running', JSON.stringify(h));
  await sleep(1000);
  const r = await csharp('EditorApplication.isPlaying = false; return "stopped";');
  check('10: run_csharp EditorApplication.isPlaying = false', resultOf(r) === 'stopped', r.text);
  const res = await pollJob(id);
  check('10: error "aborted: Play Mode was exited"', res.header?.status === 'error' && res.isError && /aborted: Play Mode was exited/.test(res.text), short(res.text, 400));
  await afterJob('10');
}

async function s11() {
  let active = resultOf(await csharp('return UnityEditorInternal.InternalEditorUtility.isApplicationActive;'));
  if (active === 'true') {
    try { execFileSync('osascript', ['-e', 'tell application "Finder" to activate']); } catch { /* checked below */ }
    await sleep(1000);
    active = resultOf(await csharp('return UnityEditorInternal.InternalEditorUtility.isApplicationActive;'));
  }
  if (active !== 'false') {
    note('11: not verified', `the Editor is focused (isApplicationActive=${active})`);
    return;
  }
  const mark = await lastSeq();
  const started = Date.now();
  const start = await call('run_tests', { mode: 'playMode', filter: 'Kensei.E2E.KPTests' });
  const id = header(start.text)?.jobId;
  await sleep(20_000); // no calls at all: only the job's own KeepAwake moves the Editor
  const g = await call('get_job', { jobId: id, waitSec: 0 });
  const h = header(g.text);
  const after = resultOf(await csharp('return UnityEditorInternal.InternalEditorUtility.isApplicationActive;'));
  check('11: the job moved during 20 s without calls', h && (h.status !== 'running' || h.finishedTests > 0), firstLine(g.text));
  const res = h?.status === 'running' ? await pollJob(id) : { header: h, text: g.text };
  const wall = Date.now() - started;
  const logs = await call('get_logs', { since: mark, limit: 500, filter: 'KP-FRAMES' });
  const frames = Number(/KP-FRAMES (\d+)/.exec(logs.text)?.[1] ?? NaN);
  if (after !== 'false') {
    note('11: not verified', `the Editor got the focus during the run (isApplicationActive=${after}); frames ${frames}, wall ${wall} ms`);
    return;
  }
  check('11: Play Mode frames in 2 s of real time ≥ 30 (unfocused)', frames >= 30, `${frames} frames`);
  check('11: the whole fixture run (no Explicit) ≤ 60 s', wall <= 60_000 && !!res.header, `${wall} ms, ${firstLine(res.text)}`);
  note('11: measurement', `unfocused: ${frames} frames in 2 s, run ${wall} ms, finishedTests after 20 s: ${h?.finishedTests ?? h?.status}`);
}

async function s12() {
  const start = await call('run_tests', { mode: 'playMode', filter: 'KenseiE2ELong.KPLong.Slow120' });
  const id = header(start.text)?.jobId;
  const h = await waitPhase(id, ['running']);
  check('12: Slow120 running', h?.phase === 'running', JSON.stringify(h));
  await sleep(2000);
  let r = await call('cancel_job', { jobId: id });
  check('12: cancel_job → cancelled, "Cancelled; Edit Mode restored"', header(r.text)?.status === 'cancelled' && r.isError && /Cancelled; Edit Mode restored/.test(r.text),
    `${r.ms} ms: ${short(r.text, 300)}`);
  await afterJob('12');
  r = await call('get_job', { jobId: id, waitSec: 0 });
  check('12: get_job of it → cancelled, isError', header(r.text)?.status === 'cancelled' && r.isError, firstLine(r.text));
  r = await call('cancel_job', { jobId: id });
  check('12: cancel_job again → "already finished: cancelled"', !r.isError && /already finished: cancelled/.test(r.text), r.text);
  const next = await runJob({ mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass' }, { label: '12 next run' });
  check('12: the next Pass run is green', next.header?.status === 'passed', firstLine(next.text));
}

async function runnersIdle(label) {
  const r = await csharp(RUNNER_CODE);
  check(`${label}: IsRunActive false, no EditModeRunner with RunningTests`, resultOf(r) === 'active=False runningRunners=0', r.text);
}

async function s13() {
  let res = await runJob({ mode: 'playMode', filter: 'KenseiE2ELong.KPLong.Slow120', timeoutSec: 20 }, { label: '13 playMode timeoutSec=20' });
  check('13: PlayMode → timedOut "Timed out after 20 s; the run was cancelled"', res.header?.status === 'timedOut' && res.isError &&
    /Timed out after 20 s; the run was cancelled/.test(res.text), `${res.ms} ms: ${short(res.text, 300)}`);
  await afterJob('13 playMode');
  res = await runJob({ mode: 'editMode', filter: 'KenseiE2ELong.KELong.Slow120', timeoutSec: 10 }, { label: '13 editMode timeoutSec=10' });
  check('13: EditMode → timedOut "Timed out after 10 s"', res.header?.status === 'timedOut' && /Timed out after 10 s; the run was cancelled/.test(res.text),
    `${res.ms} ms: ${short(res.text, 300)}`);
  await afterJob('13 editMode');
  await runnersIdle('13 before recompile');
  const mark = await lastSeq();
  const rc = await call('recompile', { force: true });
  check('13: recompile force:true OK', !rc.isError && /^OK/.test(rc.text), firstLine(rc.text));
  await waitReady();
  await runnersIdle('13 after recompile');
  const logs = await call('get_logs', { since: mark, limit: 500, filter: 'Unexpected assembly reload' });
  check('13: no "Unexpected assembly reload" in get_logs', !/Unexpected assembly reload/.test(logs.text.split('\n').slice(1).join('\n')), firstLine(logs.text));
}

const runStarts = async () => Number(resultOf(await csharp('return SessionState.GetInt("KP.runStarts", 0);')));

async function s14() {
  const e0 = await epoch();
  const starts0 = await runStarts();
  const start = await call('run_tests', { mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass' });
  const id = header(start.text)?.jobId;
  const r = await call('cancel_job', { jobId: id });
  const h = header(r.text);
  note('14: cancel_job right after the start', `${r.ms} ms: ${firstLine(r.text)}`);
  const res = h?.status === 'running' ? await pollJob(id) : { header: h, text: r.text };
  const starts1 = await runStarts();
  check('14: cancel right after the start → cancelled', res.header?.status === 'cancelled' && /Cancelled; Edit Mode restored/.test(res.text), short(res.text, 300));
  // RunStarted is what moves starting → running: if it never came, the cancel landed in starting. If it came, the
  // cancel may still have landed in starting (Play Mode can be entered after it), so that is only a note.
  if (starts1 === starts0) check('14: … and it landed in phase starting (RunStarted never came)', true, `RunStarted ${starts0} → ${starts1}`);
  else note('14: phase at the cancel not confirmed', `RunStarted came during the run (${starts0} → ${starts1}): the cancel may have landed in running`);
  note('14: epoch', `${e0} → ${await epoch()}`);
  await afterJob('14');
}

async function s15() {
  const enters0 = await playEnters();
  const start = await call('run_tests', { mode: 'all', filter: 'KenseiE2ELong.KELong.Slow120' });
  const id = header(start.text)?.jobId;
  const h = await waitPhase(id, ['running']);
  check('15: the EditMode part is running', h?.part === 'editMode' && h?.phase === 'running', JSON.stringify(h));
  check('15: totalTests counts the tests the filter selected', h?.totalTests === 1, JSON.stringify(h));
  await sleep(1000);
  const r = await call('cancel_job', { jobId: id });
  const res = header(r.text)?.status === 'running' ? await pollJob(id) : { header: header(r.text), text: r.text };
  const enters1 = await playEnters();
  check('15: cancelled', res.header?.status === 'cancelled', short(res.text, 300));
  check('15: the PlayMode part never started (no Play Mode entered)', enters1 === enters0, `entries ${enters0} → ${enters1}`);
  await afterJob('15');
}

async function s16() {
  let r = await call('get_job', { jobId: 'tdeadbeef' });
  check('16: get_job unknown jobId → "Unknown test job"', r.isError && /Unknown test job 'tdeadbeef'/.test(r.text), r.text);
  r = await call('get_job', { waitSec: 21 });
  check('16: get_job waitSec=21 → accepted (an answer with a header, not invalid_params)', !!header(r.text), `${r.ms} ms: ${firstLine(r.text)}`);
  // The cut itself shows only while a job runs: waitSec=60 must answer "running" after about 20 s, not 60.
  const start = await call('run_tests', { mode: 'playMode', filter: 'KenseiE2ELong.KPLong.Slow120' });
  const id = header(start.text)?.jobId;
  r = await call('get_job', { jobId: id, waitSec: 60 }, { timeout: 120_000 });
  check('16: get_job waitSec=60 during a long run → "running" after ~20 s (cut to 20)', header(r.text)?.status === 'running' && r.ms >= 19_000 && r.ms <= 24_000,
    `${r.ms} ms: ${firstLine(r.text)}`);
  r = await call('cancel_job', { jobId: id });
  if (header(r.text)?.status === 'running') await pollJob(id);
  await afterJob('16');
  for (const [name, args] of [
    ['get_job', { waitSec: -1 }],
    ['run_tests', { mode: 'bogus' }],
    ['run_tests', { timeoutSec: 5 }],
    ['run_tests', { timeoutSec: 86401 }],
    ['run_tests', { waitSec: -1 }],
    ['cancel_job', { jobId: '' }],
  ]) {
    r = await call(name, args);
    check(`16: ${name} ${JSON.stringify(args)} → invalid_params`, r.isError && /invalid_params/.test(r.text), r.text);
  }
}

async function s17() {
  const second = startBridge('bridge2');
  await second.connect();
  try {
    const start = await call('run_tests', { mode: 'playMode', filter: 'KenseiE2ELong.KPLong.Ticker' });
    const id = header(start.text)?.jobId;
    await waitPhase(id, ['running']);
    let r = await call('get_job', { jobId: id, waitSec: 0 }, { c: second.client });
    check('17: the second bridge sees the job by jobId', header(r.text)?.jobId === id && header(r.text)?.status === 'running', firstLine(r.text));
    r = await call('get_job', { waitSec: 0 }, { c: second.client });
    check('17: … and without jobId', header(r.text)?.jobId === id, firstLine(r.text));
    r = await call('cancel_job', { jobId: id }, { c: second.client });
    const res = header(r.text)?.status === 'running' ? await pollJob(id, { c: second.client }) : { header: header(r.text), text: r.text };
    check('17: the second bridge cancels it', res.header?.status === 'cancelled', short(res.text, 300));
    r = await call('get_job', { jobId: id, waitSec: 0 });
    check('17: the first bridge sees it cancelled', header(r.text)?.status === 'cancelled', firstLine(r.text));
  } finally {
    await second.client.close().catch(() => {});
  }
  await afterJob('17');
}

async function s18() {
  const res = await runJob({ filter: 'KenseiE2ELong.KELong.Sleep50' }, { label: '18 Sleep50', allowBusy: true });
  check('18: a synchronous 50 s EditMode test → passed, job not lost', res.header?.status === 'passed' && /EditMode — PASSED: 1 passed/.test(res.text), short(res.text, 300));
  check('18: at most one "main thread busy" timeout', res.busyTimeouts <= 1, `${res.polls} polls, ${res.busyTimeouts} busy timeouts`);
  note('18: polls', `${res.polls} get_job calls, ${res.busyTimeouts} busy timeouts, ${res.ms} ms`);
}

async function s19() {
  let r = await call('open_prefab', { asset: PREFAB });
  check('19: open_prefab (clean)', !r.isError, r.text);
  const before = readFileSync(path.join(project, PREFAB), 'utf8');
  const res = await runJob({ mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass' }, { label: '19 with Prefab Mode open' });
  check('19: the run passes', res.header?.status === 'passed', short(res.text, 300));
  check('19: the prefab on disk is unchanged', readFileSync(path.join(project, PREFAB), 'utf8') === before);
  await waitReady();
  r = await call('get_hierarchy', { depth: 1 });
  const stillOpen = /^Prefab Mode: /.test(r.text);
  note('19: Prefab Mode after the run', stillOpen ? 'still open' : `closed (${firstLine(r.text)})`);
  await call('close_prefab', { discard: true });
  const p = await ping();
  check('19: back in Edit Mode', p && !p.isPlaying, JSON.stringify(p));
  check('19: no bootstrap scene left', bootstrapScenes().length === 0, bootstrapScenes().join(', '));
}

async function s20() {
  const last = header((await call('get_job', { waitSec: 0 })).text)?.jobId;
  const r = await csharp(`var api = ScriptableObject.CreateInstance<UnityEditor.TestTools.TestRunner.Api.TestRunnerApi>();
var guid = api.Execute(new UnityEditor.TestTools.TestRunner.Api.ExecutionSettings(new UnityEditor.TestTools.TestRunner.Api.Filter {
  testMode = UnityEditor.TestTools.TestRunner.Api.TestMode.PlayMode, testNames = new[] { "Kensei.E2E.KPTests.Pass" } }));
Object.DestroyImmediate(api);
return guid;`);
  check('20: a manual TestRunnerApi.Execute started', !r.isError && /^[0-9a-f-]{32,36}$/.test(resultOf(r) ?? ''), r.text);
  const rt = await call('run_tests', { mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass' });
  check('20: run_tests during it → busy (IsRunActive)', isBusy(rt) && /Unity Test Runner/.test(rt.text), rt.text);
  let idle;
  for (let i = 0; i < 120 && !idle; i++) {
    await sleep(500);
    const s = await csharp(RUNNER_CODE);
    idle = /active=False/.test(s.text) && !(await ping())?.isPlaying;
  }
  check('20: the manual run finished', idle);
  const g = await call('get_job', { waitSec: 0 });
  check('20: get_job without jobId shows no new job', header(g.text)?.jobId === last && header(g.text)?.status !== 'running', `${firstLine(g.text)} (before: ${last})`);
  const stop = await call('set_play_mode', { state: 'stop' });
  check('20: set_play_mode not busy afterwards', !isBusy(stop), stop.text);
  await afterJob('20');
}

const PAUSED_TEXT = /\n\nPlay Mode is paused, so the run does not advance: call set_play_mode resume \(or cancel_job to stop it\)/;

async function s21() {
  const start = await call('run_tests', { mode: 'playMode', filter: 'KenseiE2ELong.KPLong.Ticker|Kensei.E2E.KPTests.Pass' });
  const id = header(start.text)?.jobId;
  const h0 = await waitPhase(id, ['running']);
  check('21: running', h0?.phase === 'running', JSON.stringify(h0));
  await sleep(500);
  let r = await csharp('EditorApplication.isPaused = true; return EditorApplication.isPaused;');
  check('21: paused through run_csharp', resultOf(r) === 'true', r.text);
  const g1 = await call('get_job', { jobId: id, waitSec: 0 });
  const h1 = header(g1.text);
  // Player frames, not finishedTests: no test of this filter could finish within these 3 s anyway.
  const f1 = Number(resultOf(await csharp('return Time.frameCount;')));
  await sleep(3000);
  const f2 = Number(resultOf(await csharp('return Time.frameCount;')));
  const h2 = header((await call('get_job', { jobId: id, waitSec: 0 })).text);
  check('21: get_job → "paused":true', h1?.paused === true && h2?.paused === true, `${JSON.stringify(h1)} | ${JSON.stringify(h2)}`);
  check('21: … and the text says the run does not advance: set_play_mode resume', PAUSED_TEXT.test(g1.text), g1.text.split('\n\n')[1]);
  check('21: no player frames while paused', Number.isFinite(f1) && f2 - f1 <= 1, `Time.frameCount ${f1} → ${f2} in 3 s`);
  const step = await call('set_play_mode', { state: 'step' });
  check('21: set_play_mode step while paused → not busy', !step.isError && /Stepped/.test(step.text), step.text);
  r = await call('set_play_mode', { state: 'resume' });
  check('21: set_play_mode resume → not busy', !r.isError && /Resumed/.test(r.text), r.text);
  const running = await call('set_play_mode', { state: 'step' });
  check('21: set_play_mode step while running → busy (a step would pause the run)', isBusy(running) && running.text.includes(id), running.text);
  const res = await pollJob(id);
  check('21: the run goes on to passed', res.header?.status === 'passed' && /PlayMode — PASSED: 2 passed/.test(res.text), short(res.text, 300));
  await afterJob('21');

  // (b) Play Mode entered paused (the Pause toggle left on): RunStarted never comes, the job stays in "starting".
  r = await csharp('EditorApplication.isPaused = true; return EditorApplication.isPaused;');
  check('21b: Pause toggle armed in Edit Mode', resultOf(r) === 'true', r.text);
  const s = await call('run_tests', { mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass' });
  const jid = header(s.text)?.jobId;
  let hp;
  for (let i = 0; i < 100; i++) {
    const g = await call('get_job', { jobId: jid, waitSec: 0 });
    hp = header(g.text);
    if (hp) hp.text = g.text;
    if (!hp || hp.status !== 'running' || hp.paused) break;
    await sleep(300);
  }
  if (hp?.paused) {
    await sleep(2000);
    const again = header((await call('get_job', { jobId: jid, waitSec: 0 })).text);
    check('21b: get_job → "paused":true in phase starting', hp.phase === 'starting' && again?.paused === true && again?.phase === 'starting',
      `${firstLine(hp.text)} | ${JSON.stringify(again)}`);
    check('21b: … with the resume hint', PAUSED_TEXT.test(hp.text), hp.text.split('\n\n')[1]);
    r = await call('set_play_mode', { state: 'resume' });
    check('21b: set_play_mode resume → not busy', !r.isError && /Resumed/.test(r.text), r.text);
    const done = await pollJob(jid);
    check('21b: the run goes on to passed', done.header?.status === 'passed', short(done.text, 300));
  } else {
    note('21b: not verified', `Play Mode did not start paused: ${JSON.stringify(hp)}`);
    if (hp?.status === 'running') await pollJob(jid);
  }
  await csharp('EditorApplication.isPaused = false; return EditorApplication.isPaused;');
  await afterJob('21b');
}

async function s22() {
  let r = await call('run_tests', { filter: 'Kensei.E2E.KETests.Pass', waitSec: 20 });
  let h = header(r.text);
  check('22: run_tests waitSec=20 (EditMode) → the result as get_job gives it', h?.status === 'passed' && !r.isError && /EditMode — PASSED: 1 passed/.test(r.text), `${r.ms} ms: ${short(r.text, 300)}`);
  const g = await call('get_job', { jobId: h?.jobId, waitSec: 0 });
  check('22: … the same text as get_job (but finishedAgoSec)', withoutAgo(g.text) === withoutAgo(r.text) && !!g.isError === !!r.isError, `${short(g.text, 200)}`);
  r = await call('run_tests', { mode: 'playMode', filter: 'Kensei.E2E.KPTests.Pass', waitSec: 20 });
  h = header(r.text);
  check('22: run_tests waitSec=20 (PlayMode) → the result or the start answer, not "result unknown"', !!h && !LOST.test(r.text), `${r.ms} ms: ${short(r.text, 300)}`);
  note('22: PlayMode waitSec=20 answer', `${r.ms} ms, status ${h?.status}`);
  if (h?.status === 'running') await pollJob(h.jobId);
  await afterJob('22');
}

const latestJobId = async () => header((await call('get_job', { waitSec: 0 })).text)?.jobId;
const brokenDir = path.join(project, BROKEN_DIR);

function removeBroken() {
  rmSync(brokenDir, { recursive: true, force: true });
  rmSync(`${brokenDir}.meta`, { force: true });
}

/** Removes the broken script (if any) and recompiles: 0 errors expected. */
async function fixCompile(label) {
  removeBroken();
  const r = await call('recompile');
  check(`${label}: script removed, recompile → OK, 0 errors`, !r.isError && /^OK, .*\b0 errors/.test(r.text), firstLine(r.text));
  await waitReady();
  const failed = resultOf(await csharp('return EditorUtility.scriptCompilationFailed;'));
  check(`${label}: … scriptCompilationFailed false`, /^false$/i.test(failed ?? ''), failed);
}

/** run_tests for a mode that must be refused at once, without a job and without Play Mode. */
async function refused(label, mode, pattern) {
  const last = await latestJobId();
  const enters0 = await playEnters();
  const r = await call('run_tests', { mode, filter: 'Kensei.E2E.KPTests.Pass' });
  const p = await ping();
  check(`${label}: run_tests ${mode} → synchronous refusal, no job`, r.isError && !header(r.text) && !isBusy(r) && pattern.test(r.text) && r.ms < 2000,
    `${r.ms} ms: ${r.text}`);
  const enters1 = await playEnters();
  check(`${label}: … no job created, no Play Mode`, (await latestJobId()) === last && enters1 === enters0 && p && !p.isPlaying,
    `latest job ${last}, Play Mode entries ${enters0} → ${enters1}, ${JSON.stringify(p)}`);
}

const COMPILE_REFUSAL = /^Scripts have compile errors, so Unity cannot enter Play Mode .*get_logs level=error.*recompile/s;

async function s23() {
  // (a) A compile error present before the run: playMode and all refuse, editMode runs on the loaded assemblies.
  write(path.join(brokenDir, 'Kensei.E2E.Broken.asmdef'), BROKEN_ASMDEF);
  write(path.join(brokenDir, 'KBroken.cs'), BROKEN_SRC);
  try {
    const rc = await call('recompile');
    check('23: recompile with the broken script → FAILED, KBroken.cs named', rc.isError && /^FAILED/.test(rc.text) && rc.text.includes('KBroken.cs'), short(rc.text, 300));
    await waitReady();
    const failed = resultOf(await csharp('return EditorUtility.scriptCompilationFailed;'));
    check('23: scriptCompilationFailed true', /^true$/i.test(failed ?? ''), failed);
    for (const mode of ['playMode', 'all']) await refused('23', mode, COMPILE_REFUSAL);
    const enters0 = await playEnters();
    const r = await runJob({ mode: 'editMode', filter: 'Kensei.E2E.KETests' }, { label: '23 editMode with compile errors' });
    check('23: editMode with compile errors runs: "EditMode — FAILED: 1 passed, 1 failed"', r.header?.status === 'failed' &&
      /EditMode — FAILED: 1 passed, 1 failed, 0 skipped/.test(r.text) && r.text.includes('KE deliberate failure'), short(r.text, 300));
    check('23: … without Play Mode', (await playEnters()) === enters0);
  } finally {
    await fixCompile('23');
  }

  // (b) The compile error appears during the EditMode part of mode=all (a test writes the script and refreshes):
  // the PlayMode part waits for the compilation, then is not started.
  const enters0 = await playEnters();
  try {
    const r = await runJob({ mode: 'all', filter: 'KenseiE2EBreak.KEBreak.WriteBrokenScript', timeoutSec: 120 }, { label: '23b all, script broken in the EditMode part' });
    check('23b: error "The PlayMode part was not started: Scripts have compile errors…"', r.header?.status === 'error' && r.isError &&
      /The PlayMode part was not started: Scripts have compile errors/.test(r.text), short(r.text, 400));
    check('23b: … with the result of the EditMode part', /EditMode — PASSED: 1 passed, 0 failed/.test(r.text) && r.header?.counts?.passed === 1, short(r.text, 400));
    check('23b: … and no Play Mode entered', (await playEnters()) === enters0);
    check('23b: the test really broke the compilation', existsSync(path.join(brokenDir, 'KBroken.cs')));
  } finally {
    await fixCompile('23b');
  }
  await afterJob('23');
}

const startScene = async () => resultOf(await csharp(`var s = UnityEditor.SceneManagement.EditorSceneManager.playModeStartScene;
return s == null ? "null" : AssetDatabase.GetAssetPath(s);`));

async function clearStartScene(label) {
  const r = resultOf(await csharp(`UnityEditor.SceneManagement.EditorSceneManager.playModeStartScene = null;
return UnityEditor.SceneManagement.EditorSceneManager.playModeStartScene == null;`));
  check(`${label}: playModeStartScene restored to null`, /^true$/i.test(r ?? ''), r);
}

async function s24() {
  // (a) Set before the run: playMode and all refuse naming the scene, editMode runs.
  const escaped = SCENE.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const pattern = new RegExp(`^EditorSceneManager\\.playModeStartScene is set to ${escaped}: .*set it to null`, 's');
  try {
    const r = await csharp(`UnityEditor.SceneManagement.EditorSceneManager.playModeStartScene = AssetDatabase.LoadAssetAtPath<SceneAsset>("${SCENE}");
return AssetDatabase.GetAssetPath(UnityEditor.SceneManagement.EditorSceneManager.playModeStartScene);`);
    check(`24: playModeStartScene set to ${SCENE}`, resultOf(r) === SCENE, r.text);
    for (const mode of ['playMode', 'all']) await refused('24', mode, pattern);
    const job = await runJob({ mode: 'editMode', filter: 'Kensei.E2E.KETests.Pass' }, { label: '24 editMode with a start scene' });
    check('24: editMode with a start scene runs: passed', job.header?.status === 'passed' && /EditMode — PASSED: 1 passed/.test(job.text), short(job.text, 300));
    check('24: the setting itself is left as it was', (await startScene()) === SCENE);
  } finally {
    await clearStartScene('24');
  }

  // (b) Set by a test of the EditMode part of mode=all.
  const enters0 = await playEnters();
  try {
    const r = await runJob({ mode: 'all', filter: 'KenseiE2EBreak.KEBreak.SetStartScene', timeoutSec: 120 }, { label: '24b all, start scene set in the EditMode part' });
    check('24b: error "The PlayMode part was not started: …playModeStartScene is set to <scene>…"', r.header?.status === 'error' && r.isError &&
      r.text.includes(`The PlayMode part was not started: EditorSceneManager.playModeStartScene is set to ${SCENE}`), short(r.text, 400));
    check('24b: … with the result of the EditMode part', /EditMode — PASSED: 1 passed, 0 failed/.test(r.text), short(r.text, 400));
    check('24b: … and no Play Mode entered', (await playEnters()) === enters0);
  } finally {
    await clearStartScene('24b');
  }
  await afterJob('24');
}

/** The size of one job in the plugin's SessionState store (-1 when it is not there). */
async function storedSize(jobId) {
  const r = await csharp(`var s = SessionState.GetString("Kensei.UnityMcp.TestJobs", "");
foreach (var j in (Newtonsoft.Json.Linq.JArray)Newtonsoft.Json.Linq.JObject.Parse(s)["jobs"])
    if ((string)j["id"] == "${jobId}") return j.ToString(Newtonsoft.Json.Formatting.None).Length + " " + s.Length;
return "-1 " + s.Length;`);
  const [job, all] = (resultOf(r) ?? '').split(' ').map(Number);
  return { job, all, text: r.text };
}

function checkCap(label, r, parts) {
  const blocks = r.text.split('\n\n').filter((b) => b.startsWith('✗ '));
  const kept = MAX_FAILURES * parts.length;
  check(`${label}: failed, counts exact (${MANY * parts.length} failed)`, r.header?.status === 'failed' && r.header?.counts?.failed === MANY * parts.length,
    JSON.stringify(r.header?.counts));
  check(`${label}: ${kept} failures listed`, blocks.length === kept, `${blocks.length} ✗ blocks`);
  for (const part of parts) {
    const fixture = part === 'PlayMode' || (!part && label.includes('playMode')) ? 'KenseiE2EMany.KPMany' : 'KenseiE2EMany.KEMany';
    const names = Array.from({ length: MANY - MAX_FAILURES }, (_, i) => `${fixture}.Fails(${MAX_FAILURES + i})`);
    const omitted = `+${MANY - MAX_FAILURES} more${part ? ` [${part}]` : ''} failures not shown (only the first ${MAX_FAILURES} of a part are kept); ` +
      `their names, to run them with filter: ${names.join('|')}`;
    check(`${label}: "${omitted.slice(0, 40)}…" with the ${names.length} names`, r.text.includes(omitted), short(r.text.slice(-800), 800));
  }
  const cut = blocks.filter((b) => /m… \(\+\d+ chars\)/.test(b));
  check(`${label}: every message cut to ${MAX_MESSAGE_CHARS} chars with "… (+N chars)"`, cut.length === blocks.length && !new RegExp(`m{${MAX_MESSAGE_CHARS}}`).test(r.text),
    `${cut.length} of ${blocks.length} cut`);
  // Per failure: the name, the message and the stack excerpt, each at most MaxMessageChars plus the "… (+N chars)" tail.
  const bound = kept * (2 * MAX_MESSAGE_CHARS + 400) + 4096;
  check(`${label}: answer bounded (${r.text.length} chars ≤ ${bound})`, r.text.length <= bound, `${r.text.length} chars`);
  return blocks;
}

async function s25() {
  let r = await runJob({ mode: 'editMode', filter: 'KenseiE2EMany.KEMany' }, { label: '25 editMode 60 failures' });
  checkCap('25 editMode', r, [null]);
  let size = await storedSize(r.jobId);
  check('25 editMode: the stored job is bounded too', size.job > 0 && size.job <= MAX_FAILURES * (2 * MAX_MESSAGE_CHARS + 600) + 4096, `job ${size.job} chars, store ${size.all} chars`);
  // get_job again: the same text (rebuilt from the stored parts).
  const again = await call('get_job', { jobId: r.jobId, waitSec: 0 });
  check('25 editMode: get_job again → the same text (but finishedAgoSec)', withoutAgo(again.text) === withoutAgo(r.text), `${again.text.length} vs ${r.text.length} chars`);
  // The names of the failures not shown go straight into filter: exactly those run.
  const names = r.text.split('\n').find((l) => l.includes('their names, to run them with filter: '))?.split('their names, to run them with filter: ')[1];
  const rerun = await runJob({ mode: 'editMode', filter: names ?? 'none' }, { label: '25 editMode the omitted names' });
  check('25 editMode: filter = the omitted names → exactly those fail', rerun.header?.counts?.failed === MANY - MAX_FAILURES && rerun.header?.counts?.passed === 0 &&
    rerun.text.includes(`✗ KenseiE2EMany.KEMany.Fails(${MAX_FAILURES})\n`) && !rerun.text.includes(`KEMany.Fails(${MAX_FAILURES - 1})\n`),
    JSON.stringify(rerun.header?.counts));

  r = await runJob({ mode: 'playMode', filter: 'KenseiE2EMany.KPMany' }, { label: '25 playMode 60 failures' });
  checkCap('25 playMode', r, [null]);

  r = await runJob({ mode: 'all', filter: 'KenseiE2EMany' }, { label: '25 all 60+60 failures' });
  const blocks = checkCap('25 all', r, ['EditMode', 'PlayMode']);
  check('25 all: the failures carry the mode prefix', blocks.filter((b) => b.startsWith('✗ [EditMode] KenseiE2EMany.KEMany')).length === MAX_FAILURES &&
    blocks.filter((b) => b.startsWith('✗ [PlayMode] KenseiE2EMany.KPMany')).length === MAX_FAILURES, short(blocks[0] ?? '', 200));
  size = await storedSize(r.jobId);
  note('25: stored sizes', `all job ${size.job} chars, whole store ${size.all} chars`);
  await afterJob('25');
}

// ---------------------------------------------------------------- main

const SCENARIOS = [
  [1, 'playMode, everything', s1, 'both'],
  [2, 'filters, nothing matched, mode hints', s2, 'both'],
  [3, 'all with a failed EditMode test', s3, 'both'],
  [4, 'editMode and no mode', s4, 'both'],
  [6, 'get_job across the domain reload', s6, 'both'],
  [7, 'dirty scene and dirty Prefab Mode', s7, 'both'],
  [8, 'already in Play Mode', s8, 'both'],
  [9, 'busy tools during a PlayMode run', s9, 'both'],
  [10, 'the user leaves Play Mode', s10, 'both'],
  [11, 'unfocused Editor, no calls', s11, 'both'],
  [12, 'cancel_job during a long test', s12, 'both'],
  [13, 'watchdog timeoutSec (PlayMode and EditMode)', s13, 'both'],
  [14, 'cancel in phase starting', s14, 'both'],
  [19, 'clean Prefab Mode open', s19, 'both'],
  [20, 'a manual run that is not ours', s20, 'both'],
  [15, 'all, cancel during the EditMode part', s15, 'once'],
  [16, 'invalid arguments', s16, 'once'],
  [17, 'a second bridge', s17, 'once'],
  [18, 'a synchronous 50 s EditMode test', s18, 'once'],
  [21, 'paused Play Mode', s21, 'once'],
  [22, 'run_tests waitSec', s22, 'once'],
  [23, 'compile errors: playMode and all refused', s23, 'once'],
  [24, 'playModeStartScene set: playMode and all refused', s24, 'once'],
  [25, 'more failures than a part keeps', s25, 'once'],
];

let exitCode = 0;
for (const signal of ['SIGINT', 'SIGTERM']) {
  process.once(signal, async () => {
    if (interrupted) process.exit(130);
    interrupted = true;
    if (cleaningUp) {
      // The final cleanup is already running: let it finish (a second signal quits at once).
      process.once(signal, () => process.exit(130));
      return;
    }
    // A second signal ends at once (the handler above was the only one, so re-arm it).
    process.once(signal, () => process.exit(130));
    console.log(`\n${elapsed()} ${signal}: stopping the scenarios and cleaning up (send it again to quit at once)`);
    cfg = 'cleanup';
    await cleanup().catch((e) => console.log(`${elapsed()} FAIL cleanup: ${e.stack ?? e.message}`));
    await client.close().catch(() => {});
    process.exit(130);
  });
}
const hadSceneTemplateSettings = existsSync(sceneTemplateSettings);
let settingsChanged = false;
const gitBefore = gitStatus('TestProject~');
try {
  await main.connect();
  console.log(`${elapsed()} bridge started (cwd ${project})`);
  const st = await call('status');
  if (!/Selected: \w+/.test(st.text) || /Selected: none/.test(st.text)) throw new Error(`no Unity instance selected:\n${st.text}`);
  const disk = settingsOnDisk();
  const git = gitStatus('TestProject~/ProjectSettings');
  if (disk.enabled !== '1' || disk.options !== '0' || git !== '')
    throw new Error(`refusing to run: EditorSettings.asset has ${JSON.stringify(disk)} and git status ProjectSettings is '${git}' (left over from an interrupted run?)`);
  await waitReady();
  // The file may still say 0 while the Editor holds another value in memory (a run killed before any SaveAssets).
  // Only the options: Unity 6 reports enterPlayModeOptionsEnabled as False even when the file says 1.
  const memory = resultOf(await csharp('return (int)EditorSettings.enterPlayModeOptions;'));
  if (memory !== '0')
    throw new Error(`refusing to run: the Editor has Enter Play Mode Options ${memory} in memory, not 0 (left over from an interrupted run?)`);
  const scene = await startScene();
  if (scene !== 'null')
    throw new Error(`refusing to run: EditorSceneManager.playModeStartScene is set to ${scene} (left over from an interrupted run?), so every PlayMode run would be refused`);
  await ensureEditMode();

  removeKp();
  write(path.join(kpDir, 'Runtime', 'Kensei.E2E.Runtime.asmdef'), RUNTIME_ASMDEF);
  write(path.join(kpDir, 'Runtime', 'KPTests.cs'), RUNTIME_SRC);
  write(path.join(kpDir, 'Editor', 'Kensei.E2E.Editor.asmdef'), EDITOR_ASMDEF);
  write(path.join(kpDir, 'Editor', 'KETests.cs'), EDITOR_SRC);
  const rc = await call('recompile');
  if (rc.isError || !/^OK, .*\b0 errors/.test(rc.text)) throw new Error(`setup recompile failed: ${rc.text}`);
  console.log(`${elapsed()} setup: fixtures compiled: ${firstLine(rc.text)}`);
  await waitReady();
  // The prefab and a scene copy, built without Undo so the open scene stays clean.
  const assets = await csharp(`var go = new GameObject("KPPrefab");
PrefabUtility.SaveAsPrefabAsset(go, "${PREFAB}");
Object.DestroyImmediate(go);
var copied = UnityEditor.SceneManagement.EditorSceneManager.SaveScene(UnityEngine.SceneManagement.SceneManager.GetActiveScene(), "${SCENE}", true);
AssetDatabase.SaveAssets();
return copied + " " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty;`);
  if (resultOf(assets) !== 'True False') throw new Error(`setup assets failed: ${assets.text}`);
  await takeSnapshot();
  console.log(`${elapsed()} setup: snapshot ${short(baseline.hierarchy)} | env ${baseline.env}`);

  for (const c of configs) {
    cfg = c;
    if (c === 'noreload') {
      settingsChanged = true;
      console.log(`${elapsed()} ===== configuration: no domain reload (${await setReload(false)})`);
    } else {
      console.log(`${elapsed()} ===== configuration: domain reload (project default)`);
    }
    try {
      for (const [id, title, fn, when] of SCENARIOS) {
        if (when === 'once' && c !== configs[0]) continue;
        await scenario(id, title, fn);
      }
    } finally {
      if (c === 'noreload') {
        await ensureEditMode().catch(() => {});
        if (!(await restoreReload())) exitCode = 2;
        settingsChanged = false;
      }
    }
  }
} catch (e) {
  exitCode = 2;
  console.log(`${elapsed()} ABORT ${e.stack ?? e}`);
  if (!verbose) console.log(`bridge stderr (last 20):\n  ${main.log.slice(-20).map((l) => l.line).join('\n  ')}`);
} finally {
  // After a signal the handler runs the cleanup and exits; this one would race it.
  if (interrupted) await new Promise(() => {});
  cfg = 'cleanup';
  await cleanup().catch((e) => {
    exitCode = 2;
    console.log(`${elapsed()} FAIL cleanup: ${e.stack ?? e.message}`);
  });
  await client.close().catch(() => {});
}

const failed = results.filter((r) => !r.ok);
const notes = results.filter((r) => r.note);
console.log(`\n${results.length - notes.length - failed.length} passed, ${failed.length} failed, ${notes.length} notes`);
// A scenario that only wrote notes, or said "not verified", is NOTE, not PASS.
const table = new Map();
for (const r of results) {
  if (!r.scenario) continue;
  const key = `${r.scenario}`;
  const row = table.get(key) ?? {};
  const cell = (row[r.cfg] ??= { checks: 0, failed: false, unverified: false });
  if (r.note) cell.unverified ||= /not verified/.test(r.name);
  else cell.checks++;
  cell.failed ||= !r.ok;
  table.set(key, row);
}
const verdict = (cell) => (!cell ? '-' : cell.failed ? 'FAIL' : cell.unverified || cell.checks === 0 ? 'NOTE' : 'PASS');
console.log('scenario  ' + configs.map((c) => c.padEnd(9)).join(' '));
for (const [k, row] of [...table].sort((a, b) => Number(a[0]) - Number(b[0]))) console.log(`${k.padEnd(9)} ${configs.map((c) => verdict(row[c]).padEnd(9)).join(' ')}`);
for (const f of failed) console.log(`  FAIL ${f.name}${f.detail ? ` — ${short(f.detail, 400)}` : ''}`);
for (const n of notes) console.log(`  NOTE ${n.name} — ${short(n.detail, 400)}`);
if (failed.length && !exitCode) exitCode = 1;
process.exit(exitCode);

function cleanup() {
  cleaningUp = true;
  return cleanupContext.run(true, cleanupSteps);
}

async function cleanupSteps() {
  console.log(`${elapsed()} ===== cleanup`);
  await stopForeignJob().catch(() => {});
  const p = await ping().catch(() => undefined);
  if (p?.isPlaying) await call('set_play_mode', { state: 'stop' });
  await call('close_prefab', { discard: true });
  // Scenario 24 sets it (to a fixture scene, removed below); a PlayMode run would be refused while it is set.
  const scene = resultOf(await csharp(`UnityEditor.SceneManagement.EditorSceneManager.playModeStartScene = null;
return UnityEditor.SceneManagement.EditorSceneManager.playModeStartScene == null;`));
  console.log(`${elapsed()} ${/^true$/i.test(scene ?? '') ? 'ok  ' : 'FAIL'} cleanup: playModeStartScene null (${scene})`);
  await csharp(`UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.DefaultGameObjects, UnityEditor.SceneManagement.NewSceneMode.Single);
return "new";`);
  removeKp();
  const left = bootstrapScenes();
  for (const f of left) rmSync(path.join(project, 'Assets', f), { force: true });
  console.log(`${elapsed()} ${left.length ? 'FAIL' : 'ok  '} cleanup: bootstrap scenes left: ${left.join(', ') || 'none'}`);
  if (left.length) exitCode = exitCode || 1;
  const r = await call('recompile');
  const ok = !r.isError && /^OK, .*0 errors/.test(r.text);
  console.log(`${elapsed()} ${ok ? 'ok  ' : 'FAIL'} cleanup: ${firstLine(r.text)}`);
  await csharp('EditorApplication.isPaused = false; return "";'); // scenario 21b arms it in Edit Mode
  if (settingsChanged || settingsOnDisk().options !== '0') await restoreReload();
  dropSceneTemplateSettings();
  const git = gitStatus('TestProject~').split('\n').filter((l) => l && !/TestProject~\/(Library|Temp|Logs)\//.test(l)).join('\n');
  const clean = git === gitBefore;
  console.log(`${elapsed()} ${clean ? 'ok  ' : 'FAIL'} cleanup: git status TestProject~: '${git}' (before: '${gitBefore}')`);
  if (!ok) throw new Error(r.text);
  if (!clean) exitCode = exitCode || 1;
}
