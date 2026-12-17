import { mkdirSync, rmSync, utimesSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { BridgeOptions } from '../src/bridge.js';
import type { ModalDialogInfo, PluginTool, ToolResult } from '../src/protocol.js';
import { SourceWatcher } from '../src/sources.js';
import { parseStaleMode, runsOnOldCode, STALE_GUARD_ENV, stalePolicy } from '../src/staleGuard.js';
import { answerAfterReload, echoTool, FakePlugin, mutateTool, recompileTool, textResult, type ToolCall } from './fakePlugin.js';
import { sandbox, startSession, textOf, until, type Sandbox, type TestSession } from './helpers.js';

/** A base in the past: sources and compile times are placed around it, never ahead of the clock. */
const T0 = Math.floor(Date.now() / 1000) * 1000 - 600_000;

const COMPILED = 'OK, 2.1 s, 0 errors, 1 warnings (domain reloaded)';
const FAILED = 'FAILED, 0.9 s, 1 errors, 0 warnings\nAssets/Foo.cs:5: error CS1002: ; expected';

let box: Sandbox;
let project: string;
let plugin: FakePlugin;
let session: TestSession | undefined;

beforeEach(async () => {
  box = sandbox();
  project = box.project('Game');
  plugin = await new FakePlugin({ home: box.home, projectPath: project, tools: [recompileTool, echoTool, mutateTool] }).start();
});

afterEach(async () => {
  await session?.close();
  session = undefined;
  await plugin.dispose();
  box.cleanup();
});

/** Scans are not reused here, so a test can change a file right before a call. */
const open = async (opts: Partial<BridgeOptions> = {}) =>
  (session = await startSession({ home: box.home, roots: [project], staleScan: { maxReuseMs: 0 }, ...opts }));

/** Writes a source file (relative to the project unless absolute) with the given modification time. */
function source(rel: string, mtimeMs: number): string {
  const full = path.isAbsolute(rel) ? rel : path.join(project, rel);
  mkdirSync(path.dirname(full), { recursive: true });
  writeFileSync(full, `// ${mtimeMs}`);
  utimesSync(full, mtimeMs / 1000, mtimeMs / 1000);
  return full;
}

const failed = (): ToolResult => ({ content: [{ type: 'text', text: FAILED }], isError: true });
const ran = (c: ToolCall, p: FakePlugin): ToolResult => textResult(`${c.name} ran in epoch ${p.epoch}`);
const names = () => plugin.calls.map((c) => c.name);
const count = (request: string) => plugin.requests.filter((r) => r === request).length;

/** The plugin compiles what is on disk: reloads the domain and reports `compiledAt` from then on. */
function compileOnRecompile(compiledAt: () => number, report = COMPILED): void {
  plugin.onCall = (c, p) =>
    c.name === 'recompile' ? answerAfterReload(p, c, report, () => (p.sourcesCompiledAt = compiledAt())) : ran(c, p);
}

describe('stale code guard in Edit Mode', () => {
  it('recompiles first when sources are newer than the loaded code, then runs the tool with a note', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    compileOnRecompile(() => T0 + 5000, `${COMPILED}\nAssets/Foo.cs:3: warning CS0168: unused variable`);
    const s = await open();

    const r = await s.call('mutate', { x: 1 });
    expect(r.isError).toBeFalsy();
    expect(r.content).toEqual([
      { type: 'text', text: `Recompiled first (sources changed): ${COMPILED}` },
      { type: 'text', text: 'mutate ran in epoch 2' },
    ]);
    expect(names()).toEqual(['recompile', 'mutate']);
    expect(plugin.calls[0]?.args).toEqual({});
    expect(plugin.calls[1]?.args).toEqual({ x: 1 });

    // Compiled now: the next call goes straight through.
    const again = await s.call('echo');
    expect(again.content).toEqual([{ type: 'text', text: 'echo ran in epoch 2' }]);
    expect(names()).toEqual(['recompile', 'mutate', 'echo']);
    expect(count('ping')).toBe(1);
  });

  it('adds no traffic when the loaded code is newer than the sources', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    source('Packages/com.me.tools/Tool.cs', T0 + 2000);
    plugin.sourcesCompiledAt = T0 + 2000; // saved at the very moment still counts as compiled
    const s = await open();
    const r = await s.call('mutate');
    expect(r.content).toEqual([{ type: 'text', text: 'mutate:{}' }]);
    await s.call('echo');
    expect(plugin.requests).toEqual(['tools/list', 'tools/call mutate', 'tools/call echo']);
  });

  it('does nothing when Unity compiled the change on its own', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    const s = await open();
    await until(() => plugin.connectionCount > 0);
    // Auto Refresh picked the change up and nothing had to be reloaded: only a ping tells.
    plugin.sourcesCompiledAt = T0 + 3000;
    const r = await s.call('mutate');
    expect(r.content).toEqual([{ type: 'text', text: 'mutate:{}' }]);
    await s.call('mutate');
    expect(names()).toEqual(['mutate', 'mutate']);
    expect(count('ping')).toBe(1);
  });

  it('returns the compile errors instead of running the tool', async () => {
    const foo = source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.onCall = (c, p) => (c.name === 'recompile' ? failed() : ran(c, p));
    const s = await open();

    const r = await s.call('mutate');
    expect(r.isError).toBe(true);
    expect(textOf(r)).toBe(`"mutate" was not run: script sources changed (Assets/Foo.cs) and the recompile failed.\n${FAILED}`);
    expect(names()).toEqual(['recompile']);

    // Nothing changed since: the errors stand, and Unity is not asked to compile the same sources again.
    const again = await s.call('mutate');
    expect(again.isError).toBe(true);
    expect(textOf(again)).toBe(
      `"mutate" was not run: script compilation fails and the sources have not changed since (call recompile to check again).\n${FAILED}`);
    expect(names()).toEqual(['recompile']);

    // The fix is a new change: compile again, then run.
    utimesSync(foo, (T0 + 2000) / 1000, (T0 + 2000) / 1000);
    compileOnRecompile(() => T0 + 5000);
    const fixed = await s.call('mutate');
    expect(fixed.isError).toBeFalsy();
    expect(textOf(fixed)).toBe(`Recompiled first (sources changed): ${COMPILED}\nmutate ran in epoch 2`);
    expect(names()).toEqual(['recompile', 'recompile', 'mutate']);
  });

  it('runs a read-only tool and a save on the old code when the sources do not compile, with the errors in front', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    const saveScene: PluginTool = { ...mutateTool, name: 'save_scene' };
    plugin.tools = [recompileTool, echoTool, mutateTool, saveScene];
    plugin.onCall = (c, p) => (c.name === 'recompile' ? failed() : ran(c, p));
    const s = await open();
    await until(async () => (await s.toolNames()).includes('save_scene'));
    const note =
      'Warning: script sources changed since the last compile (Assets/Foo.cs), so Unity still runs the old code. ' +
      `They do not compile:\n${FAILED}`;

    // Another session may be in the middle of a refactor: a screenshot or a hierarchy read still works.
    const read = await s.call('echo');
    expect(read.isError).toBeFalsy();
    expect(read.content).toEqual([{ type: 'text', text: note }, { type: 'text', text: 'echo ran in epoch 1' }]);
    expect(names()).toEqual(['recompile', 'echo']);

    // The errors stand: no second compile, and a save goes through the same way.
    const saved = await s.call('save_scene');
    expect(saved.isError).toBeFalsy();
    expect(saved.content).toEqual([{ type: 'text', text: note }, { type: 'text', text: 'save_scene ran in epoch 1' }]);
    expect(names()).toEqual(['recompile', 'echo', 'save_scene']);

    // A tool that changes the scene or runs project code is still held back.
    const held = await s.call('mutate');
    expect(held.isError).toBe(true);
    expect(textOf(held)).toContain('"mutate" was not run: script compilation fails');
    expect(names()).toEqual(['recompile', 'echo', 'save_scene']);
  });

  it('reuses the errors of an explicit recompile for the next guarded call', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.onCall = (c, p) => (c.name === 'recompile' ? failed() : ran(c, p));
    const s = await open();
    const explicit = await s.call('recompile');
    expect(explicit.isError).toBe(true);
    expect(textOf(explicit)).toBe(FAILED);
    const r = await s.call('mutate');
    expect(textOf(r)).toContain('"mutate" was not run: script compilation fails and the sources have not changed since');
    expect(names()).toEqual(['recompile']);

    // An explicit recompile always reaches Unity, and a success clears the remembered errors.
    plugin.onCall = (c, p) => (c.name === 'recompile' ? textResult('OK, nothing to rebuild, 0 errors, 0 warnings') : ran(c, p));
    await s.call('recompile');
    plugin.sourcesCompiledAt = T0 + 5000;
    expect(textOf(await s.call('mutate'))).toBe('mutate ran in epoch 1');
    expect(names()).toEqual(['recompile', 'recompile', 'mutate']);
  });

  it('covers a file saved during the recompile when Unity compiled after it', async () => {
    const foo = source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.onCall = (c, p) => {
      if (c.name !== 'recompile') return ran(c, p);
      utimesSync(foo, (T0 + 2000) / 1000, (T0 + 2000) / 1000); // saved before the refresh that feeds the compile
      return answerAfterReload(p, c, COMPILED, () => (p.sourcesCompiledAt = T0 + 3000));
    };
    const s = await open();
    const r = await s.call('mutate');
    expect(textOf(r)).toBe(`Recompiled first (sources changed): ${COMPILED}\nmutate ran in epoch 2`);
    expect(names()).toEqual(['recompile', 'mutate']);
  });

  it('recompiles once more for a file saved while Unity compiled, and stops there if it keeps changing', async () => {
    const foo = source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    let saves = 0;
    let keepsChanging = true;
    plugin.onCall = (c, p) => {
      if (c.name !== 'recompile') return ran(c, p);
      // Each compile is dated half a second before a save that lands while it runs.
      const compiledAt = T0 + 1500 + saves * 1000;
      if (keepsChanging) {
        const savedAt = T0 + 2000 + saves++ * 1000;
        utimesSync(foo, savedAt / 1000, savedAt / 1000);
      }
      return answerAfterReload(p, c, COMPILED, () => (p.sourcesCompiledAt = compiledAt));
    };
    const s = await open();

    const r = await s.call('mutate');
    expect(r.isError).toBeFalsy();
    expect(names()).toEqual(['recompile', 'recompile', 'mutate']);
    expect(r.content).toEqual([
      {
        type: 'text',
        text: `Recompiled first (sources changed): ${COMPILED}\n` +
          'Warning: script sources changed since the last compile (Assets/Foo.cs), so Unity still runs the old code. ' +
          'It changed again while Unity recompiled.',
      },
      { type: 'text', text: 'mutate ran in epoch 3' },
    ]);

    // Once the file settles, one more recompile catches up.
    keepsChanging = false;
    const settled = await s.call('mutate');
    expect(textOf(settled)).toBe(`Recompiled first (sources changed): ${COMPILED}\nmutate ran in epoch 4`);
    expect(names()).toEqual(['recompile', 'recompile', 'mutate', 'recompile', 'mutate']);
    await s.call('mutate');
    expect(names()).toHaveLength(6);
  });

  it('does not take a recompile that only waited for a running compilation as proof', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    let compiles = 0;
    // Unity was already compiling what it had read before the edit; recompile waits for that and answers OK.
    compileOnRecompile(() => (++compiles === 1 ? T0 + 500 : T0 + 5000));
    const s = await open();
    const r = await s.call('mutate');
    expect(names()).toEqual(['recompile', 'recompile', 'mutate']);
    expect(textOf(r)).toBe(`Recompiled first (sources changed): ${COMPILED}\nmutate ran in epoch 3`);
    await s.call('mutate');
    expect(names()).toEqual(['recompile', 'recompile', 'mutate', 'mutate']);
  });

  it('trusts a compilation dated after its request over file dates it cannot compare', async () => {
    // A date slightly ahead of this machine's clock (a shared folder, a clock that was set back).
    const ahead = Date.now() + 1500;
    source('Assets/Foo.cs', ahead);
    plugin.sourcesCompiledAt = T0;
    compileOnRecompile(() => Date.now());
    const s = await open();
    expect(textOf(await s.call('mutate'))).toBe(`Recompiled first (sources changed): ${COMPILED}\nmutate ran in epoch 2`);
    // The file still looks newer than the compilation, but the compilation came after the walk that saw it.
    expect(textOf(await s.call('mutate'))).toBe('mutate ran in epoch 2');
    expect(names()).toEqual(['recompile', 'mutate', 'mutate']);
  });

  it('stops recompiling when Unity compiles but holds the domain reload back', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    // Locked assemblies or a hot-reload tool: the compile succeeds, nothing is loaded, the compile time stays.
    plugin.onCall = (c, p) => (c.name === 'recompile' ? textResult('OK, 1.0 s, 0 errors, 0 warnings') : ran(c, p));
    const s = await open();
    const heldBack =
      'Warning: script sources changed since the last compile (Assets/Foo.cs), so Unity still runs the old code. ' +
      'They compile, but Unity has not reloaded the domain to load the result (the reload is held back, e.g. by locked ' +
      'assemblies or a hot-reload tool).';

    const r = await s.call('mutate');
    expect(r.isError).toBeFalsy();
    expect(textOf(r)).toBe(`Recompiled first (sources changed): OK, 1.0 s, 0 errors, 0 warnings\n${heldBack}\nmutate ran in epoch 1`);
    expect(names()).toEqual(['recompile', 'recompile', 'mutate']);

    // Remembered for these sources: later calls only warn.
    expect(textOf(await s.call('mutate'))).toBe(`${heldBack}\nmutate ran in epoch 1`);
    expect(textOf(await s.call('echo'))).toBe(`${heldBack}\necho ran in epoch 1`);
    expect(names()).toEqual(['recompile', 'recompile', 'mutate', 'mutate', 'echo']);

    // The reload happens at last: the new domain reports the compile, and the warning is gone.
    await plugin.reload([], 50, () => (plugin.sourcesCompiledAt = T0 + 5000));
    expect(textOf(await s.call('mutate'))).toBe('mutate ran in epoch 2');
    expect(names().filter((n) => n === 'recompile')).toHaveLength(2);
  });

  it('checks a held-back reload again after a source change or an explicit recompile', async () => {
    const foo = source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.onCall = (c, p) => (c.name === 'recompile' ? textResult('OK, 1.0 s, 0 errors, 0 warnings') : ran(c, p));
    const s = await open();
    await s.call('mutate');
    await s.call('mutate');
    expect(names()).toEqual(['recompile', 'recompile', 'mutate', 'mutate']);

    utimesSync(foo, (T0 + 2000) / 1000, (T0 + 2000) / 1000);
    await s.call('mutate');
    expect(names().filter((n) => n === 'recompile')).toHaveLength(4);
    await s.call('mutate');
    expect(names().filter((n) => n === 'recompile')).toHaveLength(4);

    await s.call('recompile');
    await s.call('mutate');
    expect(names().filter((n) => n === 'recompile')).toHaveLength(7);
  });

  it('has a baseline from the handshake on, so a file deleted before the first call is noticed', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    const obsolete = source('Assets/ObsoleteTests.cs', T0 + 500);
    plugin.sourcesCompiledAt = T0 + 2000;
    compileOnRecompile(() => Date.now());
    const s = await open();
    await until(() => plugin.connectionCount > 0);
    await new Promise((r) => setTimeout(r, 150)); // the walk the hello starts
    rmSync(obsolete);
    expect(textOf(await s.call('mutate'))).toBe(`Recompiled first (sources changed): ${COMPILED}\nmutate ran in epoch 2`);
  });

  it('recompiles once for calls that arrive together', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    compileOnRecompile(() => T0 + 5000);
    const s = await open();
    const [a, b, c] = await Promise.all([s.call('mutate'), s.call('echo'), s.call('mutate')]);
    expect(names().filter((n) => n === 'recompile')).toHaveLength(1);
    expect(textOf(a)).toBe(`Recompiled first (sources changed): ${COMPILED}\nmutate ran in epoch 2`);
    expect(textOf(b)).toBe('echo ran in epoch 2');
    expect(textOf(c)).toBe('mutate ran in epoch 2');
  });

  it('notices a deleted source file', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    const obsolete = source('Assets/ObsoleteTests.cs', T0 + 500);
    plugin.sourcesCompiledAt = T0 + 2000;
    compileOnRecompile(() => Date.now());
    const s = await open();
    expect(textOf(await s.call('mutate'))).toBe('mutate ran in epoch 1');

    rmSync(obsolete);
    const r = await s.call('mutate');
    expect(textOf(r)).toBe(`Recompiled first (sources changed): ${COMPILED}\nmutate ran in epoch 2`);
    expect(textOf(await s.call('mutate'))).toBe('mutate ran in epoch 2');
    expect(names()).toEqual(['mutate', 'recompile', 'mutate', 'mutate']);
  });

  it('watches local file: packages of the manifest', async () => {
    source('Assets/Foo.cs', T0 - 5000);
    const pkg = path.join(box.dir, 'unity-plugin');
    source(path.join(pkg, 'Editor', 'Plugin.cs'), T0 + 1000);
    mkdirSync(path.join(project, 'Packages'), { recursive: true });
    writeFileSync(path.join(project, 'Packages', 'manifest.json'), JSON.stringify({ dependencies: { 'com.me.plugin': 'file:../../unity-plugin' } }));
    plugin.sourcesCompiledAt = T0;
    plugin.onCall = (c, p) => (c.name === 'recompile' ? failed() : ran(c, p));
    const s = await open();
    const r = await s.call('mutate');
    expect(textOf(r)).toContain('script sources changed (../unity-plugin/Editor/Plugin.cs) and the recompile failed');
  });

  it('runs a tool that only exists after the recompile', async () => {
    source('Assets/Editor/NewTool.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    const newTool: PluginTool = { ...echoTool, name: 'new_tool' };
    plugin.onCall = (c, p) =>
      c.name === 'recompile'
        ? answerAfterReload(p, c, COMPILED, () => {
          p.sourcesCompiledAt = T0 + 5000;
          p.tools = [recompileTool, echoTool, mutateTool, newTool];
          p.toolsHash = 'hash-2';
        })
        : ran(c, p);
    const s = await open();
    const r = await s.call('new_tool');
    expect(r.isError).toBeFalsy();
    expect(textOf(r)).toBe(`Recompiled first (sources changed): ${COMPILED}\nnew_tool ran in epoch 2`);
    expect(await s.toolNames()).toContain('new_tool');
  });

  it('treats an unknown compile time as stale', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = 0; // the project did not compile when the Editor started
    plugin.onCall = (c, p) => (c.name === 'recompile' ? failed() : ran(c, p));
    const s = await open();
    expect(textOf(await s.call('mutate'))).toContain('and the recompile failed');
  });
});

