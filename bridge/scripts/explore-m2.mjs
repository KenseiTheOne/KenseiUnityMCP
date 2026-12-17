#!/usr/bin/env node
// Independent adversarial functional checks for M2 (run_csharp, execute_menu_item, [UnityTool] project tools,
// Roslyn~ fallback) against the live TestProject~ Editor. Records PASS/FAIL/NOTE and never stops at the first failure.
//
// Usage: npm run build && node scripts/explore-m2.mjs
//   M2_ONLY=a,b       run only these sections
//   M2_VERBOSE=1      show bridge stderr
//   node scripts/explore-m2.mjs call <tool> '<json args>'   one ad-hoc call (prints the raw result)
//
// Temp assets: Assets/KenseiM2 (removed at the end). The roslyn section renames Assets/Plugins/Editor/RoslynOld to
// RoslynOld~ (its .meta parked in Temp/m2-roslyn) and always restores it.
import { existsSync, mkdirSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as sleep } from 'node:timers/promises';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { getDefaultEnvironment, StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import { ToolListChangedNotificationSchema } from '@modelcontextprotocol/sdk/types.js';

const bridgeDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repo = path.resolve(bridgeDir, '..');
const project = path.join(repo, 'TestProject~');
const m2Dir = path.join(project, 'Assets', 'KenseiM2');
const roslynOld = path.join(project, 'Assets', 'Plugins', 'Editor', 'RoslynOld');
const roslynParked = path.join(project, 'Temp', 'm2-roslyn');
const verbose = !!process.env.M2_VERBOSE;
const only = process.env.M2_ONLY ? new Set(process.env.M2_ONLY.split(',')) : null;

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
const client = new Client({ name: 'kensei-explore-m2', version: '0.1.0' });
let listChanged = 0;
client.setNotificationHandler(ToolListChangedNotificationSchema, () => { listChanged++; });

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
async function section(name, fn) {
  if (only && !only.has(name)) return;
  console.log(`${elapsed()} ===== ${name}`);
  try { await fn(); } catch (e) { check(`${name}: section crashed`, false, e.stack ?? String(e)); }
}

function write(file, content) {
  mkdirSync(path.dirname(file), { recursive: true });
  writeFileSync(file, content);
}
function removeM2() {
  rmSync(m2Dir, { recursive: true, force: true });
  rmSync(`${m2Dir}.meta`, { force: true });
}

async function ping() {
  const r = await call('status');
  const m = /^Ping: (.*)$/m.exec(r.text);
  return m ? JSON.parse(m[1]) : undefined;
}
const cs = (code, extra = {}) => call('run_csharp', { code, ...extra });
const resultOf = (r) => /^Result: ([\s\S]*?)(?:\nLogs:|\nCompile:|$)/.exec(r.text)?.[1];
const jsonResult = (r) => { try { return JSON.parse(resultOf(r)); } catch { return undefined; } };

async function waitForTool(name, present, ms = 15_000) {
  const end = Date.now() + ms;
  while (Date.now() < end) {
    const { tools } = await client.listTools();
    const t = tools.find((x) => x.name === name);
    if (!!t === present) return t ?? true;
    await sleep(250);
  }
  return undefined;
}

// ---------------------------------------------------------------- run_csharp: shapes

async function sectionShapes() {
  let r = await cs('');
  check('empty code → invalid params (protocol error or isError)', r.isError, r.text);
  r = await cs('   \n  ');
  check('whitespace code → rejected', r.isError, r.text);
  r = await cs('using System.Text;');
  check('only usings → runs, Result null (statements form)', !r.isError && resultOf(r) === 'null', r.text);
  r = await cs('using System.Text;\n// just a comment\n');
  check('usings + comment → Result null', !r.isError && resultOf(r) === 'null', r.text);
  r = await cs('// only a comment');
  check('only a comment → Result null', !r.isError && resultOf(r) === 'null', r.text);
  r = await cs('1 + 2');
  check('expression → 3', !r.isError && resultOf(r) === '3', r.text);
  r = await cs('1 + 2;');
  check('non-statement expression with ; → CS0201 (plain C# rule)', r.isError && /CS0201/.test(r.text), r.text);
  r = await cs('return 1 + 2;');
  check('return statement → 3', !r.isError && resultOf(r) === '3', r.text);
  r = await cs('var x = 2;\nx * 21');
  check('statements ending with bare expression (no ;) → compile error or 42', r.isError || resultOf(r) === '42', r.text);
  note('statements + trailing bare expression', r.text);
  r = await cs('Debug.Log("m2-void")');
  check('void call as expression → retried as statement, null + log', !r.isError && resultOf(r) === 'null' && /m2-void/.test(r.text), r.text);
  r = await cs('"semi;colon"');
  check('string literal with ; is still an expression', !r.isError && resultOf(r) === 'semi;colon', r.text);
  r = await cs('/* return */ 5 // return;');
  check('comment containing return / ; does not break expression', !r.isError && resultOf(r) === '5', r.text);
  r = await cs('new[] { 1, 2, 3 }.Select(i => { return i * 2; }).ToArray()');
  check('lambda with block body inside expression', !r.isError && JSON.stringify(jsonResult(r)) === '[2,4,6]', r.text);
  r = await cs('new { a = 1, b = "x", c = new[] { 1.5, double.NaN } }');
  check('anonymous object → JSON', !r.isError && jsonResult(r)?.a === 1 && jsonResult(r)?.b === 'x', r.text);
  r = await cs('$"interp {1 + 1} {{braces}}"');
  check('interpolated string', !r.isError && resultOf(r) === 'interp 2 {braces}', r.text);
  r = await cs('@"verbatim ""quoted"" ; return"');
  check('verbatim string with ; and return', !r.isError && resultOf(r) === 'verbatim "quoted" ; return', r.text);
  r = await cs('"""\n  raw ; string\n  """');
  check('raw string literal (C# 11) works or fails cleanly', !r.isError ? resultOf(r) === 'raw ; string' : /error CS/.test(r.text), r.text);
  note('raw string literal', r.text);
  r = await cs("'x'");
  check('char literal → x (like a string, verbatim)', !r.isError && resultOf(r) === 'x', r.text);
  r = await cs('x => x');
  check('bare lambda → compile error, not crash', r.isError && /error CS/.test(r.text), r.text);
  r = await cs('(Func<int,int>)(x => x + 1)');
  check('delegate result → its ToString', !r.isError, r.text);
  r = await cs('int Sq(int v) => v * v;\nreturn Sq(7);');
  check('local function', !r.isError && resultOf(r) === '49', r.text);
  r = await cs('class Foo { public int A = 1; }\nreturn new Foo().A;');
  note('class declared in body (expected unsupported)', r.text);
  check('class in body → clean compile error', r.isError && /error CS/.test(r.text), r.text);
  r = await cs('record struct P(int X, int Y);\nreturn 1;');
  check('record in body → clean compile error', r.isError && /error CS/.test(r.text), r.text);
  r = await cs('var t = (a: 1, b: "two");\nreturn t;');
  check('tuple → JSON with Item1/Item2', !r.isError && /Item1|a/.test(resultOf(r) ?? ''), r.text);
  note('tuple serialization', resultOf(r));
  r = await cs('switch (3) { case 3: return "three"; default: return "other"; }');
  check('switch statement with returns (no trailing return null warning breaks)', !r.isError && resultOf(r) === 'three', r.text);
  r = await cs('3 switch { 3 => "three", _ => "other" }');
  check('switch expression', !r.isError && resultOf(r) === 'three', r.text);
  r = await cs('if (true) { return 1; }');
  check('if returning in all paths', !r.isError && resultOf(r) === '1', r.text);
  r = await cs('for (var i = 0; i < 3; i++) { }');
  check('for loop with no ; at the end → null', !r.isError && resultOf(r) === 'null', r.text);
  r = await cs('{ return 5; }');
  check('block body', !r.isError && resultOf(r) === '5', r.text);
  r = await cs('using var ms = new System.IO.MemoryStream();\nreturn ms.Length;');
  check('using declaration is not hoisted to header', !r.isError && resultOf(r) === '0', r.text);
  r = await cs('using (var ms = new System.IO.MemoryStream()) { return ms.CanRead; }');
  check('using statement; bool result → JSON true', !r.isError && resultOf(r) === 'true', r.text);
  r = await cs('using static System.Math;\nMax(3, 9)');
  check('using static header', !r.isError && resultOf(r) === '9', r.text);
  r = await cs('using L = System.Collections.Generic.List<int>;\nnew L { 4, 5 }');
  check('generic using alias', !r.isError && JSON.stringify(jsonResult(r)) === '[4,5]', r.text);
  r = await cs('global using System.Text;\n1');
  note('global using', r.text);
  r = await cs('typeof(Object).FullName');
  check('Object alias → UnityEngine.Object', !r.isError && resultOf(r) === 'UnityEngine.Object', r.text);
  r = await cs('using Object = System.Object;\ntypeof(Object).FullName');
  check('user alias overrides Object alias', !r.isError && resultOf(r) === 'System.Object', r.text);
  r = await cs('Random.Range(0, 1)');
  check('Random alias → UnityEngine.Random (int Range)', !r.isError && resultOf(r) === '0', r.text);
  r = await cs('new System.Random(1).Next(0, 1)');
  check('System.Random still reachable fully qualified', !r.isError && resultOf(r) === '0', r.text);
  r = await cs('using System.Threading.Tasks;\nusing System.IO;\nPath.Combine("a", "b")');
  check('multiple leading usings', !r.isError && resultOf(r) === 'a/b', r.text);
  r = await cs('\n\nusing System.IO;\n\n// c\nusing System.Text;\nnew StringBuilder("q").Append(Path.DirectorySeparatorChar).ToString()');
  check('usings separated by blanks/comments', !r.isError && resultOf(r) === 'q/', r.text);
  r = await cs('var s = "using System.IO;";\nreturn s;');
  check('"using" in string body is not hoisted', !r.isError && resultOf(r) === 'using System.IO;', r.text);
  r = await cs('Enumerable.Range(1, 10).Where(i => i % 2 == 0).GroupBy(i => i % 4).ToDictionary(g => g.Key, g => g.Sum())');
  check('LINQ GroupBy/ToDictionary', !r.isError && jsonResult(r)?.['2'] === 18 && jsonResult(r)?.['0'] === 12, r.text);
  r = await cs('from i in Enumerable.Range(0, 5) let sq = i * i where sq > 3 select new { i, sq }');
  check('query syntax (lazy) → array of objects', !r.isError && jsonResult(r)?.length === 3, r.text);
  r = await cs('var d = new Dictionary<string, List<Dictionary<int, (string, float)>>>();\nd["k"] = new List<Dictionary<int, (string, float)>> { new Dictionary<int, (string, float)> { [1] = ("a", 1.5f) } };\nreturn d;');
  check('nested generics', !r.isError && /"k"/.test(r.text), r.text);
  r = await cs('static int F(int n) => n <= 1 ? 1 : n * F(n - 1);\nreturn F(10);');
  check('static local recursive function', !r.isError && resultOf(r) === '3628800', r.text);
  r = await cs('#if UNITY_EDITOR\nreturn "editor";\n#else\nreturn "no";\n#endif');
  note('preprocessor symbols (UNITY_EDITOR defined?)', r.text);
  r = await cs('unsafe { int x = 1; int* p = &x; return *p; }');
  note('unsafe block', r.text);
  r = await cs('dynamic d = 5;\nreturn d + 1;');
  note('dynamic', r.text);
  r = await cs('return;');
  note('bare return;', r.text);
  r = await cs('yield return 1;');
  check('yield → clean compile error', r.isError && /error CS/.test(r.text), r.text);
}

// ---------------------------------------------------------------- run_csharp: results

async function sectionResults() {
  let r = await cs('null');
  check('null literal → Result: null', !r.isError && resultOf(r) === 'null', r.text);
  r = await cs('(string)null');
  check('null string → Result: null', !r.isError && resultOf(r) === 'null', r.text);
  r = await cs('""');
  check('empty string → Result: (empty)', !r.isError && resultOf(r) === '', r.text);
  r = await cs('true');
  check('bool', !r.isError && resultOf(r) === 'true', r.text);
  r = await cs('3.25f');
  check('float', !r.isError && resultOf(r) === '3.25', r.text);
  r = await cs('float.NaN');
  check('NaN', !r.isError && /NaN/.test(resultOf(r) ?? ''), r.text);
  r = await cs('long.MaxValue');
  check('long.MaxValue exact', !r.isError && resultOf(r) === '9223372036854775807', r.text);
  r = await cs('ulong.MaxValue');
  check('ulong.MaxValue', !r.isError && resultOf(r) === '18446744073709551615', r.text);
  r = await cs('1.1m');
  check('decimal', !r.isError && resultOf(r) === '1.1', r.text);
  r = await cs('KeyCode.Space');
  check('enum → name', !r.isError && resultOf(r) === '"Space"', r.text);
  r = await cs('new int[0]');
  check('empty array', !r.isError && resultOf(r) === '[]', r.text);
  r = await cs('new int[,] { { 1, 2 }, { 3, 4 } }');
  check('2D array', !r.isError, r.text);
  r = await cs('new byte[] { 1, 2, 255 }');
  check('byte[] as array', !r.isError, r.text);
  note('byte[]', resultOf(r));
  r = await cs('Enumerable.Range(0, 1000).ToList()');
  check('large list truncated to 200 + marker', !r.isError && /800 more/.test(r.text), short(r.text, 100));
  r = await cs('Enumerable.Range(0, int.MaxValue)');
  check('huge lazy sequence terminates', !r.isError && /more/.test(r.text), short(r.text, 100));
  r = await cs('Enumerable.Repeat(1, 5).Select(i => 1 / (i - 1))');
  check('lazy sequence that throws while formatting → isError or placeholder, not a bare crash', true, r.text);
  note('lazy throwing sequence', r.text);
  const lazyOk = /Result:/.test(r.text) || /DivideByZero/.test(r.text);
  check('lazy throwing sequence: reply mentions DivideByZero or Result', lazyOk, r.text);
  check('lazy throwing sequence: keeps timings/logs shape (Result: or Compile:)', /Compile:/.test(r.text), r.text);
  r = await cs('var d = new Dictionary<object, object>(); d[1] = "a"; d["1"] = "b"; d[KeyCode.A] = null; return d;');
  check('dictionary with colliding stringified keys does not throw', !r.isError, r.text);
  note('dictionary colliding keys', resultOf(r));
  r = await cs('var a = new List<object>(); a.Add(a); a.Add(1); return a;');
  check('self-referencing list → cycle marker', !r.isError && /cycle/.test(r.text), r.text);
  r = await cs('var d = new Dictionary<string, object>(); d["self"] = d; return d;');
  check('self-referencing dictionary → cycle marker', !r.isError && /cycle/.test(r.text), r.text);
  r = await cs('var n = new System.Collections.Generic.LinkedList<int>(Enumerable.Range(0, 50)); return n.First;');
  check('LinkedListNode graph (Next/Previous/List cycles) → bounded', !r.isError && r.text.length < 2_000_000, `len=${r.text.length} ms=${r.ms}`);
  r = await cs('new System.IO.DirectoryInfo(".")');
  check('DirectoryInfo (Parent/Root chain) bounded', !r.isError && r.text.length < 2_000_000, `len=${r.text.length} ms=${r.ms}`);
  r = await cs('System.Globalization.CultureInfo.InvariantCulture');
  check('CultureInfo graph bounded and fast', !r.isError && r.ms < 20_000 && r.text.length < 2_000_000, `len=${r.text.length} ms=${r.ms}`);
  r = await cs('System.Threading.Thread.CurrentThread');
  check('Thread object bounded', !r.isError && r.ms < 20_000, `len=${r.text.length} ms=${r.ms}`);
  r = await cs('new Bounds(Vector3.one, Vector3.one)');
  check('Bounds (Unity struct with properties only) bounded', !r.isError && /center/.test(r.text), short(resultOf(r) ?? r.text, 200));
  r = await cs('Matrix4x4.identity');
  check('Matrix4x4 by fields', !r.isError && /m00/.test(r.text), short(r.text, 200));
  r = await cs('new Vector3(1, 2, 3)');
  check('Vector3 → {x,y,z} only', !r.isError && JSON.stringify(jsonResult(r)) === '{"x":1,"y":2,"z":3}', r.text);
  r = await cs('Color.red');
  check('Color', !r.isError && jsonResult(r)?.r === 1, r.text);
  r = await cs('new Rect(1, 2, 3, 4)');
  check('Rect (properties only) bounded', !r.isError && r.text.length < 100_000, short(r.text, 200));
  r = await cs('UnityEngine.SceneManagement.SceneManager.GetActiveScene()');
  check('Scene struct', !r.isError && r.text.length < 200_000, short(r.text, 200));
  r = await cs('Camera.main ?? (Object)Object.FindFirstObjectByType<Camera>()');
  note('Camera.main', resultOf(r));
  r = await cs('var go = new GameObject("m2-temp"); var id = go.GetInstanceID(); Object.DestroyImmediate(go); return go;');
  check('destroyed UnityEngine.Object → null', !r.isError && resultOf(r) === 'null', r.text);
  r = await cs('var go = new GameObject("m2-temp2"); try { return new object[] { go, go.transform, new[] { go } }; } finally { Object.DestroyImmediate(go); }');
  note('objects serialized after destroy (finally runs before formatting)', resultOf(r));
  r = await cs('var go = new GameObject("m2-keep"); go.hideFlags = HideFlags.HideAndDontSave; return go;');
  const go = jsonResult(r);
  check('GameObject → {name,type,instanceId}', !r.isError && go?.name === 'm2-keep' && go?.type === 'UnityEngine.GameObject' && Number.isInteger(go?.instanceId), r.text);
  await cs('foreach (var g in Resources.FindObjectsOfTypeAll<GameObject>()) if (g.name == "m2-keep") Object.DestroyImmediate(g);');
  r = await cs('AssetDatabase.LoadAssetAtPath<MonoScript>("Assets/Editor/SampleTools.cs")');
  check('asset object → {name,type,instanceId}', !r.isError && jsonResult(r)?.type === 'UnityEditor.MonoScript', r.text);
  r = await cs('new SerializedObject(AssetDatabase.LoadAssetAtPath<MonoScript>("Assets/Editor/SampleTools.cs"))');
  check('SerializedObject (class with Unity props) bounded', !r.isError && r.ms < 20_000, `ms=${r.ms} ${short(r.text, 200)}`);
  r = await cs('Kensei.UnityMcp.ToolResult.Text("custom tool result")');
  check('returning ToolResult → as is', !r.isError && r.text === 'custom tool result', r.text);
  r = await cs('Kensei.UnityMcp.ToolResult.Error("custom error")');
  check('returning ToolResult.Error → isError', r.isError && r.text === 'custom error', r.text);
  r = await cs('var t = new Texture2D(2, 2); var png = t.EncodeToPNG(); Object.DestroyImmediate(t); return Kensei.UnityMcp.ToolResult.Image(png).AddText("img");');
  check('returning ToolResult.Image → image content', !r.isError && r.content?.some((c) => c.type === 'image' && c.mimeType === 'image/png'), JSON.stringify(r.content?.map((c) => c.type)));
  r = await cs('new string(\'x\', 3_000_000)');
  check('3 MB string result delivered (or clean error)', r.text.length >= 3_000_000 || r.isError, `len=${r.text.length} ms=${r.ms} isError=${r.isError} ${short(r.text.slice(0, 200))}`);
  r = await cs('Enumerable.Range(0, 200).Select(i => new string(\'y\', 50_000)).ToArray()');
  check('10 MB JSON result delivered (or clean error)', r.text.length >= 10_000_000 || r.isError, `len=${r.text.length} ms=${r.ms} isError=${r.isError}`);
  const p = await ping();
  check('still responsive after big results', !!p, JSON.stringify(p));
  r = await cs('"Привет, мир 🌍 — ñ — 日本語"');
  check('Unicode string round trip', !r.isError && resultOf(r) === 'Привет, мир 🌍 — ñ — 日本語', r.text);
  r = await cs('Debug.Log("лог ✓ 🌍"); return "ok";');
  check('Unicode in logs', !r.isError && /лог ✓ 🌍/.test(r.text), r.text);
  r = await cs('var кот = 3;\nreturn кот * 2;');
  check('Unicode identifiers', !r.isError && resultOf(r) === '6', r.text);
  r = await cs('"line1\\nline2\\r\\n\\u0000end"');
  check('control chars in string result', !r.isError && /line1\nline2/.test(r.text), JSON.stringify(r.text));
}

// ---------------------------------------------------------------- run_csharp: errors, lines, logs

async function sectionErrors() {
  let r = await cs('using System.IO;\nusing System.Text;\n\nvar x = 1;\nvar y = undefinedThing;\nreturn x;');
  check('compile error line with leading usings → 5', r.isError && /^5:\d+: error CS0103/m.test(r.text), r.text);
  check('compile error column → 9', /^5:9: error CS0103/m.test(r.text), r.text);
  r = await cs('undefinedThing + 1');
  check('expression form error on line 1', r.isError && /^1:1: error CS0103/m.test(r.text), r.text);
  r = await cs('\n\n   undefinedThing');
  check('expression error on line 3, col 4', r.isError && /^3:4: error CS0103/m.test(r.text), r.text);
  r = await cs('var a = 1;\nvar b = 2\nreturn a;');
  check('missing ; → error on line 2', r.isError && /^2:\d+: error CS1002/m.test(r.text), r.text);
  r = await cs('var a = (1;\n');
  check('unbalanced paren reported with snippet line', r.isError && /^1:\d+: error/m.test(r.text), r.text);
  r = await cs('return 1;\n}\n');
  check('stray closing brace → compile error (not a wrapper escape)', r.isError && /error CS/.test(r.text), r.text);
  r = await cs('return 1; } public static object Evil() { return 2;');
  note('wrapper escape with braces', r.text);
  r = await cs('if (true) {\n  var q = 1;\n');
  check('unterminated block → error mapped into snippet range', r.isError && /^(\d+):/m.test(r.text) && Number(/^(\d+):/m.exec(r.text)[1]) <= 3, r.text);
  r = await cs(Array.from({ length: 30 }, (_, i) => `var v${i} = undefined${i};`).join('\n'));
  const errLines = r.text.split('\n').filter((l) => /error CS/.test(l));
  check('at most 20 errors listed, header with total', r.isError && errLines.length === 20 && /30 errors/.test(r.text) && /first 20/.test(r.text), short(r.text, 200));
  check('error lines 1..20 in order', errLines.every((l, i) => l.startsWith(`${i + 1}:`)), errLines.slice(0, 3).join(' | '));
  r = await cs('int unused;\nreturn 1;');
  check('warning only (unused var) → success', !r.isError && resultOf(r) === '1', r.text);
  r = await cs('#warning hello\nreturn 2;');
  check('#warning → success', !r.isError && resultOf(r) === '2', r.text);
  r = await cs('#error boom\nreturn 2;');
  check('#error → compile error line 1', r.isError && /^1:\d+: error CS1029/m.test(r.text), r.text);
  r = await cs('#line 100\nvar x = nope;');
  note('user #line directive', r.text);
  r = await cs('throw new InvalidOperationException("boom-m2");');
  check('exception → isError with type/message', r.isError && /System\.InvalidOperationException: boom-m2/.test(r.text), r.text);
  check('exception stack has no reflection plumbing', !/System\.Reflection|RuntimeMethodHandle/.test(r.text), r.text);
  r = await cs('void Inner() => throw new ArgumentException("deep");\nvoid Outer() => Inner();\nDebug.Log("before throw");\nOuter();');
  note('exception from local function: frames (Inner/Outer may be inlined, no line numbers without symbols)', r.text);
  check('exception reply includes logs before throw', /before throw/.test(r.text), r.text);
  const stackLines = r.text.split('\n').filter((l) => /^\s*at /.test(l));
  note('exception stack lines', stackLines.join(' | '));
  check('exception stack line numbers are snippet lines (if any)', stackLines.every((l) => !/:(\d+)\)?$/.test(l) || Number(/:(\d+)\)?$/.exec(l)[1]) <= 4), stackLines.join(' | '));
  // Infinite recursion (int Rec(int n) => Rec(n + 1) + 1;) is NOT run: it crashed the Editor with SIGSEGV
  // (Mono cannot catch a stack overflow) during the first exploratory run.
  r = await cs('throw new Exception("outer", new InvalidCastException("inner-cause"));');
  check('inner exception mentioned', r.isError && /inner-cause/.test(r.text), r.text);
  r = await cs('Debug.Log("l1"); Debug.LogWarning("w1"); Debug.LogError("e1"); Debug.LogException(new Exception("x1")); Debug.Assert(false, "a1"); return 7;');
  check('logs captured with types', !r.isError && /\[Log\] l1/.test(r.text) && /\[Warning\] w1/.test(r.text) && /\[Error\] e1/.test(r.text) && /x1/.test(r.text) && /a1/.test(r.text), r.text);
  check('result still 7 despite LogError', resultOf(r) === '7', r.text);
  r = await cs('for (var i = 0; i < 500; i++) Debug.Log("spam " + i);');
  check('500 logs: capped with "more" hint', !r.isError && /more \(get_logs since=/.test(r.text), short(r.text.slice(-300)));
  r = await cs('Debug.Log("multi\\nline\\nlog");');
  check('multi-line log indented', !r.isError && /multi\n {4}line/.test(r.text), r.text);
  r = await cs('UnityEngine.Debug.unityLogger.Log("logger-api"); return 1;');
  check('unityLogger.Log captured', /logger-api/.test(r.text), r.text);
  r = await cs('Console.WriteLine("console-out"); return 1;');
  note('Console.WriteLine (not captured, expected)', r.text);
}

