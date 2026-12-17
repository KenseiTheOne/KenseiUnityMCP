#!/usr/bin/env node
// Independent adversarial live checks for M3, written separately from explore-m3.mjs.
// Acts like a model building and editing a small game scene through the bridge's own tools.
//
// Usage: npm run build && node scripts/explore-m3b.mjs
//   M3B_ONLY=a,b    run only these sections (setup and cleanup always run)
//   M3B_VERBOSE=1   bridge stderr
//   node scripts/explore-m3b.mjs call <tool> '<json args>'
//
// Temporary content: Assets/KenseiM3bTmp (deleted at the end). The originally open scene is the never-saved default
// Untitled scene; the script saves it into the temp folder to test scene tools, and at the end recreates a fresh
// default Untitled scene (Main Camera + Directional Light, clean) the same way run_tests does.
import { existsSync, readFileSync, rmSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { getDefaultEnvironment, StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';

const bridgeDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repo = path.resolve(bridgeDir, '..');
const project = path.join(repo, 'TestProject~');
const T = 'Assets/KenseiM3bTmp';
const tmpDir = path.join(project, T);
const verbose = !!process.env.M3B_VERBOSE;
const only = process.env.M3B_ONLY ? new Set(process.env.M3B_ONLY.split(',')) : null;

const t0 = Date.now();
const elapsed = () => `${((Date.now() - t0) / 1000).toFixed(1)}s`.padStart(7);
const results = [];
const sizes = [];

const transport = new StdioClientTransport({
  command: process.execPath,
  args: [path.join(bridgeDir, 'dist', 'index.js')],
  cwd: project,
  env: { ...getDefaultEnvironment() },
  stderr: 'pipe',
});
transport.stderr?.on('data', (d) => { if (verbose) process.stderr.write(`[bridge] ${d}`); });
const client = new Client({ name: 'kensei-explore-m3b', version: '0.1.0' });

const textOf = (r) => (r.content ?? []).filter((c) => c.type === 'text').map((c) => c.text).join('\n');
const short = (s, n = 400) => {
  const one = String(s).replace(/\s*\n\s*/g, ' ⏎ ');
  return one.length > n ? `${one.slice(0, n)}…` : one;
};

async function call(name, args = {}, { timeout = 200_000 } = {}) {
  const started = Date.now();
  try {
    const r = await client.callTool({ name, arguments: args }, undefined, { timeout });
    return { ...r, text: textOf(r), ms: Date.now() - started };
  } catch (e) {
    return { thrown: e, isError: true, content: [], text: `THROWN: ${e.message}`, ms: Date.now() - started };
  }
}
function check(name, ok, detail = '') {
  results.push({ name, ok: !!ok, detail });
  console.log(`${elapsed()} ${ok ? 'PASS' : 'FAIL'} ${name}${detail !== '' ? ` — ${short(detail)}` : ''}`);
  return !!ok;
}
function note(name, detail) {
  results.push({ name, ok: true, note: true, detail });
  console.log(`${elapsed()} NOTE ${name} — ${short(detail, 900)}`);
}
function size(label, r) {
  sizes.push({ label, chars: r.text.length, ms: r.ms });
  console.log(`${elapsed()} SIZE ${label}: ${r.text.length} chars, ${r.ms} ms`);
}
async function section(name, fn, always = false) {
  if (only && !always && !only.has(name)) return;
  console.log(`${elapsed()} ===== ${name}`);
  try { await fn(); } catch (e) { check(`${name}: section crashed`, false, e.stack ?? String(e)); }
}

async function ping() {
  const r = await call('status');
  const m = /^Ping: (.*)$/m.exec(r.text);
  return m ? JSON.parse(m[1]) : undefined;
}
async function alive(label) {
  const before = await ping();
  await call('get_selection');
  const after = await ping();
  return check(`${label}: main thread still ticking (no modal)`, after && after.msSinceUpdate < 5000 && after.updates > before.updates,
    JSON.stringify({ before: before?.msSinceUpdate, after: after?.msSinceUpdate, q: after?.queue }));
}

const cs = (code, timeout) => call('run_csharp', timeout ? { code, timeoutMs: timeout } : { code }, timeout ? { timeout: timeout + 10_000 } : {});
const resultOf = (r) => /^Result: ([\s\S]*?)(?:\nLogs:|\nCompile:|$)/.exec(r.text)?.[1];
const jsonOf = (r) => { try { return JSON.parse(resultOf(r)); } catch { return undefined; } };
const idOf = (text) => Number(/#(-?\d+)/.exec(text)?.[1]);
const disk = (rel) => readFileSync(path.join(project, rel), 'utf8');
const err = (r) => r.isError === true;
const ok = (r) => !r.isError;

/** C# value of a field on the Everything component of the object with this instance id. */
async function field(id, expr) {
  const r = await cs(`var e = ((GameObject)EditorUtility.EntityIdToObject(${id})).GetComponent<KenseiM3b.Everything>(); return ${expr};`);
  const raw = resultOf(r);
  try { const v = JSON.parse(raw); return typeof v === 'boolean' ? (v ? 'True' : 'False') : String(v); } catch { return raw; }
}
async function undoRecords() {
  const r = await cs(`var undo = new System.Collections.Generic.List<string>(); var redo = new System.Collections.Generic.List<string>();
typeof(Undo).GetMethod("GetRecords", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static, null,
  new[] { typeof(System.Collections.Generic.List<string>), typeof(System.Collections.Generic.List<string>) }, null).Invoke(null, new object[] { undo, redo });
return new { undo = undo.Skip(System.Math.Max(0, undo.Count - 4)).ToArray(), redo = redo.Take(3).ToArray() };`);
  return jsonOf(r) ?? { raw: r.text };
}
const undo = () => cs('Undo.PerformUndo(); return "u";');
const redo = () => cs('Undo.PerformRedo(); return "r";');
async function sceneState() {
  return jsonOf(await cs(`var list = new System.Collections.Generic.List<object>();
for (var i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++) { var s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
  list.Add(new { s.name, s.path, s.isDirty, s.isLoaded, roots = s.isLoaded ? s.GetRootGameObjects().Select(g => g.name).ToArray() : null }); }
return list;`));
}

// ---------------------------------------------------------------- temp project content

const TYPES = `using System;
using System.Collections.Generic;
using UnityEngine;

namespace KenseiM3b
{
    public enum Kind { Slow, Fast, Ludicrous }
    public enum Gapped { A = 1, B = 5, C = 10 }
    [Flags] public enum Abilities { None = 0, Jump = 1, Dash = 2, Fly = 4 }

    [Serializable] public class Inner { public string label = "x"; public Color tint = Color.white; }
    [Serializable] public class Stats { public int hp = 10; public float armor; public Vector3 spawn; public Inner inner = new Inner(); public List<Inner> list = new List<Inner>(); }

    public interface IBehavior { }
    [Serializable] public class Patrol : IBehavior { public float speed = 2; }
    [Serializable] public class Guard : IBehavior { public int radius = 3; }
}
`;
const EVERYTHING = `using System.Collections.Generic;
using UnityEngine;

namespace KenseiM3b
{
    public class Everything : MonoBehaviour
    {
        [SerializeField] int secret = 7;
        public long big; public uint unsignedVal; public byte smallByte; public short shortVal; public ulong huge;
        public float f; public double d; public bool flag; public string text = ""; public char letter = 'a';
        public Kind kind; public Gapped gapped = Gapped.A; public Abilities abilities;
        public Vector2 v2; public Vector3 v3; public Vector4 v4; public Vector2Int v2i; public Vector3Int v3i;
        public Color color = Color.white; public Rect rect; public RectInt rectInt; public Bounds bounds; public BoundsInt boundsInt;
        public Quaternion rot = Quaternion.identity;
        public AnimationCurve curve = AnimationCurve.Linear(0, 0, 1, 1);
        public Gradient gradient = new Gradient();
        public LayerMask mask; public Hash128 hash;
        public Material mat; public GameObject go; public Transform tr; public Rigidbody body; public Everything peer;
        public Sprite sprite; public ScriptableObject so; public Texture2D tex;
        public int[] ints = new int[0]; public List<string> names = new List<string>();
        public Stats stats = new Stats(); public Stats[] statsArr = new Stats[0];
        [SerializeReference] public IBehavior behavior = new Patrol();
        [SerializeReference] public IBehavior nothing;
        public int[] bigArray = new int[500];
        public string longText = "";
        public int Secret => secret;
    }
}
`;
const NEEDS = `using UnityEngine;
namespace KenseiM3b { [RequireComponent(typeof(Rigidbody))] public class NeedsBody : MonoBehaviour { } }
`;
const SINGLE = `using UnityEngine;
namespace KenseiM3b { [DisallowMultipleComponent] public class OnlyOne : MonoBehaviour { public int n; } }
`;
const CONFIG = `using System.Collections.Generic;
using UnityEngine;
namespace KenseiM3b
{
    public class Config : ScriptableObject
    {
        public float speed = 1; public string title = ""; public Material mat; public GameObject sceneRef;
        public List<int> levels = new List<int>(); public Kind kind;
    }
}
`;

const S = { scene0: null, ids: {}, hadSTS: existsSync(path.join(project, 'ProjectSettings', 'SceneTemplateSettings.json')) };

// ---------------------------------------------------------------- setup

async function sectionSetup() {
  S.scene0 = await sceneState();
  note('initial scenes', JSON.stringify(S.scene0));
  if (existsSync(tmpDir)) {
    note('setup', 'leftover temp folder: deleting');
    await cs(`AssetDatabase.DeleteAsset("${T}"); return 1;`);
    rmSync(tmpDir, { recursive: true, force: true });
    rmSync(`${tmpDir}.meta`, { force: true });
  }
  let r = await cs(`AssetDatabase.CreateFolder("Assets", "KenseiM3bTmp");
System.IO.File.WriteAllText("${T}/M3bTypes.cs", ${JSON.stringify(TYPES)});
System.IO.File.WriteAllText("${T}/Everything.cs", ${JSON.stringify(EVERYTHING)});
System.IO.File.WriteAllText("${T}/NeedsBody.cs", ${JSON.stringify(NEEDS)});
System.IO.File.WriteAllText("${T}/OnlyOne.cs", ${JSON.stringify(SINGLE)});
System.IO.File.WriteAllText("${T}/Config.cs", ${JSON.stringify(CONFIG)});
return "ok";`);
  check('setup: scripts written', resultOf(r) === 'ok', r.text);
  r = await call('recompile', {});
  check('setup: recompile', ok(r) && /^OK/.test(r.text), r.text.split('\n').slice(0, 3).join(' '));
  await call('wait_ready', { timeoutMs: 120_000 });

  r = await cs(`var red = new Material(Shader.Find("Standard")) { color = Color.red }; AssetDatabase.CreateAsset(red, "${T}/Red.mat");
var blue = new Material(Shader.Find("Standard")) { color = Color.blue }; AssetDatabase.CreateAsset(blue, "${T}/Blue.mat");
var cfg = ScriptableObject.CreateInstance<KenseiM3b.Config>(); AssetDatabase.CreateAsset(cfg, "${T}/Config.asset");
var tex = new Texture2D(4, 4); System.IO.File.WriteAllBytes("${T}/Icon.png", tex.EncodeToPNG()); Object.DestroyImmediate(tex);
AssetDatabase.ImportAsset("${T}/Icon.png");
var imp = (TextureImporter)AssetImporter.GetAtPath("${T}/Icon.png"); imp.textureType = TextureImporterType.Sprite; imp.spriteImportMode = SpriteImportMode.Single; imp.SaveAndReimport();
var root = new GameObject("Crate"); root.AddComponent<BoxCollider>();
new GameObject("Lid").transform.SetParent(root.transform, false);
var hinge = new GameObject("Hinge"); hinge.transform.SetParent(root.transform, false); hinge.SetActive(false);
var crate = PrefabUtility.SaveAsPrefabAsset(root, "${T}/Crate.prefab"); Object.DestroyImmediate(root);
var inst = (GameObject)PrefabUtility.InstantiatePrefab(crate, UnityEngine.SceneManagement.SceneManager.GetActiveScene());
PrefabUtility.SaveAsPrefabAsset(inst, "${T}/CrateVariant.prefab"); Object.DestroyImmediate(inst);
AssetDatabase.SaveAssets();
return PrefabUtility.GetPrefabAssetType(AssetDatabase.LoadAssetAtPath<GameObject>("${T}/CrateVariant.prefab")).ToString();`);
  check('setup: assets (materials, config, sprite, prefab + variant)', resultOf(r) === 'Variant', r.text);
  const st = await sceneState();
  check('setup: the open scene is untouched (clean)', st && st.length === 1 && !st[0].isDirty, JSON.stringify(st));
  await alive('setup');
}

// ---------------------------------------------------------------- tool schemas / descriptions

async function sectionSchemas() {
  const { tools } = await client.listTools();
  const m3 = ['get_hierarchy', 'find_objects', 'get_object', 'modify_object', 'create_object', 'instantiate_prefab', 'destroy_object',
    'set_parent', 'add_component', 'remove_component', 'open_scene', 'save_scene', 'open_prefab', 'close_prefab', 'save_prefab',
    'save_assets', 'find_assets', 'get_selection', 'set_selection'];
  let total = 0;
  for (const name of m3) {
    const t = tools.find((x) => x.name === name);
    if (!check(`schema: ${name} listed`, !!t)) continue;
    total += JSON.stringify(t).length;
  }
  note('schema: total JSON size of the 18 M3 tool definitions (chars)', String(total));
  const sel = tools.find((x) => x.name === 'set_selection');
  note('schema: set_selection.targets', JSON.stringify(sel?.inputSchema?.properties?.targets));
  const sp = tools.find((x) => x.name === 'set_parent');
  note('schema: set_parent required/parent', JSON.stringify({ req: sp?.inputSchema?.required, parent: sp?.inputSchema?.properties?.parent }));
  const co = tools.find((x) => x.name === 'create_object');
  note('schema: create_object.primitive', JSON.stringify(co?.inputSchema?.properties?.primitive));
  const os = tools.find((x) => x.name === 'open_scene');
  note('schema: open_scene.mode', JSON.stringify(os?.inputSchema?.properties?.mode));
  const mo = tools.find((x) => x.name === 'modify_object');
  note('schema: modify_object.changes', JSON.stringify(mo?.inputSchema?.properties?.changes));
}

// ---------------------------------------------------------------- untitled scene: refusals without dialogs

async function sectionUntitled() {
  let r = await call('create_object', { name: 'TempX' });
  check('untitled: create_object in the Untitled scene', ok(r) && /^Created TempX #-?\d+/.test(r.text), r.text);
  const st = await sceneState();
  check('untitled: scene is dirty after create', st?.[0]?.isDirty === true, JSON.stringify(st));

  r = await call('open_scene', { path: `${T}/Nope.unity` });
  check('untitled: open_scene nonexistent → error', err(r) && /No scene asset/.test(r.text), r.text);
  r = await call('open_scene', { path: 'Assets/KenseiM3bTmp/Crate.prefab' });
  check('untitled: open_scene on a prefab path → clear error', err(r), r.text);

  r = await call('save_scene', {});
  check('untitled: save_scene on dirty Untitled → error asking for saveAs', err(r) && /saveAs/.test(r.text), r.text);
  r = await call('open_scene', { path: `${T}/Main.unity`, saveDirty: true, discard: true });
  check('untitled: open_scene saveDirty+discard → invalid params', err(r) && /mutually exclusive/.test(r.text), r.text);
  await alive('untitled save_scene');
  r = await call('save_scene', { saveAs: 'Assets/NoSuchFolder/X.unity' });
  check('untitled: saveAs into missing folder → error', err(r) && /does not exist/.test(r.text), r.text);
  r = await call('save_scene', { saveAs: '../outside.unity' });
  check('untitled: saveAs outside Assets → error', err(r), r.text);

  r = await undo();
  const st2 = await sceneState();
  check('untitled: Undo of create → scene clean again, TempX gone', st2?.[0]?.isDirty === false && !st2[0].roots.includes('TempX'), JSON.stringify(st2));

  r = await call('save_scene', {});
  check('untitled: save_scene with nothing modified → "Nothing to save"', ok(r) && /Nothing to save/.test(r.text), r.text);

  // Make it dirty again for open_scene refusals: we need some saved scene first, so save the Untitled scene as Main.
  r = await call('create_object', { name: 'Ground', primitive: 'Plane' });
  check('untitled: create primitive Plane', ok(r) && /MeshCollider/.test(r.text), r.text);
  r = await call('save_scene', { saveAs: `${T}/Main` });
  check('untitled: saveAs (no .unity extension) → Main.unity', ok(r) && existsSync(path.join(tmpDir, 'Main.unity')), r.text);
  check('untitled: saved file has Ground', existsSync(path.join(tmpDir, 'Main.unity')) && /m_Name: Ground/.test(disk(`${T}/Main.unity`)));
  const st3 = await sceneState();
  check('untitled: scene is now Main, clean', st3?.[0]?.name === 'Main' && st3[0].isDirty === false, JSON.stringify(st3));
}

// ---------------------------------------------------------------- multiple scenes

async function sectionScenes() {
  // A second scene, created additively next to Main (allowed now that Main has a path).
  let r = await cs(`var s = UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene, UnityEditor.SceneManagement.NewSceneMode.Additive);
UnityEditor.SceneManagement.EditorSceneManager.SaveScene(s, "${T}/Second.unity");
UnityEngine.SceneManagement.SceneManager.SetActiveScene(UnityEngine.SceneManagement.SceneManager.GetSceneByName("Main")); return s.path;`);
  check('scenes: Second.unity created additively', resultOf(r) === `${T}/Second.unity`, r.text);

  r = await call('create_object', { name: 'Shared' });
  S.ids.sharedMain = idOf(r.text);
  r = await call('create_object', { name: 'Child', parent: S.ids.sharedMain });
  check('scenes: create with parent id', ok(r) && /Main:Shared\/Child/.test(r.text), r.text);
  r = await call('create_object', { name: 'Shared', scene: 'Second' });
  check('scenes: create in scene "Second"', ok(r) && /Second:Shared/.test(r.text), r.text);
  S.ids.sharedSecond = idOf(r.text);
  r = await call('create_object', { name: 'Child', parent: 'Second:Shared' });
  check('scenes: create with parent "Second:Shared"', ok(r) && /Second:Shared\/Child/.test(r.text), r.text);
  r = await call('create_object', { name: 'Enemy', scene: `${T}/Second.unity`, position: { x: 1, y: 2, z: 3 } });
  check('scenes: create in scene by path with position', ok(r), r.text);
  S.ids.enemy = idOf(r.text);
  r = await call('create_object', { name: 'X', parent: 'Shared', scene: 'Second' });
  check('scenes: parent+scene together → invalid params', err(r), r.text);

  r = await call('get_object', { target: 'Shared/Child' });
  check('scenes: ambiguous path → error listing both with scene prefixes and ids',
    err(r) && /Main:Shared\/Child #-?\d+/.test(r.text) && /Second:Shared\/Child #-?\d+/.test(r.text), r.text);
  r = await call('get_object', { target: 'Second:Shared/Child', components: ['GameObject'] });
  check('scenes: "Second:Shared/Child" resolves', ok(r) && /path: Second:Shared\/Child/.test(r.text), r.text);
  r = await call('get_object', { target: 'Nope:Shared/Child' });
  check('scenes: unknown scene prefix → hint lists loaded scenes', err(r) && /Main/.test(r.text) && /Second/.test(r.text), r.text);
  r = await call('find_objects', { name: 'Child' });
  check('scenes: find_objects lists both, prefixed', ok(r) && /2 found/.test(r.text) && /Main:Shared\/Child/.test(r.text) && /Second:Shared\/Child/.test(r.text), r.text);

  // references between scenes are refused (Unity would drop them on save)
  r = await call('create_object', { name: 'JointHost', components: ['FixedJoint'] });
  const jointHost = idOf(r.text);
  r = await call('create_object', { name: 'Body', scene: 'Second', components: ['Rigidbody'] });
  const body = idOf(r.text);
  r = await call('modify_object', { target: jointHost, changes: [{ component: 'FixedJoint', property: 'm_ConnectedBody', value: body }] });
  check('scenes: reference to an object in another scene → refused', err(r) && /does not save references between scenes/.test(r.text), r.text);
  r = await call('create_object', { name: 'Body2', scene: 'Main', components: ['Rigidbody'] });
  const body2 = idOf(r.text);
  r = await call('modify_object', { target: jointHost, changes: [{ component: 'FixedJoint', property: 'm_ConnectedBody', value: 'Main:Body2' }] });
  check('scenes: reference within the same scene → ok', ok(r) && /m_ConnectedBody: \{"ref"/.test(r.text), r.text);
  await call('destroy_object', { target: jointHost });
  await call('destroy_object', { target: body2 });
  await call('destroy_object', { target: body });
  r = await call('get_hierarchy', {});
  check('scenes: get_hierarchy has both scene headers with modified flag',
    ok(r) && /Scene Main \(Assets\/KenseiM3bTmp\/Main\.unity, modified, active\)/.test(r.text) && /Scene Second \(.*modified/.test(r.text), r.text);
  size('get_hierarchy two small scenes', r);

  r = await call('set_parent', { target: S.ids.enemy, parent: 'Main:Shared' });
  check('scenes: set_parent across scenes', ok(r) && /Main:Shared\/Enemy/.test(r.text), r.text);
  r = await cs(`var e = (GameObject)EditorUtility.EntityIdToObject(${S.ids.enemy}); return e.transform.position.ToString() + " " + e.scene.name;`);
  check('scenes: world position kept (1,2,3) and moved to Main', /\(1\.00, 2\.00, 3\.00\) Main/.test(resultOf(r) ?? ''), r.text);
  await undo();
  r = await cs(`var e = (GameObject)EditorUtility.EntityIdToObject(${S.ids.enemy}); return (e.transform.parent == null) + " " + e.scene.name;`);
  check('scenes: Undo of cross-scene set_parent → back at Second root', resultOf(r) === 'True Second', r.text);
  r = await call('set_parent', { target: S.ids.enemy, parent: null });
  check('scenes: set_parent null when already at root → "already has that parent"', ok(r) && /already/.test(r.text), r.text);
  r = await call('set_parent', { target: 'Main:Shared', parent: 'Main:Shared/Child' });
  check('scenes: set_parent into own child → cycle error', err(r) && /cycle/.test(r.text), r.text);

  r = await call('save_scene', {});
  check('scenes: save_scene saves both modified scenes', ok(r) && /Main\.unity/.test(r.text) && /Second\.unity/.test(r.text), r.text);
  check('scenes: Second.unity on disk has Enemy', /m_Name: Enemy/.test(disk(`${T}/Second.unity`)));

  r = await call('open_scene', { path: `${T}/Second.unity`, mode: 'additive' });
  check('scenes: additive open of an already open scene → message, no error', ok(r) && /already open/.test(r.text), r.text);

  r = await call('modify_object', { target: S.ids.enemy, changes: [{ component: 'GameObject', property: 'm_Name', value: 'Boss' }] });
  check('scenes: rename via m_Name', ok(r) && /Boss/.test(r.text), r.text);
  r = await call('open_scene', { path: `${T}/Main.unity` });
  check('scenes: open_scene single with dirty Second → refused, lists it', err(r) && /Second\.unity/.test(r.text), r.text);
  await alive('open_scene refused');
  r = await call('open_scene', { path: `${T}/Second`, saveDirty: true });
  check('scenes: open Second single with saveDirty → saved + opened', ok(r) && /saved first/.test(r.text), r.text);
  check('scenes: Second.unity on disk has Boss', /m_Name: Boss/.test(disk(`${T}/Second.unity`)));
  let st = await sceneState();
  check('scenes: only Second is loaded, clean', st?.length === 1 && st[0].name === 'Second' && !st[0].isDirty, JSON.stringify(st));
  await alive('open_scene saveDirty');

  r = await call('open_scene', { path: `${T}/Main.unity`, mode: 'additive' });
  check('scenes: open Main additive', ok(r) && /additively/.test(r.text), r.text);
  r = await call('save_scene', { scene: 'Second', saveAs: `${T}/Main.unity` });
  check('scenes: saveAs onto another open scene → refused', err(r) && /another open scene/.test(r.text), r.text);
  r = await call('save_scene', { saveAs: `${T}/Third.unity` });
  check('scenes: saveAs with 2 loaded and no scene → error', err(r) && /several scenes/.test(r.text), r.text);

  // An LLM overwriting an existing, closed scene file: refused unless overwrite=true.
  r = await cs(`System.IO.File.Copy("${T}/Main.unity", "${T}/Keep.unity"); AssetDatabase.ImportAsset("${T}/Keep.unity"); return 1;`);
  const keepBefore = disk(`${T}/Keep.unity`);
  r = await call('save_scene', { scene: 'Second', saveAs: `${T}/Keep.unity` });
  check('scenes: saveAs onto an existing closed scene file → refused, file untouched',
    err(r) && /already exists; pass overwrite=true/.test(r.text) && disk(`${T}/Keep.unity`) === keepBefore, r.text);
  r = await call('save_scene', { scene: 'Second', saveAs: `${T}/Keep.unity`, overwrite: true });
  check('scenes: saveAs overwrite=true replaces it and says the scene was renamed',
    ok(r) && /replaced the existing file/.test(r.text) && /scene 'Second' is now 'Keep'/.test(r.text) && /m_Name: Boss/.test(disk(`${T}/Keep.unity`)), r.text);
  st = await sceneState();
  check('scenes: after saveAs, the loaded scene is Keep', st?.some((x) => x.name === 'Keep') && !st.some((x) => x.name === 'Second'), JSON.stringify(st));

  r = await call('open_scene', { path: `${T}/Main.unity` });
  check('scenes: open Main single (clean) → ok', ok(r), r.text);
  st = await sceneState();
  check('scenes: only Main loaded', st?.length === 1 && st[0].name === 'Main', JSON.stringify(st));

  // discard: drop unsaved changes of a saved scene without any dialog
  r = await call('create_object', { name: 'Throwaway' });
  r = await call('open_scene', { path: `${T}/Main.unity` });
  check('scenes: open_scene with a dirty saved scene → refusal offers saveDirty and discard', err(r) && /saveDirty=true/.test(r.text) && /discard=true/.test(r.text), r.text);
  r = await call('open_scene', { path: `${T}/Main.unity`, discard: true });
  check('scenes: open_scene discard=true → reopened, changes dropped', ok(r) && /unsaved changes dropped: 1/.test(r.text), r.text);
  await alive('open_scene discard');
  st = await sceneState();
  check('scenes: … Main clean, Throwaway gone', st?.length === 1 && st[0].name === 'Main' && !st[0].isDirty && !st[0].roots.includes('Throwaway'), JSON.stringify(st));
  check('scenes: … file on disk never had Throwaway', !/m_Name: Throwaway/.test(disk(`${T}/Main.unity`)));
}

// ---------------------------------------------------------------- build a little game scene

async function sectionBuild() {
  let r = await call('create_object', { name: 'Player', primitive: 'Capsule', components: ['Rigidbody', 'KenseiM3b.Everything'], position: { x: 0, y: 1, z: 0 } });
  check('build: Player capsule with Rigidbody + Everything', ok(r) && /Rigidbody/.test(r.text) && /Everything/.test(r.text), r.text);
  S.ids.player = idOf(r.text);
  const recs = await undoRecords();
  check('build: undo record named "MCP: create_object"', recs.undo?.includes('MCP: create_object'), JSON.stringify(recs));

  r = await call('create_object', { name: 'Bad', components: ['Rigidbody', 'Rigidbody2D'] });
  check('build: create with conflicting components → error, nothing created', err(r), r.text);
  r = await cs('return GameObject.Find("Bad") == null;');
  check('build: … no "Bad" object left behind', resultOf(r) === 'true', r.text);
  await alive('conflicting components');
  r = await call('create_object', { name: 'Bad2', components: ['NoSuchComp'] });
  check('build: unknown component → error with suggestions?', err(r), r.text);
  r = await call('create_object', { name: 'Bad3', components: ['Collider'] });
  check('build: abstract component → error', err(r) && /abstract/.test(r.text), r.text);
  r = await call('create_object', { name: 'Cube1', primitive: 'cube' });
  note('build: primitive lowercase "cube"', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  if (ok(r)) await call('destroy_object', { target: idOf(r.text) });
  r = await call('create_object', { name: 'Cube1', primitive: 'Pyramid' });
  check('build: unknown primitive → error naming options', err(r) && /cube/i.test(r.text), r.text);

  r = await call('add_component', { target: 'Player', component: 'KenseiM3b.NeedsBody' });
  check('build: add_component NeedsBody (Rigidbody present)', ok(r), r.text);
  r = await call('remove_component', { target: 'Player', component: 'Rigidbody' });
  check('build: remove Rigidbody required by NeedsBody → refused', err(r) && /NeedsBody/.test(r.text), r.text);
  r = await call('add_component', { target: 'Player', component: 'OnlyOne' });
  check('build: add OnlyOne', ok(r), r.text);
  r = await call('add_component', { target: 'Player', component: 'OnlyOne' });
  check('build: second OnlyOne → [DisallowMultipleComponent] error', err(r) && /DisallowMultiple/.test(r.text), r.text);
  r = await call('add_component', { target: 'Player', component: 'Rigidbody2D' });
  check('build: Rigidbody2D next to Rigidbody → error with Unity reason', err(r), r.text);
  await alive('add conflicting component');
  r = await call('add_component', { target: 'Player', component: 'BoxCollider' });
  check('build: add second collider (BoxCollider next to CapsuleCollider)', ok(r) && /BoxCollider/.test(r.text), r.text);
  r = await call('add_component', { target: 'Player', component: 'AudioSource' });
  r = await call('add_component', { target: 'Player', component: 'AudioSource' });
  check('build: second AudioSource → labelled AudioSource#1', ok(r) && /Added AudioSource#1/.test(r.text), r.text);
  r = await call('add_component', { target: 'Player', component: 'Transform' });
  check('build: add Transform → error', err(r), r.text);
  r = await call('add_component', { target: `${T}/Crate.prefab`, component: 'Rigidbody' });
  check('build: add_component to a prefab asset → refused (use open_prefab)', err(r) && /open_prefab/.test(r.text), r.text);
  r = await call('add_component', { target: 'Player', component: 'button' });
  note('build: add_component "button" (ambiguous-ish short name)', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);

  r = await call('instantiate_prefab', { asset: `${T}/Crate.prefab`, position: { x: 5, y: 0, z: 0 } });
  check('build: instantiate Crate', ok(r) && /\(prefab: Assets\/KenseiM3bTmp\/Crate\.prefab\)/.test(r.text), r.text);
  S.ids.crate = idOf(r.text);
  r = await call('instantiate_prefab', { asset: `${T}/CrateVariant.prefab`, parent: 'Shared' });
  check('build: instantiate variant under Shared', ok(r) && /Shared\/Crate/.test(r.text), r.text);
  S.ids.variant = idOf(r.text);
  r = await call('instantiate_prefab', { asset: `${T}/Red.mat` });
  check('build: instantiate a material → error', err(r), r.text);
  r = await call('instantiate_prefab', { asset: 'Crate.prefab' });
  check('build: instantiate without Assets/ → invalid', err(r), r.text);

  r = await call('destroy_object', { target: 'Crate/Lid' });
  check('build: destroy a child of a prefab instance → refused with open_prefab hint', err(r) && /open_prefab/.test(r.text), r.text);
  r = await call('remove_component', { target: S.ids.crate, component: 'BoxCollider' });
  note('build: remove a component that belongs to a prefab instance', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  if (ok(r)) await undo();

  // Hierarchy edge cases
  await call('create_object', { name: 'Dup' });
  await call('create_object', { name: 'Dup' });
  await call('create_object', { name: 'A/B' });
  await call('create_object', { name: 'A' });
  await call('create_object', { name: 'B', parent: 'A' });
  await call('create_object', { name: '123' });
  await call('create_object', { name: 'Assets' });
  await call('create_object', { name: ' Padded ' });
  await call('create_object', { name: 'Main:Fake' });
  r = await call('create_object', { name: 'Sleeper' });
  S.ids.sleeper = idOf(r.text);
  await call('create_object', { name: 'Kid', parent: 'Sleeper' });
  r = await call('modify_object', { target: 'Sleeper', changes: [{ component: 'GameObject', property: 'm_IsActive', value: false }] });
  check('build: deactivate via m_IsActive', ok(r) && /m_IsActive: false/.test(r.text), r.text);
  r = await cs(`var g = (GameObject)EditorUtility.EntityIdToObject(${S.ids.sleeper}); return g.activeSelf + " " + g.transform.GetChild(0).gameObject.activeInHierarchy;`);
  check('build: … really inactive (activeSelf false, child inactive in hierarchy)', resultOf(r) === 'False False', r.text);
}

// ---------------------------------------------------------------- target resolution

async function sectionTargets() {
  let r = await call('get_object', { target: 'Dup' });
  check('targets: duplicate names → ambiguous with ids', err(r) && /matches 2 objects/.test(r.text) && (r.text.match(/#-?\d+/g) ?? []).length >= 2, r.text);
  r = await call('get_object', { target: 'A/B', components: ['GameObject'] });
  note('targets: "A/B" (object literally named A/B and A→B both exist)', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  r = await call('find_objects', { name: 'A/B' });
  note('targets: find_objects "A/B"', short(r.text));
  r = await call('get_hierarchy', { depth: 1, showComponents: false });
  note('targets: get_hierarchy depth 1 (names with / and duplicates)', r.text);
  r = await call('get_object', { target: '123', components: ['GameObject'] });
  note('targets: object named "123" via "123"', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  r = await call('get_object', { target: 'Assets', components: ['GameObject'] });
  note('targets: object named "Assets" via "Assets"', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  r = await call('get_object', { target: ' Padded ', components: ['GameObject'] });
  note('targets: object " Padded " (spaces)', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  r = await call('get_object', { target: 'Main:Fake', components: ['GameObject'] });
  note('targets: object named "Main:Fake" while scene Main loaded', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  r = await call('get_object', { target: 'Main:Main:Fake', components: ['GameObject'] });
  note('targets: "Main:Main:Fake"', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);

  r = await call('get_object', { target: 'Sleeper/Kid', components: ['GameObject'] });
  check('targets: inactive branch resolves by path', ok(r) && /inactive in hierarchy/.test(r.text), r.text);
  r = await call('find_objects', { name: 'Kid', includeInactive: false });
  check('targets: find_objects includeInactive=false skips inactive subtree', ok(r) && /No matching/.test(r.text), r.text);
  r = await call('find_objects', { name: 'kid' });
  check('targets: find_objects case-insensitive, inactive included by default', ok(r) && /Sleeper\/Kid/.test(r.text), r.text);

  r = await call('get_object', { target: 'Player/Nope' });
  check('targets: missing child → lists Player\'s children / no children', err(r) && /Player/.test(r.text), r.text);
  r = await call('get_object', { target: 'Plyer' });
  check('targets: typo "Plyer" → suggests Player #id', err(r) && /Player #-?\d+/.test(r.text), r.text);
  r = await call('get_object', { target: 'Shared/Chlid' });
  check('targets: typo in leaf → children of Shared listed', err(r) && /Child/.test(r.text), r.text);
  r = await call('get_object', { target: 0 });
  check('targets: id 0 → not found', err(r), r.text);
  r = await call('get_object', { target: 99999999999 });
  check('targets: id out of int range → error', err(r), r.text);
  r = await call('get_object', { target: 1.5 });
  check('targets: float target → invalid params', err(r), r.text);
  r = await call('get_object', { target: '' });
  check('targets: empty → error', err(r), r.text);
  r = await call('get_object', { target: 'Player//Child' });
  check('targets: empty segment → error', err(r), r.text);
  r = await call('get_object', { target: `${String(S.ids.player)}` , components: ['GameObject'] });
  check('targets: id as digit string', ok(r) && /GameObject "Player"/.test(r.text), r.text);

  // component instance id
  r = await cs(`return ((GameObject)EditorUtility.EntityIdToObject(${S.ids.player})).GetComponent<Rigidbody>().GetInstanceID();`);
  S.ids.playerBody = Number(resultOf(r));
  r = await call('get_object', { target: S.ids.playerBody });
  check('targets: component id → header + only that component', ok(r) && /\[Rigidbody\]/.test(r.text) && !/\[Transform\]/.test(r.text), short(r.text, 600));
  r = await call('modify_object', { target: S.ids.playerBody, changes: [{ property: 'm_Mass', value: 3 }] });
  check('targets: modify by component id without component', ok(r) && /m_Mass: 3/.test(r.text), r.text);
  r = await call('modify_object', { target: S.ids.playerBody, changes: [{ property: 'mass', value: 4 }] });
  check('targets: friendly "mass" → m_Mass', ok(r) && /m_Mass: 4/.test(r.text), r.text);

  // asset paths
  r = await call('get_object', { target: `${T}/Red.mat` });
  check('targets: material asset', ok(r) && /^Material "Red"/.test(r.text), short(r.text, 300));
  size('get_object material', r);
  r = await call('get_object', { target: `${T}/Crate.prefab` });
  check('targets: prefab path → root with prefab header', ok(r) && /asset root/.test(r.text), short(r.text, 500));
  r = await call('get_object', { target: `${T}/Crate.prefab/Lid` });
  note('targets: "Assets/…/Crate.prefab/Lid" (child inside prefab asset)', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  r = await call('get_object', { target: `${T}/Icon.png` });
  check('targets: texture asset', ok(r) && /Texture2D/.test(r.text), short(r.text, 300));
  r = await call('get_object', { target: 'Packages/com.kensei.unitymcp/package.json' });
  check('targets: Packages/ path', ok(r), short(r.text, 300));
  r = await call('get_object', { target: `${T}/Rd.mat` });
  check('targets: missing asset → similar suggestion', err(r) && /No asset/.test(r.text), r.text);
  r = await call('get_object', { target: `${T}` });
  note('targets: folder path', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);

  // component specs
  r = await call('get_object', { target: 'Player', components: ['Collider'] });
  check('targets: get_object base type "Collider" → every collider', ok(r) && /\[CapsuleCollider\]/.test(r.text) && /\[BoxCollider\]/.test(r.text), short(r.text, 300));
  r = await call('modify_object', { target: 'Player', changes: [{ component: 'Collider', property: 'm_IsTrigger', value: true }] });
  check('targets: modify_object with an ambiguous base type → error listing the matches', err(r) && /'Collider' matches 2 components/.test(r.text) && /CapsuleCollider, BoxCollider/.test(r.text), r.text);
  r = await call('remove_component', { target: 'Player', component: 'Collider' });
  check('targets: remove_component with an ambiguous base type → refused', err(r) && /matches 2 components/.test(r.text), r.text);
  r = await call('get_object', { target: 'Player', components: ['Collider#1'] });
  check('targets: "Collider#1" → the second collider (BoxCollider)', ok(r) && /\[BoxCollider\]/.test(r.text), short(r.text, 300));
  r = await call('get_object', { target: 'Player', components: ['AudioSource#1'] });
  check('targets: AudioSource#1', ok(r) && /\[AudioSource#1\]/.test(r.text), short(r.text, 200));
  r = await call('get_object', { target: 'Player', components: ['AudioSource#2'] });
  check('targets: AudioSource#2 out of range → error listing components', err(r) && /out of range/.test(r.text), r.text);
  r = await call('get_object', { target: 'Player', components: ['rigidbody'] });
  check('targets: case-insensitive component', ok(r) && /\[Rigidbody\]/.test(r.text), short(r.text, 200));
  r = await call('get_object', { target: 'Player', components: ['Light'] });
  check('targets: missing component → error listing components', err(r) && /Components:/.test(r.text), r.text);
}

// ---------------------------------------------------------------- values of every type

async function sectionValues() {
  const P = S.ids.player;
  const mod = (changes) => call('modify_object', { target: P, changes: changes.map((c) => ({ component: 'Everything', ...c })) });
  let r = await call('get_object', { target: P, components: ['Everything'] });
  check('values: get_object Everything', ok(r) && /^secret: 7$/m.test(r.text), short(r.text, 300));
  size('get_object Everything (all types, default)', r);
  note('values: get_object Everything output', r.text);
  check('values: bigArray truncated with marker', /bigArray: \[0,0,.*"… 480 more"\]/.test(r.text), (/bigArray.*/.exec(r.text) ?? [''])[0]);

  const cases = [
    ['secret (private)', [{ property: 'secret', value: 42 }], 'e.Secret', '42'],
    ['long', [{ property: 'big', value: -5000000000 }], 'e.big', '-5000000000'],
    ['ulong as string', [{ property: 'huge', value: '18446744073709551615' }], 'e.huge.ToString() + "u"', '18446744073709551615u'],
    ['uint', [{ property: 'unsignedVal', value: 4000000000 }], 'e.unsignedVal', '4000000000'],
    ['short', [{ property: 'shortVal', value: -300 }], 'e.shortVal', '-300'],
    ['float', [{ property: 'f', value: 0.1 }], 'e.f.ToString("R")', '0.1'],
    ['double', [{ property: 'd', value: 1e-300 }], 'e.d.ToString("R") + "d"', '1E-300d'],
    ['bool', [{ property: 'flag', value: true }], 'e.flag', 'True'],
    ['string with unicode/newline', [{ property: 'text', value: 'héllo\n"world"' }], 'e.text', 'héllo\n"world"'],
    ['char', [{ property: 'letter', value: 'Z' }], 'e.letter', 'Z'],
    ['enum by name', [{ property: 'kind', value: 'Ludicrous' }], 'e.kind', 'Ludicrous'],
    ['enum case-insensitive', [{ property: 'kind', value: 'fast' }], 'e.kind', 'Fast'],
    ['gapped enum by name C (=10)', [{ property: 'gapped', value: 'C' }], '(int)e.gapped', '10'],
    ['gapped enum by number 5 (=B)', [{ property: 'gapped', value: 5 }], 'e.gapped', 'B'],
    ['flags enum by number 3', [{ property: 'abilities', value: 3 }], '(int)e.abilities', '3'],
    ['flags enum by names', [{ property: 'abilities', value: 'Jump|Fly' }], '(int)e.abilities', '5'],
    ['flags enum as array', [{ property: 'abilities', value: ['dash'] }], '(int)e.abilities', '2'],
    ['flags enum back to Jump|Dash', [{ property: 'abilities', value: 'Jump, Dash' }], '(int)e.abilities', '3'],
    ['Color by name', [{ property: 'color', value: 'red' }], 'e.color.ToString()', 'RGBA(1.000, 0.000, 0.000, 1.000)'],
    ['Color hex without #', [{ property: 'color', value: 'FF000080' }], 'e.color.ToString()', 'RGBA(1.000, 0.000, 0.000, 0.502)'],
    ['Vector2 partial {y}', [{ property: 'v2', value: { y: 2 } }], 'e.v2.ToString()', '(0.00, 2.00)'],
    ['Vector3 array form', [{ property: 'v3', value: [1, 2, 3] }], 'e.v3.ToString()', '(1.00, 2.00, 3.00)'],
    ['Vector4', [{ property: 'v4', value: { x: 1, y: 2, z: 3, w: 4 } }], 'e.v4.ToString()', '(1.00, 2.00, 3.00, 4.00)'],
    ['Vector2Int', [{ property: 'v2i', value: { x: 7, y: -7 } }], 'e.v2i.ToString()', '(7, -7)'],
    ['Vector3Int', [{ property: 'v3i', value: { x: 1, y: 2, z: 3 } }], 'e.v3i.ToString()', '(1, 2, 3)'],
    ['Color hex', [{ property: 'color', value: '#FF000080' }], 'e.color.ToString()', 'RGBA(1.000, 0.000, 0.000, 0.502)'],
    ['Color object partial', [{ property: 'color', value: { g: 1 } }], 'e.color.ToString()', 'RGBA(1.000, 1.000, 0.000, 0.502)'],
    ['Rect', [{ property: 'rect', value: { x: 1, y: 2, width: 3, height: 4 } }], 'e.rect.ToString()', '(x:1.00, y:2.00, width:3.00, height:4.00)'],
    ['RectInt', [{ property: 'rectInt', value: { x: 1, y: 2, width: 3, height: 4 } }], 'e.rectInt.ToString()', '(x:1, y:2, width:3, height:4)'],
    ['Bounds center+extents', [{ property: 'bounds', value: { center: { x: 1 }, extents: { x: 2, y: 2, z: 2 } } }], 'e.bounds.ToString()', 'Center: (1.00, 0.00, 0.00), Extents: (2.00, 2.00, 2.00)'],
    ['BoundsInt', [{ property: 'boundsInt', value: { position: { x: 1, y: 1, z: 1 }, size: { x: 2, y: 2, z: 2 } } }], 'e.boundsInt.ToString()', 'Position: (1, 1, 1), Size: (2, 2, 2)'],
    ['Quaternion euler', [{ property: 'rot', value: { euler: { y: 90 } } }], 'e.rot.eulerAngles.ToString()', '(0.00, 90.00, 0.00)'],
    ['Quaternion non-normalized', [{ property: 'rot', value: { x: 0, y: 0, z: 0, w: 0.5 } }], 'e.rot.ToString()', '(0.00000, 0.00000, 0.00000, 1.00000)'],
    ['Quaternion euler + matching x,y,z,w', [{ property: 'rot', value: { euler: { y: 90 }, x: 0, y: 0.7071068, z: 0, w: 0.7071068 } }], 'Mathf.Round(e.rot.eulerAngles.y)', '90'],
    ['AnimationCurve', [{ property: 'curve', value: { keys: [{ time: 0, value: 1 }, { time: 2, value: 3 }, { time: 4, value: 0 }], postWrapMode: 'Loop' } }], 'e.curve.length + " " + e.curve.postWrapMode + " " + e.curve.Evaluate(2)', '3 Loop 3'],
    ['Gradient', [{ property: 'gradient', value: { colorKeys: [{ time: 0, color: '#00FF00' }, { time: 1, color: { r: 0, g: 0, b: 1, a: 1 } }], mode: 'Fixed' } }], 'e.gradient.colorKeys.Length + " " + e.gradient.mode', '2 Fixed'],
    ['LayerMask names', [{ property: 'mask', value: 'Default|Water' }], 'e.mask.value', String((1 << 0) | (1 << 4))],
    ['LayerMask array', [{ property: 'mask', value: ['UI'] }], 'e.mask.value', String(1 << 5)],
    ['LayerMask Everything', [{ property: 'mask', value: 'Everything' }], 'e.mask.value', '-1'],
    ['Hash128', [{ property: 'hash', value: '0123456789abcdef0123456789abcdef' }], 'e.hash.ToString()', '0123456789abcdef0123456789abcdef'],
    ['ref material by path', [{ property: 'mat', value: `${T}/Red.mat` }], 'e.mat.name', 'Red'],
    ['ref material by {ref,type}', [{ property: 'mat', value: { ref: `${T}/Blue.mat`, type: 'Material' } }], 'e.mat.name', 'Blue'],
    ['ref GameObject by scene path', [{ property: 'go', value: 'Shared/Child' }], 'e.go.name', 'Child'],
    ['ref Transform from a GameObject path (coerced)', [{ property: 'tr', value: 'Shared' }], 'e.tr.name + " " + e.tr.GetType().Name', 'Shared Transform'],
    ['ref component of own type from GameObject', [{ property: 'peer', value: 'Player' }], 'e.peer == e', 'True'],
    ['ref Sprite from texture path (sub-asset)', [{ property: 'sprite', value: `${T}/Icon.png` }], 'e.sprite != null ? e.sprite.GetType().Name : "null"', 'Sprite'],
    ['ref ScriptableObject', [{ property: 'so', value: `${T}/Config.asset` }], 'e.so.name', 'Config'],
    ['ref prefab asset (GameObject field)', [{ property: 'go', value: `${T}/Crate.prefab` }], 'AssetDatabase.GetAssetPath(e.go)', `${T}/Crate.prefab`],
    ['ref null', [{ property: 'mat', value: null }], '(e.mat == null)', 'True'],
    ['int[] array', [{ property: 'ints', value: [1, 2, 3] }], 'string.Join(",", e.ints)', '1,2,3'],
    ['int[] resize {size}', [{ property: 'ints', value: { size: 5 } }], 'string.Join(",", e.ints)', '1,2,3,3,3'],
    ['int[] element via friendly path', [{ property: 'ints[4]', value: 9 }], 'e.ints[4]', '9'],
    ['List<string>', [{ property: 'names', value: ['a', 'b'] }], 'string.Join(",", e.names)', 'a,b'],
    ['nested struct object', [{ property: 'stats', value: { hp: 99, inner: { label: 'deep' } } }], 'e.stats.hp + " " + e.stats.inner.label', '99 deep'],
    ['nested path stats.inner.tint', [{ property: 'stats.inner.tint', value: { r: 0 } }], 'e.stats.inner.tint.r', '0'],
    ['array of classes', [{ property: 'statsArr', value: [{ hp: 1 }, { hp: 2, list: [{ label: 'L' }] }] }], 'e.statsArr.Length + " " + e.statsArr[1].hp + " " + e.statsArr[1].list[0].label', '2 2 L'],
    ['path into array of classes', [{ property: 'statsArr[0].spawn', value: { z: 5 } }], 'e.statsArr[0].spawn.z', '5'],
    ['[SerializeReference] field values', [{ property: 'behavior', value: { speed: 9 } }], '((KenseiM3b.Patrol)e.behavior).speed', '9'],
    ['[SerializeReference] child path', [{ property: 'behavior.speed', value: 11 }], '((KenseiM3b.Patrol)e.behavior).speed', '11'],
    ['long string', [{ property: 'longText', value: 'y'.repeat(3000) }], 'e.longText.Length', '3000'],
  ];
  for (const [label, changes, expr, want] of cases) {
    r = await mod(changes);
    const got = await field(P, expr);
    check(`values: ${label}`, ok(r) && got === want, `${r.isError ? 'ERR ' : ''}${short(r.text, 250)} | C#: ${got}`);
  }

  r = await call('get_object', { target: P, components: ['Everything'] });
  note('values: get_object Everything after writes', r.text);
  check('values: long string read truncated', /longText: "y{500}… \(3000 chars\)"/.test(r.text), (/longText.*/.exec(r.text) ?? [''])[0].slice(0, 80));
  check('values: flags read back meaningful', /abilities: /.test(r.text), (/abilities.*/.exec(r.text) ?? [''])[0]);
  note('values: flags enum as read', (/abilities.*/.exec(r.text) ?? [''])[0]);
  note('values: quaternion as read', (/^rot.*/m.exec(r.text) ?? [''])[0]);
  note('values: gradient as read', (/^gradient.*/m.exec(r.text) ?? [''])[0]);
  note('values: sprite ref as read', (/^sprite.*/m.exec(r.text) ?? [''])[0]);
  note('values: tr ref as read', (/^tr:.*/m.exec(r.text) ?? [''])[0]);

  // round trip: feed get_object's own JSON back into modify_object
  const vline = (name) => JSON.parse((new RegExp(`^${name}: (.*)$`, 'm').exec(r.text) ?? [])[1] ?? 'null');
  const rt = ['rot', 'bounds', 'curve', 'gradient', 'mask', 'tr', 'sprite', 'behavior', 'color', 'rect', 'abilities'];
  const before = Object.fromEntries(rt.map((n) => [n, vline(n)]));
  const rr = await mod(rt.map((n) => ({ property: n, value: before[n] })));
  check('values: get_object output round-trips into modify_object unchanged', ok(rr), rr.text);
  const r2 = await call('get_object', { target: P, components: ['Everything'] });
  const changed = rt.filter((n) => JSON.stringify(vline.call(null, n)) !== JSON.stringify(JSON.parse((new RegExp(`^${n}: (.*)$`, 'm').exec(r2.text) ?? [])[1] ?? 'null')));
  check('values: round-tripped values identical on re-read', changed.length === 0, changed.join(', '));
  // values get_object did not show in full are refused instead of written as data
  const snapRt = await field(P, 'JsonUtility.ToJson(e)');
  for (const [label, name] of [['statsArr (nested "{…}")', 'statsArr'], ['bigArray (… N more)', 'bigArray'], ['longText (… (N chars))', 'longText']]) {
    const rm = await mod([{ property: name, value: vline(name) }]);
    check(`values: round trip of a cut value refused: ${label}`, err(rm) && /get_object/.test(rm.text) && await field(P, 'JsonUtility.ToJson(e)') === snapRt, short(rm.text, 300));
  }

  // rejected values (each must leave the object untouched)
  const bad = [
    ['byte out of range', { property: 'smallByte', value: 300 }],
    ['int given a float', { property: 'secret', value: 1.5 }],
    ['int given bool', { property: 'secret', value: true }],
    ['float given a string', { property: 'f', value: '1.5' }],
    ['bool given 1', { property: 'flag', value: 1 }],
    ['enum unknown name', { property: 'kind', value: 'Warp' }],
    ['flags by unknown name', { property: 'abilities', value: 'Jump|Swim' }],
    ['flags with unknown bits', { property: 'abilities', value: 8 }],
    ['float beyond float range', { property: 'f', value: 1e40 }],
    ['Quaternion given as {x,y,z} angles', { property: 'rot', value: { x: 0, y: 90, z: 0 } }],
    ['Quaternion euler contradicting x,y,z,w', { property: 'rot', value: { euler: { y: 90 }, x: 0, y: 0, z: 0, w: 1 } }],
    ['gradient alpha key with object time', { property: 'gradient', value: { colorKeys: [{ color: 'red' }], alphaKeys: [{ time: {}, alpha: 1 }] } }],
    ['gradient with too many keys', { property: 'gradient', value: { colorKeys: Array.from({ length: 9 }, (_, i) => ({ time: i / 8, color: 'red' })) } }],
    ['bookkeeping m_ObjectHideFlags', { property: 'm_ObjectHideFlags', value: 61 }],
    ['bookkeeping m_GameObject', { property: 'm_GameObject', value: 'Shared' }],
    ['Vector2Int float', { property: 'v2i', value: { x: 1.5 } }],
    ['Vector3 unknown member', { property: 'v3', value: { q: 1 } }],
    ['Vector3 wrong array length', { property: 'v3', value: [1, 2] }],
    ['Color bad hex', { property: 'color', value: '#GG0000' }],
    ['Quaternion zero', { property: 'rot', value: { x: 0, y: 0, z: 0, w: 0 } }],
    ['LayerMask unknown layer', { property: 'mask', value: 'Nope' }],
    ['ref wrong type (material into Texture2D)', { property: 'tex', value: `${T}/Red.mat` }],
    ['ref GameObject without Rigidbody', { property: 'body', value: 'Shared' }],
    ['ref missing target', { property: 'mat', value: `${T}/Nope.mat` }],
    ['array element out of range', { property: 'ints[10]', value: 1 }],
    ['array of wrong element type', { property: 'ints', value: [1, 'x'] }],
    ['struct unknown field', { property: 'stats', value: { mana: 1 } }],
    ['SerializeReference type change', { property: 'behavior', value: { $type: 'KenseiM3b.Guard', radius: 1 } }],
    ['SerializeReference null field set', { property: 'nothing', value: { speed: 1 } }],
    ['gradient key not an object', { property: 'gradient', value: { colorKeys: [1] } }],
    ['curve key with string time', { property: 'curve', value: { keys: [{ time: 'a', value: 1 }] } }],
    ['curve bad wrap mode', { property: 'curve', value: { keys: [], postWrapMode: 'Sideways' } }],
    ['Hash128 garbage', { property: 'hash', value: 'zz' }],
    ['char two letters', { property: 'letter', value: 'ab' }],
    ['unknown property', { property: 'nope', value: 1 }],
    ['unknown key in change', { property: 'secret', value: 1, extra: 2 }],
    ['missing value', { property: 'secret' }],
    ['array size negative', { property: 'ints', value: { size: -1 } }],
  ];
  const snapshot = async () => resultOf(await cs(`var e = ((GameObject)EditorUtility.EntityIdToObject(${P})).GetComponent<KenseiM3b.Everything>(); return JsonUtility.ToJson(e);`));
  const snap0 = await snapshot();
  for (const [label, change] of bad) {
    const rb = await call('modify_object', { target: P, changes: [{ component: 'Everything', property: 'secret', value: 1234 }, { component: 'Everything', ...change }] });
    const snap = await snapshot();
    const crashed = /internal|Exception|THROWN/i.test(rb.text);
    check(`reject: ${label} → isError, nothing written, clear message`, err(rb) && snap === snap0 && !crashed && /Nothing was changed/.test(rb.text), short(rb.text, 300));
  }
  await alive('rejections');

  // Integer for a non-flags enum outside the defined values
  r = await mod([{ property: 'kind', value: 99 }]);
  const kind = await field(P, '(int)e.kind');
  check('values: enum number 99 (undefined for Kind) is rejected', err(r) && kind !== '99', `${short(r.text)} | C#: ${kind}`);
  r = await mod([{ property: 'gapped', value: 3 }]);
  const gapped = await field(P, '(int)e.gapped');
  check('values: enum number 3 (undefined for Gapped) is rejected', err(r) && gapped !== '3', `${short(r.text)} | C#: ${gapped}`);
  await mod([{ property: 'kind', value: 'Slow' }, { property: 'gapped', value: 'A' }]);
  r = await mod([{ property: 'f', value: 1e40 }]);
  const fv = await field(P, 'e.f');
  check('values: float overflow 1e40 rejected (not silently Infinity)', err(r), `${short(r.text)} | C#: ${fv}`);
  await mod([{ property: 'f', value: 0 }]);

  // asset cannot reference scene object
  r = await call('modify_object', { target: `${T}/Config.asset`, changes: [{ property: 'sceneRef', value: 'Player' }] });
  const sref = resultOf(await cs(`return (AssetDatabase.LoadAssetAtPath<KenseiM3b.Config>("${T}/Config.asset").sceneRef == null).ToString();`));
  check('values: asset → scene object reference rejected', err(r) && /True/.test(sref ?? ''), `${short(r.text)} | null: ${sref}`);

  // multi-component validation and undo
  const pos0 = resultOf(await cs(`return ((GameObject)EditorUtility.EntityIdToObject(${P})).transform.localPosition.ToString();`));
  r = await call('modify_object', { target: P, changes: [
    { component: 'Transform', property: 'localPosition', value: { x: 10 } },
    { component: 'Everything', property: 'secret', value: 555 },
    { component: 'Rigidbody', property: 'm_Mass', value: 'heavy' },
    { component: 'Light', property: 'm_Color', value: {} },
  ] });
  check('multi: two bad changes → both reported, nothing written', err(r) && /changes\[2\]/.test(r.text) && /changes\[3\]/.test(r.text), r.text);
  const pos1 = resultOf(await cs(`return ((GameObject)EditorUtility.EntityIdToObject(${P})).transform.localPosition.ToString();`));
  check('multi: transform untouched', pos0 === pos1, `${pos0} vs ${pos1}`);

  await mod([{ property: 'secret', value: 1 }]);
  r = await call('modify_object', { target: P, changes: [
    { component: 'Transform', property: 'localPosition', value: { x: 10 } },
    { component: 'Transform', property: 'localRotation', value: { euler: { y: 45 } } },
    { component: 'Everything', property: 'secret', value: 555 },
    { component: 'GameObject', property: 'm_Layer', value: 'Water' },
    { component: 'GameObject', property: 'm_TagString', value: 'Player' },
    { component: 'GameObject', property: 'm_StaticEditorFlags', value: 6 },
  ] });
  check('multi: valid multi-component change', ok(r), r.text);
  size('modify_object 6 changes reply', r);
  let recs = await undoRecords();
  note('multi: undo records (raw) "MCP: modify_object"', JSON.stringify(recs));
  r = await cs(`var g = (GameObject)EditorUtility.EntityIdToObject(${P}); return g.transform.localPosition.x + " " + Mathf.Round(g.transform.localEulerAngles.y) + " " + g.GetComponent<KenseiM3b.Everything>().Secret + " " + g.layer + " " + g.tag + " " + (int)GameObjectUtility.GetStaticEditorFlags(g);`);
  check('multi: all applied in C#', resultOf(r) === '10 45 555 4 Player ' + String(4 | 2), r.text);
  r = await call('get_object', { target: P, components: ['Transform'] });
  note('multi: Transform as read (euler hint?)', r.text);
  await undo();
  r = await cs(`var g = (GameObject)EditorUtility.EntityIdToObject(${P}); return g.transform.localPosition.x + " " + Mathf.Round(g.transform.localEulerAngles.y) + " " + g.GetComponent<KenseiM3b.Everything>().Secret + " " + g.layer + " " + g.tag;`);
  check('multi: one Undo reverts every component', resultOf(r) === '0 0 1 0 Untagged', r.text);
  await redo();
  r = await cs(`var g = (GameObject)EditorUtility.EntityIdToObject(${P}); return g.transform.localPosition.x + " " + g.GetComponent<KenseiM3b.Everything>().Secret;`);
  check('multi: Redo re-applies', resultOf(r) === '10 555', r.text);

  r = await call('modify_object', { target: P, changes: [{ component: 'GameObject', property: 'm_StaticEditorFlags', value: 'BatchingStatic|OccludeeStatic' }] });
  check('multi: m_StaticEditorFlags by names (as ParseStaticFlags intends)', ok(r), r.text);
  r = await call('modify_object', { target: P, changes: [{ property: 'm_Enabled', value: false }] });
  check('multi: ambiguous property m_Enabled → asks for component', err(r) && /several components/.test(r.text), r.text);
  r = await call('modify_object', { target: P, changes: [{ property: 'secret', value: 2 }] });
  check('multi: property unique to one component works without component', ok(r) && /Everything\.secret: 2/.test(r.text), r.text);
  r = await call('modify_object', { target: P, changes: [{ component: 'GameObject', property: 'm_TagString', value: 'Bogus' }] });
  check('multi: undefined tag → error listing tags', err(r) && /Untagged/.test(r.text), r.text);
  r = await call('modify_object', { target: P, changes: [{ component: 'GameObject', property: 'm_Layer', value: 40 }] });
  check('multi: layer 40 → error', err(r), r.text);
  r = await call('modify_object', { target: P, changes: [{ component: 'Transform', property: 'position', value: { x: 1 } }] });
  check('multi: non-serialized "position" → error listing properties', err(r) && /m_LocalPosition/.test(r.text), r.text);
  r = await call('modify_object', { target: P, changes: [] });
  check('multi: empty changes → error', err(r), r.text);

  // Undo of structural tools: one PerformUndo reverts exactly that call, Redo re-applies it.
  const q = async (code) => resultOf(await cs(code));
  r = await call('create_object', { name: 'U1', components: ['Rigidbody'], position: { x: 4, y: 0, z: 0 } });
  check('undo: create U1 (with component and position)', ok(r), r.text);
  await undo();
  check('undo: create_object reverted by one Undo', await q('return GameObject.Find("U1") == null;') === 'true');
  await redo();
  check('undo: Redo create brings U1 with Rigidbody', await q('var g = GameObject.Find("U1"); return g != null && g.GetComponent<Rigidbody>() != null && g.transform.position.x == 4;') === 'true');
  r = await call('add_component', { target: 'U1', component: 'Light' });
  await undo();
  check('undo: add_component reverted by one Undo (U1 kept)', await q('var g = GameObject.Find("U1"); return g != null && g.GetComponent<Light>() == null;') === 'true');
  await call('add_component', { target: 'U1', component: 'Light' });
  r = await call('remove_component', { target: 'U1', component: 'Light' });
  await undo();
  check('undo: remove_component reverted by one Undo', await q('return GameObject.Find("U1").GetComponent<Light>() != null;') === 'true');
  r = await call('set_parent', { target: 'U1', parent: 'Main:Shared', worldPositionStays: false });
  check('undo: set_parent worldPositionStays=false', ok(r) && /Shared\/U1/.test(r.text), r.text);
  await undo();
  check('undo: set_parent reverted by one Undo', await q('var g = GameObject.Find("U1"); return g != null && g.transform.parent == null && g.transform.position.x == 4;') === 'true');
  await call('set_parent', { target: 'U1', parent: 'Main:Shared' });
  r = await call('destroy_object', { target: 'Main:Shared' });
  check('destroy: Shared with descendants count', ok(r) && /descendant/.test(r.text), r.text);
  await undo();
  check('undo: destroy_object reverted by one Undo (with children)', await q('return GameObject.Find("Shared/U1") != null && GameObject.Find("Shared/Child") != null;') === 'true');
  r = await call('instantiate_prefab', { asset: `${T}/Crate.prefab` });
  const extra = idOf(r.text);
  await undo();
  check('undo: instantiate_prefab reverted by one Undo', await q(`return EditorUtility.EntityIdToObject(${extra}) == null;`) === 'true');
  r = await call('modify_object', { target: 'Shared/U1', changes: [{ component: 'Rigidbody', property: 'm_Mass', value: 9 }, { component: 'Transform', property: 'm_LocalScale', value: { x: 2 } }] });
  await undo();
  let qv = await q('var g = GameObject.Find("Shared/U1"); return g.GetComponent<Rigidbody>().mass + " " + g.transform.localScale.x;');
  check('undo: modify_object (2 components) reverted by one Undo', qv === '1 1', qv);
  await undo();
  qv = await q('var g = GameObject.Find("U1"); var h = GameObject.Find("Shared/U1"); return (g != null) + " " + (h != null) + " " + ((g ?? h)?.GetComponent<Light>() != null);');
  check('undo: … and the Undo before it reverts the previous call (set_parent), not more', qv === 'True False True', qv);
  await call('set_parent', { target: 'U1', parent: 'Main:Shared' });
  r = await call('add_component', { target: 'Shared/U1', component: 'HingeJoint' });
  r = await call('remove_component', { target: 'Shared/U1', component: 'Rigidbody' });
  check('remove: Rigidbody required by HingeJoint → refused', err(r) && /HingeJoint/.test(r.text), r.text);
  r = await call('remove_component', { target: 'Shared/U1', component: 'Transform' });
  check('remove: Transform → refused', err(r), r.text);
  r = await call('destroy_object', { target: S.ids.playerBody });
  check('destroy: component id → hint remove_component', err(r) && /remove_component/.test(r.text), r.text);
  r = await call('destroy_object', { target: `${T}/Red.mat` });
  check('destroy: asset → refused', err(r) && /asset/.test(r.text), r.text);
}

// ---------------------------------------------------------------- ScriptableObject

async function sectionAsset() {
  const C = `${T}/Config.asset`;
  let r = await call('get_object', { target: C });
  check('so: read Config', ok(r) && /speed: 1/.test(r.text), r.text);
  note('so: get_object Config', r.text);
  r = await call('modify_object', { target: C, changes: [
    { property: 'speed', value: 2.5 }, { property: 'title', value: 'Hero' }, { property: 'mat', value: `${T}/Red.mat` },
    { property: 'levels', value: [1, 2, 3] }, { property: 'kind', value: 'Fast' }] });
  check('so: modify Config → "modified but not saved"', ok(r) && /not saved/.test(r.text), r.text);
  check('so: on disk unchanged before save', !/Hero/.test(disk(C)));
  await undo();
  let tv = resultOf(await cs('return AssetDatabase.LoadAssetAtPath<KenseiM3b.Config>("' + C + '").title;'));
  check('so: Undo reverts the asset edit', tv === '', tv);
  await redo();
  tv = resultOf(await cs('return AssetDatabase.LoadAssetAtPath<KenseiM3b.Config>("' + C + '").title;'));
  check('so: Redo re-applies', tv === 'Hero', tv);
  r = await cs('return EditorUtility.IsDirty(AssetDatabase.LoadAssetAtPath<KenseiM3b.Config>("' + C + '"));');
  check('so: asset marked dirty', resultOf(r) === 'true', r.text);
  r = await cs('AssetDatabase.SaveAssets(); return 1;');
  const d = disk(C);
  check('so: after SaveAssets the file has the values', /speed: 2\.5/.test(d) && /title: Hero/.test(d) && /kind: 1/.test(d), d.slice(-300));
  r = await call('modify_object', { target: C, changes: [{ component: 'Config', property: 'speed', value: 3 }] });
  check('so: component on an asset → clear error (omit component)', err(r) && /omit 'component'/.test(r.text), r.text);
  r = await call('modify_object', { target: `${T}/Red.mat`, changes: [{ property: 'm_SavedProperties.m_Colors[0].second', value: '#00FF00' }] });
  note('so: material color via saved properties path', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  r = await call('get_object', { target: `${T}/Red.mat`, depth: 4 });
  size('get_object material depth 4', r);
  r = await call('modify_object', { target: `${T}/Crate.prefab`, changes: [{ component: 'BoxCollider', property: 'm_Size', value: { x: 2 } }] });
  check('so: modify a prefab asset root directly (allowed?)', ok(r), r.text);
  r = await cs(`AssetDatabase.SaveAssets(); return 1;`);
  check('so: prefab asset change on disk after SaveAssets', /m_Size: \{x: 2, y: 1, z: 1\}/.test(disk(`${T}/Crate.prefab`)));
  r = await cs(`return ((GameObject)EditorUtility.EntityIdToObject(${S.ids.crate})).GetComponent<BoxCollider>().size.x;`);
  check('so: scene instance of Crate picks up the prefab change', Number(resultOf(r)) === 2, r.text);
}

// ---------------------------------------------------------------- Prefab Mode

async function sectionPrefab() {
  const P = `${T}/Crate.prefab`;
  let r = await call('open_prefab', { asset: `${T}/Red.mat` });
  check('prefab: open a material → error', err(r), r.text);
  r = await call('open_prefab', { asset: P });
  check('prefab: open Crate', ok(r) && /root "Crate"/.test(r.text), r.text);
  await alive('open_prefab');
  const auto = jsonOf(await cs(`var st = UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage();
var p = typeof(UnityEditor.SceneManagement.PrefabStage).GetProperty("autoSave", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
return new { autoSave = p == null ? "?" : p.GetValue(st).ToString() };`));
  note('prefab: stage autoSave', JSON.stringify(auto));

  r = await call('get_object', { target: 'Crate/Lid', components: ['GameObject'] });
  check('prefab: "Crate/Lid" resolves to Prefab Mode first', ok(r) && /in Prefab Mode of/.test(r.text), r.text);
  r = await call('get_object', { target: 'Main:Crate/Lid', components: ['GameObject'] });
  check('prefab: "Main:Crate/Lid" → the scene instance', ok(r) && /path: Main:Crate\/Lid/.test(r.text), r.text);
  r = await call('get_object', { target: 'Crate/Hinge', components: ['GameObject'] });
  check('prefab: inactive child in stage', ok(r) && /active: false/.test(r.text), r.text);
  r = await call('get_hierarchy', { depth: 2 });
  check('prefab: get_hierarchy shows Prefab Mode first then scenes', ok(r) && /^Prefab Mode: Assets\/KenseiM3bTmp\/Crate\.prefab/.test(r.text) && /Scene Main/.test(r.text), r.text.slice(0, 300));
  r = await call('find_objects', { name: 'Lid' });
  check('prefab: find_objects lists stage (unprefixed) and scene (prefixed)', ok(r) && /^Crate\/Lid #/m.test(r.text) && /Main:Crate\/Lid/.test(r.text), r.text);

  r = await cs(`return UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage().prefabContentsRoot.transform.Find("Lid").gameObject.GetInstanceID();`);
  const lidId = Number(resultOf(r));
  r = await call('modify_object', { target: 'Crate/Lid', changes: [{ component: 'Transform', property: 'm_LocalPosition', value: { y: 0.75 } }] });
  check('prefab: modify Lid in stage', ok(r), r.text);
  r = await call('create_object', { name: 'Handle', primitive: 'Cube' });
  check('prefab: create_object defaults to prefab root', ok(r) && /Crate\/Handle/.test(r.text), r.text);
  r = await call('add_component', { target: 'Crate', component: 'Rigidbody' });
  check('prefab: add Rigidbody to root', ok(r), r.text);
  r = await call('set_parent', { target: 'Crate/Handle', parent: null });
  check('prefab: set_parent null in Prefab Mode → refused', err(r), r.text);
  r = await call('set_parent', { target: 'Crate/Handle', parent: 'Main:Shared' });
  check('prefab: moving between stage and scene → refused', err(r), r.text);
  r = await call('destroy_object', { target: 'Crate' });
  check('prefab: destroy root → refused', err(r), r.text);
  r = await call('instantiate_prefab', { asset: P });
  check('prefab: instantiate the same prefab into its own Prefab Mode → refused', err(r) && /cannot contain itself/.test(r.text), r.text);
  await alive('self-instantiation');
  if (ok(r)) await call('destroy_object', { target: idOf(r.text) });
  r = await call('instantiate_prefab', { asset: `${T}/CrateVariant.prefab` });
  check('prefab: instantiate a variant of the open prefab into it → refused', err(r) && /contains or derives from/.test(r.text), r.text);
  if (ok(r)) await call('destroy_object', { target: idOf(r.text) });

  // a prefab cannot keep references to scene objects
  r = await call('add_component', { target: 'Crate', component: 'FixedJoint' });
  r = await call('modify_object', { target: 'Crate', changes: [{ component: 'FixedJoint', property: 'm_ConnectedBody', value: 'Main:Player' }] });
  check('prefab: reference from Prefab Mode to a scene object → refused', err(r) && /outside the prefab open in Prefab Mode/.test(r.text), r.text);
  r = await call('remove_component', { target: 'Crate', component: 'FixedJoint' });
  check('prefab: … FixedJoint removed again', ok(r), r.text);
  r = await call('modify_object', { target: 'Shared', changes: [{ component: 'Transform', property: 'm_LocalScale', value: { x: 1 } }] });
  check('prefab: a bare path that falls back to the scene → note says so', ok(r) && /Note: Prefab Mode is open .* but this object is in scene Main/.test(r.text), r.text);

  const dirty = jsonOf(await cs(`var st = UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage(); return new { scene = st.scene.isDirty };`));
  note('prefab: stage dirty before save', JSON.stringify(dirty));
  r = await call('open_scene', { path: `${T}/Second.unity` });
  note('prefab: open_scene while Prefab Mode open (scene Main dirty too)', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);

  r = await call('save_prefab', {});
  check('prefab: save_prefab', ok(r) && /Saved/.test(r.text), r.text);
  await alive('save_prefab');
  const d = disk(P);
  check('prefab: on disk: Handle, Rigidbody, Lid y 0.75', /m_Name: Handle/.test(d) && /Rigidbody:/.test(d) && /m_LocalPosition: \{x: 0, y: 0\.75, z: 0\}/.test(d), '');
  r = await cs(`var o = EditorUtility.EntityIdToObject(${lidId}); return o == null ? "gone" : "same";`);
  check('prefab: stage object ids survive save_prefab', resultOf(r) === 'same', r.text);
  r = await call('get_object', { target: 'Crate/Lid', components: ['GameObject'] });
  check('prefab: stage still addressable after save', ok(r) && idOf(r.text) === lidId, short(r.text, 200));
  r = await cs(`return ((GameObject)EditorUtility.EntityIdToObject(${S.ids.crate})).transform.Find("Handle") != null;`);
  check('prefab: scene instance received Handle', resultOf(r) === 'true', r.text);

  r = await call('modify_object', { target: 'Crate/Lid', changes: [{ component: 'GameObject', property: 'm_Name', value: 'Top' }] });
  const isDirty = jsonOf(await cs(`var st = UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage();
var p = typeof(UnityEditor.SceneManagement.PrefabStage).GetProperty("hasUnsavedChanges", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
return new { unsaved = p == null ? "?" : p.GetValue(st).ToString() };`));
  note('prefab: hasUnsavedChanges after rename', JSON.stringify(isDirty));
  r = await call('open_prefab', { asset: `${T}/CrateVariant.prefab` });
  note('prefab: open another prefab while unsaved changes', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  await alive('open other prefab');
  r = await call('close_prefab', {});
  note('prefab: close_prefab with rename pending', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  await alive('close_prefab');
  if (err(r)) {
    r = await call('close_prefab', { discard: true });
    check('prefab: close_prefab discard', ok(r) && /discarded/.test(r.text), r.text);
    check('prefab: discarded rename not on disk', !/m_Name: Top/.test(disk(P)));
  }
  r = await call('close_prefab', {});
  check('prefab: close when not open → message', ok(r) && /not open/.test(r.text), r.text);

  // Variant: change + save, must remain a variant and not touch the base.
  const base0 = disk(P);
  r = await call('open_prefab', { asset: `${T}/CrateVariant.prefab` });
  check('prefab: open variant', ok(r), r.text);
  r = await call('get_object', { target: 'Crate', components: ['GameObject'] });
  note('prefab: in variant Prefab Mode, "Crate" (scene instance name, not in the stage) resolves to', short(r.text, 300));
  r = await call('modify_object', { target: 'CrateVariant', changes: [{ component: 'Transform', property: 'm_LocalScale', value: { x: 3, y: 3, z: 3 } }] });
  check('prefab: variant root scale', ok(r), r.text);
  r = await call('create_object', { name: 'VariantOnly' });
  r = await call('save_prefab', {});
  check('prefab: save variant', ok(r), r.text);
  const vd = disk(`${T}/CrateVariant.prefab`);
  check('prefab: variant file is still a variant with the override and added child', /PrefabInstance:/.test(vd) && /m_SourcePrefab/.test(vd) && /VariantOnly/.test(vd) && /m_LocalScale\.x[\s\S]*?value: 3/.test(vd), vd.slice(0, 200));
  check('prefab: base prefab untouched by variant save', disk(P) === base0);
  r = await cs(`return PrefabUtility.GetPrefabAssetType(AssetDatabase.LoadAssetAtPath<GameObject>("${T}/CrateVariant.prefab")).ToString();`);
  check('prefab: AssetDatabase says Variant', resultOf(r) === 'Variant', r.text);
  r = await call('close_prefab', {});
  check('prefab: close variant', ok(r), r.text);
  await alive('prefab end');
}

// ---------------------------------------------------------------- selection, find_assets

async function sectionSelection() {
  let r = await call('set_selection', { targets: ['Player', `${T}/Red.mat`, S.ids.crate] });
  check('selection: set 3 (scene path, asset, id)', ok(r) && /Selected 3/.test(r.text), r.text);
  r = await call('get_selection', {});
  check('selection: get, active first', ok(r) && /^3 selected:\nMain:?Player|^3 selected:\nPlayer/.test(r.text) && /\(active\)/.test(r.text), r.text);
  r = await call('set_selection', { targets: ['Player', 'Nobody'] });
  check('selection: one bad target → not changed', err(r) && /not changed/.test(r.text), r.text);
  r = await call('get_selection', {});
  check('selection: still 3', /^3 selected/.test(r.text), r.text);
  r = await call('set_selection', { targets: [S.ids.playerBody] });
  check('selection: component id selects…', ok(r), r.text);
  r = await call('get_selection', {});
  note('selection: after selecting a component id', r.text);
  r = await call('set_selection', { targets: [] });
  check('selection: clear', ok(r) && /cleared/.test(r.text), r.text);
  r = await call('get_selection', {});
  check('selection: nothing', /Nothing/.test(r.text), r.text);

  r = await call('find_assets', { filter: 't:Material', folders: [T] });
  check('find_assets: materials in temp folder', ok(r) && /2 found/.test(r.text) && /Red\.mat \(Material\)/.test(r.text), r.text);
  r = await call('find_assets', { filter: 't:Config' });
  check('find_assets: custom SO type', ok(r) && /Config\.asset \(Config\)/.test(r.text), r.text);
  r = await call('find_assets', { filter: 't:Prefab', folders: [`${T}/`] });
  check('find_assets: prefabs incl. variant, trailing slash folder', ok(r) && /2 found/.test(r.text), r.text);
  r = await call('find_assets', { filter: 't:Scene', folders: [T] });
  check('find_assets: scenes', ok(r) && /Main\.unity \(SceneAsset\)/.test(r.text), r.text);
  r = await call('find_assets', { filter: 't:Object', limit: 3 });
  check('find_assets: limit marker', ok(r) && /… \d+ more/.test(r.text), r.text);
  size('find_assets t:Object limit 3', r);
  r = await call('find_assets', { filter: 'zzzznothing' });
  check('find_assets: no match', ok(r) && /No assets/.test(r.text), r.text);
  r = await call('find_assets', { filter: 't:Material', folders: ['Assets/Nope'] });
  check('find_assets: bad folder → error', err(r), r.text);
  r = await call('find_assets', { filter: 'Icon', folders: [T] });
  check('find_assets: texture with sprite sub-asset listed once', ok(r) && /1 found/.test(r.text), r.text);
}

// ---------------------------------------------------------------- Play Mode

async function sectionPlay() {
  // Save so Play Mode starts from a clean, known state.
  await call('save_scene', {});
  let r = await call('set_play_mode', { state: 'play' });
  check('play: enter', ok(r), r.text);
  await call('wait_ready', { timeoutMs: 60_000 });
  r = await call('create_object', { name: 'PlayTemp' });
  check('play: create_object warns', ok(r) && /Play Mode/.test(r.text), r.text);
  r = await call('modify_object', { target: 'Player', changes: [{ component: 'Everything', property: 'secret', value: 77 }] });
  check('play: modify scene object warns', ok(r) && /Play Mode/.test(r.text), r.text);
  r = await call('modify_object', { target: `${T}/Config.asset`, changes: [{ property: 'speed', value: 7 }] });
  check('play: modify asset — no scene warning (it persists)', ok(r) && !/Play Mode/.test(r.text), r.text);
  r = await call('add_component', { target: 'Player', component: 'Light' });
  check('play: add_component warns', ok(r) && /Play Mode/.test(r.text), r.text);
  r = await call('set_parent', { target: 'PlayTemp', parent: 'Shared' });
  check('play: set_parent warns', ok(r) && /Play Mode/.test(r.text), r.text);
  r = await call('destroy_object', { target: 'Shared/PlayTemp' });
  check('play: destroy warns', ok(r) && /Play Mode/.test(r.text), r.text);
  r = await call('instantiate_prefab', { asset: `${T}/Crate.prefab` });
  check('play: instantiate warns', ok(r) && /Play Mode/.test(r.text), r.text);
  r = await call('open_scene', { path: `${T}/Second.unity` });
  check('play: open_scene refused', err(r) && /Play Mode/.test(r.text), r.text);
  r = await call('save_scene', {});
  check('play: save_scene refused', err(r) && /Play Mode/.test(r.text), r.text);
  r = await call('open_prefab', { asset: `${T}/Crate.prefab` });
  note('play: open_prefab in Play Mode', `${r.isError ? 'ERROR' : 'OK'}: ${short(r.text)}`);
  if (ok(r)) { const c = await call('close_prefab', { discard: true }); note('play: … close', short(c.text)); }
  await alive('play');
  r = await call('set_play_mode', { state: 'stop' });
  check('play: stop', ok(r), r.text);
  await call('wait_ready', { timeoutMs: 60_000 });
  r = await cs('return GameObject.Find("Player").GetComponent<KenseiM3b.Everything>().Secret + " " + (GameObject.Find("Player").GetComponent<Light>() == null);');
  check('play: scene change reverted after Play Mode', resultOf(r) === '2 True' || /^\d+ True$/.test(resultOf(r) ?? ''), r.text);
  const so = resultOf(await cs(`return AssetDatabase.LoadAssetAtPath<KenseiM3b.Config>("${T}/Config.asset").speed;`));
  check('play: asset change persisted', Number(so) === 7, so);
}

// ---------------------------------------------------------------- big hierarchy

async function sectionBig() {
  let r = await cs(`var root = new GameObject("Big");
for (var i = 0; i < 2000; i++) { var g = new GameObject("Item" + i); g.transform.SetParent(root.transform, false); if (i % 2 == 0) g.AddComponent<BoxCollider>(); }
var chain = new GameObject("Chain"); var t = chain.transform;
for (var i = 0; i < 150; i++) { var g = new GameObject("L" + i); g.transform.SetParent(t, false); t = g.transform; }
for (var i = 0; i < 400; i++) new GameObject("Root" + i);
return root.GetInstanceID();`);
  S.ids.big = Number(resultOf(r));
  check('big: created 2000 + chain 150 + 400 roots', Number.isFinite(S.ids.big), r.text);

  r = await call('get_hierarchy', {});
  check('big: get_hierarchy default fast and limited', ok(r) && r.ms < 2000 && /limit 300 reached/.test(r.text), `${r.ms} ms, ${r.text.length} chars, last: ${r.text.split('\n').at(-1)}`);
  size('get_hierarchy default with 2550+ objects', r);
  check('big: get_hierarchy default output ≤ ~20k chars', r.text.length < 20000, String(r.text.length));
  r = await call('get_hierarchy', { root: 'Big', depth: 2, limit: 50, showComponents: false });
  check('big: root=Big limit 50 → "… N more"', ok(r) && /… 1950 more|… 1951 more/.test(r.text), `${r.ms} ms; ${r.text.split('\n').at(-1)}`);
  r = await call('get_hierarchy', { root: 'Chain', depth: 100, showComponents: false });
  check('big: deep chain depth 100 cut with marker', ok(r) && /more \(children; raise depth/.test(r.text), `${r.ms} ms; ${r.text.split('\n').at(-1)}`);
  r = await call('get_hierarchy', { depth: 100, limit: 5000 });
  check('big: get_hierarchy max (depth 100, limit 5000) still fast', ok(r) && r.ms < 3000, `${r.ms} ms, ${r.text.length} chars`);
  size('get_hierarchy depth 100 limit 5000', r);
  r = await call('find_objects', { name: 'Item1*' });
  check('big: find_objects glob → count + 50 listed + marker', ok(r) && /^1111 found/.test(r.text) && /… 1061 more/.test(r.text) && r.ms < 2000, `${r.ms} ms; ${r.text.split('\n')[0]} … ${r.text.split('\n').at(-1)}`);
  size('find_objects 50 of 1111', r);
  r = await call('find_objects', { component: 'BoxCollider' });
  check('big: find_objects component', ok(r) && /^\d+ found/.test(r.text), r.text.split('\n')[0]);
  r = await call('find_objects', { layer: 'Default', limit: 1 });
  check('big: find_objects layer', ok(r) && /… \d+ more/.test(r.text), r.text.split('\n')[0]);
  r = await call('find_objects', { tag: 'Nope' });
  check('big: undefined tag → error', err(r), r.text);
  r = await call('find_objects', {});
  check('big: no filter → error', err(r), r.text);
  r = await call('get_object', { target: 'Big' });
  check('big: get_object Big children list truncated', ok(r) && /children \(2000\)/.test(r.text) && /… 1980 more/.test(r.text) && r.text.length < 3000, `${r.text.length} chars`);
  r = await call('get_object', { target: 'Big/Item999x' });
  check('big: not found under 2000 children → bounded hint', err(r) && r.text.length < 2500 && r.ms < 2000, `${r.ms} ms ${r.text.length} chars: ${short(r.text, 300)}`);
  r = await call('get_object', { target: 'Chain/L0/L1/L2/L3/L4/L5/L6/L7/L8/L9', components: ['GameObject'] });
  check('big: deep path resolves', ok(r), short(r.text, 200));

  // Beyond MaxVisited (50k): cap must hold, main thread must stay responsive.
  r = await cs(`var root = new GameObject("Huge"); for (var i = 0; i < 60000; i++) new GameObject("H" + i).transform.SetParent(root.transform, false); return root.GetInstanceID();`, 110_000);
  S.ids.huge = Number(resultOf(r));
  check('big: 60k objects created', Number.isFinite(S.ids.huge), short(r.text));
  r = await call('find_objects', { name: 'zzz-none' });
  check('big: find_objects stops at 50000 visited and says so', ok(r) && /50000/.test(r.text) && r.ms < 5000, `${r.ms} ms: ${r.text}`);
  r = await call('get_object', { target: 'Qqqqq' });
  check('big: not-found suggestions bounded', err(r) && r.ms < 5000, `${r.ms} ms: ${short(r.text)}`);
  r = await call('get_hierarchy', {});
  check('big: get_hierarchy with 60k objects fast', ok(r) && r.ms < 5000, `${r.ms} ms; ${r.text.split('\n').at(-1)}`);
  r = await call('get_hierarchy', { root: 'Huge', depth: 2, limit: 10 });
  check('big: Huge root limit 10 marker', ok(r), `${r.ms} ms; ${r.text.split('\n').at(-1)}`);
  r = await call('set_selection', { targets: ['Huge'] });
  r = await call('get_selection', {});
  r = await call('set_selection', { targets: [] });

  r = await cs(`Object.DestroyImmediate(EditorUtility.EntityIdToObject(${S.ids.huge})); Object.DestroyImmediate(EditorUtility.EntityIdToObject(${S.ids.big}));
Object.DestroyImmediate(GameObject.Find("Chain")); for (var i = 0; i < 400; i++) Object.DestroyImmediate(GameObject.Find("Root" + i)); return "gone";`);
  check('big: cleaned up', resultOf(r) === 'gone', r.text);
  await alive('big');
}

// ---------------------------------------------------------------- output efficiency

async function sectionOutput() {
  let r = await call('get_object', { target: 'Player' });
  size('get_object Player (all components)', r);
  note('output: get_object Player (all) first 3000 chars', r.text.slice(0, 3000));
  r = await call('get_object', { target: 'Player', components: ['CapsuleCollider'] });
  note('output: CapsuleCollider', r.text);
  r = await call('get_object', { target: 'Player', components: ['MeshRenderer'] });
  size('get_object MeshRenderer', r);
  note('output: MeshRenderer', r.text);
  r = await call('get_object', { target: 'Player', components: ['AudioSource'] });
  size('get_object AudioSource', r);
  note('output: AudioSource (first 1500)', r.text.slice(0, 1500));
  r = await call('get_hierarchy', {});
  note('output: get_hierarchy', r.text);
}

// ---------------------------------------------------------------- cleanup

async function sectionCleanup() {
  const p = await ping();
  if (p?.isPlaying) { await call('set_play_mode', { state: 'stop' }); await call('wait_ready', { timeoutMs: 60_000 }); }
  await call('close_prefab', { discard: true });
  await call('set_selection', { targets: [] });
  let r = await cs(`UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.DefaultGameObjects, UnityEditor.SceneManagement.NewSceneMode.Single);
return "new";`);
  check('cleanup: fresh default Untitled scene', resultOf(r) === 'new', r.text);
  r = await cs(`var ok = AssetDatabase.DeleteAsset("${T}"); return ok;`);
  check('cleanup: temp folder deleted', !existsSync(tmpDir), r.text);
  rmSync(tmpDir, { recursive: true, force: true });
  rmSync(`${tmpDir}.meta`, { force: true });
  const sts = path.join(project, 'ProjectSettings', 'SceneTemplateSettings.json');
  if (!S.hadSTS && existsSync(sts)) { rmSync(sts); note('cleanup', 'removed generated ProjectSettings/SceneTemplateSettings.json'); }
  r = await call('recompile', {});
  check('cleanup: recompile clean', ok(r) && /^OK/.test(r.text), r.text.split('\n').slice(0, 3).join(' '));
  await call('wait_ready', { timeoutMs: 120_000 });
  const st = await sceneState();
  check('cleanup: one Untitled scene, clean, default roots',
    st?.length === 1 && st[0].path === '' && !st[0].isDirty && JSON.stringify(st[0].roots) === JSON.stringify(S.scene0?.[0]?.roots), JSON.stringify(st));
  const fin = await ping();
  check('cleanup: Edit Mode', fin && !fin.isPlaying && !fin.isCompiling, JSON.stringify(fin));
}

// ---------------------------------------------------------------- main

async function adhoc(tool, json) {
  await client.connect(transport);
  const r = await call(tool, json ? JSON.parse(json) : {});
  console.log(r.isError ? 'ERROR' : 'OK', `${r.ms} ms`);
  console.log(r.text);
  await client.close();
}

async function main() {
  await client.connect(transport);
  const p = await ping();
  if (p?.isPlaying) await call('set_play_mode', { state: 'stop' });
  try {
    await section('schemas', sectionSchemas);
    await section('setup', sectionSetup, true);
    await section('untitled', sectionUntitled);
    await section('scenes', sectionScenes);
    await section('build', sectionBuild);
    await section('targets', sectionTargets);
    await section('values', sectionValues);
    await section('asset', sectionAsset);
    await section('prefab', sectionPrefab);
    await section('selection', sectionSelection);
    await section('play', sectionPlay);
    await section('big', sectionBig);
    await section('output', sectionOutput);
  } finally {
    if (!process.env.M3B_KEEP) await section('cleanup', sectionCleanup, true);
    await client.close();
  }
  const fails = results.filter((x) => !x.ok);
  console.log(`\n${results.filter((x) => x.ok && !x.note).length} passed, ${fails.length} failed, ${results.filter((x) => x.note).length} notes`);
  for (const f of fails) console.log(`FAIL ${f.name} — ${short(f.detail, 700)}`);
  console.log('\nSIZES'); for (const s of sizes) console.log(`  ${s.label}: ${s.chars} chars, ${s.ms} ms`);
  process.exitCode = fails.length ? 1 : 0;
}

if (process.argv[2] === 'call') await adhoc(process.argv[3], process.argv[4]);
else await main();