describe('stale code guard when it cannot recompile', () => {
  it('does not recompile in Play Mode: runs the tool with a warning', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.ping.isPlaying = true;
    const s = await open();
    const r = await s.call('mutate');
    expect(r.isError).toBeFalsy();
    expect(r.content).toEqual([
      {
        type: 'text',
        text: 'Warning: script sources changed since the last compile (Assets/Foo.cs), so Unity still runs the old code. ' +
          'Not recompiled in Play Mode.',
      },
      { type: 'text', text: 'mutate:{}' },
    ]);
    expect(names()).toEqual(['mutate']);

    // Back in Edit Mode the next call recompiles.
    plugin.ping.isPlaying = false;
    compileOnRecompile(() => T0 + 5000);
    expect(textOf(await s.call('mutate'))).toMatch(/^Recompiled first/);
  });

  it('does not recompile while Play Mode is being entered', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.ping.isPlaying = false; // not there yet
    plugin.ping.isPlayingOrWillChangePlaymode = true;
    const s = await open();
    const r = await s.call('mutate');
    expect(textOf(r)).toBe(
      'Warning: script sources changed since the last compile (Assets/Foo.cs), so Unity still runs the old code. ' +
      'Not recompiled in Play Mode.\nmutate:{}');
    expect(names()).toEqual(['mutate']);
  });

  it('asks the plugin to refuse the recompile in Play Mode, and warns when it does', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    const withFlag: PluginTool = {
      ...recompileTool,
      inputSchema: { type: 'object', properties: { force: { type: 'boolean' }, editModeOnly: { type: 'boolean' } } },
    };
    plugin.tools = [withFlag, echoTool, mutateTool];
    // The ping said Edit Mode, but Play Mode was requested before the recompile reached the main thread.
    plugin.onCall = (c, p) => {
      if (c.name !== 'recompile') return ran(c, p);
      p.respond({ type: 'response', id: c.id, ok: false, error: { code: 'busy', message: 'the Editor is in Play Mode or entering it; not recompiled (editModeOnly)' } });
      return undefined;
    };
    const s = await open();
    await until(async () => (await s.toolNames()).includes('recompile'));
    const r = await s.call('mutate');
    expect(plugin.calls[0]).toMatchObject({ name: 'recompile', args: { editModeOnly: true } });
    expect(r.isError).toBeFalsy();
    expect(textOf(r)).toBe(
      'Warning: script sources changed since the last compile (Assets/Foo.cs), so Unity still runs the old code. ' +
      'Unity did not recompile: [busy] the Editor is in Play Mode or entering it; not recompiled (editModeOnly)\nmutate ran in epoch 1');

    // An explicit recompile is the caller's own decision: passed through as given.
    await s.call('recompile', { force: true });
    expect(plugin.calls.at(-1)).toMatchObject({ name: 'recompile', args: { force: true } });
  });

  it('runs the tool with a warning when Unity refuses to recompile', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.onCall = (c, p) => {
      if (c.name !== 'recompile') return ran(c, p);
      p.respond({ type: 'response', id: c.id, ok: false, error: { code: 'busy', message: 'a run_tests job is going' } });
      return undefined;
    };
    const s = await open();
    const r = await s.call('mutate');
    expect(r.isError).toBeFalsy();
    expect(textOf(r)).toBe(
      'Warning: script sources changed since the last compile (Assets/Foo.cs), so Unity still runs the old code. ' +
      'Unity did not recompile: [busy] a run_tests job is going\nmutate ran in epoch 1');
  });

  it('gives up within the recompile timeout and does not run the tool', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.tools = [{ ...recompileTool, timeoutMs: 300 }, mutateTool];
    plugin.onCall = (c, p) => (c.name === 'recompile' ? undefined : ran(c, p));
    const s = await open();
    await until(async () => (await s.toolNames()).includes('recompile'));
    const started = Date.now();
    const r = await s.call('mutate');
    expect(Date.now() - started).toBeLessThan(3000);
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(
      /^"mutate" was not run: script sources changed \(Assets\/Foo\.cs\) and the recompile before it did not finish: "recompile" timed out after \d+ ms\..*Diagnosis: ready/);
    expect(names()).toEqual(['recompile']);
  });

  it('keeps the note when the tool itself fails after the recompile', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.onCall = (c, p) =>
      c.name === 'recompile'
        ? answerAfterReload(p, c, COMPILED, () => (p.sourcesCompiledAt = T0 + 5000))
        : { content: [{ type: 'text', text: 'no camera' }], isError: true };
    const s = await open();
    const r = await s.call('mutate');
    expect(r.isError).toBe(true);
    expect(textOf(r)).toBe(`Recompiled first (sources changed): ${COMPILED}\nno camera`);
  });
});