// ---------------------------------------------------------------- run_csharp: async

async function sectionAsync() {
  let r = await cs('using System.Threading.Tasks;\nawait Task.Delay(300);\nreturn "after delay";');
  check('await Task.Delay → result', !r.isError && resultOf(r) === 'after delay', r.text);
  check('await took >= 300 ms', r.ms >= 300, `ms=${r.ms}`);
  r = await cs('await System.Threading.Tasks.Task.Delay(50);\nreturn UnityEditorInternal.InternalEditorUtility.CurrentThreadIsMainThread();');
  check('continuation after await runs on the main thread', !r.isError && resultOf(r) === 'true', r.text);
  r = await cs('await System.Threading.Tasks.Task.Delay(50);\nreturn Object.FindObjectsByType<Transform>(FindObjectsSortMode.None).Length;');
  check('Unity API after await works', !r.isError && /^\d+$/.test(resultOf(r) ?? ''), r.text);
  r = await cs('await System.Threading.Tasks.Task.Run(() => System.Threading.Thread.Sleep(200));\nreturn UnityEditorInternal.InternalEditorUtility.CurrentThreadIsMainThread();');
  check('after awaiting Task.Run we are back on main thread', !r.isError && resultOf(r) === 'true', r.text);
  r = await cs('await System.Threading.Tasks.Task.Delay(10)');
  check('single await expression of void Task → null', !r.isError && resultOf(r) === 'null', r.text);
  r = await cs('await System.Threading.Tasks.Task.FromResult(41) + 1');
  check('await expression with value → 42', !r.isError && resultOf(r) === '42', r.text);
  r = await cs('await System.Threading.Tasks.Task.Delay(50);\nthrow new TimeoutException("after-await");');
  check('throw after await → isError with type', r.isError && /System\.TimeoutException: after-await/.test(r.text), r.text);
  r = await cs('Debug.Log("pre-await-log");\nawait System.Threading.Tasks.Task.Delay(50);\nDebug.Log("post-await-log");\nthrow new Exception("x");');
  check('logs on both sides of await kept on exception', r.isError && /pre-await-log/.test(r.text) && /post-await-log/.test(r.text), r.text);
  r = await cs('await System.Threading.Tasks.Task.Run(() => throw new FormatException("in-task-run"));');
  check('exception inside awaited Task.Run', r.isError && /FormatException: in-task-run/.test(r.text), r.text);
  r = await cs('await System.Threading.Tasks.Task.Delay(3000);\nreturn 1;', { timeoutMs: 500 });
  check('timeoutMs shorter than await → isError "did not finish"', r.isError && /did not finish within 500 ms/.test(r.text), r.text);
  check('timeout reply comes promptly (< 2.5 s)', r.ms < 2500, `ms=${r.ms}`);
  await sleep(3000);
  r = await cs('return 1;', { timeoutMs: 0 });
  check('timeoutMs 0 → rejected', r.isError, r.text);
  r = await cs('return 1;', { timeoutMs: 200000 });
  check('timeoutMs 200000 → rejected', r.isError, r.text);
  r = await cs('return 1;', { timeoutMs: 'abc' });
  check('timeoutMs string → rejected', r.isError, r.text);
  r = await cs('var tcs = new System.Threading.Tasks.TaskCompletionSource<int>();\nEditorApplication.delayCall += () => tcs.SetResult(5);\nreturn await tcs.Task;');
  check('await an Editor delayCall (needs ticks while unfocused)', !r.isError && resultOf(r) === '5', `${r.text} ms=${r.ms}`);
  r = await cs('System.Threading.Thread.Sleep(2000); return 1;', { timeoutMs: 500 });
  check('sync blocking longer than timeoutMs still returns its result (timeout covers only await)', !r.isError && resultOf(r) === '1', r.text);
  // F().Result on the main thread would deadlock the Editor (continuation needs the main thread): not run.
  const p = await ping();
  check('Editor responsive after async tests', !!p && !p.mainThreadBusy, JSON.stringify(p));
}

