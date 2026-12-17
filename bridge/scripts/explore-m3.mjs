#!/usr/bin/env node
// Live e2e for M3 (scene, object and asset tools) against the TestProject~ Editor.
// Records PASS/FAIL/NOTE and never stops at the first failure.
//
// Usage: npm run build && node scripts/explore-m3.mjs
//   M3_ONLY=a,b       run only these sections (setup and cleanup always run)
//   M3_VERBOSE=1      show bridge stderr
//   node scripts/explore-m3.mjs call <tool> '<json args>'   one ad-hoc call (prints the raw result)
//
// Everything temporary lives in Assets/KenseiM3Tmp and is deleted at the end. The open scene is the user's: the
// mini-scene is built in it through the tools (all Undo-registered) and reverted at the end with
// Undo.RevertAllDownToGroup, which also makes the scene clean again; the script checks that the scene ends as it began.
import { existsSync, readFileSync, rmSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { getDefaultEnvironment, StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';

const bridgeDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repo = path.resolve(bridgeDir, '..');
const project = path.join(repo, 'TestProject~');
const tmpRel = 'Assets/KenseiM3Tmp';
const tmpDir = path.join(project, tmpRel);
const verbose = !!process.env.M3_VERBOSE;
const only = process.env.M3_ONLY ? new Set(process.env.M3_ONLY.split(',')) : null;

const t0 = Date.now();
const elapsed = () => `${((Date.now() - t0) / 1000).toFixed(1)}s`.padStart(7);
const results = [];

const transport = new StdioClientTransport({
  command: process.execPath,
  args: [path.join(bridgeDir, 'dist', 'index.js')],
  cwd: project,
  env: { ...getDefaultEnvironment(), ...(process.env.KENSEI_UNITY_MCP_HOME ? { KENSEI_UNITY_MCP_HOME: process.env.KENSEI_UNITY_MCP_HOME } : {}) },
  stderr: 'pipe',
});
transport.stderr?.on('data', (d) => { if (verbose) process.stderr.write(`[bridge] ${d}`); });
const client = new Client({ name: 'kensei-explore-m3', version: '0.1.0' });

const textOf = (r) => (r.content ?? []).filter((c) => c.type === 'text').map((c) => c.text).join('\n');
const short = (s, n = 300) => {
  const one = String(s).replace(/\s*\n\s*/g, ' ⏎ ');
  return one.length > n ? `${one.slice(0, n)}…` : one;
};

async function call(name, args = {}, { timeout = 330_000 } = {}) {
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
  console.log(`${elapsed()} NOTE ${name} — ${short(detail, 500)}`);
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
/** A modal dialog would freeze the main thread: ping still answers but updates stop. */
async function mainThreadAlive(label) {
  const before = await ping();
  await call('get_selection');
  const after = await ping();
  check(`${label}: main thread still ticking (no modal dialog)`, after && after.msSinceUpdate < 5000 && after.updates > before.updates,
    JSON.stringify({ before: before?.msSinceUpdate, after: after?.msSinceUpdate }));
}

const cs = (code) => call('run_csharp', { code });
const resultOf = (r) => /^Result: ([\s\S]*?)(?:\nLogs:|\nCompile:|$)/.exec(r.text)?.[1];
const jsonResult = (r) => { try { return JSON.parse(resultOf(r)); } catch { return undefined; } };
const idOf = (text) => Number(/#(-?\d+)/.exec(text)?.[1]);
const readDisk = (rel) => readFileSync(path.join(project, rel), 'utf8');

// ---------------------------------------------------------------- temp project content

const THING = `using System.Collections.Generic;
using UnityEngine;

namespace KenseiM3
{
    public enum M3Kind { Slow, Fast, Ludicrous }

    [RequireComponent(typeof(BoxCollider))]
    public class M3Thing : MonoBehaviour
    {
        [SerializeField] int secret;
        public Vector3 offset;
        public M3Kind kind;
        public Material mat;
        public int[] values = new int[0];
        public List<string> tags = new List<string>();
        public GameObject target;
        public Quaternion turn = Quaternion.identity;

        public int Secret => secret;
    }
}
`;

const CONFIG = `using UnityEngine;

namespace KenseiM3
{
    public class M3Config : ScriptableObject
    {
        public float speed = 1;
        public string title = "";
        public Color tint = Color.white;
        public Vector2 range;
    }
}
`;

const state = { group: null, scene: null, ids: {} };
// Saving a scene makes Unity write this default settings file if it is missing; it is not ours to leave behind.
const sceneTemplateSettings = path.join(project, 'ProjectSettings', 'SceneTemplateSettings.json');
const hadSceneTemplateSettings = existsSync(sceneTemplateSettings);

// ---------------------------------------------------------------- sections

async function sectionSetup() {
  if (existsSync(tmpDir)) {
    note('setup', 'leftover Assets/KenseiM3Tmp from an earlier run: deleting it');
    await cs(`AssetDatabase.DeleteAsset("${tmpRel}")`);
    rmSync(tmpDir, { recursive: true, force: true });
    rmSync(`${tmpDir}.meta`, { force: true });
  }
  let r = await cs(`AssetDatabase.CreateFolder("Assets", "KenseiM3Tmp");
System.IO.File.WriteAllText("${tmpRel}/M3Thing.cs", ${JSON.stringify(THING)});
System.IO.File.WriteAllText("${tmpRel}/M3Config.cs", ${JSON.stringify(CONFIG)});
return "ok";`);
  check('setup: temp folder and scripts written', resultOf(r) === 'ok', r.text);
  r = await call('recompile', {});
  check('setup: recompile with the temp scripts', !r.isError && /^OK/.test(r.text), r.text.split('\n')[0]);
  await call('wait_ready', { timeoutMs: 120_000 });

  r = await cs(`var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
return new { path = scene.path, name = scene.name, dirty = scene.isDirty, count = UnityEngine.SceneManagement.SceneManager.sceneCount,
  roots = scene.GetRootGameObjects().Select(g => g.name).ToArray() };`);
  state.scene = jsonResult(r);
  check('setup: one clean scene is open', state.scene && state.scene.count === 1 && state.scene.dirty === false, r.text);
  note('setup: the open scene', JSON.stringify(state.scene));

  r = await cs(`var mat = new Material(Shader.Find("Standard")) { color = Color.red };
AssetDatabase.CreateAsset(mat, "${tmpRel}/M3Mat.mat");
var mat2 = new Material(Shader.Find("Standard"));
AssetDatabase.CreateAsset(mat2, "${tmpRel}/M3Mat2.mat");
var cfg = ScriptableObject.CreateInstance<KenseiM3.M3Config>();
AssetDatabase.CreateAsset(cfg, "${tmpRel}/M3Config.asset");
// Built without Undo, so the open scene stays clean.
var go = new GameObject("M3Prefab");
go.AddComponent<KenseiM3.M3Thing>();
new GameObject("Muzzle").transform.SetParent(go.transform, false);
PrefabUtility.SaveAsPrefabAsset(go, "${tmpRel}/M3Prefab.prefab");
Object.DestroyImmediate(go);
// A copy of the open scene: the open one keeps its path and clean state.
var copied = UnityEditor.SceneManagement.EditorSceneManager.SaveScene(UnityEngine.SceneManagement.SceneManager.GetActiveScene(), "${tmpRel}/M3Scene.unity", true);
AssetDatabase.SaveAssets();
return copied + " " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty;`);
  check('setup: material, ScriptableObject, prefab and scene assets created; scene still clean', resultOf(r) === 'True False', r.text);

  r = await cs('Undo.IncrementCurrentGroup(); return Undo.GetCurrentGroup();');
  state.group = Number(resultOf(r));
  check('setup: undo group recorded', Number.isInteger(state.group), r.text);
}

async function sectionAssets() {
  let r = await call('find_assets', { filter: 't:M3Config' });
  check('find_assets t:M3Config → the ScriptableObject', !r.isError && r.text.includes(`${tmpRel}/M3Config.asset (M3Config)`), r.text);
  r = await call('find_assets', { filter: 't:Material', folders: [tmpRel] });
  check('find_assets in a folder → both materials, path (Type)', !r.isError && /^2 found:/.test(r.text) && r.text.includes(`${tmpRel}/M3Mat.mat (Material)`), r.text);
  r = await call('find_assets', { filter: 't:Material', folders: [tmpRel], limit: 1 });
  check('find_assets limit → "… 1 more"', !r.isError && /… 1 more/.test(r.text), r.text);
  r = await call('find_assets', { filter: 'M3Prefab t:Prefab' });
  check('find_assets name + type', r.text.includes(`${tmpRel}/M3Prefab.prefab (GameObject)`), r.text);
  r = await call('find_assets', { filter: 't:Scene', folders: [tmpRel] });
  check('find_assets t:Scene', r.text.includes(`${tmpRel}/M3Scene.unity (SceneAsset)`), r.text);
  r = await call('find_assets', { filter: 'nothing-like-this-kx' });
  check('find_assets with no match → plain message', !r.isError && /No assets match/.test(r.text), r.text);
  r = await call('find_assets', { filter: 't:Material', folders: ['Assets/NoSuchFolderKx'] });
  check('find_assets with a missing folder → error', r.isError && /Not a folder/.test(r.text), r.text);
}

async function sectionBuild() {
  let r = await call('create_object', { name: 'M3Root', position: { x: 10, y: 0, z: 0 } });
  check('create_object M3Root', !r.isError && /^Created M3Root #-?\d+/.test(r.text), r.text);
  state.ids.root = idOf(r.text);
  r = await cs('UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty');
  check('the scene is marked modified after a change', resultOf(r) === 'true', r.text);

  r = await call('create_object', { name: 'Cube', parent: 'M3Root', primitive: 'cube', components: ['M3Thing'] });
  check('create_object primitive cube with M3Thing under M3Root', !r.isError && /M3Root\/Cube #-?\d+ \[MeshFilter, BoxCollider, MeshRenderer, M3Thing\]/.test(r.text), r.text);
  state.ids.cube = idOf(r.text);
  r = await call('create_object', { name: 'Enemy', components: ['Rigidbody'], position: { x: 1, y: 2, z: 3 } });
  check('create_object Enemy with Rigidbody at a position', !r.isError && /Enemy #-?\d+ \[Rigidbody\]/.test(r.text), r.text);
  state.ids.enemy = idOf(r.text);
  r = await call('create_object', { name: 'Bad', components: ['NoSuchComponentKx'] });
  check('create_object with an unknown component → error, nothing created', r.isError && /Unknown component type/.test(r.text), r.text);
  r = await call('find_objects', { name: 'Bad' });
  check('… and no "Bad" object exists', /No matching objects/.test(r.text), r.text);
  r = await call('create_object', { name: 'X', parent: 'M3Root', scene: 'Untitled' });
  check('create_object with parent and scene → invalid params', r.isError, r.text);

  r = await call('instantiate_prefab', { asset: `${tmpRel}/M3Prefab.prefab`, parent: 'M3Root', position: { x: 0, y: 5, z: 0 } });
  check('instantiate_prefab under M3Root', !r.isError && /M3Root\/M3Prefab #-?\d+ .*\(prefab: Assets\/KenseiM3Tmp\/M3Prefab\.prefab\)/.test(r.text), r.text);
  state.ids.instance = idOf(r.text);
  r = await call('instantiate_prefab', { asset: `${tmpRel}/M3Mat.mat` });
  check('instantiate_prefab of a material → error', r.isError && /not a prefab/.test(r.text), r.text);

  r = await call('add_component', { target: 'Enemy', component: 'M3Thing' });
  check('add_component M3Thing adds the required BoxCollider too', !r.isError && /components now: Transform, Rigidbody, BoxCollider, M3Thing/.test(r.text), r.text);
  r = await call('add_component', { target: 'Enemy', component: 'Transform' });
  check('add_component Transform → error', r.isError, r.text);
  r = await call('add_component', { target: 'Enemy', component: 'Collider' });
  check('add_component of an abstract (native) base type → error with Unity\'s reason', r.isError && /Unity did not add Collider to Enemy: Can't add component 'Collider'/.test(r.text), r.text);
  r = await call('add_component', { target: 'Enemy', component: 'Rigidbody2D' });
  check('add_component conflicting with Rigidbody → error with Unity\'s reason', r.isError && /conflicts with the existing 'Rigidbody'/.test(r.text), r.text);

  r = await call('set_parent', { target: 'Enemy', parent: 'M3Root/Cube' });
  check('set_parent Enemy → M3Root/Cube', !r.isError && /Moved to M3Root\/Cube\/Enemy/.test(r.text), r.text);
  r = await cs(`var t = ((GameObject)EditorUtility.EntityIdToObject(${state.ids.enemy})).transform; return t.position.ToString("F1");`);
  check('… world position kept (worldPositionStays=true)', resultOf(r) === '(1.0, 2.0, 3.0)', r.text);
  r = await call('set_parent', { target: 'M3Root', parent: 'M3Root/Cube/Enemy' });
  check('set_parent into its own descendant → error', r.isError && /cycle/.test(r.text), r.text);
  r = await call('set_parent', { target: state.ids.enemy, parent: null, worldPositionStays: false });
  check('set_parent null → scene root', !r.isError && /Moved to Enemy #/.test(r.text), r.text);
  r = await call('set_parent', { target: 'Enemy', parent: 'M3Root' });
  check('set_parent Enemy → M3Root', !r.isError, r.text);
  r = await call('set_parent', { target: 'M3Root/M3Prefab/Muzzle', parent: 'M3Root' });
  check('set_parent of an object inside a prefab instance → explained error', r.isError && /part of the prefab instance/.test(r.text), r.text);
  r = await call('set_parent', { target: 'Enemy' });
  check('set_parent without parent → invalid params (parent is required, null allowed)', r.isError, r.text);
  await call('create_object', { name: 'Twin', parent: 'M3Root' });
  await call('create_object', { name: 'Twin', parent: 'M3Root' });
}

async function sectionRead() {
  let r = await call('get_hierarchy');
  check('get_hierarchy: scene header', /^Scene Untitled \(never saved, modified, active\)/m.test(r.text), r.text);
  check('get_hierarchy: indented tree with ids and components', /^M3Root #-?\d+\n {2}Cube #-?\d+ \[MeshFilter, BoxCollider, MeshRenderer, M3Thing\]/m.test(r.text), r.text);
  check('get_hierarchy: prefab instance marked', /M3Prefab #-?\d+ \[BoxCollider, M3Thing\] \(prefab: Assets\/KenseiM3Tmp\/M3Prefab\.prefab\)/.test(r.text), r.text);
  check('get_hierarchy: user objects listed', state.scene.roots.every((n) => r.text.includes(`${n} #`)), r.text);
  r = await call('get_hierarchy', { root: 'M3Root', depth: 1 });
  check('get_hierarchy root+depth=1 → "… N more (children"', /^M3Root #-?\d+.*\n {2}… 5 more \(children/m.test(r.text), r.text);
  r = await call('get_hierarchy', { root: state.ids.root, limit: 2, showComponents: false });
  check('get_hierarchy limit → "… N more (limit 2 reached"', /… \d+ more \(limit 2 reached/.test(r.text) && !/\[/.test(r.text.split('\n').slice(1).join('\n')), r.text);
  r = await call('get_hierarchy', { root: `${tmpRel}/M3Prefab.prefab` });
  check('get_hierarchy of a prefab asset', /^Prefab asset Assets\/KenseiM3Tmp\/M3Prefab\.prefab\nM3Prefab #-?\d+ \[BoxCollider, M3Thing\]\n {2}Muzzle/.test(r.text), r.text);
  r = await call('get_hierarchy', { depth: 0 });
  check('get_hierarchy depth 0 → invalid params', r.isError, r.text);

  r = await call('get_object', { target: 'M3Root/Cube' });
  check('get_object header: path, active, tag, layer', /^GameObject "Cube" #-?\d+\npath: M3Root\/Cube \(scene Untitled\)\nactive: true, tag: Untagged, layer: 0 \(Default\), static: none/.test(r.text), r.text);
  check('get_object: per-component sections', /\[Transform\] #-?\d+/.test(r.text) && /\[BoxCollider\] #-?\d+/.test(r.text) && /\[M3Thing\] #-?\d+/.test(r.text), r.text);
  check('get_object: private [SerializeField] shown', /^secret: 0$/m.test(r.text), r.text);
  check('get_object: vector, enum, reference, array as compact JSON', /^offset: \{"x":0,"y":0,"z":0\}$/m.test(r.text) && /^kind: "Slow"$/m.test(r.text) && /^mat: null$/m.test(r.text) && /^values: \[\]$/m.test(r.text), r.text);
  check('get_object: hidden plumbing (m_GameObject, m_ObjectHideFlags) not shown', !/m_GameObject|m_ObjectHideFlags/.test(r.text), r.text);
  r = await call('get_object', { target: 'M3Root/Cube', components: ['M3Thing', 'GameObject'] });
  check('get_object components filter + GameObject pseudo-component', /\[M3Thing\]/.test(r.text) && /\[GameObject\]\nm_Name: "Cube"\nm_IsActive: true\nm_TagString: "Untagged"\nm_Layer: 0\nm_StaticEditorFlags: "Nothing"/.test(r.text) && !/\[Transform\]/.test(r.text), r.text);
  r = await call('get_object', { target: state.ids.root, components: ['Rigidbody'] });
  check('get_object with a missing component → error listing components', r.isError && /Components: Transform/.test(r.text), r.text);
  r = await call('get_object', { target: 'Main Camera', components: ['Camera'], maxArray: 2 });
  check('get_object of a user object (read only)', !r.isError && /\[Camera\]/.test(r.text), short(r.text, 200));
  r = await call('get_object', { target: `${tmpRel}/M3Mat.mat`, maxArray: 3 });
  check('get_object of a material asset, arrays cut at maxArray', !r.isError && /^Material "M3Mat" #-?\d+ — Assets\/KenseiM3Tmp\/M3Mat\.mat/.test(r.text) && /… \d+ more/.test(r.text), short(r.text, 600));
  r = await call('get_object', { target: `${tmpRel}/M3Prefab.prefab` });
  check('get_object of a prefab asset → its root', /^GameObject "M3Prefab" #-?\d+\nasset: Assets\/KenseiM3Tmp\/M3Prefab\.prefab → M3Prefab/.test(r.text) && /prefab: asset root \(Regular\)/.test(r.text), r.text);
  r = await call('get_object', { target: 'M3Root/M3Prefab' });
  check('get_object of a prefab instance → prefab link', /prefab: instance of Assets\/KenseiM3Tmp\/M3Prefab\.prefab/.test(r.text), r.text);
  r = await call('get_object', { target: state.ids.cube, depth: 0 });
  check('get_object depth 0 → collapsed structures', !r.isError, short(r.text, 200));

  // Addressing
  r = await call('get_object', { target: 'M3Root/Twin' });
  check('ambiguous path → error listing path + id of each', r.isError && /matches 2 objects: M3Root\/Twin #-?\d+, M3Root\/Twin #-?\d+/.test(r.text), r.text);
  r = await call('get_object', { target: 'M3Root/Cub' });
  check('missing path → error with the parent\'s children and similar paths', r.isError && /has children: Cube, M3Prefab/.test(r.text) && /Similar: M3Root\/Cube #/.test(r.text), r.text);
  r = await call('get_object', { target: 'Untitled:M3Root/Cube' });
  check('SceneName: prefix', !r.isError && /^GameObject "Cube"/.test(r.text), r.text);
  r = await call('get_object', { target: String(state.ids.cube) });
  check('instance id as a digit string', !r.isError && /^GameObject "Cube"/.test(r.text), r.text);
  r = await call('get_object', { target: 2147480000 });
  check('unknown instance id → error', r.isError && /No object with instance id/.test(r.text), r.text);
  r = await call('get_object', { target: `${tmpRel}/Nope.mat` });
  check('missing asset path → error', r.isError && /No asset at/.test(r.text), r.text);
  r = await call('get_object', { target: true });
  check('target of the wrong type → error', r.isError, r.text);
}

async function sectionModify() {
  let r = await call('modify_object', {
    target: 'M3Root/Cube',
    changes: [
      { component: 'M3Thing', property: 'secret', value: 42 },
      { component: 'M3Thing', property: 'offset', value: { x: 1, y: 2, z: 3 } },
      { component: 'M3Thing', property: 'kind', value: 'Fast' },
      { component: 'M3Thing', property: 'mat', value: `${tmpRel}/M3Mat.mat` },
      { component: 'M3Thing', property: 'values', value: [5, 6, 7] },
      { component: 'M3Thing', property: 'tags', value: ['a', 'b'] },
      { component: 'M3Thing', property: 'target', value: { ref: 'M3Root/Enemy' } },
      { component: 'M3Thing', property: 'turn', value: { euler: { x: 0, y: 90, z: 0 } } },
      { property: 'localScale', value: { y: 3 } },
    ],
  });
  check('modify_object: private field, vector, enum, asset ref, arrays, scene ref, quaternion, auto component', !r.isError, r.text);
  check('… replies with the new values', /M3Thing\.secret: 42/.test(r.text) && /M3Thing\.kind: "Fast"/.test(r.text) && /M3Thing\.mat: \{"ref":"Assets\/KenseiM3Tmp\/M3Mat\.mat","type":"Material"\}/.test(r.text) && /M3Thing\.values: \[5,6,7\]/.test(r.text) && /Transform\.m_LocalScale: \{"x":1,"y":3,"z":1\}/.test(r.text) && /"euler":\{"x":0,"y":90,"z":0\}/.test(r.text), r.text);
  r = await cs(`var t = ((GameObject)EditorUtility.EntityIdToObject(${state.ids.cube})).GetComponent<KenseiM3.M3Thing>();
return new { t.Secret, offset = t.offset.ToString("F0"), kind = t.kind.ToString(), mat = t.mat ? AssetDatabase.GetAssetPath(t.mat) : null, values = t.values, tags = t.tags, target = t.target ? t.target.name : null, y = Mathf.RoundToInt(t.turn.eulerAngles.y) };`);
  const v = jsonResult(r);
  check('… the component really holds them', v && v.Secret === 42 && v.offset === '(1, 2, 3)' && v.kind === 'Fast' && v.mat === `${tmpRel}/M3Mat.mat` && JSON.stringify(v.values) === '[5,6,7]' && JSON.stringify(v.tags) === '["a","b"]' && v.target === 'Enemy' && v.y === 90, r.text);

  r = await call('modify_object', {
    target: state.ids.cube,
    changes: [
      { component: 'M3Thing', property: 'secret', value: 1000 },
      { component: 'M3Thing', property: 'kind', value: 'Medium' },
      { component: 'M3Thing', property: 'nothere', value: 1 },
      { component: 'M3Thing', property: 'mat', value: 'M3Root' },
      { component: 'M3Thing', property: 'offset', value: { q: 1 } },
    ],
  });
  check('invalid batch → error naming each bad change', r.isError && /Nothing was changed \(4 of 5/.test(r.text) && /changes\[1\]: kind: expected one of Slow=0, Fast=1, Ludicrous=2/.test(r.text) && /changes\[2\]: M3Thing has no property 'nothere'/.test(r.text) && /changes\[3\]: mat: the field holds a Material/.test(r.text) && /changes\[4\]: offset: unknown member 'q'/.test(r.text), r.text);
  r = await cs(`((GameObject)EditorUtility.EntityIdToObject(${state.ids.cube})).GetComponent<KenseiM3.M3Thing>().Secret`);
  check('… and the valid change in it was not written either', resultOf(r) === '42', r.text);

  r = await call('modify_object', { target: 'M3Root/Cube', changes: [{ component: 'M3Thing', property: 'secret', value: 99 }, { component: 'M3Thing', property: 'values', value: { size: 1 } }] });
  check('modify_object secret=99, values size 1', !r.isError && /secret: 99/.test(r.text) && /values: \[5\]/.test(r.text), r.text);
  r = await cs(`Undo.PerformUndo();
var t = ((GameObject)EditorUtility.EntityIdToObject(${state.ids.cube})).GetComponent<KenseiM3.M3Thing>();
return t.Secret + " " + t.values.Length;`);
  check('Undo.PerformUndo via run_csharp → the whole call is reverted (42, 3 values)', resultOf(r) === '42 3', r.text);

  r = await call('modify_object', { target: 'M3Root/Cube', changes: [{ component: 'GameObject', property: 'm_Layer', value: 'Water' }, { property: 'm_TagString', value: 'Player' }, { property: 'm_IsActive', value: false }] });
  check('GameObject fields: layer by name, tag, active', !r.isError && /GameObject\.m_Layer: 4/.test(r.text) && /m_TagString: "Player"/.test(r.text) && /m_IsActive: false/.test(r.text), r.text);
  r = await cs(`var g = (GameObject)EditorUtility.EntityIdToObject(${state.ids.cube}); return g.layer + " " + g.tag + " " + g.activeSelf;`);
  check('… applied to the GameObject', resultOf(r) === '4 Player False', r.text);
  r = await call('get_hierarchy', { root: 'M3Root', depth: 2 });
  check('… get_hierarchy shows (inactive)', /Cube #-?\d+ .*\(inactive\)/.test(r.text), r.text);
  r = await call('modify_object', { target: 'M3Root/Cube', changes: [{ property: 'm_IsActive', value: true }, { property: 'm_Layer', value: 0 }, { property: 'm_TagString', value: 'Untagged' }] });
  check('GameObject fields restored', !r.isError, r.text);
  r = await call('modify_object', { target: 'M3Root/Cube', changes: [{ property: 'm_Center', value: { x: 1 } }] });
  check('a property only BoxCollider has → found without component', !r.isError && /BoxCollider\.m_Center/.test(r.text), r.text);
  r = await call('modify_object', { target: 'M3Root/Cube', changes: [{ property: 'm_Enabled', value: false }] });
  check('a property several components have → asks for component', r.isError && /several components/.test(r.text), r.text);
  r = await call('modify_object', { target: 'M3Root/Cube', changes: [{ component: 'M3Thing', property: 'secret', value: 1, extra: 1 }] });
  check('a change with an unknown key → error', r.isError && /unknown key/.test(r.text), r.text);
  r = await call('modify_object', { target: 'M3Root/Cube', changes: [] });
  check('no changes → invalid params', r.isError, r.text);
}

async function sectionScriptableObject() {
  const asset = `${tmpRel}/M3Config.asset`;
  let r = await call('get_object', { target: asset });
  check('get_object of a ScriptableObject asset', !r.isError && /^M3Config "M3Config" #-?\d+ — Assets\/KenseiM3Tmp\/M3Config\.asset/.test(r.text) && /^speed: 1$/m.test(r.text) && /^tint: \{"r":1,"g":1,"b":1,"a":1\}$/m.test(r.text), r.text);
  r = await call('modify_object', { target: asset, changes: [{ property: 'speed', value: 7.5 }, { property: 'title', value: 'hello m3' }, { property: 'tint', value: '#00FF00' }, { property: 'range', value: [1, 2] }] });
  check('modify_object on the asset (no component needed)', !r.isError && /M3Config\.speed: 7\.5/.test(r.text) && /not saved: save_assets target="Assets\/KenseiM3Tmp\/M3Config\.asset"/.test(r.text), r.text);
  let disk = readDisk(`${asset}`);
  check('… not saved yet: disk unchanged', /speed: 1\b/.test(disk), disk);
  r = await call('save_assets', { target: asset });
  check('save_assets target=<asset>', !r.isError && /^Saved Assets\/KenseiM3Tmp\/M3Config\.asset$/.test(r.text), r.text);
  r = await call('save_assets', { target: asset });
  check('save_assets again → nothing to save', !r.isError && /no unsaved changes/.test(r.text), r.text);
  disk = readDisk(`${asset}`);
  check('… after save_assets the file has the values', /speed: 7\.5/.test(disk) && /title: hello m3/.test(disk) && /tint: \{r: 0, g: 1, b: 0, a: 1\}/.test(disk) && /range: \{x: 1, y: 2\}/.test(disk), disk);
  r = await call('destroy_object', { target: asset });
  check('destroy_object of an asset → error, asset kept', r.isError && /is an asset/.test(r.text) && existsSync(path.join(project, asset)), r.text);
}

/**
 * Prefab Mode auto-saves every change when the user preference is on (it is in this Editor), which would hide the
 * "unsaved changes" paths. The stage's transient, internal m_TemporarilyDisableAutoSave (Unity 6.3) switches that off
 * for the open stage only (the preference is not touched).
 */
async function disableAutoSave() {
  const r = await cs(`var stage = UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage();
var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
typeof(UnityEditor.SceneManagement.PrefabStage).GetField("m_TemporarilyDisableAutoSave", flags).SetValue(stage, true);
return (bool)typeof(UnityEditor.SceneManagement.PrefabStage).GetProperty("temporarilyDisableAutoSave", flags).GetValue(stage);`);
  return check('Prefab Mode auto-save switched off for this stage', resultOf(r) === 'true', r.text);
}

async function sectionPrefab() {
  const prefabPath = `${tmpRel}/M3Prefab.prefab`;
  let r = await call('open_prefab', { asset: prefabPath });
  check('open_prefab', !r.isError && /Opened Assets\/KenseiM3Tmp\/M3Prefab\.prefab in Prefab Mode; root "M3Prefab"/.test(r.text), r.text);
  await disableAutoSave();
  r = await call('open_prefab', { asset: prefabPath });
  check('open_prefab of the open prefab → already open', !r.isError && /already open/.test(r.text), r.text);
  r = await call('get_hierarchy');
  check('get_hierarchy shows Prefab Mode first, then the scene', /^Prefab Mode: Assets\/KenseiM3Tmp\/M3Prefab\.prefab\nM3Prefab #-?\d+ \[BoxCollider, M3Thing\]\n {2}Muzzle/.test(r.text) && /^Scene Untitled/m.test(r.text), r.text);
  r = await call('get_object', { target: 'M3Prefab/Muzzle' });
  check('paths resolve inside Prefab Mode first', !r.isError && /\(in Prefab Mode of Assets\/KenseiM3Tmp\/M3Prefab\.prefab\)/.test(r.text), r.text);
  r = await call('get_object', { target: 'Untitled:M3Root/M3Prefab/Muzzle' });
  check('scene objects need the SceneName: prefix while Prefab Mode is open — and get it in output', !r.isError && /path: Untitled:M3Root\/M3Prefab\/Muzzle/.test(r.text), r.text);
  r = await call('modify_object', { target: 'M3Prefab/Muzzle', changes: [{ property: 'm_LocalPosition', value: { z: 2 } }] });
  check('modify inside Prefab Mode', !r.isError, r.text);
  r = await call('modify_object', { target: 'M3Prefab', changes: [{ component: 'M3Thing', property: 'secret', value: 7 }] });
  check('modify the prefab root component', !r.isError, r.text);
  r = await call('create_object', { name: 'Barrel' });
  check('create_object in Prefab Mode goes under the prefab root', !r.isError && /Created M3Prefab\/Barrel/.test(r.text), r.text);
  r = await call('get_hierarchy', { depth: 1 });
  check('get_hierarchy marks Prefab Mode modified', /^Prefab Mode: Assets\/KenseiM3Tmp\/M3Prefab\.prefab \(modified\)/.test(r.text), r.text);
  r = await call('open_prefab', { asset: `${tmpRel}/M3Mat.mat` });
  check('open_prefab of a non-prefab → error', r.isError && /not (an editable prefab|a prefab asset)/.test(r.text), r.text);
  r = await call('destroy_object', { target: 'M3Prefab' });
  check('destroy_object of the prefab root in Prefab Mode → error', r.isError && /prefab root/.test(r.text), r.text);
  check('… not saved to disk yet', /secret: 0/.test(readDisk(prefabPath)), short(readDisk(prefabPath), 200));

  r = await call('close_prefab');
  check('close_prefab with unsaved changes → error, no dialog', r.isError && /unsaved changes/.test(r.text), r.text);
  await mainThreadAlive('close_prefab refused');
  r = await call('open_scene', { path: `${tmpRel}/M3Scene.unity` });
  check('open_scene while Prefab Mode is unsaved → error listing it', r.isError && /Prefab Mode Assets\/KenseiM3Tmp\/M3Prefab\.prefab/.test(r.text), r.text);
  r = await call('open_prefab', { asset: prefabPath.replace('M3Prefab', 'M3PrefabOther') });
  check('open_prefab of a missing asset → error', r.isError && /No asset at/.test(r.text), r.text);
  r = await call('save_prefab');
  check('save_prefab', !r.isError && /Saved Assets\/KenseiM3Tmp\/M3Prefab\.prefab/.test(r.text), r.text);
  r = await call('close_prefab');
  check('close_prefab after saving', !r.isError && /Closed Prefab Mode/.test(r.text), r.text);
  r = await call('close_prefab');
  check('close_prefab when none is open → says so', !r.isError && /not open/.test(r.text), r.text);
  r = await call('save_prefab');
  check('save_prefab when none is open → error', r.isError, r.text);

  const disk = readDisk(prefabPath);
  check('on disk: secret 7, Muzzle z=2, Barrel added', /secret: 7/.test(disk) && /m_LocalPosition: \{x: 0, y: 0, z: 2\}/.test(disk) && /m_Name: Barrel/.test(disk), short(disk, 400));
  r = await call('get_object', { target: 'M3Root/M3Prefab', components: ['M3Thing'] });
  check('the scene instance picked up the saved prefab', /^secret: 7$/m.test(r.text), r.text);

  // Discard path
  await call('open_prefab', { asset: prefabPath });
  await disableAutoSave();
  await call('modify_object', { target: 'M3Prefab', changes: [{ component: 'M3Thing', property: 'secret', value: 8 }] });
  r = await call('close_prefab', { discard: true });
  check('close_prefab discard=true', !r.isError && /unsaved changes discarded/.test(r.text), r.text);
  await mainThreadAlive('close_prefab discard');
  check('… disk still has the saved value', /secret: 7/.test(readDisk(prefabPath)), short(readDisk(prefabPath), 200));
  await call('open_prefab', { asset: prefabPath });
  r = await call('close_prefab', { discard: true });
  check('close_prefab discard=true without changes says nothing was discarded', !r.isError && /nothing to discard/.test(r.text) && !/changes discarded/.test(r.text), r.text);
}

async function sectionScenes() {
  const scenePath = `${tmpRel}/M3Scene.unity`;
  let r = await call('open_scene', { path: scenePath });
  check('open_scene single with the modified Untitled scene → error listing it', r.isError && /Unsaved changes in: Untitled \(never saved\)/.test(r.text), r.text);
  await mainThreadAlive('open_scene refused');
  r = await call('open_scene', { path: scenePath, saveDirty: true });
  check('open_scene saveDirty with a never-saved scene → error, nothing opened', r.isError && /never saved/.test(r.text), r.text);
  r = await call('open_scene', { path: scenePath, mode: 'additive' });
  check('open_scene additive next to Untitled → explained error (Unity forbids it)', r.isError && /never-saved scene/.test(r.text), r.text);
  r = await call('open_scene', { path: `${tmpRel}/M3Scen.unity` });
  check('open_scene of a missing scene → error with similar', r.isError && /No scene asset/.test(r.text) && /M3Scene\.unity/.test(r.text), r.text);
  r = await call('save_scene');
  check('save_scene of the never-saved scene → error asking for saveAs, no dialog', r.isError && /saveAs/.test(r.text), r.text);
  r = await call('save_scene', { scene: 'NoSuchScene' });
  check('save_scene of an unknown scene → error', r.isError && /No loaded scene/.test(r.text), r.text);
  r = await call('save_scene', { saveAs: 'Assets/NoSuchFolderKx/x.unity' });
  check('save_scene saveAs into a missing folder → error', r.isError && /does not exist/.test(r.text), r.text);
  await mainThreadAlive('scene refusals');
  r = await cs('UnityEngine.SceneManagement.SceneManager.GetActiveScene().path + "|" + UnityEngine.SceneManagement.SceneManager.sceneCount');
  check('the open scene is unchanged after the refusals', resultOf(r) === '|1', r.text);
}

async function sectionFind() {
  let r = await call('find_objects', { name: 'M3*' });
  check('find_objects glob M3* → M3Root, M3Prefab', !r.isError && /^2 found:/.test(r.text) && /^M3Root #/m.test(r.text) && /^M3Root\/M3Prefab #/m.test(r.text), r.text);
  r = await call('find_objects', { component: 'M3Thing' });
  check('find_objects by component', /^3 found:/.test(r.text) && /M3Root\/Cube #/.test(r.text) && /M3Root\/Enemy #/.test(r.text), r.text);
  r = await call('find_objects', { component: 'Collider', name: 'cube' });
  check('find_objects base component type + name substring (case-insensitive)', /^1 found:\nM3Root\/Cube #/.test(r.text), r.text);
  r = await call('find_objects', { tag: 'MainCamera' });
  check('find_objects by tag', /Main Camera #/.test(r.text), r.text);
  r = await call('find_objects', { layer: 'Default', name: 'Twin', limit: 1 });
  check('find_objects layer + limit → "… 1 more"', /^2 found:/.test(r.text) && /… 1 more/.test(r.text), r.text);
  r = await call('find_objects', {});
  check('find_objects without filters → invalid params', r.isError, r.text);
  r = await call('find_objects', { tag: 'NoSuchTagKx' });
  check('find_objects unknown tag → error', r.isError && /not defined/.test(r.text), r.text);
  r = await call('find_objects', { name: 'zzz-none' });
  check('find_objects no match', !r.isError && /No matching objects/.test(r.text), r.text);
}

async function sectionSelection() {
  let r = await call('set_selection', { targets: ['M3Root/Cube', `${tmpRel}/M3Mat.mat`, state.ids.root] });
  check('set_selection: scene objects and an asset', !r.isError && /^Selected 3/.test(r.text), r.text);
  r = await call('get_selection');
  check('get_selection lists them, active first', /^3 selected:\nM3Root\/Cube #-?\d+ \(active\)/.test(r.text) && /Assets\/KenseiM3Tmp\/M3Mat\.mat \(Material\)/.test(r.text), r.text);
  r = await call('set_selection', { targets: ['M3Root/Cube', 'Nope/Nothing'] });
  check('set_selection with a bad target → error, selection unchanged', r.isError && /targets\[1\]/.test(r.text), r.text);
  r = await call('get_selection');
  check('… still 3 selected', /^3 selected/.test(r.text), r.text);
  r = await call('set_selection', { targets: [] });
  check('set_selection [] clears', !r.isError && /cleared/.test(r.text), r.text);
  r = await call('get_selection');
  check('get_selection → nothing', /Nothing is selected/.test(r.text), r.text);
}

async function sectionRemove() {
  let r = await call('remove_component', { target: 'M3Root/Enemy', component: 'BoxCollider' });
  check('remove_component required by M3Thing → error naming the dependent', r.isError && /M3Thing require/.test(r.text), r.text);
  r = await call('remove_component', { target: 'M3Root/Enemy', component: 'Transform' });
  check('remove_component Transform → error', r.isError, r.text);
  r = await call('remove_component', { target: 'M3Root/Enemy', component: 'Rigidbody' });
  check('remove_component Rigidbody', !r.isError && /components now: Transform, BoxCollider, M3Thing/.test(r.text), r.text);
  r = await call('remove_component', { target: 'M3Root/Enemy', component: 'Rigidbody' });
  check('remove_component of a missing component → error', r.isError, r.text);

  r = await call('destroy_object', { target: 'M3Root/M3Prefab/Muzzle' });
  check('destroy_object inside a prefab instance → explained error', r.isError && /part of the prefab instance/.test(r.text), r.text);
  r = await call('destroy_object', { target: 'M3Root/Enemy' });
  check('destroy_object Enemy', !r.isError && /^Deleted M3Root\/Enemy #/.test(r.text), r.text);
  r = await call('find_objects', { name: 'Enemy' });
  check('… gone', /No matching objects/.test(r.text), r.text);
  r = await cs('Undo.PerformUndo(); return GameObject.Find("M3Root/Enemy") != null;');
  check('… Undo.PerformUndo brings it back', resultOf(r) === 'true', r.text);
  r = await call('destroy_object', { target: `${state.ids.cube}` , extra: 1 });
  check('unknown argument → invalid params', r.isError, r.text);
}

async function sectionPlayMode() {
  let r = await call('set_play_mode', { state: 'play' });
  check('enter Play Mode', !r.isError, r.text);
  r = await call('modify_object', { target: 'Main Camera', changes: [{ component: 'Camera', property: 'm_Depth', value: 5 }] });
  check('modify_object in Play Mode → works, with the "lost" warning', !r.isError && /Play Mode — changes to scene objects are lost/.test(r.text), r.text);
  r = await call('create_object', { name: 'M3PlayTmp' });
  check('create_object in Play Mode → warning', !r.isError && /Play Mode/.test(r.text), r.text);
  r = await call('open_scene', { path: `${tmpRel}/M3Scene.unity` });
  check('open_scene in Play Mode → error', r.isError && /Play Mode/.test(r.text), r.text);
  r = await call('save_scene');
  check('save_scene in Play Mode → error', r.isError && /Play Mode/.test(r.text), r.text);
  r = await call('set_play_mode', { state: 'stop' });
  check('exit Play Mode', !r.isError, r.text);
  r = await cs('Camera.main.depth + " " + (GameObject.Find("M3PlayTmp") == null)');
  check('… Play Mode changes are gone', resultOf(r) === '-1 True', r.text);
}

async function sectionCleanup() {
  let r = await call('close_prefab', { discard: true });
  if (!/not open/.test(r.text)) note('cleanup: Prefab Mode was still open', r.text);
  await call('set_selection', { targets: [] });
  if (state.group != null) {
    r = await cs(`Undo.RevertAllDownToGroup(${state.group});
var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
return new { path = scene.path, name = scene.name, dirty = scene.isDirty, count = UnityEngine.SceneManagement.SceneManager.sceneCount,
  roots = scene.GetRootGameObjects().Select(g => g.name).ToArray() };`);
    const after = jsonResult(r);
    check('cleanup: undo back to the start → the scene is the original one, clean, same roots',
      after && state.scene && after.path === state.scene.path && after.dirty === false && after.count === 1 && JSON.stringify(after.roots) === JSON.stringify(state.scene.roots), r.text);
  }
  r = await cs(`AssetDatabase.DeleteAsset("${tmpRel}")`);
  if (existsSync(tmpDir)) {
    rmSync(tmpDir, { recursive: true, force: true });
    rmSync(`${tmpDir}.meta`, { force: true });
  }
  r = await call('recompile', {});
  check('cleanup: recompile without the temp scripts', !r.isError && /^OK/.test(r.text), r.text.split('\n')[0]);
  await call('wait_ready', { timeoutMs: 120_000 });
  check('cleanup: Assets/KenseiM3Tmp removed', !existsSync(tmpDir) && !existsSync(`${tmpDir}.meta`));
  if (!hadSceneTemplateSettings) rmSync(sceneTemplateSettings, { force: true });
  r = await cs(`var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene(); return scene.path + "|" + scene.isDirty + "|" + EditorApplication.isPlaying + "|" + EditorUtility.scriptCompilationFailed;`);
  check('cleanup: Edit Mode, clean compile, same clean scene', resultOf(r) === `${state.scene?.path ?? ''}|False|False|False`, r.text);
}

// ---------------------------------------------------------------- main

async function adhoc(tool, json) {
  await client.connect(transport);
  const r = await call(tool, json ? JSON.parse(json) : {});
  console.log(JSON.stringify({ isError: r.isError, ms: r.ms, content: r.content?.map((c) => (c.type === 'text' ? c.text : `<${c.type} ${c.mimeType}>`)), thrown: r.thrown?.message }, null, 2));
  await client.close();
}

async function main() {
  await client.connect(transport);
  const ready = await call('wait_ready', { timeoutMs: 60_000 });
  if (ready.isError) throw new Error(`Unity not ready: ${ready.text}`);
  const p = await ping();
  if (p?.isPlaying) await call('set_play_mode', { state: 'stop' });
  const { tools } = await client.listTools();
  const m3 = ['get_hierarchy', 'find_objects', 'get_object', 'modify_object', 'create_object', 'instantiate_prefab', 'destroy_object',
    'set_parent', 'add_component', 'remove_component', 'open_scene', 'save_scene', 'open_prefab', 'close_prefab', 'save_prefab',
    'save_assets', 'find_assets', 'get_selection', 'set_selection'];
  const missing = m3.filter((n) => !tools.some((t) => t.name === n));
  check('all M3 tools are listed', missing.length === 0, missing.join(', '));
  const readOnly = tools.filter((t) => m3.includes(t.name) && t.annotations?.readOnlyHint).map((t) => t.name).sort();
  check('read-only hints on the reading tools', JSON.stringify(readOnly) === JSON.stringify(['find_assets', 'find_objects', 'get_hierarchy', 'get_object', 'get_selection']), readOnly.join(', '));
  try {
    await section('playmode', sectionPlayMode); // first: nothing of ours exists yet, Play Mode cannot disturb the undo history
    await section('setup', sectionSetup, true);
    await section('assets', sectionAssets);
    await section('build', sectionBuild);
    await section('read', sectionRead);
    await section('modify', sectionModify);
    await section('so', sectionScriptableObject);
    await section('prefab', sectionPrefab);
    await section('scenes', sectionScenes);
    await section('find', sectionFind);
    await section('selection', sectionSelection);
    await section('remove', sectionRemove);
  } finally {
    await section('cleanup', sectionCleanup, true);
    const fin = await ping();
    console.log(`${elapsed()} final ping: ${JSON.stringify(fin)}`);
    await client.close();
  }
  const fails = results.filter((x) => !x.ok);
  console.log(`\n${results.filter((x) => x.ok && !x.note).length} passed, ${fails.length} failed, ${results.filter((x) => x.note).length} notes`);
  for (const f of fails) console.log(`FAIL ${f.name} — ${short(f.detail, 600)}`);
  process.exitCode = fails.length ? 1 : 0;
}

if (process.argv[2] === 'call') await adhoc(process.argv[3], process.argv[4]);
else await main();