describe('stale code guard and modal dialogs', () => {
  const dialog: ModalDialogInfo = {
    title: 'Scene(s) Have Been Modified',
    message: 'The open scene has been modified externally.',
    buttons: ['Reload', 'Ignore'],
  };
  const DIAGNOSIS =
    'blocked by a modal dialog: "Scene(s) Have Been Modified" — The open scene has been modified externally. [Reload | Ignore]. ' +
    'Answer it with answer_dialog, or ask the user to.';
  const showDialog = () => Object.assign(plugin.ping, { msSinceUpdate: 3000, dialogs: [dialog] });
  const closeDialog = () => Object.assign(plugin.ping, { msSinceUpdate: 5, dialogs: undefined });

  it('does not recompile into an open dialog: says at once what blocks Unity', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    compileOnRecompile(() => T0 + 5000);
    showDialog();
    const s = await open();
    const started = Date.now();
    const r = await s.call('mutate');
    expect(Date.now() - started).toBeLessThan(1500);
    expect(r.isError).toBe(true);
    expect(textOf(r)).toBe(`"mutate" was not run: script sources changed (Assets/Foo.cs), and Unity is ${DIAGNOSIS}`);
    expect(names()).toEqual([]);

    closeDialog();
    expect(textOf(await s.call('mutate'))).toBe(`Recompiled first (sources changed): ${COMPILED}\nmutate ran in epoch 2`);
  });

  it('stops waiting when the recompile raises a dialog, and does not hold later calls behind it', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    let stuck: ToolCall | undefined;
    // The asset refresh finds the open scene changed on disk and asks: the main thread waits in that dialog.
    plugin.onCall = (c, p) => {
      if (c.name !== 'recompile') return ran(c, p);
      stuck = c;
      showDialog();
      return undefined;
    };
    const s = await open({ staleDialogPollMs: 50 });
    const started = Date.now();
    const [first, second] = await Promise.all([s.call('mutate'), s.call('echo')]);
    expect(Date.now() - started).toBeLessThan(3000); // not the recompile's 5 s, let alone the real 300 s
    expect(first.isError).toBe(true);
    expect(textOf(first)).toBe(
      '"mutate" was not run: script sources changed (Assets/Foo.cs) and the recompile before it did not finish: ' +
      `${DIAGNOSIS} The recompile is still due in Unity and runs once the dialog is closed.`);
    // The call that queued behind it sees the dialog in its own first look.
    expect(second.isError).toBe(true);
    expect(textOf(second)).toBe(`"echo" was not run: script sources changed (Assets/Foo.cs), and Unity is ${DIAGNOSIS}`);
    expect(names()).toEqual(['recompile']);

    // The dialog is answered: Unity finishes the recompile it had started, and the next call finds the code compiled.
    closeDialog();
    await plugin.reload([stuck!.id], 50, () => {
      plugin.sourcesCompiledAt = T0 + 5000;
      plugin.completed.push({ id: stuck!.id, response: { type: 'response', id: stuck!.id, ok: true, result: textResult(COMPILED) } });
    });
    expect(textOf(await s.call('mutate'))).toBe('mutate ran in epoch 2');
    expect(names()).toEqual(['recompile', 'mutate']);
  });

  it('does not poll for dialogs once the recompile has ended', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    compileOnRecompile(() => T0 + 5000);
    const s = await open({ staleDialogPollMs: 30 });
    await s.call('mutate');
    const pings = count('ping');
    await new Promise((r) => setTimeout(r, 200));
    expect(count('ping')).toBe(pings);
  });
});