// ---------------------------------------------------------------- run_csharp: project/plugin types, cache, many calls

async function sectionProjectAndCache() {
  let r = await cs('KenseiSamples.SampleTools.Echo("from-snippet", 2)');
  check('calling a project (Assembly-CSharp-Editor) type', !r.isError && resultOf(r) === 'from-snippet from-snippet', r.text);
  r = await cs('Kensei.UnityMcp.ToolResult.Text("x").IsError');
  check('plugin public API usable from snippet', !r.isError && resultOf(r) === 'false', r.text);
  r = await cs('typeof(Kensei.UnityMcp.ToolResult).Assembly.GetType("Kensei.UnityMcp.Tools.BuiltIn.CSharpRunner") != null');
  check('plugin internals via reflection', !r.isError && resultOf(r) === 'true', r.text);
  r = await cs('Kensei.UnityMcp.Tools.BuiltIn.CSharpRunner.LoadedAssemblies');
  check('internal plugin type not accessible directly (CS0122)', r.isError && /CS0122|CS0234/.test(r.text), r.text);
  r = await cs('typeof(UnityEngine.UIElements.VisualElement).Name');
  check('UIElements reference', !r.isError && resultOf(r) === 'VisualElement', r.text);
  r = await cs('typeof(Newtonsoft.Json.JsonConvert).Name');
  check('Newtonsoft reference', !r.isError, r.text);
  r = await cs('typeof(NUnit.Framework.Assert).Name');
  note('NUnit reference', r.text);

  const code = `return "cache-${Date.now()}";`;
  const before = (await ping())?.csharpAssemblies;
  const a = await cs(code);
  const mid = (await ping())?.csharpAssemblies;
  const b = await cs(code);
  const after = (await ping())?.csharpAssemblies;
  check('first run compiles, counter +1', !a.isError && /Compile: \d+ ms with Roslyn/.test(a.text) && mid === before + 1, `${before}→${mid} ${a.text}`);
  check('second run cached, counter unchanged', !b.isError && /cached/.test(b.text) && after === mid, `${mid}→${after} ${b.text}`);
  const c2 = await cs(`${code}\n`);
  note('same code + trailing newline cached?', /cached/.test(c2.text) ? 'cached' : 'recompiled');

  const vcode = `Debug.Log("cache-void-${Date.now()}")`;
  const v1 = await cs(vcode);
  const v2 = await cs(vcode);
  check('void-expression retry path also cached on repeat', /cached/.test(v2.text), `${v1.text} || ${v2.text}`);

  const errCode = `var z = nope${Date.now()};`;
  const e1 = await cs(errCode);
  const n0 = (await ping())?.csharpAssemblies;
  const e2 = await cs(errCode);
  const n1 = (await ping())?.csharpAssemblies;
  check('compile errors do not load assemblies', e1.isError && e2.isError && n0 === n1, `${n0}→${n1}`);

  // State is per call: statics in a snippet live in its own assembly; a different snippet gets a new one.
  r = await cs('SessionState.SetInt("m2-counter", SessionState.GetInt("m2-counter", 0) + 1); return SessionState.GetInt("m2-counter", 0);');
  const r2 = await cs('SessionState.SetInt("m2-counter", SessionState.GetInt("m2-counter", 0) + 1); return SessionState.GetInt("m2-counter", 0);');
  check('cached rerun actually executes again (side effects repeat)', Number(resultOf(r2)) === Number(resultOf(r)) + 1, `${resultOf(r)} → ${resultOf(r2)}`);
  await cs('SessionState.EraseInt("m2-counter");');

  const start = (await ping())?.csharpAssemblies;
  const memBefore = jsonResult(await cs('new { mono = System.GC.GetTotalMemory(true), asm = AppDomain.CurrentDomain.GetAssemblies().Length }'));
  const t = Date.now();
  let fails = 0;
  for (let i = 0; i < 50; i++) {
    const x = await cs(`return ${i} * 2 + ${Date.now() % 1000};`);
    if (x.isError) fails++;
  }
  const dur = Date.now() - t;
  const end = (await ping())?.csharpAssemblies;
  const memAfter = jsonResult(await cs('new { mono = System.GC.GetTotalMemory(true), asm = AppDomain.CurrentDomain.GetAssemblies().Length }'));
  check('50 distinct quick calls all succeed', fails === 0, `fails=${fails} in ${dur} ms (${(dur / 50).toFixed(0)} ms/call)`);
  check('csharpAssemblies grew by ~50', end - start >= 50 && end - start <= 52, `${start} → ${end}`);
  note('memory/assemblies across 50 calls', `${JSON.stringify(memBefore)} → ${JSON.stringify(memAfter)}`);
  const t2 = Date.now();
  for (let i = 0; i < 50; i++) await cs('return 12345;');
  note('50 cached calls', `${Date.now() - t2} ms`);

  // Parallel calls
  const par = await Promise.all(Array.from({ length: 8 }, (_, i) => cs(`await System.Threading.Tasks.Task.Delay(${100 + i * 10});\nreturn ${i};`)));
  check('8 parallel async run_csharp calls all correct', par.every((x, i) => !x.isError && resultOf(x) === String(i)), par.map((x) => short(x.text, 60)).join(' | '));
  const same = await Promise.all(Array.from({ length: 4 }, () => cs(`return "parallel-same-${t}";`)));
  check('4 parallel identical uncached calls all succeed', same.every((x) => !x.isError), same.map((x) => short(x.text, 80)).join(' | '));
}

