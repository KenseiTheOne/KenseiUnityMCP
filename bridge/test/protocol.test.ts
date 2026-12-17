import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { LOST_MESSAGE } from '../src/link.js';
import { echoTool, FakePlugin, mutateTool, textResult } from './fakePlugin.js';
import { sandbox, startSession, textOf, until, type Sandbox, type TestSession } from './helpers.js';

let box: Sandbox;
let plugin: FakePlugin;
let session: TestSession | undefined;

beforeEach(async () => {
  box = sandbox();
  plugin = await new FakePlugin({ home: box.home, projectPath: box.project('Game') }).start();
});

afterEach(async () => {
  await session?.close();
  session = undefined;
  await plugin.dispose();
  box.cleanup();
});

const open = async () => (session = await startSession({ home: box.home, roots: [box.project('Game')] }));

describe('handshake and calls', () => {
  it('sends a strict hello and forwards tool calls', async () => {
    const s = await open();
    const r = await s.call('echo', { text: 'hi' });
    expect(r.isError).toBeFalsy();
    expect(textOf(r)).toBe('echo:{"text":"hi"}');
    expect(plugin.hellos[0]).toEqual({ type: 'hello', protocol: 1, token: plugin.token, client: 'kensei-unity-mcp/0.3.1' });
  });

  it('lists built-in tools plus plugin tools with read-only hints', async () => {
    const s = await open();
    await until(async () => (await s.toolNames()).includes('echo'));
    const { tools } = await s.client.listTools();
    expect(tools.map((t) => t.name)).toEqual(['status', 'select_instance', 'wait_ready', 'answer_dialog', 'echo', 'mutate']);
    expect(tools.find((t) => t.name === 'echo')?.annotations?.readOnlyHint).toBe(true);
    expect(tools.find((t) => t.name === 'mutate')?.annotations?.readOnlyHint).toBe(false);
  });

  it('passes the tool result through as-is, including images and isError', async () => {
    plugin.onCall = () => ({
      content: [{ type: 'image', data: 'AAAA', mimeType: 'image/png' }, { type: 'text', text: '1×1, ~1 tokens' }],
      isError: false,
    });
    const s = await open();
    const r = await s.call('echo');
    expect(r.content[0]).toEqual({ type: 'image', data: 'AAAA', mimeType: 'image/png' });

    plugin.onCall = () => ({ content: [{ type: 'text', text: 'no camera' }], isError: true });
    const e = await s.call('echo');
    expect(e.isError).toBe(true);
    expect(textOf(e)).toBe('no camera');
  });

  it('turns plugin protocol errors into isError results', async () => {
    const s = await open();
    const r = await s.call('nope');
    expect(r.isError).toBe(true);
    expect(textOf(r)).toContain('[unknown_tool]');
  });

  it('reports a rejected token at once instead of waiting out the connect timeout', async () => {
    await plugin.stop();
    plugin = await new FakePlugin({ home: box.home, projectPath: box.project('Game'), acceptToken: 'other' }).start();
    session = await startSession({ home: box.home, roots: [box.project('Game')], connectTimeoutMs: 60_000 });
    const started = Date.now();
    const r = await session.call('echo');
    expect(Date.now() - started).toBeLessThan(5000);
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/rejected the connection \(handshake rejected: invalid token\)/);
    expect(plugin.calls).toHaveLength(0);
    expect(textOf(await session.call('status'))).toMatch(/Diagnosis: connection rejected by the plugin/);
    const w = await session.call('wait_ready', { timeoutMs: 30_000 });
    expect(w.isError).toBe(true);
    expect(Date.now() - started).toBeLessThan(10_000);
  });

  it('rejects unknown or mistyped arguments of built-in tools', async () => {
    const s = await open();
    const bad = await s.call('wait_ready', { timeoutMs: 'soon' });
    expect(bad.isError).toBe(true);
    expect(textOf(bad)).toMatch(/'timeoutMs' must be an integer/);
    const unknown = await s.call('status', { bogus: 1 });
    expect(unknown.isError).toBe(true);
    expect(textOf(unknown)).toMatch(/unknown argument 'bogus'/);
  });

  it('handles large responses split across many chunks', async () => {
    const big = 'x'.repeat(3 * 1024 * 1024);
    plugin.onCall = () => ({ content: [{ type: 'image', data: big, mimeType: 'image/jpeg' }] });
    const s = await open();
    const r = await s.call('echo');
    expect(r.content[0]).toMatchObject({ type: 'image', mimeType: 'image/jpeg' });
    expect((r.content[0] as { data: string }).data.length).toBe(big.length);
  });
});