describe('stale code guard policy', () => {
  const jobTools = ['get_job', 'cancel_job', 'clear_logs', 'get_logs'].map<PluginTool>((name) => ({ ...mutateTool, name }));

  it('never checks recompile, the job tools and the bridge tools', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.tools = [recompileTool, mutateTool, ...jobTools];
    plugin.onCall = (c) => textResult(`${c.name} ran`);
    const s = await open();
    for (const name of ['recompile', 'get_job', 'cancel_job', 'clear_logs']) {
      const r = await s.call(name);
      expect(r.content).toEqual([{ type: 'text', text: `${name} ran` }]);
    }
    expect(names()).toEqual(['recompile', 'get_job', 'cancel_job', 'clear_logs']);
    expect(count('ping')).toBe(0);

    expect((await s.call('wait_ready', { timeoutMs: 2000 })).isError).toBeFalsy();
    await s.call('select_instance');
    expect(names().filter((n) => n === 'recompile')).toHaveLength(1);
  });

  it('only warns on a passive read', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    plugin.tools = [recompileTool, mutateTool, ...jobTools];
    plugin.onCall = (c) => textResult(`${c.name} ran`);
    const s = await open();
    const r = await s.call('get_logs');
    expect(r.content).toEqual([
      {
        type: 'text',
        text: 'Warning: script sources changed since the last compile (Assets/Foo.cs), so Unity still runs the old code. Call recompile.',
      },
      { type: 'text', text: 'get_logs ran' },
    ]);
    expect(names()).toEqual(['get_logs']);

    // In Play Mode, also on the way into it, a recompile is not the next step: say when it is.
    const inPlayMode =
      'Warning: script sources changed since the last compile (Assets/Foo.cs), so Unity still runs the old code. ' +
      'Call recompile after leaving Play Mode.';
    plugin.ping.isPlaying = true;
    expect(textOf(await s.call('get_logs'))).toBe(`${inPlayMode}\nget_logs ran`);
    plugin.ping.isPlaying = false;
    plugin.ping.isPlayingOrWillChangePlaymode = true;
    expect(textOf(await s.call('get_logs'))).toBe(`${inPlayMode}\nget_logs ran`);
    plugin.ping.isPlayingOrWillChangePlaymode = false;
    expect(textOf(await s.call('get_logs'))).toMatch(/old code\. Call recompile\.\nget_logs ran$/);
    expect(names()).toEqual(['get_logs', 'get_logs', 'get_logs', 'get_logs']);
  });

  it('classifies tools by name and mode', () => {
    expect(stalePolicy('recompile', 'auto')).toBe('exempt');
    expect(stalePolicy('get_job', 'auto')).toBe('exempt');
    // Not worth a domain reload: a passive read, the Game view's own state, tools that only work in Play Mode.
    for (const tool of ['get_logs', 'get_game_view', 'set_game_view', 'record_frames', 'simulate_input']) {
      expect(stalePolicy(tool, 'auto')).toBe('warn');
      expect(stalePolicy(tool, 'off')).toBe('exempt');
    }
    for (const tool of ['run_tests', 'set_play_mode', 'run_csharp', 'screenshot', 'get_hierarchy', 'wait_for', 'get_ui', 'get_render_stats', 'my_project_tool']) {
      expect(stalePolicy(tool, 'auto')).toBe('recompile');
      expect(stalePolicy(tool, 'warn')).toBe('warn');
      expect(stalePolicy(tool, 'off')).toBe('exempt');
    }
    expect(stalePolicy('recompile', 'warn')).toBe('exempt');
  });

  it('lets read-only tools and saves run on the old code when the sources do not compile', () => {
    expect(runsOnOldCode('get_hierarchy', true)).toBe(true);
    expect(runsOnOldCode('my_read_only_project_tool', true)).toBe(true);
    for (const tool of ['save_scene', 'save_assets', 'save_prefab']) expect(runsOnOldCode(tool, false)).toBe(true);
    for (const tool of ['run_tests', 'run_csharp', 'set_play_mode', 'modify_object', 'open_scene']) expect(runsOnOldCode(tool, false)).toBe(false);
  });

  it('stays out of the way of a plugin that does not report its compile time', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    const s = await open();
    const r = await s.call('mutate');
    expect(r.content).toEqual([{ type: 'text', text: 'mutate:{}' }]);
    expect(plugin.requests).toEqual(['tools/list', 'tools/call mutate']);
    expect(textOf(await s.call('status'))).toContain('Stale guard: inactive — this plugin version does not report when it compiled the sources');
  });
});