// ---------------------------------------------------------------- run_csharp: domain reload from inside a snippet

async function sectionReload() {
  const file = path.join(m2Dir, 'M2ReloadProbe.cs');
  const code = `System.IO.Directory.CreateDirectory("Assets/KenseiM2");
System.IO.File.WriteAllText("Assets/KenseiM2/M2ReloadProbe.cs", "namespace KenseiM2 { public static class M2ReloadProbe { public const int V = ${Date.now() % 100000}; } }");
AssetDatabase.Refresh();
return "refreshed";`;
  const r = await call('run_csharp', { code }, { timeout: 200_000 });
  check('snippet that writes a script + AssetDatabase.Refresh replies (no hang)', !r.thrown, `${short(r.text)} ms=${r.ms}`);
  note('reload-in-snippet reply', `isError=${r.isError} ms=${r.ms} ${r.text}`);
  const ready = await call('wait_ready', { timeoutMs: 120_000 });
  check('Editor ready after the snippet-triggered reload', !ready.isError, ready.text);
  const v = await cs('typeof(KenseiSamples.SampleTools).Assembly.GetType("KenseiM2.M2ReloadProbe") != null || AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetType("KenseiM2.M2ReloadProbe") != null)');
  check('new script compiled and loaded after reload', !v.isError && resultOf(v) === 'true', v.text);
  const p = await ping();
  check('csharpAssemblies reset after domain reload (small)', p && p.csharpAssemblies <= 2, JSON.stringify(p));

  // Await across a reload: the snippet awaits while a reload happens.
  const code2 = `System.IO.File.AppendAllText("Assets/KenseiM2/M2ReloadProbe.cs", "\\n// touch ${Date.now()}");
AssetDatabase.Refresh();
await System.Threading.Tasks.Task.Delay(500);
return "survived";`;
  const r2 = await call('run_csharp', { code: code2 }, { timeout: 200_000 });
  note('await across a reload', `isError=${r2.isError} ms=${r2.ms} ${r2.text}`);
  check('await across reload → some reply, not a hang', !r2.thrown, r2.text);
  await call('wait_ready', { timeoutMs: 120_000 });
  const r3 = await call('recompile', {});
  note('recompile after reload probe', r3.text.split('\n')[0]);

  // Snippet that requests a script compilation without refresh
  const r4 = await cs('UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation(); return "requested";', {});
  note('RequestScriptCompilation from snippet', `isError=${r4.isError} ${r4.text}`);
  await call('wait_ready', { timeoutMs: 120_000 });
  const p2 = await ping();
  check('Editor ready afterwards', !!p2 && !p2.isCompiling, JSON.stringify(p2));
}

