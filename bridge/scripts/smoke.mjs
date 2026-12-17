#!/usr/bin/env node
// End-to-end smoke test against a live Unity Editor with the plugin installed (TestProject~).
// Spawns the built bridge (dist/index.js) over stdio and walks the M1 tool set.
// Usage: npm run build && node scripts/smoke.mjs   (SMOKE_VERBOSE=1 shows bridge stderr)
import { existsSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { getDefaultEnvironment, StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';

const bridgeDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repo = path.resolve(bridgeDir, '..');
const project = path.join(repo, 'TestProject~');
const outDir = path.join(repo, 'e2e-output');
const scriptDir = path.join(project, 'Assets', 'KenseiSmoke');
const scriptFile = path.join(scriptDir, 'SmokeProbe.cs');

const BROKEN = `namespace KenseiSmoke
{
    public static class SmokeProbe
    {
        public static int Value() => "not an int";
    }
}
`;
const BROKEN_LINE = 5;
const FIXED = BROKEN.replace('"not an int"', '42');

const verbose = !!process.env.SMOKE_VERBOSE;
const bridgeLog = [];
const t0 = Date.now();
const elapsed = () => `${((Date.now() - t0) / 1000).toFixed(1)}s`.padStart(6);

const transport = new StdioClientTransport({
  command: process.execPath,
  args: [path.join(bridgeDir, 'dist', 'index.js')],
  cwd: project,
  env: { ...getDefaultEnvironment(), ...(process.env.KENSEI_UNITY_MCP_HOME ? { KENSEI_UNITY_MCP_HOME: process.env.KENSEI_UNITY_MCP_HOME } : {}) },
  stderr: verbose ? 'inherit' : 'pipe',
});
transport.stderr?.on('data', (d) => bridgeLog.push(...String(d).split('\n').filter(Boolean)));
const client = new Client({ name: 'kensei-smoke', version: '0.1.0' });

const textOf = (r) => r.content.filter((c) => c.type === 'text').map((c) => c.text).join('\n');
const firstLine = (s) => s.split('\n').find((l) => l.trim()) ?? '';

class StepError extends Error {}

async function call(name, args = {}, timeout = 330_000) {
  return client.callTool({ name, arguments: args }, undefined, { timeout });
}

async function step(label, fn) {
  const started = Date.now();
  try {
    const summary = await fn();
    console.log(`${elapsed()} ok   ${label} (${Date.now() - started} ms): ${summary}`);
  } catch (e) {
    console.log(`${elapsed()} FAIL ${label} (${Date.now() - started} ms): ${e.message}`);
    throw e;
  }
}

/** Calls a tool, fails the step on isError, returns the text. */
async function expectOk(name, args) {
  const r = await call(name, args);
  const text = textOf(r);
  if (r.isError) throw new StepError(`${name} returned an error:\n${text}`);
  return { r, text };
}

function saveImage(r, name) {
  const img = r.content.find((c) => c.type === 'image');
  if (!img) throw new StepError('no image in the result');
  const ext = img.mimeType === 'image/png' ? 'png' : 'jpg';
  const file = path.join(outDir, `smoke-${name}.${ext}`);
  mkdirSync(outDir, { recursive: true });
  writeFileSync(file, Buffer.from(img.data, 'base64'));
  return file;
}

function writeScript(source) {
  mkdirSync(scriptDir, { recursive: true });
  writeFileSync(scriptFile, source);
}

let playing = false;
let exitCode = 0;
try {
  await client.connect(transport);
  console.log(`${elapsed()} bridge started (cwd ${project})`);

  await step('status', async () => {
    const { text } = await expectOk('status');
    const selected = text.split('\n').find((l) => l.startsWith('Selected:')) ?? '';
    if (!selected || selected.startsWith('Selected: none')) throw new StepError(`no Unity instance selected:\n${text}`);
    let diag = text.split('\n').find((l) => l.startsWith('Diagnosis:')) ?? '';
    if (diag !== 'Diagnosis: ready') {
      diag += ` -> wait_ready: ${firstLine((await expectOk('wait_ready', { timeoutMs: 120_000 })).text)}`;
    }
    return `${selected}; ${diag}`;
  });

  await step('get_logs', async () => {
    const { text } = await expectOk('get_logs', { limit: 5 });
    return firstLine(text);
  });

  await step('recompile with a compile error', async () => {
    writeScript(BROKEN);
    const r = await call('recompile');
    const text = textOf(r);
    const hit = text.split('\n').find((l) => l.includes('SmokeProbe.cs') && l.includes(`:${BROKEN_LINE}`));
    if (!hit) throw new StepError(`expected an error at SmokeProbe.cs:${BROKEN_LINE}, got:\n${text}`);
    return `${firstLine(text)} | ${hit.trim()}`;
  });

  await step('recompile after the fix (domain reload)', async () => {
    writeScript(FIXED);
    const { text } = await expectOk('recompile');
    if (!text.startsWith('OK')) throw new StepError(`expected OK, got:\n${text}`);
    return firstLine(text);
  });

  await step('set_play_mode play', async () => {
    const { text } = await expectOk('set_play_mode', { state: 'play' });
    playing = true;
    return firstLine(text);
  });

  await step('screenshot (game, play mode)', async () => {
    const { r, text } = await expectOk('screenshot', {});
    return `${firstLine(text)} -> ${saveImage(r, 'game')}`;
  });

  await step('set_play_mode stop', async () => {
    const { text } = await expectOk('set_play_mode', { state: 'stop' });
    playing = false;
    return firstLine(text);
  });

  await step('screenshot (scene)', async () => {
    const { r, text } = await expectOk('screenshot', { target: 'scene' });
    return `${firstLine(text)} -> ${saveImage(r, 'scene')}`;
  });

  await step('run_tests + get_job', async () => {
    // run_tests only starts a job; get_job (long poll) gives the result.
    const { text } = await expectOk('run_tests', {});
    const { jobId } = JSON.parse(firstLine(text));
    for (let polls = 1; polls <= 30; polls++) {
      const { text: job } = await expectOk('get_job', { jobId, waitSec: 20 });
      const { status } = JSON.parse(firstLine(job));
      if (status !== 'running') return `${status} after ${polls} poll(s): ${firstLine(job.split('\n\n')[1] ?? '')}`;
    }
    throw new StepError(`job ${jobId} still running after 30 polls`);
  });

  await step('status', async () => {
    const { text } = await expectOk('status');
    return text.split('\n').find((l) => l.startsWith('Diagnosis:')) ?? firstLine(text);
  });
} catch (e) {
  exitCode = 1;
  if (!(e instanceof StepError)) console.log(`error: ${e.stack ?? e}`);
  if (!verbose && bridgeLog.length) console.log(`bridge stderr (last 20 lines):\n  ${bridgeLog.slice(-20).join('\n  ')}`);
} finally {
  await cleanup().catch((e) => {
    exitCode = 1;
    console.log(`${elapsed()} FAIL cleanup: ${e.message}`);
  });
  await client.close().catch(() => {});
}
console.log(exitCode ? 'SMOKE FAILED' : 'SMOKE PASSED');
process.exit(exitCode);

/** Leaves the project as it was: edit mode, no probe script. */
async function cleanup() {
  if (playing) await call('set_play_mode', { state: 'stop' }, 130_000);
  if (!existsSync(scriptDir)) return;
  rmSync(scriptDir, { recursive: true, force: true });
  rmSync(`${scriptDir}.meta`, { force: true });
  const r = await call('recompile');
  console.log(`${elapsed()} ${r.isError ? 'FAIL' : 'ok  '} cleanup: removed probe script, ${firstLine(textOf(r))}`);
  if (r.isError) throw new Error(textOf(r));
}