describe('stale code guard modes', () => {
  beforeEach(() => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0;
    compileOnRecompile(() => T0 + 5000);
  });

  it('off: no check at all', async () => {
    const s = await open({ staleGuard: 'off' });
    const r = await s.call('mutate');
    expect(r.content).toEqual([{ type: 'text', text: 'mutate ran in epoch 1' }]);
    expect(plugin.requests).toEqual(['tools/list', 'tools/call mutate']);
    expect(textOf(await s.call('status'))).toContain(`Stale guard: off (${STALE_GUARD_ENV})`);
  });

  it('warn: runs the tool with a warning and never recompiles', async () => {
    const s = await open({ staleGuard: 'warn' });
    const r = await s.call('mutate');
    expect(textOf(r)).toBe(
      'Warning: script sources changed since the last compile (Assets/Foo.cs), so Unity still runs the old code. Call recompile.\n' +
      'mutate ran in epoch 1');
    expect(names()).toEqual(['mutate']);
  });

  it('auto is the default, and the environment variable selects the mode', async () => {
    const before = process.env[STALE_GUARD_ENV];
    try {
      delete process.env[STALE_GUARD_ENV];
      let s = await open();
      expect(textOf(await s.call('mutate'))).toMatch(/^Recompiled first/);
      await s.close();

      plugin.sourcesCompiledAt = T0;
      process.env[STALE_GUARD_ENV] = 'warn';
      s = await open();
      expect(textOf(await s.call('mutate'))).toMatch(/^Warning: script sources changed/);
      await s.close();

      process.env[STALE_GUARD_ENV] = 'OFF';
      s = await open();
      expect(textOf(await s.call('mutate'))).toBe(`mutate ran in epoch ${plugin.epoch}`);
      expect(names().filter((n) => n === 'recompile')).toHaveLength(1);
    } finally {
      if (before === undefined) delete process.env[STALE_GUARD_ENV];
      else process.env[STALE_GUARD_ENV] = before;
    }
  });

  it('parses the variable, falling back to auto with a log line', () => {
    const logged: string[] = [];
    const log = (m: string) => logged.push(m);
    expect(parseStaleMode(undefined, log)).toBe('auto');
    expect(parseStaleMode('', log)).toBe('auto');
    expect(parseStaleMode(' Warn ', log)).toBe('warn');
    expect(parseStaleMode('off', log)).toBe('off');
    expect(parseStaleMode('auto', log)).toBe('auto');
    expect(logged).toEqual([]);
    expect(parseStaleMode('yes', log)).toBe('auto');
    expect(logged).toEqual([`${STALE_GUARD_ENV}="yes" is not one of off, warn, auto; using auto`]);
  });
});