describe('domain reload', () => {
  it('completes a carried request from hello.completed', async () => {
    plugin.onCall = (c, p) => {
      if (c.name !== 'mutate') return textResult('echo');
      void p.reload([c.id], 200, () => {
        p.completed.push({ id: c.id, response: { type: 'response', id: c.id, ok: true, result: textResult('OK, 1.2 s, 0 errors') } });
      });
      return undefined;
    };
    const s = await open();
    const r = await s.call('mutate');
    expect(r.isError).toBeFalsy();
    expect(textOf(r)).toBe('OK, 1.2 s, 0 errors');
    expect(plugin.epoch).toBe(2);
    expect(plugin.calls.filter((c) => c.name === 'mutate')).toHaveLength(1);
  });

  it('accepts a late response for a carried id on the new connection', async () => {
    let carriedId = '';
    plugin.onCall = (c, p) => {
      carriedId = c.id;
      void p.reload([c.id], 100);
      return undefined;
    };
    const s = await open();
    const pending = s.call('mutate');
    await until(() => plugin.epoch === 2 && plugin.connectionCount > 0);
    await new Promise((r) => setTimeout(r, 100));
    plugin.respond({ type: 'response', id: carriedId, ok: true, result: textResult('entered play mode') });
    const r = await pending;
    expect(textOf(r)).toBe('entered play mode');
  });

  it('does not resend a carried read-only call and completes it from hello.completed', async () => {
    plugin.onCall = (c, p) => {
      void p.reload([c.id], 200, () => {
        p.completed.push({ id: c.id, response: { type: 'response', id: c.id, ok: true, result: textResult('job passed') } });
      });
      return undefined;
    };
    const s = await open();
    const r = await s.call('echo');
    expect(textOf(r)).toBe('job passed');
    expect(plugin.calls.filter((c) => c.name === 'echo')).toHaveLength(1);
  });

  it('accepts a late response for a carried read-only call without resending it', async () => {
    let carriedId = '';
    plugin.onCall = (c, p) => {
      carriedId = c.id;
      void p.reload([c.id], 100);
      return undefined;
    };
    const s = await open();
    const pending = s.call('echo');
    await until(() => plugin.epoch === 2 && plugin.connectionCount > 0);
    await new Promise((r) => setTimeout(r, 100));
    plugin.respond({ type: 'response', id: carriedId, ok: true, result: textResult('job running') });
    expect(textOf(await pending)).toBe('job running');
    expect(plugin.calls.filter((c) => c.name === 'echo')).toHaveLength(1);
  });

  it('carries one call through two reloads in a row', async () => {
    let carriedId = '';
    plugin.onCall = (c, p) => {
      carriedId = c.id;
      void p.reload([c.id], 100);
      return undefined;
    };
    const s = await open();
    const pending = s.call('mutate');
    await until(() => plugin.epoch === 2 && plugin.connectionCount > 0);
    await new Promise((r) => setTimeout(r, 100));
    await plugin.reload([carriedId], 100);
    await until(() => plugin.epoch === 3 && plugin.connectionCount > 0);
    await new Promise((r) => setTimeout(r, 100));
    plugin.respond({ type: 'response', id: carriedId, ok: true, result: textResult('after two reloads') });
    expect(textOf(await pending)).toBe('after two reloads');
    expect(plugin.calls.filter((c) => c.name === 'mutate')).toHaveLength(1);
  });

  it('waits out a slow reload when a call starts while Unity is down', async () => {
    const s = await open();
    await s.call('echo');
    const reload = plugin.reload([], 800);
    await new Promise((r) => setTimeout(r, 100));
    const r = await s.call('mutate');
    await reload;
    expect(r.isError).toBeFalsy();
    expect(plugin.calls.filter((c) => c.name === 'mutate')).toHaveLength(1);
  });

  it('reconnects to a new port and token after an Editor restart', async () => {
    const projectPath = box.project('Game');
    const s = await open();
    await s.call('echo');
    await plugin.stop();
    plugin = await new FakePlugin({ home: box.home, projectPath }).start();
    const r = await s.call('echo', { n: 2 });
    expect(textOf(r)).toBe('echo:{"n":2}');
  });
});