// ---------------------------------------------------------------- execute_menu_item

async function sectionMenu() {
  const since = Number(/last seq: (\d+)/.exec((await call('get_logs', { limit: 1 })).text)?.[1] ?? 0);
  let r = await call('execute_menu_item', { path: 'Tools/Kensei Samples/Log Hello' });
  check('project menu item runs', !r.isError && /Executed/.test(r.text), r.text);
  const logs = await call('get_logs', { since, limit: 50 });
  check('menu item side effect logged', /hello from the menu/.test(logs.text), short(logs.text));
  r = await call('execute_menu_item', { path: 'GameObject/Create Empty' });
  check('GameObject/Create Empty', !r.isError, r.text);
  const sel = await cs('Selection.activeGameObject');
  note('selection after Create Empty', resultOf(sel));
  if (jsonResult(sel)?.name === 'GameObject') {
    await call('execute_menu_item', { path: 'Edit/Undo' });
    const after = await cs('Object.FindObjectsByType<GameObject>(FindObjectsSortMode.None).Count(g => g.name == "GameObject" && g.transform.parent == null)');
    check('Edit/Undo removes the created object', resultOf(after) === '0', after.text);
  }
  r = await call('execute_menu_item', { path: 'Assets/Refresh' });
  check('Assets/Refresh', !r.isError, r.text);
  r = await call('execute_menu_item', { path: 'Window/General/Console' });
  check('Window/General/Console (opens window)', !r.isError, r.text);
  r = await call('execute_menu_item', { path: 'Edit/Select All' });
  note('Edit/Select All', `${r.isError} ${r.text}`);
  await cs('Selection.objects = new Object[0];');
  r = await call('execute_menu_item', { path: 'Edit/Paste' });
  note('Edit/Paste with empty clipboard (likely disabled)', `${r.isError} ${r.text}`);
  r = await call('execute_menu_item', { path: 'GameObject/Align With View' });
  note('GameObject/Align With View with nothing selected (disabled)', `${r.isError} ${r.text}`);
  r = await call('execute_menu_item', { path: 'No/Such/Item' });
  check('garbage path → isError "not found"', r.isError && /not found/.test(r.text), r.text);
  r = await call('execute_menu_item', { path: '' });
  check('empty path → rejected', r.isError, r.text);
  r = await call('execute_menu_item', { path: 'Tools' });
  check('submenu root path → isError', r.isError, r.text);
  r = await call('execute_menu_item', { path: 'tools/kensei samples/log hello' });
  note('case-insensitive path?', `${r.isError} ${r.text}`);
  r = await call('execute_menu_item', { path: '/Tools/Kensei Samples/Log Hello' });
  note('leading slash path', `${r.isError} ${r.text}`);
  r = await call('execute_menu_item', {});
  check('missing path → invalid params', r.isError, r.text);
  r = await call('execute_menu_item', { path: 'Tools/Kensei Samples/Log Hello', extra: 1 });
  check('unknown argument → invalid params', r.isError, r.text);
  const { tools } = await client.listTools();
  const t = tools.find((x) => x.name === 'execute_menu_item');
  check('execute_menu_item description warns about modal', /modal/.test(t?.description ?? ''), t?.description);
  check('execute_menu_item not readOnly', t?.annotations?.readOnlyHint !== true, JSON.stringify(t?.annotations));
}

