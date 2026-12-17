import { mkdirSync, symlinkSync } from 'node:fs';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { LOST_MESSAGE } from '../src/link.js';
import { FakePlugin } from './fakePlugin.js';
import { DEAD_PID, sandbox, startSession, textOf, until, type Sandbox, type TestSession } from './helpers.js';

let box: Sandbox;
let plugins: FakePlugin[];
let session: TestSession | undefined;

beforeEach(() => {
  box = sandbox();
  plugins = [];
});

afterEach(async () => {
  await session?.close();
  session = undefined;
  for (const p of plugins) await p.dispose();
  box.cleanup();
});

async function unity(rel: string, opts: { pid?: number } = {}): Promise<FakePlugin> {
  const p = await new FakePlugin({ home: box.home, projectPath: box.project(rel), ...opts }).start();
  p.onCall = (c) => ({ content: [{ type: 'text', text: `${rel}:${c.name}` }] });
  plugins.push(p);
  return p;
}

const open = async (roots: string[], clientRoots?: string[]) =>
  (session = await startSession({ home: box.home, roots, clientRoots }));

describe('instance selection by session roots', () => {
  it('selects the project when the root is inside it', async () => {
    await unity('repo/Client/Game');
    const sub = path.join(box.dir, 'repo/Client/Game/Assets/Scripts');
    mkdirSync(sub, { recursive: true });
    const s = await open([sub]);
    expect(textOf(await s.call('echo'))).toBe('repo/Client/Game:echo');
  });

  it('selects the project when it is inside the root', async () => {
    await unity('repo/Client/Game');
    const s = await open([path.join(box.dir, 'repo')]);
    expect(textOf(await s.call('echo'))).toBe('repo/Client/Game:echo');
  });

  it('does not treat a sibling with a common prefix as a match', async () => {
    await unity('Game');
    mkdirSync(path.join(box.dir, 'GameTools'), { recursive: true });
    const s = await open([path.join(box.dir, 'GameTools')]);
    const r = await s.call('echo');
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/no running Unity instance matches/);
  });

  it('resolves symlinked roots', async () => {
    await unity('real/Game');
    symlinkSync(path.join(box.dir, 'real'), path.join(box.dir, 'link'));
    const s = await open([path.join(box.dir, 'link/Game')]);
    expect(textOf(await s.call('echo'))).toBe('real/Game:echo');
  });

  it.runIf(process.platform === 'darwin')('compares paths case-insensitively on macOS', async () => {
    await unity('repo/Game');
    const s = await open([path.join(box.dir, 'REPO')]);
    expect(textOf(await s.call('echo'))).toBe('repo/Game:echo');
  });

  it('ignores instances whose pid is dead', async () => {
    await unity('repo/Old', { pid: DEAD_PID });
    await unity('repo/Game');
    const s = await open([path.join(box.dir, 'repo')]);
    expect(textOf(await s.call('echo'))).toBe('repo/Game:echo');
    const status = textOf(await s.call('status'));
    expect(status).toMatch(/repo\/Old .*not running/);
  });

  it('asks for select_instance when several instances match, then uses the chosen one', async () => {
    await unity('repo/A');
    const b = await unity('repo/B');
    const s = await open([path.join(box.dir, 'repo')]);

    const r = await s.call('echo');
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/2 running Unity instances match.*select_instance/s);

    const list = textOf(await s.call('select_instance'));
    expect(list).toContain(b.id);
    expect(list).toContain('repo/A');

    const sel = await s.call('select_instance', { id: b.id });
    expect(sel.isError).toBeFalsy();
    expect(textOf(await s.call('echo'))).toBe('repo/B:echo');
    expect(textOf(await s.call('status'))).toContain(`Selected: ${b.id}`);
  });

  it('selects by projectPath, including one outside the session roots', async () => {
    await unity('elsewhere/Game');
    mkdirSync(path.join(box.dir, 'session'), { recursive: true });
    const s = await open([path.join(box.dir, 'session')]);
    expect((await s.call('echo')).isError).toBe(true);
    const sel = await s.call('select_instance', { projectPath: path.join(box.dir, 'elsewhere/Game/') });
    expect(sel.isError).toBeFalsy();
    expect(textOf(await s.call('echo'))).toBe('elsewhere/Game:echo');
  });

  it('keeps the current instance and its calls when another matching Unity starts', async () => {
    const a = await unity('repo/A');
    a.onCall = async (c) => {
      await new Promise((r) => setTimeout(r, 600));
      return { content: [{ type: 'text', text: `repo/A:${c.name}` }] };
    };
    const s = await open([path.join(box.dir, 'repo')]);
    const pending = s.call('mutate');
    await new Promise((r) => setTimeout(r, 200));
    await unity('repo/B');
    const r = await pending;
    expect(textOf(r)).toBe('repo/A:mutate');
    expect(textOf(await s.call('echo'))).toBe('repo/A:echo');
  });

  it('reports a mutating call cut off by switching instances as lost, not as never run', async () => {
    const a = await unity('repo/A');
    const b = await unity('repo/B');
    a.onCall = () => undefined; // never answers
    const s = await open([path.join(box.dir, 'repo')]);
    await s.call('select_instance', { id: a.id });
    const pending = s.call('mutate');
    await a.waitForCall((c) => c.name === 'mutate');
    await s.call('select_instance', { id: b.id });
    expect(textOf(await pending)).toBe(LOST_MESSAGE);
  });

  it('returns from a manual choice to automatic selection', async () => {
    const a = await unity('repo/A');
    const s = await open([path.join(box.dir, 'repo')]);
    await s.call('select_instance', { id: a.id });
    expect(textOf(await s.call('status'))).toContain('(manual)');
    const r = await s.call('select_instance', { id: 'auto' });
    expect(textOf(r)).toContain(`Automatic selection: ${a.id}`);
    expect(textOf(await s.call('status'))).toContain('(auto)');

    // A manual choice whose Editor quits (instance file deleted) also falls back to auto.
    const b = await unity('elsewhere/B');
    await s.call('select_instance', { id: b.id });
    await b.dispose();
    b.removeInstanceFile();
    expect(textOf(await s.call('echo'))).toBe('repo/A:echo');
  });

  it('rejects an unknown id', async () => {
    await unity('Game');
    const s = await open([box.dir]);
    const r = await s.call('select_instance', { id: 'deadbeef0000' });
    expect(r.isError).toBe(true);
    expect(textOf(r)).toContain('Known instances');
  });

  it('uses roots from the client (roots/list)', async () => {
    await unity('other/Game');
    mkdirSync(path.join(box.dir, 'cwd'), { recursive: true });
    const s = await open([path.join(box.dir, 'cwd')], [path.join(box.dir, 'other')]);
    await until(() => s.bridge.roots.length === 2);
    expect(textOf(await s.call('echo'))).toBe('other/Game:echo');
  });

  it('picks up a Unity instance started after the session', async () => {
    const s = await open([path.join(box.dir, 'repo')]);
    expect(await s.toolNames()).toEqual(['status', 'select_instance', 'wait_ready', 'answer_dialog']);
    await unity('repo/Game');
    await until(() => s.listChanged() > 0);
    expect(await s.toolNames()).toContain('echo');
    expect(textOf(await s.call('echo'))).toBe('repo/Game:echo');
  });
});