describe('reload edge cases', () => {
  it('holds requests when a reloading event arrives in the same chunk as hello', async () => {
    plugin.afterHello = [{ type: 'event', event: 'reloading', epoch: 1, carried: [] }];
    let epochAtCall = 0;
    plugin.onCall = (_c, p) => {
      epochAtCall = p.epoch;
      return textResult('done');
    };
    const s = await open();
    await until(() => plugin.connectionCount > 0);
    const pending = s.call('mutate');
    await new Promise((r) => setTimeout(r, 200));
    expect(plugin.calls).toHaveLength(0); // not sent into the dying domain
    await plugin.reload([], 100);
    const r = await pending;
    expect(textOf(r)).toBe('done');
    expect(epochAtCall).toBe(2);
  });

  it('reports a carried request as lost when the next domain drops without reloading', async () => {
    plugin.tools = [{ ...mutateTool, timeoutMs: 8000 }];
    plugin.onCall = (c, p) => {
      void p.reload([c.id], 100);
      return undefined;
    };
    const s = await open();
    await until(async () => (await s.toolNames()).includes('mutate'));
    const started = Date.now();
    const pending = s.call('mutate');
    await until(() => plugin.epoch === 2 && plugin.connectionCount > 0);
    await new Promise((r) => setTimeout(r, 100));
    plugin.drop();
    const r = await pending;
    expect(textOf(r)).toBe(LOST_MESSAGE);
    expect(Date.now() - started).toBeLessThan(4000);
  });
});

describe('disconnect without reloading', () => {
  it('retries a read-only call once', async () => {
    let attempts = 0;
    plugin.onCall = (c, p) => {
      if (++attempts === 1) {
        p.drop();
        return undefined;
      }
      return textResult(`attempt ${attempts}`);
    };
    const s = await open();
    const r = await s.call('echo');
    expect(textOf(r)).toBe('attempt 2');
  });

  it('gives up on a read-only call dropped twice', async () => {
    plugin.onCall = (_c, p) => {
      p.drop();
      return undefined;
    };
    const s = await open();
    const r = await s.call('echo');
    expect(r.isError).toBe(true);
    expect(textOf(r)).toBe(LOST_MESSAGE);
    expect(plugin.calls).toHaveLength(2);
  });

  it('does not retry a mutating call and reports an unknown result', async () => {
    plugin.onCall = (_c, p) => {
      p.drop();
      return undefined;
    };
    const s = await open();
    const r = await s.call('mutate');
    expect(r.isError).toBe(true);
    expect(textOf(r)).toBe('Unity domain reloaded/connection lost during the call; result unknown');
    expect(plugin.calls).toHaveLength(1);
  });

  it('treats a reload that does not carry the request like a drop', async () => {
    plugin.onCall = (_c, p) => {
      void p.reload([], 100);
      return undefined;
    };
    const s = await open();
    const r = await s.call('mutate');
    expect(textOf(r)).toBe(LOST_MESSAGE);
  });
});