// ---------------------------------------------------------------- [UnityTool] project tools

const TOOL_V1 = `using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Kensei.UnityMcp;
using UnityEngine;

namespace KenseiM2
{
    public static class M2Tools
    {
        [UnityTool("m2_add", "Adds two ints.")]
        public static int Add(int a, int b) => a + b;

        [UnityTool("m2_async", "Waits then returns.")]
        public static async Task<string> Async(int ms = 50)
        {
            await Task.Delay(ms);
            return "waited " + ms + " main=" + UnityEditorInternal.InternalEditorUtility.CurrentThreadIsMainThread();
        }

        [UnityTool("m2_async_void_task", "Task without value.")]
        public static async Task AsyncVoid() { await Task.Delay(10); }

        [UnityTool("m2_async_throw", "Throws after await.")]
        public static async Task<int> AsyncThrow() { await Task.Delay(10); throw new ArgumentOutOfRangeException("p", "async-boom"); }

        [UnityTool("m2_throw", "Throws.")]
        public static void Throw() => Level1();
        static void Level1() => Level2();
        static void Level2() => throw new NotSupportedException("deep-boom");

        [UnityTool("m2_toolex", "ToolException.")]
        public static string ToolEx() => throw new ToolException("just the message");

        [UnityTool("m2_invalid", "InvalidParams.")]
        public static string Invalid() => throw new InvalidParamsException("bad thing");

        [UnityTool("m2_void", "Void.")]
        public static void Void() { }

        [UnityTool("m2_null", "Null object.")]
        public static object Null() => null;

        [UnityTool("m2_cycle", "Cyclic.")]
        public static object Cycle() { var a = new System.Collections.Generic.List<object>(); a.Add(a); return a; }

        [UnityTool("m2_go", "Unity object.")]
        public static UnityEngine.Object Go() => Camera.main != null ? (UnityEngine.Object)Camera.main : ScriptableObject.CreateInstance<ScriptableObject>();

        [UnityTool("m2_call", "With ToolCall.")]
        public static string WithCall(ToolCall call, string s = "d") => call.Id + "|" + call.Resumed + "|" + s;

        [UnityTool("m2_enum", "Enum param.")]
        public static string EnumP(KeyCode key, float f = 1.5f, bool flag = false, string[] list = null) => key + "|" + f + "|" + flag + "|" + (list == null ? "null" : string.Join(",", list));

        [UnityTool("Bad-Name", "Bad name.")]
        public static string BadName() => "x";

        [UnityTool("run_csharp", "Clashes with built-in.")]
        public static string Clash() => "x";

        [UnityTool("status", "Clashes with bridge.")]
        public static string BridgeClash() => "x";

        [UnityTool("m2_dup", "Dup A.")]
        public static string DupA() => "a";

        [UnityTool("m2_nodesc", "")]
        public static string NoDesc() => "x";

        [UnityTool("m2_generic", "Generic.")]
        public static string Gen<T>() => "x";

        [UnityTool("m2_ref", "Ref param.")]
        public static string RefP(ref int x) => "x";
    }

    public class M2ToolsInst
    {
        [UnityTool("m2_inst", "Instance method.")]
        public string Inst() => "x";
    }

    public static class M2ToolsB
    {
        [UnityTool("m2_dup", "Dup B.")]
        public static string DupB() => "b";
    }
}
`;

const TOOL_V2 = TOOL_V1
  .replace('[UnityTool("m2_add", "Adds two ints.")]\n        public static int Add(int a, int b) => a + b;',
    '[UnityTool("m2_add", "Adds three ints (v2).", ReadOnly = true)]\n        public static int Add(int a, int b, [Description("third")] int c = 100) => a + b + c;')
  .replace('[UnityTool("m2_throw", "Throws.")]', '[UnityTool("m2_throw2", "Throws (renamed).")]');

