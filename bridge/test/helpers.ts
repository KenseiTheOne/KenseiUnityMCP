import { mkdirSync, mkdtempSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { InMemoryTransport } from '@modelcontextprotocol/sdk/inMemory.js';
import {
  ListRootsRequestSchema,
  ToolListChangedNotificationSchema,
  type CallToolResult,
} from '@modelcontextprotocol/sdk/types.js';
import { Bridge, type BridgeOptions } from '../src/bridge.js';
import { silentLogger } from '../src/log.js';

export interface Sandbox {
  /** Canonical temp dir holding projects and the state home. */
  dir: string;
  home: string;
  project(rel: string): string;
  cleanup(): void;
}

export function sandbox(): Sandbox {
  const dir = realpathSync(mkdtempSync(path.join(tmpdir(), 'kum-test-')));
  const home = path.join(dir, 'home');
  return {
    dir,
    home,
    project(rel) {
      const p = path.join(dir, rel);
      mkdirSync(path.join(p, 'Assets'), { recursive: true });
      return p;
    },
    cleanup: () => rmSync(dir, { recursive: true, force: true }),
  };
}

export interface TestSession {
  client: Client;
  bridge: Bridge;
  /** Number of tools/list_changed notifications received. */
  listChanged(): number;
  call(name: string, args?: Record<string, unknown>): Promise<CallToolResult>;
  toolNames(): Promise<string[]>;
  close(): Promise<void>;
}

export async function startSession(
  opts: BridgeOptions & { clientRoots?: string[] },
): Promise<TestSession> {
  const bridge = new Bridge({ log: silentLogger, connectTimeoutMs: 2000, rescanMs: 100, ...opts });
  const capabilities = opts.clientRoots ? { roots: { listChanged: true } } : {};
  const client = new Client({ name: 'test-client', version: '0.0.0' }, { capabilities });
  let changed = 0;
  client.setNotificationHandler(ToolListChangedNotificationSchema, () => {
    changed++;
  });
  if (opts.clientRoots) {
    const roots = opts.clientRoots;
    client.setRequestHandler(ListRootsRequestSchema, () => ({
      roots: roots.map((r) => ({ uri: `file://${r}`, name: path.basename(r) })),
    }));
  }
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  await Promise.all([bridge.server.connect(serverTransport), client.connect(clientTransport)]);
  return {
    client,
    bridge,
    listChanged: () => changed,
    call: async (name, args = {}) => (await client.callTool({ name, arguments: args }, undefined, { timeout: 30000 })) as CallToolResult,
    toolNames: async () => (await client.listTools()).tools.map((t) => t.name),
    close: async () => {
      await client.close();
      await bridge.close();
    },
  };
}

export function textOf(r: CallToolResult): string {
  return r.content.map((c) => (c.type === 'text' ? c.text : `[${c.type}]`)).join('\n');
}

export async function until(cond: () => boolean | Promise<boolean>, timeoutMs = 5000): Promise<void> {
  const end = Date.now() + timeoutMs;
  while (!(await cond())) {
    if (Date.now() > end) throw new Error('condition not met in time');
    await new Promise((r) => setTimeout(r, 20));
  }
}

/** A pid that is certainly not running. */
export const DEAD_PID = 0x3fffffff;