describe('hung main thread', () => {
  it('times out a silent tools/call and diagnoses a busy main thread', async () => {
    plugin.tools = [{ ...mutateTool, timeoutMs: 300 }];
    plugin.onCall = (_c, p) => {
      p.ping.msSinceUpdate = 12_000;
      return undefined;
    };
    const s = await open();
    await until(async () => (await s.toolNames()).includes('mutate'));
    const started = Date.now();
    const r = await s.call('mutate');
    expect(Date.now() - started).toBeLessThan(3000);
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/timed out after 300 ms/);
    expect(textOf(r)).toMatch(/may still be running in Unity/);
    expect(textOf(r)).toMatch(/main thread busy: no editor update for 12\.0 s/);

    const status = textOf(await s.call('status'));
    expect(status).toContain('main thread busy');
  });
});

describe('modal dialogs', () => {
  const saveDialog = {
    title: 'Scene(s) Have Been Modified',
    message: 'Do you want to save the changes you made in the scenes:\n Assets/Main.unity\n\nYour changes will be lost if you don\'t save them.',
    buttons: ['Save', "Don't Save", 'Cancel'],
  };
  const described =
    '"Scene(s) Have Been Modified" — Do you want to save the changes you made in the scenes: Assets/Main.unity ' +
    "Your changes will be lost if you don't save them. [Save | Don't Save | Cancel]";

  it('names the dialog in status and in a timeout diagnosis', async () => {
    plugin.tools = [{ ...mutateTool, timeoutMs: 300 }];
    plugin.onCall = (_c, p) => {
      p.ping.msSinceUpdate = 12_000;
      p.ping.dialogs = [saveDialog];
      return undefined;
    };
    const s = await open();
    await until(async () => (await s.toolNames()).includes('mutate'));
    const r = await s.call('mutate');
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/timed out after 300 ms/);
    expect(textOf(r)).toContain(`Diagnosis: blocked by a modal dialog: ${described}. Answer it with answer_dialog, or ask the user to.`);

    const status = textOf(await s.call('status'));
    expect(status).toContain(`Diagnosis: blocked by a modal dialog: ${described}.`);
    expect(status).not.toContain('main thread busy');
  });

  it('reports a dialog before the main thread counts as busy, with the test job', async () => {
    plugin.ping.msSinceUpdate = 1500;
    plugin.ping.dialogs = [{ title: 'Hello', message: '', buttons: ['OK'] }, saveDialog];
    plugin.ping.testJob = { jobId: 't1', mode: 'editMode', phase: 'running' };
    const s = await open();
    expect(textOf(await s.call('status'))).toContain(
      'Diagnosis: blocked by a modal dialog: "Hello" [OK] (and 1 more modal window(s) behind it). ' +
      'Answer it with answer_dialog, or ask the user to.; test job t1 running (editMode, running)');
  });

  it('says a dialog without buttons has to be closed by the user', async () => {
    plugin.ping.msSinceUpdate = 8000;
    plugin.ping.dialogs = [{ title: 'Open Scene', message: '', buttons: [] }];
    const s = await open();
    expect(textOf(await s.call('status'))).toContain(
      'Diagnosis: blocked by a modal dialog: "Open Scene". It has no button answer_dialog can press ' +
      '(a modal Editor window or a file picker): ask the user to close it.');
  });

  it('says no dialog was found when the plugin looked, and keeps the old wording when it did not', async () => {
    plugin.ping.msSinceUpdate = 12_000;
    const s = await open();
    expect(textOf(await s.call('status'))).toContain('main thread busy: no editor update for 12.0 s (modal dialog, asset import or a long operation)');
    plugin.ping.dialogs = [];
    expect(textOf(await s.call('status'))).toContain('main thread busy: no editor update for 12.0 s (no modal dialog found: asset import, compilation or a long operation)');
    delete plugin.ping.dialogs;
    plugin.ping.dialogProbe = 'unanswered';
    expect(textOf(await s.call('status'))).toContain('(no modal dialog found: asset import, compilation or a long operation)');
  });

  it('survives malformed dialog entries from the plugin', async () => {
    plugin.ping.msSinceUpdate = 12_000;
    plugin.ping.dialogs = [null, { title: 7, buttons: 'x' }] as never;
    const s = await open();
    const status = await s.call('status');
    expect(status.isError).toBeFalsy();
    expect(textOf(status)).toContain('Diagnosis: blocked by a modal dialog: "". It has no button answer_dialog can press');
  });

  it('wait_ready fails at once while a dialog is open', async () => {
    plugin.ping.msSinceUpdate = 3000;
    plugin.ping.dialogs = [saveDialog];
    const s = await open();
    const started = Date.now();
    const r = await s.call('wait_ready', { timeoutMs: 30_000 });
    expect(Date.now() - started).toBeLessThan(5000);
    expect(r.isError).toBe(true);
    expect(textOf(r)).toContain(`Unity not ready: blocked by a modal dialog: ${described}.`);
  });

  it('answer_dialog sends dialog/answer and reports that the dialog closed', async () => {
    plugin.onAnswer = (p) => ({ pressed: String(p.button), title: saveDialog.title, closed: true, dialogs: [] });
    const s = await open();
    const r = await s.call('answer_dialog', { button: 'Save', title: saveDialog.title });
    expect(r.isError).toBeFalsy();
    expect(textOf(r)).toBe('Pressed "Save" in "Scene(s) Have Been Modified": the dialog closed.');
    expect(plugin.answers).toEqual([{ button: 'Save', title: saveDialog.title }]);
    expect(plugin.calls).toHaveLength(0); // not a tools/call: the main thread is blocked

    plugin.onAnswer = () => ({ pressed: "Don't Save", title: saveDialog.title, closed: true, dialogs: [{ title: 'Next', message: 'Sure?', buttons: ['Yes', 'No'] }] });
    const byIndex = await s.call('answer_dialog', { index: 2 });
    expect(textOf(byIndex)).toBe('Pressed "Don\'t Save" in "Scene(s) Have Been Modified": the dialog closed. Another modal dialog is open now: "Next" — Sure? [Yes | No]');
    expect(plugin.answers[1]).toEqual({ index: 2 });
  });

  it('answer_dialog reports a dialog that stays open as an error', async () => {
    plugin.onAnswer = () => ({ pressed: 'Save', title: 'T', closed: false, dialogs: [{ title: 'T', message: '', buttons: ['Save'] }] });
    const s = await open();
    const r = await s.call('answer_dialog', { button: 'Save' });
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/Pressed "Save" in "T", but the dialog is still open/);
  });

  it('answer_dialog passes plugin refusals through', async () => {
    plugin.onAnswer = () => ({ error: { code: 'button_not_found', message: 'the dialog "T" has no button "Yes"; its buttons: Save | Cancel; nothing was pressed' } });
    const s = await open();
    const r = await s.call('answer_dialog', { button: 'Yes' });
    expect(r.isError).toBe(true);
    expect(textOf(r)).toBe('answer_dialog failed [button_not_found]: the dialog "T" has no button "Yes"; its buttons: Save | Cancel; nothing was pressed');
  });

  it('answer_dialog explains a plugin that predates dialogs', async () => {
    const s = await open();
    await s.call('status'); // connected: the plugin version is known
    const r = await s.call('answer_dialog', { button: 'OK' });
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/answer_dialog needs a newer Unity plugin: the running one \(0\.1\.0\) cannot look at dialogs/);
  });

  it('answer_dialog needs exactly one of button and index', async () => {
    plugin.onAnswer = () => ({ pressed: 'x', title: 'x', closed: true, dialogs: [] });
    const s = await open();
    for (const args of [{}, { button: 'OK', index: 1 }, { title: 'T' }]) {
      const r = await s.call('answer_dialog', args);
      expect(r.isError).toBe(true);
      expect(textOf(r)).toMatch(/give either 'button' \(a label\) or 'index' \(1-based\)/);
    }
    expect(textOf(await s.call('answer_dialog', { index: 0 }))).toMatch(/'index' must be an integer >= 1/);
    expect(textOf(await s.call('answer_dialog', { button: 3 }))).toMatch(/'button' must be a string/);
    expect(plugin.answers).toHaveLength(0);
  });

  it('answer_dialog reports an unanswered request with a diagnosis', async () => {
    await plugin.stop();
    plugin.removeInstanceFile();
    const s = await open();
    const r = await s.call('answer_dialog', { button: 'OK' });
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/No Unity instance selected|answer_dialog failed: /);
  });
});