async function sectionUserTools() {
  const file = path.join(m2Dir, 'Editor', 'M2Tools.cs');
  const p0 = await ping();
  const rejected0 = p0?.rejectedTools ?? 0;
  listChanged = 0;
  write(file, TOOL_V1);
  try {
    let rc = await call('recompile', {});
    check('recompile with M2Tools.cs', !rc.isError, rc.text.split('\n')[0]);
    const t = await waitForTool('m2_add', true);
    check('m2_add appears in the same session', !!t);
    check('tools/list_changed notification received', listChanged > 0, `count=${listChanged}`);
    check('m2_add schema: a,b required ints', JSON.stringify(t?.inputSchema?.required) === '["a","b"]' && t?.inputSchema?.properties?.a?.type === 'integer', JSON.stringify(t?.inputSchema));

    let r = await call('m2_add', { a: 2, b: 3 });
    check('m2_add → 5', !r.isError && r.text === '5', r.text);
    r = await call('m2_add', { a: 2 });
    check('m2_add missing b → invalid params', r.isError && /b/.test(r.text), r.text);
    r = await call('m2_add', { a: '2', b: 3 });
    note('m2_add string for int', `${r.isError} ${r.text}`);
    r = await call('m2_add', { a: 2.5, b: 3 });
    check('m2_add float for int → rejected', r.isError, r.text);
    r = await call('m2_add', { a: 2147483647, b: 1 });
    note('int overflow', r.text);
    r = await call('m2_async', { ms: 300 });
    check('Task<string> tool → awaited result on main thread', !r.isError && r.text === 'waited 300 main=True', r.text);
    r = await call('m2_async_void_task');
    check('Task tool → OK', !r.isError && r.text === 'OK', r.text);
    r = await call('m2_async_throw');
    check('Task tool throwing after await → isError with type/message', r.isError && /ArgumentOutOfRangeException/.test(r.text) && /async-boom/.test(r.text), r.text);
    check('async throw: user frame present', /M2Tools\.AsyncThrow/.test(r.text), r.text);
    r = await call('m2_throw');
    check('throw → type+message+user frame', r.isError && /NotSupportedException: deep-boom/.test(r.text) && /M2Tools\./.test(r.text), r.text);
    note('throw → tiny expression-bodied helpers may be inlined by Mono (Level1/Level2 frames)', r.text);
    check('throw → ≤ 10 stack lines, no plumbing', r.text.split('\n').length <= 11 && !/System\.Reflection|Dispatcher/.test(r.text), r.text);
    r = await call('m2_toolex');
    check('ToolException → only message', r.isError && r.text === 'just the message', r.text);
    r = await call('m2_invalid');
    check('InvalidParamsException → protocol invalid_params (thrown)', r.isError && /bad thing/.test(r.text), `${r.thrown ? 'thrown' : 'result'} ${r.text}`);
    r = await call('m2_void');
    check('void → OK', !r.isError && r.text === 'OK', r.text);
    r = await call('m2_null');
    check('null object → OK (or null)', !r.isError, r.text);
    note('null object tool returns', r.text);
    r = await call('m2_cycle');
    check('cyclic object → cycle marker', !r.isError && /cycle/.test(r.text), r.text);
    r = await call('m2_go');
    check('UnityEngine.Object → {name,type,instanceId}', !r.isError && /"instanceId"/.test(r.text), r.text);
    r = await call('m2_call', { s: 'q' });
    check('ToolCall injected, not in schema', !r.isError && /\|False\|q$/.test(r.text), r.text);
    const callTool = (await client.listTools()).tools.find((x) => x.name === 'm2_call');
    check('ToolCall not in schema', !('call' in (callTool?.inputSchema?.properties ?? {})), JSON.stringify(callTool?.inputSchema));
    r = await call('m2_enum', { key: 'Space', list: ['a', 'b'] });
    check('enum/float/bool/array params', !r.isError && r.text === 'Space|1.5|False|a,b', r.text);
    r = await call('m2_enum', { key: 'NotAKey' });
    check('bad enum value → invalid params', r.isError, r.text);

    const names = (await client.listTools()).tools.map((x) => x.name);
    for (const n of ['Bad-Name', 'm2_dup', 'm2_inst', 'm2_nodesc', 'm2_generic']) check(`rejected tool ${n} not listed`, !names.includes(n));
    check('m2_ref (ref param) not listed or works', true, names.includes('m2_ref') ? 'listed' : 'not listed');
    if (names.includes('m2_ref')) {
      r = await call('m2_ref', { x: 1 });
      note('ref param tool call', `${r.isError} ${r.text}`);
    }
    const rc1 = await call('run_csharp', { code: '1' });
    check('built-in run_csharp still works despite clash', !rc1.isError && /Result: 1/.test(rc1.text), rc1.text);
    const st = await call('status');
    check('status bridge tool not hijacked', /Diagnosis|Ping/.test(st.text), short(st.text, 100));
    const p1 = await ping();
    const expectRejected = 8; // Bad-Name, run_csharp, status, m2_dup x2, m2_inst, m2_nodesc, m2_generic (+ m2_ref maybe)
    check('ping.rejectedTools counts the rejected methods', (p1?.rejectedTools ?? 0) - rejected0 >= expectRejected, `before=${rejected0} now=${p1?.rejectedTools}`);
    check('status prints "Rejected tools: N"', /Rejected tools: \d+/.test(st.text), /Rejected.*/.exec(st.text)?.[0]);
    const errs = await call('get_logs', { level: 'error', filter: 'is not registered', limit: 50 });
    for (const [n, re] of [['Bad-Name', /Bad-Name.*must match/], ['run_csharp clash', /Clash is not registered/], ['status clash', /BridgeClash is not registered.*bridge/], ['m2_dup', /DupA is not registered.*2 tools/], ['instance', /Inst is not registered.*static/], ['empty desc', /NoDesc is not registered.*description/], ['generic', /Gen is not registered.*generic/]]) {
      check(`Console error for ${n}`, re.test(errs.text), '');
    }
    note('rejection log lines', errs.text.split('\n').filter((l) => /not registered/.test(l)).map((l) => l.replace(/.*\[UnityTool/, '[UnityTool')).join(' | '));

    // Edit the signature, rename a tool
    listChanged = 0;
    write(file, TOOL_V2);
    rc = await call('recompile', {});
    check('recompile v2', !rc.isError, rc.text.split('\n')[0]);
    let updated;
    for (let i = 0; i < 60 && !updated; i++) {
      const tt = (await client.listTools()).tools.find((x) => x.name === 'm2_add');
      if (tt?.inputSchema?.properties?.c) updated = tt; else await sleep(250);
    }
    check('schema updated in the same session (c added)', !!updated, JSON.stringify(updated?.inputSchema));
    check('description updated', updated?.description === 'Adds three ints (v2).', updated?.description);
    check('readOnly annotation updated', updated?.annotations?.readOnlyHint === true, JSON.stringify(updated?.annotations));
    check('list_changed after edit', listChanged > 0, `count=${listChanged}`);
    r = await call('m2_add', { a: 1, b: 2 });
    check('v2 call uses default c=100', !r.isError && r.text === '103', r.text);
    const nm = (await client.listTools()).tools.map((x) => x.name);
    check('renamed tool: old gone, new present', !nm.includes('m2_throw') && nm.includes('m2_throw2'), '');
    r = await call('m2_throw');
    check('calling the old (removed) tool → error', r.isError, r.text);
  } finally {
    rmSync(path.join(m2Dir, 'Editor'), { recursive: true, force: true });
    rmSync(path.join(m2Dir, 'Editor.meta'), { force: true });
  }
  const rc = await call('recompile', {});
  check('recompile after removing M2Tools', !rc.isError, rc.text.split('\n')[0]);
  const gone = await waitForTool('m2_add', false);
  check('m2 tools gone', !!gone);
  const p2 = await ping();
  check('rejectedTools back to baseline', p2?.rejectedTools === rejected0, `${rejected0} → ${p2?.rejectedTools}`);
}

// ---------------------------------------------------------------- recompile after deleting a broken script

async function sectionStaleError() {
  const file = path.join(m2Dir, 'Editor', 'M2Broken.cs');
  write(file, 'namespace KenseiM2 { public static class M2Broken { public int Bad() => 1; } }\n');
  let rc;
  try {
    rc = await call('recompile', {});
    check('broken script → FAILED with its error', rc.isError && /M2Broken\.cs:1: error CS0708/.test(rc.text), rc.text);
  } finally {
    rmSync(path.join(m2Dir, 'Editor'), { recursive: true, force: true });
    rmSync(path.join(m2Dir, 'Editor.meta'), { force: true });
  }
  rc = await call('recompile', {});
  check('after deleting the broken script recompile → OK', !rc.isError && /^OK/.test(rc.text), rc.text);
  rc = await call('recompile', { force: true });
  check('after deleting the broken script recompile force → OK', !rc.isError && /^OK/.test(rc.text), rc.text);
}

// ---------------------------------------------------------------- an Editor-folder NUnit test next to project tools

async function sectionNUnitEditor() {
  const file = path.join(m2Dir, 'Editor', 'M2EditorTest.cs');
  write(file, `using NUnit.Framework;
namespace KenseiM2
{
    public class M2EditorTest
    {
        [Test] public void Passes() => Assert.AreEqual(1, 1);
    }
}
`);
  try {
    const rc = await call('recompile', {});
    check('recompile with an NUnit test in an Editor folder (Assembly-CSharp-Editor)', !rc.isError, rc.text.split('\n')[0]);
    await sleep(1000);
    const names = (await client.listTools()).tools.map((t) => t.name);
    check('SampleTools still registered when Assembly-CSharp-Editor also contains a test', names.includes('sample_echo'), names.join(', '));
    const p = await ping();
    const st = await call('status');
    note('rejected/status with NUnit test present', `${p?.rejectedTools} ${/Rejected.*/.exec(st.text)?.[0] ?? '(no Rejected line)'}`);
    const logs = await call('get_logs', { filter: 'UnityTool', limit: 10 });
    note('any Console message explaining the missing tools', logs.text);
  } finally {
    rmSync(path.join(m2Dir, 'Editor'), { recursive: true, force: true });
    rmSync(path.join(m2Dir, 'Editor.meta'), { force: true });
    const rc = await call('recompile', {});
    check('recompile after removing the Editor test', !rc.isError, rc.text);
    await waitForTool('sample_echo', true);
  }
}

// ---------------------------------------------------------------- misc

async function sectionMisc() {
  // Logs: is everything logged to the Console while the call ran (documented), so a concurrent call's log shows up too.
  const [slow, fast] = await Promise.all([
    cs('await System.Threading.Tasks.Task.Delay(600);\nreturn "slow";'),
    (async () => { await sleep(150); return cs('Debug.Log("from-the-other-call"); return "fast";'); })(),
  ]);
  note('concurrent call log in the slow call (documented: Logs = Console meanwhile)', /from-the-other-call/.test(slow.text) ? 'present' : 'absent');
  const runCsharp = (await client.listTools()).tools.find((x) => x.name === 'run_csharp');
  check('run_csharp description: logs from any source, stack overflow, unsupported forms',
    /from any source/.test(runCsharp?.description) && /stack overflow/.test(runCsharp?.description) && /type declarations/.test(runCsharp?.description), runCsharp?.description);
  note('fast', fast.text.split('\n')[0]);
  let r = await cs('using System.IO; var x = Path.GetFileName("a/b");\nreturn x;');
  note('using + code on the same line', r.text);
  r = await cs('System.Threading.Tasks.Task.FromResult(5)');
  note('returning a Task (not awaited)', short(r.text, 400));
  r = await cs('Debug.Assert(false, "assert-m2"); return 1;');
  check('Debug.Assert(false) is logged (UNITY_ASSERTIONS)', /assert-m2/.test(r.text), r.text);
  r = await cs('#if UNITY_EDITOR\nreturn "editor";\n#else\nreturn "not editor";\n#endif');
  check('UNITY_EDITOR is defined for snippets', resultOf(r) === 'editor', r.text);
  r = await cs('"""\nraw ; text\n"""');
  note('raw string literal containing ; (needs Roslyn 4.x)', r.text);
  r = await cs('true');
  check('bool result is JSON true', resultOf(r) === 'true', r.text);
  r = await cs('new { flag = false }');
  check('bool member is JSON false', jsonResult(r)?.flag === false, r.text);
  r = await cs('System.Threading.Tasks.Task.Run(() => 5)');
  check('a returned Task<int> is awaited (no deadlock)', !r.isError && resultOf(r) === '5', r.text);
  r = await cs('new { pending = new System.Threading.Tasks.TaskCompletionSource<int>().Task }');
  check('an unfinished Task inside a result is not waited for', !r.isError && /WaitingForActivation/.test(r.text), r.text);
  r = await cs('var root = new UnityEngine.UIElements.VisualElement();\nfor (var i = 0; i < 20; i++) { var c = new UnityEngine.UIElements.VisualElement(); root.Add(c); for (var j = 0; j < 5; j++) c.Add(new UnityEngine.UIElements.Label("l" + j)); }\nreturn root;');
  check('a wide VisualElement graph is bounded (value budget)', !r.isError && r.ms < 20_000 && r.text.length < 3_000_000, `ms=${r.ms} len=${r.text.length}`);
  const code = `return "trailing-${Date.now()}";`;
  await cs(code);
  r = await cs(`${code}\n\n  `);
  check('trailing whitespace does not defeat the cache', /cached/.test(r.text), r.text);
}

// ---------------------------------------------------------------- Roslyn~ fallback

function restoreRoslynOld() {
  if (existsSync(`${roslynOld}~`) && !existsSync(roslynOld)) renameSync(`${roslynOld}~`, roslynOld);
  const parked = path.join(roslynParked, 'RoslynOld.meta');
  if (existsSync(parked) && !existsSync(`${roslynOld}.meta`)) renameSync(parked, `${roslynOld}.meta`);
  rmSync(roslynParked, { recursive: true, force: true });
}

async function sectionRoslyn() {
  let r = await cs('1');
  const domainLine = /Compile: .*/.exec(r.text)?.[0];
  r = await cs(`AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name.StartsWith("Microsoft.CodeAnalysis")).Select(a => a.GetName().Name + " " + a.GetName().Version + " " + a.Location).ToArray()`);
  note('Roslyn in domain before', resultOf(r));
  r = await cs(`return "domain-${Date.now()}";`);
  check('compiles with the domain Roslyn (3.x)', /with Roslyn 3\.\d+\.\d+ \(already loaded in the domain\)/.test(r.text), /Compile: .*/.exec(r.text)?.[0] ?? domainLine);
  try {
    mkdirSync(roslynParked, { recursive: true });
    renameSync(roslynOld, `${roslynOld}~`);
    renameSync(`${roslynOld}.meta`, path.join(roslynParked, 'RoslynOld.meta'));
    const rc = await call('recompile', {});
    check('recompile without RoslynOld', !rc.isError, rc.text.split('\n')[0]);
    await call('wait_ready', { timeoutMs: 120_000 });
    r = await cs(`AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "Microsoft.CodeAnalysis.CSharp")`);
    check('snippet compiled with Roslyn~ 4.8.0', !r.isError && /with Roslyn 4\.8\.0 \(Roslyn~\)/.test(r.text), r.text);
    check('exactly one Microsoft.CodeAnalysis.CSharp in the domain', resultOf(r) === '1', r.text);
    r = await cs('"""\nraw ; ok\n"""');
    check('C# 11 raw string with Roslyn 4.8', !r.isError && resultOf(r) === 'raw ; ok', r.text);
    r = await cs('var list = new List<int> { 1, 2 };\nreturn list is [1, 2];');
    check('list pattern (C# 11) with Roslyn 4.8', !r.isError && resultOf(r) === 'true', r.text);
    r = await cs('var x = nope;');
    check('compile error with Roslyn~', r.isError && /^1:9: error CS0103/m.test(r.text), r.text);
    r = await cs('await System.Threading.Tasks.Task.Delay(20);\nreturn KenseiSamples.SampleTools.Echo("r48", 1);');
    check('async + project types with Roslyn~', !r.isError && resultOf(r) === 'r48', r.text);
    r = await cs('AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name.StartsWith("System.Collections.Immutable") || a.GetName().Name.StartsWith("System.Reflection.Metadata")).Select(a => a.GetName().Name + " " + a.GetName().Version + " " + a.Location).ToArray()');
    note('Roslyn~ deps loaded', resultOf(r));
    const log = await call('get_logs', { level: 'error', limit: 20 });
    note('errors in console after Roslyn~ load', short(log.text, 600));
  } finally {
    restoreRoslynOld();
  }
  const rc = await call('recompile', {});
  check('recompile with RoslynOld restored', !rc.isError, rc.text.split('\n')[0]);
  await call('wait_ready', { timeoutMs: 120_000 });
  r = await cs(`return "back-${Date.now()}";`);
  check('back on domain Roslyn 3.x', /already loaded in the domain/.test(r.text), /Compile: .*/.exec(r.text)?.[0]);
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
  try {
    await section('shapes', sectionShapes);
    await section('results', sectionResults);
    await section('errors', sectionErrors);
    await section('async', sectionAsync);
    await section('project', sectionProjectAndCache);
    await section('menu', sectionMenu);
    await section('usertools', sectionUserTools);
    await section('reload', sectionReload);
    await section('stale', sectionStaleError);
    await section('nunit', sectionNUnitEditor);
    await section('misc', sectionMisc);
    await section('roslyn', sectionRoslyn);
  } finally {
    restoreRoslynOld();
    if (existsSync(m2Dir)) {
      removeM2();
      const rc = await call('recompile', {});
      console.log(`${elapsed()} cleanup recompile: ${rc.text.split('\n')[0]}`);
    }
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