describe('stale code guard scan', () => {
  it('reuses a recent scan between calls', async () => {
    const foo = source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0 + 2000;
    compileOnRecompile(() => Date.now());
    const s = await open({ staleScan: { maxReuseMs: 400, reuseCostFactor: 1e9 } });
    await s.call('mutate');
    utimesSync(foo, (T0 + 3000) / 1000, (T0 + 3000) / 1000);
    // While the scan is reused the edit is not seen yet.
    expect(textOf(await s.call('mutate'))).toBe('mutate ran in epoch 1');
    await new Promise((r) => setTimeout(r, 450));
    expect(textOf(await s.call('mutate'))).toMatch(/^Recompiled first/);
  });

  it('does not make status wait for a slow walk', async () => {
    source('Assets/Foo.cs', T0 + 1000);
    plugin.sourcesCompiledAt = T0 + 2000;
    const s = await open();
    expect(textOf(await s.call('status'))).toContain('Stale guard: auto — sources are compiled; 1 source files watched');

    const scan = SourceWatcher.prototype.scan;
    const slow = vi.spyOn(SourceWatcher.prototype, 'scan').mockImplementation(async function (this: SourceWatcher, force?: boolean) {
      await new Promise((r) => setTimeout(r, 1500));
      return scan.call(this, force);
    });
    try {
      const started = Date.now();
      const status = textOf(await s.call('status'));
      expect(Date.now() - started).toBeLessThan(1000);
      expect(status).toContain('Stale guard: auto — sources are compiled; 1 source files watched (as of the previous walk; a new one is running)');
    } finally {
      slow.mockRestore();
    }
  });

  it('shows its state in status', async () => {
    const foo = source('Assets/Foo.cs', T0 + 1000);
    source('Assets/Bar.cs', T0 + 500);
    plugin.sourcesCompiledAt = T0 + 2000;
    const s = await open();
    expect(textOf(await s.call('status'))).toContain('Stale guard: auto — sources are compiled; 2 source files watched');
    utimesSync(foo, (T0 + 3000) / 1000, (T0 + 3000) / 1000);
    expect(textOf(await s.call('status'))).toContain(
      'Stale guard: auto — STALE: sources changed since the last compile (Assets/Foo.cs); 2 source files watched');
    expect(names()).toEqual([]);

    await s.close();
    session = await startSession({ home: box.home, roots: [project], staleScan: { maxFiles: 1 } });
    expect(textOf(await session.call('status'))).toMatch(/1 source files watched, scan cut short by its limits/);
  });
});