describe('tool list', () => {
  it('notifies list_changed when toolsHash changes and caches the list on disk', async () => {
    const s = await open();
    await until(async () => (await s.toolNames()).includes('echo'));
    const cacheFile = path.join(box.home, 'tools-cache', `${plugin.id}.json`);
    expect(JSON.parse(readFileSync(cacheFile, 'utf8')).toolsHash).toBe('hash-1');
    const before = s.listChanged();

    await plugin.reload([], 50, () => {
      plugin.tools = [echoTool, mutateTool, { ...echoTool, name: 'screenshot' }];
      plugin.toolsHash = 'hash-2';
    });
    await until(() => s.listChanged() > before);
    expect(await s.toolNames()).toContain('screenshot');
    expect(JSON.parse(readFileSync(cacheFile, 'utf8')).toolsHash).toBe('hash-2');
  });

  it('serves cached tools while Unity is not running', async () => {
    const s = await open();
    await until(async () => (await s.toolNames()).includes('echo'));
    await s.close();
    session = undefined;
    await plugin.stop();
    plugin.removeInstanceFile();

    session = await startSession({ home: box.home, roots: [box.project('Game')] });
    expect(await session.toolNames()).toEqual(['status', 'select_instance', 'wait_ready', 'answer_dialog', 'echo', 'mutate']);
    const r = await session.call('echo');
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/No Unity instance selected.*select_instance/);
  });

  it('ignores malformed tools-cache files', async () => {
    await plugin.stop();
    plugin.removeInstanceFile();
    const dir = path.join(box.home, 'tools-cache');
    mkdirSync(dir, { recursive: true });
    const projectPath = box.project('Game');
    writeFileSync(path.join(dir, 'aaaaaaaaaaaa.json'), JSON.stringify({
      id: 'aaaaaaaaaaaa', projectPath, toolsHash: 'h1', savedAt: '2026-01-01T00:00:00Z', tools: [echoTool],
    }));
    writeFileSync(path.join(dir, 'bbbbbbbbbbbb.json'), JSON.stringify({ // no toolsHash/savedAt, broken tools
      id: 'bbbbbbbbbbbb', projectPath, tools: [echoTool, { description: 'no name' }, 42],
    }));
    writeFileSync(path.join(dir, 'cccccccccccc.json'), JSON.stringify({
      id: 'cccccccccccc', projectPath, toolsHash: 'h3', savedAt: '2026-02-01T00:00:00Z', tools: [null],
    }));
    const s = await open();
    expect(await s.toolNames()).toEqual(['status', 'select_instance', 'wait_ready', 'answer_dialog', 'echo']);
  });

  it('never fails tools/list, even with no Unity and no cache', async () => {
    await plugin.stop();
    plugin.removeInstanceFile();
    const s = await open();
    expect(await s.toolNames()).toEqual(['status', 'select_instance', 'wait_ready', 'answer_dialog']);
    expect(existsSync(path.join(box.home, 'tools-cache'))).toBe(false);
  });
});

