#!/usr/bin/env node
// Exploratory functional test against a live Unity Editor with the plugin installed (TestProject~).
// Exercises every bridge and plugin tool with its meaningful variants and records each check as PASS/FAIL.
// It does not stop at the first failure: the goal is a full list of functional defects.
//
// Usage: npm run build && node scripts/explore.mjs
//   EXPLORE_VERBOSE=1  show bridge stderr
//   EXPLORE_ONLY=a,b   run only these sections (names below), plus setup/cleanup
//
// Temp assets live in Assets/KenseiExplore (removed at the end), temp files in Temp/kx*, an extra bridge home in
// the OS temp dir. Unity is left in Edit Mode with a clean compile. The csharp section temporarily renames
// Assets/Plugins/Editor/RoslynOld to RoslynOld~ (its .meta parked in Temp/kx-roslyn) and always restores it.
import { existsSync, mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync, statSync, writeFileSync } from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { inflateSync } from 'node:zlib';
import { setTimeout as sleep } from 'node:timers/promises';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { getDefaultEnvironment, StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import { ToolListChangedNotificationSchema } from '@modelcontextprotocol/sdk/types.js';

const bridgeDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repo = path.resolve(bridgeDir, '..');
const project = path.join(repo, 'TestProject~');
const kxDir = path.join(project, 'Assets', 'KenseiExplore');
const kxTemp = path.join(project, 'Temp', 'kx');
const realHome = process.env.KENSEI_UNITY_MCP_HOME ?? path.join(os.homedir(), '.kensei-unity-mcp');
const verbose = !!process.env.EXPLORE_VERBOSE;
const only = process.env.EXPLORE_ONLY ? new Set(process.env.EXPLORE_ONLY.split(',')) : null;

const t0 = Date.now();
const elapsed = () => `${((Date.now() - t0) / 1000).toFixed(1)}s`.padStart(7);
const results = [];
const extraCleanup = [];

// ---------------------------------------------------------------- temp assets

const HELPER = `using System.IO;
using System.Threading;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KenseiExplore
{
    [InitializeOnLoad]
    static class KXHelper
    {
        const string Dir = "Temp/kx";
        const string ScenePath = "Assets/KenseiExplore/KXScratch.unity";

        static KXHelper()
        {
            // Logged during domain load, i.e. possibly before the plugin subscribes to the log callback.
            Debug.LogWarning("KX-CCTOR helper loaded");
            EditorApplication.update += Update;
        }

        static string Describe()
        {
            var parts = new System.Collections.Generic.List<string>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                parts.Add("'" + s.name + "' path='" + s.path + "' dirty=" + s.isDirty);
            }
            return string.Join("; ", parts);
        }

        // Cameras live in an additive scratch scene asset, so the user's scene is never modified.
        static void CreateRig()
        {
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Additive);
            Debug.Log("KX-RIG created; scenes: " + Describe());
        }

        static void CloseRig()
        {
            for (var i = SceneManager.sceneCount - 1; i >= 0; i--)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.path == ScenePath) EditorSceneManager.CloseScene(s, true);
            }
            Debug.Log("KX-RIG closed; scenes: " + Describe());
        }

        static bool Take(string name)
        {
            var file = Dir + "/" + name;
            if (!File.Exists(file)) return false;
            File.Delete(file);
            return true;
        }

        static void Update()
        {
            if (Take("log"))
            {
                Debug.Log("KX-LOG helper log");
                Debug.LogWarning("KX-WARN helper warning");
                Debug.LogError("KX-ERR helper error");
            }
            if (Take("rig")) CreateRig();
            if (Take("close-rig")) CloseRig();
            var block = Dir + "/block";
            if (File.Exists(block))
            {
                int ms;
                if (!int.TryParse(File.ReadAllText(block).Trim(), out ms)) ms = 8000;
                File.Delete(block);
                Thread.Sleep(ms);
            }
        }
    }
}
`;

// A scene asset with KXRig/Sub/KXCam (red solid colour) and two cameras named KXDup under KXRig.
function goYaml(id, name, comps) {
  return `--- !u!1 &${id}
GameObject:
  m_ObjectHideFlags: 0
  serializedVersion: 6
  m_Component:
${comps.map((c) => `  - component: {fileID: ${c}}`).join('\n')}
  m_Layer: 0
  m_Name: ${name}
  m_TagString: Untagged
  m_NavMeshLayer: 0
  m_StaticEditorFlags: 0
  m_IsActive: 1
`;
}
function trYaml(id, go, father, children) {
  return `--- !u!4 &${id}
Transform:
  m_ObjectHideFlags: 0
  m_GameObject: {fileID: ${go}}
  serializedVersion: 2
  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}
  m_LocalPosition: {x: 0, y: 0, z: -10}
  m_LocalScale: {x: 1, y: 1, z: 1}
  m_ConstrainProportionsScale: 0
  m_Children:${children.length ? '\n' + children.map((c) => `  - {fileID: ${c}}`).join('\n') : ' []'}
  m_Father: {fileID: ${father}}
  m_LocalEulerAnglesHint: {x: 0, y: 0, z: 0}
`;
}
function camYaml(id, go, red) {
  return `--- !u!20 &${id}
Camera:
  m_ObjectHideFlags: 0
  m_GameObject: {fileID: ${go}}
  m_Enabled: 0
  serializedVersion: 2
  m_ClearFlags: 2
  m_BackGroundColor: {r: ${red ? 1 : 0}, g: 0, b: ${red ? 0 : 1}, a: 1}
  near clip plane: 0.3
  far clip plane: 1000
  field of view: 60
  orthographic: 0
  m_Depth: 0
  m_CullingMask:
    serializedVersion: 2
    m_Bits: 4294967295
`;
}
const SCENE_YAML = `%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
${goYaml(100, 'KXRig', [101])}${trYaml(101, 100, 0, [201, 401, 501])}${goYaml(200, 'Sub', [201])}${trYaml(201, 200, 101, [301])}${goYaml(300, 'KXCam', [301, 302])}${trYaml(301, 300, 201, [])}${camYaml(302, 300, true)}${goYaml(400, 'KXDup', [401, 402])}${trYaml(401, 400, 101, [])}${camYaml(402, 400, false)}${goYaml(500, 'KXDup', [501, 502])}${trYaml(501, 500, 101, [])}${camYaml(502, 500, false)}--- !u!1660057539 &9223372036854775807
SceneRoots:
  m_ObjectHideFlags: 0
  m_Roots:
  - {fileID: 101}
`;

const WARN_FILE = path.join(kxDir, 'Editor', 'KXWarn.cs');
const WARN_LINE = 3;
const WARN_SRC = `namespace KenseiExplore
{
#warning KX deliberate warning
    static class KXWarn { }
}
`;

const BROKEN_FILE = path.join(kxDir, 'Editor', 'KXBroken.cs');
const BROKEN_LINE = 5;
const BROKEN_SRC = `namespace KenseiExplore
{
    static class KXBroken
    {
        public static int Value() => "not an int";
    }
}
`;
const FIXED_SRC = BROKEN_SRC.replace('"not an int"', '42');

const TESTS_ASMDEF = JSON.stringify({
  name: 'KenseiExplore.Tests',
  references: ['UnityEngine.TestRunner', 'UnityEditor.TestRunner'],
  includePlatforms: ['Editor'],
  overrideReferences: true,
  precompiledReferences: ['nunit.framework.dll'],
  autoReferenced: false,
  defineConstraints: ['UNITY_INCLUDE_TESTS'],
}, null, 2);

const TESTS_SRC = `using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace KenseiExplore
{
    public class KXTests
    {
        [Test]
        public void Passes() => Assert.AreEqual(2, 1 + 1);

        [Test, Category("KXCat")]
        public void InCategory() => Assert.Pass();

        [Test]
        public void Fails()
        {
            Assert.AreEqual(1, 2, "KX deliberate failure");
        }

        [Test, Ignore("KX ignored")]
        public void Ignored() { }

        [Test, Explicit("only on request")]
        public void ExplicitOnly() => Assert.Pass();

    }
}

namespace KXSlowNs
{
    public class KXSlow
    {
        // Cancelled by the job's watchdog (timeoutSec); [Explicit] keeps it out of "run all".
        [UnityTest, Explicit("only on request"), Timeout(400000)]
        public IEnumerator Slow()
        {
            var until = System.DateTime.UtcNow.AddSeconds(320);
            while (System.DateTime.UtcNow < until) yield return null;
        }
    }
}
`;
const TEST_NS = 'KenseiExplore.KXTests';
const FAILS_LINE = TESTS_SRC.split('\n').findIndex((l) => l.includes('KX deliberate failure')) + 1;

function write(file, content) {
  mkdirSync(path.dirname(file), { recursive: true });
  writeFileSync(file, content);
}

function removeKx() {
  rmSync(kxDir, { recursive: true, force: true });
  rmSync(`${kxDir}.meta`, { force: true });
}

// ---------------------------------------------------------------- MCP client plumbing

function startBridge(env = {}, label = 'bridge') {
  const log = [];
  const transport = new StdioClientTransport({
    command: process.execPath,
    args: [path.join(bridgeDir, 'dist', 'index.js')],
    cwd: project,
    env: { ...getDefaultEnvironment(), ...(process.env.KENSEI_UNITY_MCP_HOME ? { KENSEI_UNITY_MCP_HOME: process.env.KENSEI_UNITY_MCP_HOME } : {}), ...env },
    stderr: 'pipe',
  });
  transport.stderr?.on('data', (d) => {
    for (const l of String(d).split('\n').filter(Boolean)) {
      log.push(l);
      if (verbose) console.log(`        [${label}] ${l}`);
    }
  });
  const client = new Client({ name: 'kensei-explore', version: '0.1.0' });
  return { client, transport, log, connect: () => client.connect(transport) };
}

const main = startBridge();
const client = main.client;

const textOf = (r) => (r.content ?? []).filter((c) => c.type === 'text').map((c) => c.text).join('\n');
const imageOf = (r) => (r.content ?? []).find((c) => c.type === 'image');
const firstLine = (s) => String(s).split('\n').find((l) => l.trim()) ?? '';
const short = (s, n = 160) => {
  const one = String(s).replace(/\s*\n\s*/g, ' ⏎ ');
  return one.length > n ? `${one.slice(0, n)}…` : one;
};

/** Calls a tool; a thrown protocol error becomes { thrown } so checks can inspect it. */
async function call(name, args = {}, { timeout = 330_000, c = client } = {}) {
  const started = Date.now();
  try {
    const r = await c.callTool({ name, arguments: args }, undefined, { timeout });
    return { ...r, text: textOf(r), ms: Date.now() - started };
  } catch (e) {
    return { thrown: e, isError: true, content: [], text: `THROWN: ${e.message}`, ms: Date.now() - started };
  }
}

function check(name, ok, detail = '') {
  results.push({ name, ok: !!ok, detail });
  console.log(`${elapsed()} ${ok ? 'PASS' : 'FAIL'} ${name}${detail ? ` — ${short(detail, 300)}` : ''}`);
  return !!ok;
}

function note(name, detail) {
  results.push({ name, ok: true, note: true, detail });
  console.log(`${elapsed()} NOTE ${name} — ${short(detail, 300)}`);
}

async function section(name, fn) {
  if (only && !only.has(name)) return;
  console.log(`${elapsed()} ===== ${name}`);
  try {
    await fn();
  } catch (e) {
    check(`${name}: section crashed`, false, e.stack ?? String(e));
  }
}

// ---------------------------------------------------------------- image helpers

function imageInfo(buf) {
  if (buf.length > 24 && buf.readUInt32BE(0) === 0x89504e47) {
    return { kind: 'png', width: buf.readUInt32BE(16), height: buf.readUInt32BE(20) };
  }
  if (buf.length > 4 && buf[0] === 0xff && buf[1] === 0xd8) {
    let i = 2;
    while (i + 9 < buf.length) {
      if (buf[i] !== 0xff) { i++; continue; }
      const marker = buf[i + 1];
      const len = buf.readUInt16BE(i + 2);
      if (marker >= 0xc0 && marker <= 0xc3) return { kind: 'jpg', height: buf.readUInt16BE(i + 5), width: buf.readUInt16BE(i + 7) };
      i += 2 + len;
    }
    return { kind: 'jpg' };
  }
  return { kind: 'unknown' };
}

/** RGBA of the top-left pixel of an 8-bit RGBA/RGB PNG (any filter leaves the very first pixel unchanged). */
function pngFirstPixel(buf) {
  const colorType = buf[25];
  const chunks = [];
  for (let i = 8; i < buf.length;) {
    const len = buf.readUInt32BE(i);
    const type = buf.toString('ascii', i + 4, i + 8);
    if (type === 'IDAT') chunks.push(buf.subarray(i + 8, i + 8 + len));
    i += 12 + len;
  }
  const raw = inflateSync(Buffer.concat(chunks));
  return { r: raw[1], g: raw[2], b: raw[3], a: colorType === 6 ? raw[4] : 255 };
}

const decoded = (r) => {
  const img = imageOf(r);
  if (!img) return undefined;
  const buf = Buffer.from(img.data, 'base64');
  return { ...imageInfo(buf), mimeType: img.mimeType, bytes: buf.length };
};

/** "W×H, ~N tokens" from the screenshot text. */
function parseDims(text) {
  const m = /(\d+)×(\d+), ~(\d+) tokens/.exec(text);
  return m ? { w: +m[1], h: +m[2], tokens: +m[3] } : undefined;
}

// ---------------------------------------------------------------- Unity helpers

async function ping() {
  const r = await call('status');
  const m = /^Ping: (.*)$/m.exec(r.text);
  return m ? JSON.parse(m[1]) : undefined;
}

async function waitReady(ms = 120_000) {
  const r = await call('wait_ready', { timeoutMs: ms });
  if (r.isError) throw new Error(`wait_ready failed: ${r.text}`);
  return r;
}

async function recompile(args = {}) {
  return call('recompile', args);
}

async function logsSince(since, extra = {}) {
  return call('get_logs', { since, limit: 500, ...extra });
}

const lastSeqOf = (text) => Number(/last seq: (\d+)/.exec(text)?.[1] ?? NaN);

/** Drops Temp/kx/<name> for the helper's update loop and pokes the Editor until it is consumed. */
async function trigger(name, content = '') {
  mkdirSync(kxTemp, { recursive: true });
  const file = path.join(kxTemp, name);
  writeFileSync(file, content);
  for (let i = 0; i < 40 && existsSync(file); i++) {
    await call('get_logs', { limit: 1 });
    await sleep(100);
  }
  if (existsSync(file)) throw new Error(`helper did not consume ${file}`);
}

async function ensureEditMode() {
  const p = await ping();
  if (p?.isPlaying) await call('set_play_mode', { state: 'stop' });
}

// ---------------------------------------------------------------- sections

async function sectionToolsList() {
  const { tools } = await client.listTools();
  const names = tools.map((t) => t.name).sort();
  const expected = ['cancel_job', 'clear_logs', 'execute_menu_item', 'get_job', 'get_logs', 'recompile', 'run_csharp', 'run_tests', 'screenshot',
    'select_instance', 'set_play_mode', 'status', 'wait_ready'];
  check('tools/list has all M1 and M2 tools', expected.every((n) => names.includes(n)), names.join(', '));
  for (const t of tools) {
    const props = t.inputSchema?.properties ?? {};
    const undocumented = Object.entries(props).filter(([, s]) => !s.description).map(([k]) => k);
    check(`schema ${t.name}: type object`, t.inputSchema?.type === 'object');
    check(`schema ${t.name}: description length`, (t.description ?? '').length >= 30, t.description);
    if (undocumented.length) check(`schema ${t.name}: every property described`, false, `no description: ${undocumented.join(', ')}`);
    if (t.inputSchema?.additionalProperties !== false) note(`schema ${t.name}: additionalProperties not false`, 'unknown args are not rejected by schema');
    if (t.annotations?.readOnlyHint === undefined) note(`schema ${t.name}: no readOnlyHint`, JSON.stringify(t.annotations ?? {}));
  }
  const ss = tools.find((t) => t.name === 'screenshot');
  check('screenshot schema: target enum', JSON.stringify(ss?.inputSchema?.properties?.target?.enum) === '["game","scene","camera"]',
    JSON.stringify(ss?.inputSchema?.properties?.target));
  check('screenshot schema: format enum', JSON.stringify(ss?.inputSchema?.properties?.format?.enum) === '["jpg","png"]');
  const pm = tools.find((t) => t.name === 'set_play_mode');
  check('set_play_mode schema: state required', pm?.inputSchema?.required?.includes('state'), JSON.stringify(pm?.inputSchema));
  const sp = ss?.inputSchema?.properties ?? {};
  const bounds = ['maxSize', 'quality'].filter((k) => sp[k] && sp[k].minimum === undefined);
  if (bounds.length) note('screenshot schema: numeric bounds not in schema', `${bounds.join(', ')} have no minimum/maximum (only in description / runtime check)`);
  const gl = tools.find((t) => t.name === 'get_logs')?.inputSchema?.properties ?? {};
  check('get_logs schema: level enum', JSON.stringify(gl.level?.enum) === '["log","warning","error"]', JSON.stringify(gl.level));
}

async function sectionInstances() {
  const s = await call('status');
  check('status ok', !s.isError && /Selected: \w+ .*\(auto\)/.test(s.text) && /Diagnosis: ready/.test(s.text), firstLine(s.text.split('\n').slice(2).join('\n')));
  const id = /Selected: (\w+)/.exec(s.text)?.[1];

  const w = await call('wait_ready', { timeoutMs: 5000 });
  check('wait_ready when idle', !w.isError && /ready after/.test(w.text), w.text);

  const w0 = await call('wait_ready', { timeoutMs: 0 });
  note('wait_ready timeoutMs=0', `${w0.isError ? 'isError' : 'ok'}: ${w0.text}`);

  const list = await call('select_instance');
  check('select_instance lists', !list.isError && list.text.includes(id) && /selected/.test(list.text), list.text);

  const bad = await call('select_instance', { id: 'nope000000' });
  check('select_instance bad id → isError with known list', bad.isError && bad.text.includes(id), bad.text);

  const byPath = await call('select_instance', { projectPath: project });
  check('select_instance by projectPath', !byPath.isError && byPath.text.includes(id), byPath.text);

  const byPathSlash = await call('select_instance', { projectPath: `${project}/Assets/..` });
  check('select_instance by non-normalized projectPath', !byPathSlash.isError, byPathSlash.text);

  const byId = await call('select_instance', { id });
  check('select_instance by id', !byId.isError && byId.text.startsWith(`Selected ${id}`), byId.text);

  const s2 = await call('status');
  check('status shows manual selection', /\(manual\)/.test(s2.text), /Selected:.*/.exec(s2.text)?.[0]);

  // Is there any way back to automatic selection?
  const tries = [{}, { id: '' }, { id: null }, { id: 'auto' }];
  const outcomes = [];
  for (const a of tries) {
    await call('select_instance', a);
    const st = await call('status');
    outcomes.push(`${JSON.stringify(a)} → ${/\((manual|auto)\)/.exec(st.text)?.[1]}`);
  }
  check('select_instance: manual choice can be reset to auto', outcomes.some((o) => o.endsWith('auto')), outcomes.join('; '));

  const both = await call('select_instance', { id: 'nope000000', projectPath: project });
  note('select_instance with both id (bad) and projectPath (good)', `${both.isError ? 'isError' : 'ok'}: ${both.text}`);

  const unknownArg = await call('status', { bogus: 1 });
  note('status with an unknown argument', `${unknownArg.isError ? 'isError' : 'ok (ignored)'}`);
  const wrongType = await call('wait_ready', { timeoutMs: 'soon' });
  check('wait_ready timeoutMs wrong type → clear error', wrongType.isError && /timeoutMs/.test(wrongType.text),
    `${wrongType.isError ? 'isError' : 'ok'} in ${wrongType.ms} ms: ${wrongType.text}`);
}

async function sectionInvalidArgs() {
  const cases = [
    ['get_logs', { bogus: 1 }, /unknown argument.*bogus/i],
    ['get_logs', { limit: '5' }, /limit.*integer/i],
    ['get_logs', { level: 'fatal' }, /level.*one of/i],
    ['get_logs', { since: 1.5 }, /since/i],
    ['set_play_mode', {}, /missing.*state/i],
    ['set_play_mode', { state: 'fly' }, /state.*one of/i],
    ['set_play_mode', { state: null }, /state/i],
    ['screenshot', { maxSize: 5 }, /maxSize/],
    ['screenshot', { quality: 0 }, /quality/],
    ['screenshot', { format: 'gif' }, /format.*one of/i],
    ['screenshot', { target: 'camera' }, /camera/],
    ['recompile', { force: 'yes' }, /force.*boolean/i],
    ['run_tests', { filter: 42 }, /filter.*string/i],
    ['no_such_tool', {}, /no_such_tool|unknown/i],
  ];
  for (const [name, args, re] of cases) {
    const r = await call(name, args);
    check(`invalid args ${name} ${JSON.stringify(args)} → isError, clear text`, r.isError && re.test(r.text), r.text);
  }
}

let warnLine;
async function sectionRecompile() {
  // 1. No changes.
  const r0 = await recompile();
  check('recompile without changes → OK', !r0.isError && /^OK/.test(r0.text), `${r0.ms} ms: ${firstLine(r0.text)}`);
  if (/^OK/.test(r0.text)) check('recompile without changes says nothing to rebuild', /nothing to rebuild/.test(r0.text), firstLine(r0.text));

  // 2. Warning reporting (and the helper/test assets get compiled here).
  write(WARN_FILE, WARN_SRC);
  const r1 = await recompile();
  warnLine = r1.text.split('\n').find((l) => l.includes('KXWarn.cs'));
  check('recompile with a #warning → OK, 1+ warnings', !r1.isError && /^OK/.test(r1.text) && /[1-9]\d* warnings/.test(r1.text), `${r1.ms} ms: ${firstLine(r1.text)}`);
  check('recompile warning has file:line', !!warnLine && warnLine.includes(`KXWarn.cs:${WARN_LINE}:`), warnLine ?? r1.text);
  check('recompile warning reported after domain reload', /domain reloaded/.test(r1.text), firstLine(r1.text));

  // 3. Standing warnings are repeated by a no-op recompile.
  const r2 = await recompile();
  check('no-op recompile still lists standing warning', r2.text.includes('KXWarn.cs'), r2.text);

  // 4. force:true.
  const r3 = await recompile({ force: true });
  check('recompile force:true → OK with time + reload', !r3.isError && /^OK, \d+\.\d s/.test(r3.text) && /domain reloaded/.test(r3.text), `${r3.ms} ms: ${firstLine(r3.text)}`);

  // 5. Compile error.
  write(BROKEN_FILE, BROKEN_SRC);
  const r4 = await recompile();
  const hit = r4.text.split('\n').find((l) => l.includes('KXBroken.cs') && l.includes(`:${BROKEN_LINE}:`));
  check('recompile compile error → isError FAILED', r4.isError && /^FAILED/.test(r4.text), firstLine(r4.text));
  check('compile error has file:line: message', !!hit && /CS0029/.test(hit), hit ?? r4.text);
  check('compile error report still includes the warning', r4.text.includes('KXWarn.cs'), r4.text);

  const r5 = await recompile();
  check('no-op recompile while broken → still FAILED with the error', r5.isError && r5.text.includes('KXBroken.cs'), firstLine(r5.text));

  const play = await call('set_play_mode', { state: 'play' });
  check('set_play_mode play with compile errors → isError', play.isError && /compil/i.test(play.text), play.text);
  await ensureEditMode();

  const rf = await recompile({ force: true });
  check('recompile force:true while broken → FAILED with the error', rf.isError && rf.text.includes('KXBroken.cs'), `${rf.ms} ms: ${short(rf.text, 300)}`);

  // 6. Fix, then a forced rebuild: must report the fixed state.
  write(BROKEN_FILE, FIXED_SRC);
  const r6 = await recompile({ force: true });
  check('fix + recompile force:true → OK (no stale error)', !r6.isError && /^OK/.test(r6.text) && !r6.text.includes('KXBroken.cs'), `${r6.ms} ms: ${short(r6.text, 300)}`);
  const r7 = await recompile();
  check('recompile after fix → OK', !r7.isError && /^OK/.test(r7.text), `${r7.ms} ms: ${firstLine(r7.text)}`);
  check('fixed error no longer reported', !r7.text.includes('KXBroken.cs'), r7.text);
}

async function sectionLogs() {
  const c = await call('clear_logs');
  check('clear_logs', !c.isError && /cleared/.test(c.text), c.text);
  const cleared = lastSeqOf(c.text);
  const g0 = await call('get_logs');
  check('get_logs after clear → 0 entries (or only new ones)', /^(\d+) of \1 matching/.test(g0.text) && !g0.text.includes('#' + cleared + ' '), firstLine(g0.text));

  // A reload: the helper logs KX-CCTOR from its [InitializeOnLoad] constructor (during domain load).
  write(path.join(kxDir, 'Editor', 'KXTouch.cs'), `namespace KenseiExplore { static class KXTouch { const int V = ${Date.now() % 100000}; } }\n`);
  const r = await recompile();
  if (r.isError) check('recompile for logs', false, r.text);
  await waitReady();
  await trigger('log'); // the helper logs KX-LOG/WARN/ERR from EditorApplication.update

  const all = await logsSince(cleared);
  check('logs since clear contain helper log/warn/err', ['KX-LOG', 'KX-WARN', 'KX-ERR'].every((m) => all.text.includes(m)), short(all.text, 400));
  check('logs written during domain load ([InitializeOnLoad]) are captured', all.text.includes('KX-CCTOR'),
    'KX-CCTOR is in the Editor log (e2e-output/editor.log) but not in get_logs');
  check('seq continues after clear (no reuse)', /#(\d+)/.test(all.text) && Number(/#(\d+)/.exec(all.text)[1]) > cleared, firstLine(all.text));
  check('logs carried across the reload (pre-reload compile messages present)', /since=|#/.test(all.text), '');

  const errs = await call('get_logs', { level: 'error', since: cleared, limit: 500 });
  check('level=error: has KX-ERR, no KX-WARN/KX-LOG', errs.text.includes('KX-ERR') && !errs.text.includes('KX-WARN') && !errs.text.includes('KX-LOG'), short(errs.text, 400));
  const errBlock = errs.text.split('\n#').find((b) => b.includes('KX-ERR')) ?? '';
  check('error entry has stack lines', errBlock.split('\n').length > 1 && /KXHelper/.test(errBlock), errBlock);
  const stackLines = errBlock.split('\n').slice(1).length;
  check('error stack ≤ 8 lines', stackLines <= 8, `${stackLines} lines`);

  const warns = await call('get_logs', { level: 'warning', since: cleared, limit: 500 });
  check('level=warning: has KX-WARN and KX-ERR, no KX-LOG', warns.text.includes('KX-WARN') && warns.text.includes('KX-ERR') && !warns.text.includes('KX-LOG'), firstLine(warns.text));
  const warnEntry = warns.text.split('\n#').find((b) => b.includes('KX-WARN')) ?? '';
  check('warning entry has no stack', warnEntry.split('\n').length === 1, warnEntry);

  const f = await call('get_logs', { filter: 'kx-warn', since: cleared });
  check('filter is a case-insensitive substring', f.text.includes('KX-WARN') && !f.text.includes('KX-ERR'), firstLine(f.text));

  const lim = await call('get_logs', { limit: 1 });
  const entries = lim.text.split('\n').filter((l) => /^#\d+/.test(l));
  check('limit=1 returns exactly 1 (newest)', entries.length === 1 && Number(/^#(\d+)/.exec(entries[0])[1]) === lastSeqOf(lim.text), lim.text);

  const lim0 = await call('get_logs', { limit: 0 });
  note('get_logs limit=0', `${lim0.isError ? 'isError' : 'ok'}: ${firstLine(lim0.text)}`);
  const limNeg = await call('get_logs', { limit: -5 });
  note('get_logs limit=-5', `${limNeg.isError ? 'isError' : 'ok'}: ${firstLine(limNeg.text)}`);

  const last = lastSeqOf(all.text);
  const none = await logsSince(last + 100000);
  check('since beyond last → 0 entries', /^0 of 0/.test(none.text), firstLine(none.text));
  const nothingNew = await logsSince(lastSeqOf((await call('get_logs', { limit: 1 })).text));
  check('since=last seq → nothing new', /^0 of 0/.test(nothingNew.text), firstLine(nothingNew.text));

  // Paging: since + limit gives oldest first and a cursor to continue from.
  const p1 = await call('get_logs', { since: cleared, limit: 2 });
  const p1seqs = [...p1.text.matchAll(/^#(\d+)/gm)].map((m) => +m[1]);
  const cursor = lastSeqOf(p1.text);
  check('paging: oldest first, cursor = last returned', p1seqs.length === 2 && p1seqs[0] < p1seqs[1] && cursor === p1seqs[1], firstLine(p1.text));
  const p2 = await call('get_logs', { since: cursor, limit: 2 });
  const p2seqs = [...p2.text.matchAll(/^#(\d+)/gm)].map((m) => +m[1]);
  check('paging: next page continues after cursor', p2seqs.length > 0 && p2seqs[0] > cursor, firstLine(p2.text));

  const neg = await call('get_logs', { since: -1, limit: 3 });
  note('get_logs since=-1', `${neg.isError ? 'isError' : 'ok'}: ${firstLine(neg.text)}`);
}

async function sectionCompiling() {
  // Calls made while a (forced) compilation is running.
  const before = (await call('get_logs', { limit: 1 }));
  const rc = recompile({ force: true });
  let p;
  for (let i = 0; i < 40; i++) {
    p = await ping();
    if (p?.isCompiling) break;
    await sleep(100);
  }
  check('observed isCompiling via status/ping', p?.isCompiling, JSON.stringify(p));
  if (!p?.isCompiling) {
    await rc;
    return;
  }
  const [logs, rt, shot, rc2, st, wr] = await Promise.all([
    call('get_logs', { limit: 3 }),
    call('run_tests', { filter: `${TEST_NS}.Passes` }),
    call('screenshot', { maxSize: 64 }),
    recompile(),
    call('status'),
    call('wait_ready', { timeoutMs: 120_000 }),
  ]);
  const r1 = await rc;
  check('during compile: get_logs answers', !logs.isError, `${logs.ms} ms: ${firstLine(logs.text)}`);
  check('during compile: run_tests → busy error', rt.isError && /compil|busy/i.test(rt.text), `${rt.ms} ms: ${rt.text}`);
  check('during compile: screenshot works or errors clearly', !shot.isError || shot.text.length > 0, `${shot.ms} ms: ${shot.isError ? 'isError ' : ''}${firstLine(shot.text)}`);
  check('during compile: status diagnosis mentions compiling/reloading', /compiling|reloading/.test(st.text), /Diagnosis:.*/.exec(st.text)?.[0]);
  check('during compile: first recompile OK', !r1.isError && /^OK/.test(r1.text), `${r1.ms} ms: ${firstLine(r1.text)}`);
  check('during compile: 2nd recompile waits and reports OK', !rc2.isError && /^OK/.test(rc2.text), `${rc2.ms} ms: ${firstLine(rc2.text)}`);
  check('during compile: wait_ready returns after compile', !wr.isError, `${wr.ms} ms: ${wr.text}`);
  void before;
}

/** Logs KX-LOG through the helper and reports whether get_logs saw it. */
async function logReachesBuffer() {
  const mark = lastSeqOf((await call('get_logs', { limit: 1 })).text);
  await trigger('log');
  const r = await logsSince(mark, { filter: 'KX-LOG' });
  return r.text.includes('KX-LOG');
}

async function sectionLogPlay() {
  await ensureEditMode();
  const steps = [];
  steps.push(`edit: ${await logReachesBuffer()}`);
  await call('set_play_mode', { state: 'play' });
  steps.push(`play: ${await logReachesBuffer()}`);
  await call('set_play_mode', { state: 'stop' });
  steps.push(`after stop: ${await logReachesBuffer()}`);
  await recompile({ force: true });
  steps.push(`after a reload: ${await logReachesBuffer()}`);
  check('log capture in edit → play → stop → reload', steps.every((x) => x.endsWith('true')), steps.join('; '));
}

async function sectionPlayMode() {
  await ensureEditMode();
  for (const s of ['pause', 'resume', 'step']) {
    const r = await call('set_play_mode', { state: s });
    check(`${s} in Edit Mode → isError "Not in Play Mode"`, r.isError && /Not in Play Mode/.test(r.text), r.text);
  }
  const stop0 = await call('set_play_mode', { state: 'stop' });
  check('stop in Edit Mode → Already in Edit Mode', !stop0.isError && /Already in Edit Mode/.test(stop0.text), stop0.text);

  const play = await call('set_play_mode', { state: 'play' });
  check('play → Entered Play Mode', !play.isError && /Entered Play Mode/.test(play.text), `${play.ms} ms: ${play.text}`);
  let p = await ping();
  check('ping: isPlaying after play', p?.isPlaying && !p?.isPaused, JSON.stringify(p));

  const play2 = await call('set_play_mode', { state: 'play' });
  check('play again → Already in Play Mode', !play2.isError && /Already/.test(play2.text), play2.text);

  const rt = await call('run_tests', {});
  check('run_tests in Play Mode → isError "Exit Play Mode first"', rt.isError && /Exit Play Mode first/.test(rt.text), rt.text);

  const g = await call('screenshot', { maxSize: 256 });
  check('screenshot game in Play Mode', !g.isError && !!imageOf(g) && !/Overlay UI is not captured/.test(g.text), `${g.ms} ms: ${g.text}`);
  const gcam = await call('screenshot', { camera: 'Main Camera', maxSize: 64 });
  check('screenshot camera by name in Play Mode', !gcam.isError && !!imageOf(gcam), gcam.text);

  const pause = await call('set_play_mode', { state: 'pause' });
  p = await ping();
  check('pause → Paused, ping isPaused', !pause.isError && /Paused/.test(pause.text) && p?.isPaused, `${pause.text} ${JSON.stringify(p)}`);
  const pause2 = await call('set_play_mode', { state: 'pause' });
  check('pause again → ok', !pause2.isError, pause2.text);

  const gp = await call('screenshot', { maxSize: 64 });
  p = await ping();
  check('screenshot while paused works', !gp.isError && !!imageOf(gp), `${gp.ms} ms: ${firstLine(gp.text)}`);
  check('screenshot while paused leaves the game paused', p?.isPaused, JSON.stringify(p));

  // step: does the frame count advance? measured through ping.updates is editor-wide; check the text and pause state.
  const step = await call('set_play_mode', { state: 'step' });
  p = await ping();
  check('step → stays paused', !step.isError && p?.isPaused, `${step.text} ${JSON.stringify(p)}`);

  const resume = await call('set_play_mode', { state: 'resume' });
  p = await ping();
  check('resume → not paused', !resume.isError && /Resumed/.test(resume.text) && p && !p.isPaused, `${resume.text} ${JSON.stringify(p)}`);
  const resume2 = await call('set_play_mode', { state: 'resume' });
  check('resume again → ok', !resume2.isError, resume2.text);

  const step2 = await call('set_play_mode', { state: 'step' });
  p = await ping();
  check('step while running → says paused and is paused', !step2.isError && (p?.isPaused === /paused/.test(step2.text)), `${step2.text} ${JSON.stringify(p)}`);

  // stop from paused state
  await call('set_play_mode', { state: 'pause' });
  const stop = await call('set_play_mode', { state: 'stop' });
  p = await ping();
  check('stop (from paused) → Exited Play Mode', !stop.isError && /Exited Play Mode/.test(stop.text) && !p?.isPlaying, `${stop.ms} ms: ${stop.text}`);
  check('after stop: not paused', !p?.isPaused, JSON.stringify(p));
  const stop2 = await call('set_play_mode', { state: 'stop' });
  check('stop again → Already in Edit Mode', /Already in Edit Mode/.test(stop2.text), stop2.text);

  // play + stop back to back (stop issued while entering)
  const playP = call('set_play_mode', { state: 'play' });
  await sleep(300);
  const stopEarly = await call('set_play_mode', { state: 'stop' });
  const playR = await playP;
  await waitReady();
  p = await ping();
  note('play then immediate stop', `play: ${playR.isError ? 'isError ' : ''}${playR.text} (${playR.ms} ms) | stop: ${stopEarly.isError ? 'isError ' : ''}${stopEarly.text} (${stopEarly.ms} ms) | playing now: ${p?.isPlaying}`);
  await ensureEditMode();

  // Console capture must survive the Play Mode round trips.
  const mark = lastSeqOf((await call('get_logs', { limit: 1 })).text);
  await trigger('log');
  const after = await logsSince(mark, { filter: 'KX-LOG' });
  check('logs still captured after Play Mode round trips', after.text.includes('KX-LOG'), `${firstLine(after.text)} (KX-LOG is in e2e-output/editor.log)`);
}

async function sectionScreenshot() {
  await ensureEditMode();
  await trigger('rig');
  rigOpen = true;
  const rigLog = await call('get_logs', { filter: 'KX-RIG', limit: 1 });
  note('scratch scene with cameras', rigLog.text.split('\n').slice(1).join(' '));
  try {
    await screenshotChecks();
  } finally {
    await trigger('close-rig');
    rigOpen = false;
    const closed = await call('get_logs', { filter: 'KX-RIG', limit: 1 });
    note('scratch scene closed', closed.text.split('\n').slice(1).join(' '));
  }
}

let rigOpen = false;
async function screenshotChecks() {

  const g = await call('screenshot', {});
  const gi = decoded(g);
  const gd = parseDims(g.text);
  check('game (edit mode) default → jpeg + overlay note', !g.isError && gi?.kind === 'jpg' && gi.mimeType === 'image/jpeg' && /Overlay UI/.test(g.text), `${g.text} ${JSON.stringify(gi)}`);
  check('reported W×H matches the image', gd && gi && gd.w === gi.width && gd.h === gi.height, `${JSON.stringify(gd)} vs ${JSON.stringify(gi)}`);
  check('token estimate = ceil(W/28)*ceil(H/28)', gd && gd.tokens === Math.ceil(gd.w / 28) * Math.ceil(gd.h / 28), JSON.stringify(gd));
  check('default maxSize 1024 respected', gd && Math.max(gd.w, gd.h) <= 1024, JSON.stringify(gd));

  const sc = await call('screenshot', { target: 'scene', format: 'png', maxSize: 200 });
  const si = decoded(sc);
  check('scene → png, long side 200', !sc.isError && si?.kind === 'png' && si.mimeType === 'image/png' && Math.max(si.width, si.height) === 200, `${sc.text} ${JSON.stringify(si)}`);

  const byName = await call('screenshot', { camera: 'KXCam', maxSize: 64, format: 'png' });
  check('camera by name (implies target=camera)', !byName.isError && !!imageOf(byName), byName.text);
  const byPath = await call('screenshot', { target: 'camera', camera: 'KXRig/Sub/KXCam', maxSize: 64 });
  check('camera by hierarchy path', !byPath.isError && !!imageOf(byPath), byPath.text);
  const byPathSlash = await call('screenshot', { camera: '/KXRig/Sub/KXCam/', maxSize: 64 });
  check('camera by path with slashes', !byPathSlash.isError, byPathSlash.text);
  const main = await call('screenshot', { camera: 'Main Camera', maxSize: 64 });
  check('camera "Main Camera" by name', !main.isError, main.text);
  const dup = await call('screenshot', { camera: 'KXDup' });
  check('ambiguous camera name → isError listing paths', dup.isError && /Several cameras/.test(dup.text) && dup.text.includes('KXRig/KXDup'), dup.text);
  const missing = await call('screenshot', { camera: 'NoSuchCam' });
  check('missing camera → isError listing cameras', missing.isError && /not found/.test(missing.text) && missing.text.includes('Main Camera'), missing.text);
  const sceneWithCam = await call('screenshot', { target: 'scene', camera: 'KXCam', maxSize: 64 });
  note('target=scene + camera given', `${sceneWithCam.isError ? 'isError' : 'ok'}: ${sceneWithCam.text}`);

  // KXCam clears to solid red: the right camera was rendered.
  const px = imageOf(byName) ? pngFirstPixel(Buffer.from(imageOf(byName).data, 'base64')) : undefined;
  check('camera by name renders that camera (red clear colour)', px && px.r > 200 && px.g < 60 && px.b < 60, JSON.stringify(px));
  note('ambiguous name with identical paths', 'both KXDup cameras have path KXRig/KXDup, so the suggested "pass the hierarchy path" cannot disambiguate them');

  // maxSize larger than native → native size; small → exact long side.
  const big = await call('screenshot', { maxSize: 8192, format: 'png' });
  const bd = parseDims(big.text);
  const nat = gd;
  check('maxSize 8192 → native size (≥ default capture)', bd && nat && Math.max(bd.w, bd.h) >= Math.max(nat.w, nat.h), `${big.text}`);
  const small = await call('screenshot', { maxSize: 16 });
  const sd = parseDims(small.text);
  check('maxSize 16 → long side 16', sd && Math.max(sd.w, sd.h) === 16, small.text);

  // quality affects jpeg size.
  const q10 = decoded(await call('screenshot', { quality: 10, maxSize: 512 }));
  const q100 = decoded(await call('screenshot', { quality: 100, maxSize: 512 }));
  check('jpeg quality 10 smaller than 100', q10 && q100 && q10.bytes < q100.bytes, `${q10?.bytes} vs ${q100?.bytes}`);

  // savePath: relative, extension appended, extension wins over format.
  rmSync(kxTemp, { recursive: true, force: true });
  const s1 = await call('screenshot', { savePath: 'Temp/kx/shot.png', maxSize: 64 });
  const f1 = path.join(project, 'Temp/kx/shot.png');
  const f1i = existsSync(f1) ? imageInfo(readFileSync(f1)) : undefined;
  check('savePath relative .png → PNG bytes, full resolution', !s1.isError && f1i?.kind === 'png' && bd && f1i.width === bd.w && f1i.height === bd.h, `${short(s1.text)} file=${JSON.stringify(f1i)}`);
  check('savePath with .png but format default → returned image stays jpeg', decoded(s1)?.kind === 'jpg', JSON.stringify(decoded(s1)));
  check('savePath reported in text', s1.text.includes(f1), s1.text);

  const s2 = await call('screenshot', { savePath: 'Temp/kx/noext', format: 'png', maxSize: 64 });
  const f2 = path.join(project, 'Temp/kx/noext.png');
  check('savePath without extension → .png appended', !s2.isError && existsSync(f2) && imageInfo(readFileSync(f2)).kind === 'png', s2.text);

  const s3 = await call('screenshot', { savePath: 'Temp/kx/x.jpg', format: 'png', maxSize: 64 });
  const f3 = path.join(project, 'Temp/kx/x.jpg');
  check('savePath .jpg + format png → file is JPEG', !s3.isError && existsSync(f3) && imageInfo(readFileSync(f3)).kind === 'jpg', s3.text);

  const s4 = await call('screenshot', { savePath: 'Temp/kx/odd.webp', maxSize: 64 });
  const f4 = path.join(project, 'Temp/kx/odd.webp');
  note('savePath with unsupported extension .webp', `${s4.isError ? 'isError' : 'ok'}: ${short(s4.text)}; file: ${existsSync(f4) ? imageInfo(readFileSync(f4)).kind : 'none'}`);

  // Escapes from the project folder.
  const absDir = mkdtempSync(path.join(os.tmpdir(), 'kx-abs-'));
  extraCleanup.push(() => rmSync(absDir, { recursive: true, force: true }));
  const absFile = path.join(absDir, 'abs.png');
  const s5 = await call('screenshot', { savePath: absFile, maxSize: 64 });
  check('savePath absolute outside project is rejected', s5.isError || !existsSync(absFile), `${s5.isError ? 'isError' : 'ok'}; written: ${existsSync(absFile)} (${absFile})`);
  const escName = `kx-escape-${process.pid}.png`;
  const escFile = path.join(repo, escName);
  extraCleanup.push(() => rmSync(escFile, { force: true }));
  const s6 = await call('screenshot', { savePath: `../${escName}`, maxSize: 64 });
  check('savePath ../ outside project is rejected', s6.isError || !existsSync(escFile), `${s6.isError ? 'isError' : 'ok'}; written: ${existsSync(escFile)} (${escFile})`);
  const s7 = await call('screenshot', { savePath: 'Temp/kx/../../../kx-escape2.png', maxSize: 64 });
  const esc2 = path.join(repo, 'kx-escape2.png');
  extraCleanup.push(() => rmSync(esc2, { force: true }));
  check('savePath with embedded ../ escaping project is rejected', s7.isError || !existsSync(esc2), `${s7.isError ? 'isError' : 'ok'}; written: ${existsSync(esc2)}`);
  const s8 = await call('screenshot', { savePath: 'Temp/kx', maxSize: 64 });
  note('savePath pointing at an existing directory', `${s8.isError ? 'isError' : 'ok'}: ${short(s8.text)}`);
  const s9 = await call('screenshot', { savePath: '', maxSize: 64 });
  check('savePath empty string → no save', !s9.isError && !/Saved/.test(s9.text), s9.text);
}

/** run_tests starts a job; polls get_job until it ends. Returns the final get_job answer plus the start call. */
async function runTests(args) {
  const start = await call('run_tests', args);
  let jobId;
  try { jobId = JSON.parse(firstLine(start.text)).jobId; } catch { /* a refusal */ }
  if (start.isError || !jobId) return { ...start, start, body: start.text };
  for (let polls = 1; polls <= 60; polls++) {
    const r = await call('get_job', { jobId, waitSec: 20 });
    let status;
    try { status = JSON.parse(firstLine(r.text)).status; } catch { continue; }
    // The result after the JSON header and a blank line.
    if (status !== 'running') return { ...r, start, jobId, polls, body: r.text.split('\n\n').slice(1).join('\n\n') };
  }
  return { isError: true, text: `job ${jobId} still running`, body: `job ${jobId} still running`, start };
}

async function sectionRunTests() {
  await ensureEditMode();
  const all = await runTests({});
  check('run_tests answers at once with a jobId', !all.start.isError && /^\{"jobId":"t[0-9a-f]{8}","status":"running"/.test(all.start.text), `${all.start.ms} ms: ${firstLine(all.start.text)}`);
  check('run_tests all → summary', /^EditMode — (PASSED|FAILED): \d+ passed, \d+ failed, \d+ skipped/.test(all.body), firstLine(all.body));
  check('run_tests all includes the deliberate failure', all.body.includes(`${TEST_NS}.Fails`), firstLine(all.body));
  check('run_tests all: [Explicit] tests not run (51/52 passed as before)', !/ExplicitOnly|Slow/.test(all.body), firstLine(all.body));
  check('run_tests with failures → isError', all.isError, `isError=${!!all.isError}`);

  const none = await runTests({ filter: 'NoSuchTestXYZ' });
  check('filter matching nothing → "No EditMode tests matched"', /No EditMode tests matched/.test(none.body), `${none.isError ? 'isError ' : ''}${none.body}`);

  const pass = await runTests({ filter: `${TEST_NS}.Passes` });
  check('exact full name → 1 passed', !pass.isError && /^EditMode — PASSED: 1 passed, 0 failed/.test(pass.body), pass.body);

  const fail = await runTests({ filter: `${TEST_NS}.Fails` });
  check('failing test → FAILED with message', /^EditMode — FAILED: 0 passed, 1 failed/.test(fail.body) && fail.body.includes('KX deliberate failure'), short(fail.body, 400));
  check('failing test → stack with file:line', new RegExp(`KXTests\\.cs:${FAILS_LINE}`).test(fail.body), short(fail.body, 600));
  check('failing test → stack paths relative to the project', !fail.body.includes(`${project}/`) && / in Assets\//.test(fail.body), short(fail.body, 600));
  check('failing test → isError', fail.isError, `isError=${!!fail.isError}`);

  const group = await runTests({ filter: 'KenseiExplore' });
  check('group substring → KX tests, exactly the 1 deliberate failure', /^EditMode — FAILED: [1-9]\d* passed, 1 failed/.test(group.body), firstLine(group.body));
  note('group substring also runs [Explicit] tests', `${/ 3 passed/.test(firstLine(group.body)) ? 'yes' : 'no'}: ${firstLine(group.body)}`);

  const two = await runTests({ filter: `${TEST_NS}.Passes|${TEST_NS}.InCategory` });
  check('two names with | → 2 passed', /^EditMode — PASSED: 2 passed/.test(two.body), firstLine(two.body));

  const cat = await runTests({ category: 'KXCat' });
  check('category → 1 passed', /^EditMode — PASSED: 1 passed, 0 failed/.test(cat.body), firstLine(cat.body));
  const catNone = await runTests({ category: 'NoSuchCat' });
  check('unknown category → nothing matched', /No EditMode tests matched/.test(catNone.body), catNone.body);

  const partial = await runTests({ filter: 'KXTests.Pas' });
  note('filter by partial test name', `${partial.isError ? 'isError ' : ''}${firstLine(partial.body)}`);

  // Concurrent run_tests: the second should be refused as busy, naming the running job.
  const [a, b] = await Promise.all([call('run_tests', { filter: 'KenseiExplore' }), call('run_tests', { filter: `${TEST_NS}.Passes` })]);
  check('two concurrent run_tests → one busy with the jobId', [a, b].some((r) => r.isError && /in progress \(job t[0-9a-f]{8}\)/.test(r.text)), `a: ${firstLine(a.text)} | b: ${firstLine(b.text)}`);
  await call('get_job', { waitSec: 20 }); // let the started one finish
}

// ---------------------------------------------------------------- M2

const roslynOld = path.join(project, 'Assets', 'Plugins', 'Editor', 'RoslynOld');
const roslynParked = path.join(project, 'Temp', 'kx-roslyn');

/** Puts RoslynOld (and its .meta) back if the csharp section moved it away. Idempotent and synchronous. */
function restoreRoslynOld() {
  if (existsSync(`${roslynOld}~`) && !existsSync(roslynOld)) renameSync(`${roslynOld}~`, roslynOld);
  const parkedMeta = path.join(roslynParked, 'RoslynOld.meta');
  if (existsSync(parkedMeta) && !existsSync(`${roslynOld}.meta`)) renameSync(parkedMeta, `${roslynOld}.meta`);
  rmSync(roslynParked, { recursive: true, force: true });
}

const csharp = (code, extra = {}) => call('run_csharp', { code, ...extra });
const resultOf = (r) => /^Result: ([\s\S]*?)(?:\nLogs:|\nCompile:)/.exec(r.text)?.[1];

async function sectionCSharp() {
  await ensureEditMode();
  const p0 = await ping();
  check('ping has csharpAssemblies and rejectedTools', typeof p0?.csharpAssemblies === 'number' && typeof p0?.rejectedTools === 'number',
    JSON.stringify(p0));

  // A unique constant keeps the first call from being served by the cache of an earlier run in this domain.
  const nonce = Date.now();
  const expr = await csharp(`${nonce} % 1000 + 1 + 2`);
  check('expression → Result', !expr.isError && resultOf(expr) === String((nonce % 1000) + 3), expr.text);
  check('Roslyn from the domain (RoslynOld 3.11)', /Roslyn 3\.11\.\d+ \(already loaded in the domain\)/.test(expr.text), expr.text);

  const stmts = await csharp(`var a = 2;\nvar b = 3;\nDebug.Log("KX-CS stmt " + (a * b));\nreturn a * b; // ${nonce}`);
  check('statements with return → Result', !stmts.isError && resultOf(stmts) === '6', stmts.text);
  check('statements: Debug.Log captured', /\nLogs:\n\[Log\] KX-CS stmt 6/.test(stmts.text), stmts.text);

  const noReturn = await csharp(`var kx = ${nonce};`);
  check('statements without return → Result: null', !noReturn.isError && resultOf(noReturn) === 'null', noReturn.text);

  const voidExpr = await csharp(`Debug.Log("KX-CS void ${nonce}")`);
  check('void call without ";" runs as a statement', !voidExpr.isError && resultOf(voidExpr) === 'null' && voidExpr.text.includes('KX-CS void'),
    voidExpr.text);

  const usings = await csharp(`using System.Text;\nusing SB = System.Text.StringBuilder;\nnew SB("kx").Append(${nonce % 10}).ToString()`);
  check('using + alias → header', !usings.isError && resultOf(usings) === `kx${nonce % 10}`, usings.text);

  const awaited = await csharp(`using System.Threading.Tasks;\nawait Task.Delay(300);\nreturn "awaited ${nonce}";`);
  check('await → async Run, result after the delay', !awaited.isError && resultOf(awaited) === `awaited ${nonce}`, awaited.text);
  check('await: run time includes the delay', /run: (\d+) ms/.test(awaited.text) && +/run: (\d+) ms/.exec(awaited.text)[1] >= 250, awaited.text);

  const slow = await csharp(`await System.Threading.Tasks.Task.Delay(5000); return ${nonce};`, { timeoutMs: 500 });
  check('timeoutMs bounds the wait for an async result', slow.isError && /did not finish within 500 ms/.test(slow.text) && slow.ms < 4000,
    `${slow.ms} ms: ${slow.text}`);
  const badTimeout = await csharp('1', { timeoutMs: 0 });
  check('timeoutMs 0 → invalid params', badTimeout.isError && /timeoutMs/.test(badTimeout.text), badTimeout.text);

  const projectTypes = await csharp(`KenseiSamples.SampleTools.Echo("kx${nonce % 10}", 2)`);
  check('project types are visible (SampleTools)', !projectTypes.isError && resultOf(projectTypes) === `kx${nonce % 10} kx${nonce % 10}`,
    projectTypes.text);

  const compileError = await csharp(`var a = 1;\n\nint b = "not an int"; // ${nonce}\nreturn a;`);
  check('compile error → isError with snippet line:col', compileError.isError && /\n3:9: error CS0029: /.test(compileError.text), compileError.text);
  const syntax = await csharp(`var a = 1\nreturn a; // ${nonce}`);
  check('syntax error → reported at its snippet line', syntax.isError && /\n1:10: error CS1002: /.test(syntax.text), syntax.text);

  const thrown = await csharp(`Debug.LogWarning("KX-CS before throw");\nthrow new InvalidOperationException("KX boom ${nonce}");`);
  check('exception → isError with type and message', thrown.isError && thrown.text.startsWith(`System.InvalidOperationException: KX boom ${nonce}`),
    thrown.text);
  check('exception → stack has the snippet frame', /at KenseiSnippet\.Run/.test(thrown.text), thrown.text);
  check('exception → logs before it are included', /\[Warning\] KX-CS before throw/.test(thrown.text), thrown.text);

  const levels = await csharp(`Debug.Log("KX-CS l1");\nDebug.LogWarning("KX-CS l2");\nDebug.LogError("KX-CS l3");\nreturn ${nonce % 7};`);
  check('logs of every level, in order, with type',
    /\[Log\] KX-CS l1\n\[Warning\] KX-CS l2\n\[Error\] KX-CS l3/.test(levels.text), levels.text);

  const uobj = await csharp(`AssetDatabase.LoadAssetAtPath<MonoScript>("Assets/Editor/SampleTools.cs") // ${nonce}`);
  let parsed;
  try { parsed = JSON.parse(resultOf(uobj) ?? ''); } catch { /* checked below */ }
  check('UnityEngine.Object → {name, type, instanceId}',
    parsed?.name === 'SampleTools' && parsed?.type === 'UnityEditor.MonoScript' && Number.isInteger(parsed?.instanceId)
      && Object.keys(parsed).length === 3, uobj.text);

  const vec = await csharp(`new { v = new Vector3(1, 2, 3), list = new List<int> { ${nonce % 10} } }`);
  check('objects → JSON (Vector3 as x/y/z)', /"v": \{\s*"x": 1\.0,\s*"y": 2\.0,\s*"z": 3\.0\s*\}/.test(vec.text), vec.text);

  const toolResult = await csharp(`Kensei.UnityMcp.ToolResult.Error("KX custom ${nonce}")`);
  check('ToolResult returned as is', toolResult.isError && toolResult.text === `KX custom ${nonce}`, toolResult.text);

  const before = (await ping())?.csharpAssemblies;
  const code = `"cached ${nonce}"`;
  const first = await csharp(code);
  const second = await csharp(code);
  const after = (await ping())?.csharpAssemblies;
  check('same code again → compile cached', /Compile: \d+ ms/.test(first.text) && /Compile: cached/.test(second.text) && resultOf(second) === `cached ${nonce}`,
    `${firstLine(first.text)} | ${second.text}`);
  check('cached run loads no new assembly (csharpAssemblies +1 for both)', after === before + 1, `before ${before}, after ${after}`);

  // Roslyn~: hide the domain's Roslyn 3.11, reload the domain, and compile with the package's own copy.
  extraCleanup.push(restoreRoslynOld);
  try {
    mkdirSync(roslynParked, { recursive: true });
    renameSync(roslynOld, `${roslynOld}~`);
    renameSync(`${roslynOld}.meta`, path.join(roslynParked, 'RoslynOld.meta'));
    const rc = await recompile();
    check('recompile without RoslynOld', !rc.isError && /^OK/.test(rc.text), firstLine(rc.text));
    const own = await csharp(`AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "Microsoft.CodeAnalysis.CSharp").Location // ${nonce}`);
    check('Roslyn~ copy loaded when the domain has none', !own.isError && /Roslyn 4\.8\.0 \(Roslyn~\)/.test(own.text)
      && /unity-plugin\/Roslyn~\/Microsoft\.CodeAnalysis\.CSharp\.dll/.test(own.text), own.text);
    const ownAwait = await csharp(`await System.Threading.Tasks.Task.Yield(); return "${nonce}".Length;`);
    check('Roslyn~: async code works too', !ownAwait.isError && resultOf(ownAwait) === String(String(nonce).length), ownAwait.text);
  } finally {
    restoreRoslynOld();
    const rc = await recompile();
    check('RoslynOld restored, recompile OK', !rc.isError && /^OK/.test(rc.text) && existsSync(roslynOld) && existsSync(`${roslynOld}.meta`),
      firstLine(rc.text));
  }
  const back = await csharp(`${nonce} % 3`);
  check('after restore: Roslyn from the domain again', /Roslyn 3\.11\.\d+ \(already loaded in the domain\)/.test(back.text), back.text);
}

async function sectionMenuItem() {
  await ensureEditMode();
  const since = lastSeqOf((await call('get_logs', { limit: 1 })).text);
  const ok = await call('execute_menu_item', { path: 'Tools/Kensei Samples/Log Hello' });
  check('execute_menu_item: existing item', !ok.isError && /Executed/.test(ok.text), ok.text);
  const logs = await logsSince(since, { filter: 'hello from the menu' });
  check('execute_menu_item: the item ran (its log)', /KenseiSamples: hello from the menu/.test(logs.text), logs.text);
  const missing = await call('execute_menu_item', { path: 'Tools/KX No Such/Item' });
  check('execute_menu_item: missing item → isError', missing.isError && /not found or not available/.test(missing.text), missing.text);
  const empty = await call('execute_menu_item', { path: '' });
  check('execute_menu_item: empty path → error', empty.isError, empty.text);
  const { tools } = await client.listTools();
  check('execute_menu_item description warns about modal dialogs', /modal/.test(tools.find((t) => t.name === 'execute_menu_item')?.description ?? ''));
}

const DYNAMIC_FILE = path.join(kxDir, 'Editor', 'KXTools.cs');
const DYNAMIC_SRC = `using Kensei.UnityMcp;

namespace KenseiExplore
{
    static class KXTools
    {
        [UnityTool("kx_dynamic", "Explore: a tool added while the bridge runs.")]
        static string Dynamic(int value = 1) => "kx_dynamic " + (value * 2);

        [UnityTool("KX-Bad", "Explore: an invalid name.")]
        static string Bad() => "";

        [UnityTool("sample_echo", "Explore: a duplicate name.")]
        static string Duplicate() => "";
    }
}
`;

async function sectionUserTools() {
  await ensureEditMode();
  let changed = 0;
  client.setNotificationHandler(ToolListChangedNotificationSchema, () => { changed++; });

  const { tools } = await client.listTools();
  const names = tools.map((t) => t.name);
  check('project tools listed (SampleTools)', ['sample_echo', 'sample_scene_stats', 'sample_fail'].every((n) => names.includes(n)), names.join(', '));
  check('sample_scene_stats is readOnly', tools.find((t) => t.name === 'sample_scene_stats')?.annotations?.readOnlyHint === true);
  const echoSchema = tools.find((t) => t.name === 'sample_echo')?.inputSchema;
  check('sample_echo schema from the signature', JSON.stringify(echoSchema?.required) === '["text"]' && echoSchema?.properties?.times?.default === 1,
    JSON.stringify(echoSchema));

  const echo = await call('sample_echo', { text: 'kx', times: 3 });
  check('sample_echo → string result', !echo.isError && echo.text === 'kx kx kx', echo.text);
  const stats = await call('sample_scene_stats');
  let json;
  try { json = JSON.parse(stats.text); } catch { /* checked below */ }
  check('sample_scene_stats → JSON object', !stats.isError && typeof json?.rootObjects === 'number' && Array.isArray(json?.cameras), stats.text);
  if (json?.cameras?.length) {
    check('sample_scene_stats: cameras as {name, type, instanceId}', json.cameras.every((c) => c.type === 'UnityEngine.Camera' && Number.isInteger(c.instanceId)),
      JSON.stringify(json.cameras));
  }
  const fail = await call('sample_fail');
  check('sample_fail → isError with type and message', fail.isError && fail.text.startsWith('System.InvalidOperationException: sample_fail always fails'), fail.text);
  check('sample_fail → user stack, no plumbing', /SampleTools\.Fail/.test(fail.text) && !/System\.Reflection|Dispatcher/.test(fail.text), fail.text);
  check('sample_fail → at most 10 stack lines', fail.text.split('\n').length <= 11, fail.text);

  // A tool added by a script while the bridge keeps running.
  const since = lastSeqOf((await call('get_logs', { limit: 1 })).text);
  write(DYNAMIC_FILE, DYNAMIC_SRC);
  try {
    const rc = await recompile();
    check('recompile with the new tools file', !rc.isError && /^OK/.test(rc.text), firstLine(rc.text));
    let listed = false;
    for (let i = 0; i < 50 && !listed; i++) {
      listed = (await client.listTools()).tools.some((t) => t.name === 'kx_dynamic');
      if (!listed) await sleep(200);
    }
    check('new tool listed without restarting the bridge', listed);
    check('tools/list_changed notification sent', changed > 0, `notifications: ${changed}`);
    const dyn = await call('kx_dynamic', { value: 21 });
    check('new tool callable', !dyn.isError && dyn.text === 'kx_dynamic 42', dyn.text);

    const st = await call('status');
    check('status shows 3 rejected tools (bad name + both sample_echo claimants)', /Rejected tools: 3 /.test(st.text) && /"rejectedTools":3/.test(st.text),
      /Rejected.*|Ping.*/.exec(st.text)?.[0]);
    const errors = await logsSince(since, { level: 'error', filter: 'is not registered', limit: 20 });
    check('rejection reason for the bad name in the Console', /KXTools\.Bad is not registered: the name must match/.test(errors.text), errors.text);
    check('rejection reason for the duplicate name in the Console',
      /KXTools\.Duplicate is not registered: 2 tools are named 'sample_echo'/.test(errors.text)
        && /SampleTools\.Echo is not registered: 2 tools are named 'sample_echo'/.test(errors.text), errors.text);
    const names = (await client.listTools()).tools.map((t) => t.name);
    check('a contested name goes to neither tool', !names.includes('sample_echo'), names.join(', '));
  } finally {
    rmSync(DYNAMIC_FILE, { force: true });
    rmSync(`${DYNAMIC_FILE}.meta`, { force: true });
  }
  const rc = await recompile();
  check('recompile without the tools file', !rc.isError && /^OK/.test(rc.text), firstLine(rc.text));
  let gone = false;
  for (let i = 0; i < 50 && !gone; i++) {
    gone = !(await client.listTools()).tools.some((t) => t.name === 'kx_dynamic');
    if (!gone) await sleep(200);
  }
  check('removed tool disappears from the list', gone);
  const echoBack = await call('sample_echo', { text: 'back' });
  check('sample_echo registered again once the duplicate is gone', !echoBack.isError && echoBack.text === 'back', echoBack.text);
  const st = await call('status');
  check('no rejected tools any more', !/Rejected tools/.test(st.text) && /"rejectedTools":0/.test(st.text), /Ping.*/.exec(st.text)?.[0]);
}

async function sectionBlocked() {
  // Main thread blocked for 8 s by the helper (Temp/kx/block): status must say "busy", wait_ready must not say ready.
  mkdirSync(kxTemp, { recursive: true });
  const blockFile = path.join(kxTemp, 'block');
  writeFileSync(blockFile, '15000');
  // Wake the Editor; the helper blocks on that tick. The wake-up call itself may still be answered first (the
  // plugin's update handler runs before the helper's), so the timed call is sent only once the block has begun.
  const wake = call('get_logs', { limit: 1 });
  for (let i = 0; i < 250 && existsSync(blockFile); i++) await sleep(20);
  const kick = call('get_logs', { limit: 1 });
  await sleep(7000); // past the bridge's 5 s "busy" threshold
  const p = await ping();
  const st = await call('status');
  const wr = await call('wait_ready', { timeoutMs: 3000 });
  const k = await kick;
  await wake;
  check('blocked main thread: status diagnosis "main thread busy"', /main thread busy/.test(st.text), `${/Diagnosis:.*/.exec(st.text)?.[0]} ping=${JSON.stringify(p)}`);
  check('blocked main thread: wait_ready does not report ready', wr.isError || !/ready after/.test(wr.text), `${wr.ms} ms: ${wr.text}; msSinceUpdate=${p?.msSinceUpdate}`);
  check('blocked main thread: call past its timeout → clear timeout + busy diagnosis', k.isError && /timed out/.test(k.text) && /main thread busy/.test(k.text), `${k.ms} ms: ${k.text}`);
  await waitReady();
  const after = await call('get_logs', { limit: 1 });
  check('blocked main thread: tools work again after unblock', !after.isError, `${after.ms} ms`);
}

async function sectionWrongToken() {
  const inst = JSON.parse(readFileSync(path.join(realHome, 'instances', `${await selectedId()}.json`), 'utf8'));
  const home = mkdtempSync(path.join(os.tmpdir(), 'kx-home-'));
  extraCleanup.push(() => rmSync(home, { recursive: true, force: true }));
  mkdirSync(path.join(home, 'instances'), { recursive: true, mode: 0o700 });
  writeFileSync(path.join(home, 'instances', `${inst.id}.json`), JSON.stringify({ ...inst, token: '0'.repeat(64) }));
  const b = startBridge({ KENSEI_UNITY_MCP_HOME: home }, 'badtoken');
  await b.connect();
  try {
    const r = await call('get_logs', { limit: 1 }, { c: b.client, timeout: 90_000 });
    check('wrong token → isError mentioning the rejection', r.isError && /reject|token/i.test(r.text), `${r.ms} ms: ${r.text}`);
    check('wrong token → fails fast (< 10 s)', r.ms < 10_000, `${r.ms} ms`);
    const st = await call('status', {}, { c: b.client });
    note('status with wrong token', /Diagnosis:.*/.exec(st.text)?.[0] ?? st.text);
  } finally {
    await b.client.close().catch(() => {});
  }
}

async function sectionToolsCache() {
  // A cache entry with a bogus tool list (as from another plugin version or a corrupted write): tools/list must not fail.
  const home = mkdtempSync(path.join(os.tmpdir(), 'kx-cache-'));
  extraCleanup.push(() => rmSync(home, { recursive: true, force: true }));
  mkdirSync(path.join(home, 'tools-cache'), { recursive: true });
  writeFileSync(path.join(home, 'tools-cache', 'deadbeef0000.json'), JSON.stringify({
    id: 'deadbeef0000', projectPath: project, savedAt: new Date().toISOString(),
    tools: [{ name: 'ok_tool', description: 'x', inputSchema: { type: 'object', properties: {} }, readOnly: true, timeoutMs: 1000 }, { description: 'no name' }, 42],
  }));
  const b = startBridge({ KENSEI_UNITY_MCP_HOME: home }, 'cache');
  await b.connect();
  try {
    let listed;
    try {
      listed = await b.client.listTools();
      check('corrupted tools cache: tools/list still works', true, listed.tools.map((t) => t.name).join(', '));
    } catch (e) {
      check('corrupted tools cache: tools/list still works', false, e.message);
    }
    const st = await call('status', {}, { c: b.client });
    note('status with no Unity in home + cached tools', short(st.text, 400));
    const r = await call('get_logs', {}, { c: b.client, timeout: 20_000 });
    check('no instance: plugin tool → isError suggesting select_instance', r.isError && /select_instance/.test(r.text), `${r.ms} ms: ${r.text}`);
  } finally {
    await b.client.close().catch(() => {});
  }
}

async function sectionWedgedClient() {
  // A raw protocol client that authenticates, asks for big screenshots and never reads the replies.
  const inst = JSON.parse(readFileSync(path.join(realHome, 'instances', `${await selectedId()}.json`), 'utf8'));
  const sock = net.connect({ host: '127.0.0.1', port: inst.port });
  await new Promise((res, rej) => { sock.once('connect', res); sock.once('error', rej); });
  sock.write(JSON.stringify({ type: 'hello', protocol: 1, token: inst.token, client: 'kx-wedge/0' }) + '\n');
  await new Promise((res) => sock.once('data', res));
  sock.pause(); // stop reading from here on
  let received = '';
  sock.on('data', (d) => { received += d; });
  const closed = new Promise((res) => sock.once('close', res));
  for (let i = 0; i < 12; i++) {
    sock.write(JSON.stringify({ type: 'request', id: `w${i}`, method: 'tools/call', params: { name: 'screenshot', arguments: { maxSize: 8192, format: 'png' } } }) + '\n');
  }
  await sleep(8000);
  const st = await call('status');
  check('wedged client: other clients unaffected (status ready)', /Diagnosis: ready/.test(st.text), /Diagnosis:.*/.exec(st.text)?.[0]);
  const shot = await call('screenshot', { maxSize: 64 });
  check('wedged client: other clients still get tool results', !shot.isError, `${shot.ms} ms`);
  const r = await recompile({ force: true });
  check('wedged client: domain reload still completes', !r.isError && /domain reloaded/.test(r.text), `${r.ms} ms: ${firstLine(r.text)}`);
  sock.resume();
  await Promise.race([closed, sleep(10_000)]);
  const answered = [...received.matchAll(/"id":"(w\d+)"/g)].map((m) => m[1]);
  note('wedged client: replies it got once it read again',
    `${answered.length}/12 screenshot replies (${(received.length / 1e6).toFixed(1)} MB), socket closed by the reload: ${sock.destroyed || sock.readableEnded}`);
  sock.destroy();
  const after = await call('status');
  check('wedged client: plugin healthy after reload', /Diagnosis: ready/.test(after.text), /Diagnosis:.*/.exec(after.text)?.[0]);
}

async function sectionRunTestsTimeout() {
  // The job's watchdog (timeoutSec) cancels the 320 s test; the old ~5 min wait for the 290 s cap is gone.
  const r = await runTests({ filter: 'KXSlowNs.KXSlow.Slow', timeoutSec: 10 });
  check('slow run with timeoutSec=10 → timedOut', r.isError && /"status":"timedOut"/.test(firstLine(r.text)) && /Timed out after 10 s; the run was cancelled/.test(r.body),
    `${r.polls} polls: ${short(r.text, 300)}`);
  const r2 = await runTests({ filter: `${TEST_NS}.Passes` });
  check('run_tests right after a timed-out run → correct', /^EditMode — PASSED: 1 passed/.test(r2.body), `${r2.isError ? 'isError ' : ''}${short(r2.text, 300)}`);
  // A cancelled EditMode run must not stay registered: the next reload would log "Unexpected assembly reload". That
  // message is logged during the reload (which get_logs misses), so the Editor log file is the witness when it exists.
  const editorLog = path.join(repo, 'e2e-output', 'editor.log');
  const offset = existsSync(editorLog) ? statSync(editorLog).size : 0;
  const mark = lastSeqOf((await call('get_logs', { limit: 1 })).text);
  await recompile({ force: true });
  await waitReady();
  const viaTool = (await logsSince(mark, { filter: 'Unexpected assembly reload happened while running tests' })).text.includes('TestRunner: Unexpected');
  const viaFile = existsSync(editorLog) && readFileSync(editorLog).subarray(offset).toString('utf8').includes('Unexpected assembly reload happened while running tests');
  check('timed-out test run is not left running in Unity', !viaTool && !viaFile,
    `interrupted by the next reload: get_logs=${viaTool}, Editor log=${viaFile}`);
}

async function selectedId() {
  const s = await call('status');
  return /Selected: (\w+)/.exec(s.text)?.[1];
}

// ---------------------------------------------------------------- main

let exitCode = 0;
try {
  await main.connect();
  console.log(`${elapsed()} bridge started (cwd ${project})`);
  const st = await call('status');
  if (!/Selected: \w+/.test(st.text) || /Selected: none/.test(st.text)) throw new Error(`no Unity instance selected:\n${st.text}`);
  await waitReady();
  await ensureEditMode();

  // Setup: helper, tests; compiled by the recompile section (or here if it is skipped).
  removeKx();
  rmSync(kxTemp, { recursive: true, force: true });
  write(path.join(kxDir, 'Editor', 'KXHelper.cs'), HELPER);
  write(path.join(kxDir, 'Tests', 'KenseiExplore.Tests.asmdef'), TESTS_ASMDEF);
  write(path.join(kxDir, 'Tests', 'KXTests.cs'), TESTS_SRC);
  write(path.join(kxDir, 'KXScratch.unity'), SCENE_YAML);

  await section('toolslist', sectionToolsList);
  await section('instances', sectionInstances);
  await section('invalid', sectionInvalidArgs);
  {
    const r = await recompile();
    if (r.isError) throw new Error(`setup recompile failed: ${r.text}`);
    console.log(`${elapsed()} setup: helper + tests compiled: ${firstLine(r.text)}`);
  }
  await section('recompile', sectionRecompile);
  await section('logs', sectionLogs);
  await section('compiling', sectionCompiling);
  await section('logplay', sectionLogPlay);
  await section('playmode', sectionPlayMode);
  await section('screenshot', sectionScreenshot);
  await section('runtests', sectionRunTests);
  await section('csharp', sectionCSharp);
  await section('menu', sectionMenuItem);
  await section('usertools', sectionUserTools);
  await section('blocked', sectionBlocked);
  await section('wedge', sectionWedgedClient);
  await section('token', sectionWrongToken);
  await section('cache', sectionToolsCache);
  await section('slowtests', sectionRunTestsTimeout);
} catch (e) {
  exitCode = 2;
  console.log(`${elapsed()} ABORT ${e.stack ?? e}`);
  if (!verbose) console.log(`bridge stderr (last 20):\n  ${main.log.slice(-20).join('\n  ')}`);
} finally {
  await cleanup().catch((e) => {
    exitCode = 2;
    console.log(`${elapsed()} FAIL cleanup: ${e.stack ?? e.message}`);
  });
  await client.close().catch(() => {});
}

const failed = results.filter((r) => !r.ok);
const notes = results.filter((r) => r.note);
console.log(`\n${results.length - notes.length - failed.length} passed, ${failed.length} failed, ${notes.length} notes`);
for (const f of failed) console.log(`  FAIL ${f.name}${f.detail ? ` — ${short(f.detail, 400)}` : ''}`);
if (failed.length && !exitCode) exitCode = 1;
process.exit(exitCode);

async function cleanup() {
  console.log(`${elapsed()} ===== cleanup`);
  for (const fn of extraCleanup) {
    try { fn(); } catch { /* best effort */ }
  }
  const p = await ping().catch(() => undefined);
  if (p?.isPlaying) await call('set_play_mode', { state: 'stop' });
  if (existsSync(kxDir)) {
    // Close the helper's scratch scene before its script goes away.
    mkdirSync(kxTemp, { recursive: true });
    if (rigOpen) await trigger('close-rig').catch(() => {});
    removeKx();
  }
  const r = await recompile();
  rmSync(kxTemp, { recursive: true, force: true });
  rmSync(`${kxTemp}.jpg`, { force: true }); // savePath 'Temp/kx' check
  const ok = !r.isError && /^OK, .*0 errors/.test(r.text) && !r.text.includes('KenseiExplore');
  console.log(`${elapsed()} ${ok ? 'ok  ' : 'FAIL'} cleanup: ${firstLine(r.text)}`);
  if (!ok) throw new Error(r.text);
  const s = await call('status');
  const playing = /"isPlaying":true/.test(s.text);
  console.log(`${elapsed()} ${playing ? 'FAIL' : 'ok  '} final state: ${/Diagnosis:.*/.exec(s.text)?.[0]}`);
  for (const f of [path.join(repo, 'kx-escape2.png')]) if (existsSync(f)) rmSync(f);
}