describe('status and wait_ready', () => {
  it('reports ready with ping details', async () => {
    const s = await open();
    const t = textOf(await s.call('status'));
    expect(t).toContain(`Selected: ${plugin.id}`);
    expect(t).toContain('(auto)');
    expect(t).toContain('Diagnosis: ready');
    expect(t).toContain('"signalTick":true');
  });

  it('shows the run_tests job in progress, also in a timeout diagnosis', async () => {
    plugin.ping.testJob = { jobId: 't1234abcd', mode: 'playMode', phase: 'starting' };
    plugin.tools = [{ ...mutateTool, timeoutMs: 300 }];
    plugin.onCall = () => undefined;
    const s = await open();
    const t = textOf(await s.call('status'));
    expect(t).toContain('Diagnosis: ready (test job t1234abcd running (playMode, starting))');
    expect(t).toContain('"testJob":{"jobId":"t1234abcd","mode":"playMode","phase":"starting"}');

    await until(async () => (await s.toolNames()).includes('mutate'));
    const r = await s.call('mutate');
    expect(textOf(r)).toMatch(/timed out after 300 ms.*Diagnosis: ready \(test job t1234abcd running \(playMode, starting\)\)/s);

    plugin.ping.msSinceUpdate = 12_000;
    expect(textOf(await s.call('status'))).toMatch(/main thread busy: .*; test job t1234abcd running/);

    plugin.ping.msSinceUpdate = 5;
    delete plugin.ping.testJob; // no job, or an older plugin
    expect(textOf(await s.call('status'))).toContain('Diagnosis: ready\n');
  });

  it('reports tools the plugin rejected', async () => {
    plugin.ping.rejectedTools = 2;
    const s = await open();
    const t = textOf(await s.call('status'));
    expect(t).toMatch(/Rejected tools: 2 \[UnityTool\] method\(s\) not registered/);
    plugin.ping.rejectedTools = 0;
    expect(textOf(await s.call('status'))).not.toContain('Rejected tools');
  });

  it('reports "not responding" when the pid is alive but nothing answers', async () => {
    const s = await open();
    await s.call('echo');
    await plugin.stop(); // instance file stays, pid (this process) is alive
    const t = textOf(await s.call('status'));
    expect(t).toMatch(/Diagnosis: not responding/);
  });

  it('reports "reloading" during a domain reload', async () => {
    const s = await open();
    await s.call('echo');
    const reload = plugin.reload([], 1500);
    await new Promise((r) => setTimeout(r, 200));
    const t = textOf(await s.call('status'));
    expect(t).toContain('Diagnosis: reloading');
    await reload;
  });

  it('reports "Unity not running" for a dead pid', async () => {
    const s = await open();
    await s.call('echo');
    await plugin.stop();
    plugin.writeInstanceFile({ pid: 0x3fffffff });
    const t = textOf(await s.call('status'));
    expect(t).toMatch(/Unity not running/);
  });

  it('wait_ready waits until compilation ends', async () => {
    const s = await open();
    const started = Date.now();
    plugin.ping.isCompiling = true;
    setTimeout(() => (plugin.ping.isCompiling = false), 600);
    const r = await s.call('wait_ready', { timeoutMs: 5000 });
    expect(r.isError).toBeFalsy();
    expect(textOf(r)).toMatch(/Unity ready/);
    expect(Date.now() - started).toBeGreaterThanOrEqual(500);
  });

  it('wait_ready does not report ready while the main thread is stuck', async () => {
    plugin.ping.msSinceUpdate = 45_000;
    const s = await open();
    const r = await s.call('wait_ready', { timeoutMs: 500 });
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/not ready after 500 ms: main thread busy: no editor update for 45\.0 s/);
  });

  it('wait_ready fails after its timeout', async () => {
    plugin.ping.isUpdating = true;
    const s = await open();
    const r = await s.call('wait_ready', { timeoutMs: 500 });
    expect(r.isError).toBe(true);
    expect(textOf(r)).toMatch(/not ready after 500 ms: importing assets/);
  });
});
