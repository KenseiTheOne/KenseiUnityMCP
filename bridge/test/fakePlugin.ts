// A fake Unity plugin: a real TCP server speaking the bridge protocol, with knobs for the
// failure modes the bridge must handle (bad token, domain reloads, drops, a hung main thread) and for the compile
// time the stale code guard reads.
import { createHash, randomBytes } from 'node:crypto';
import { mkdirSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import net from 'node:net';
import path from 'node:path';
import type { CompletedEntry, DialogAnswerResult, ErrorBody, InstanceFile, PingResult, PluginTool, ResponseMessage, ToolResult } from '../src/protocol.js';

export interface ToolCall {
  id: string;
  name: string;
  args: Record<string, unknown>;
}

/** Returns the result to send, or undefined to stay silent (the test answers later or never). */
export type CallHandler = (call: ToolCall, plugin: FakePlugin) => ToolResult | undefined | Promise<ToolResult | undefined>;

export interface FakePluginOptions {
  home: string;
  projectPath: string;
  tools?: PluginTool[];
  toolsHash?: string;
  /** Token the server accepts; the instance file always carries `token`. */
  acceptToken?: string;
  pid?: number;
  onCall?: CallHandler;
}

export const echoTool: PluginTool = {
  name: 'echo',
  description: 'Echoes its arguments',
  inputSchema: { type: 'object', properties: { text: { type: 'string' } } },
  readOnly: true,
  timeoutMs: 2000,
};

export const mutateTool: PluginTool = {
  name: 'mutate',
  description: 'Changes something',
  inputSchema: { type: 'object', properties: {} },
  readOnly: false,
  timeoutMs: 2000,
};

export const recompileTool: PluginTool = {
  name: 'recompile',
  description: 'Refreshes assets and recompiles scripts',
  inputSchema: { type: 'object', properties: { force: { type: 'boolean' } } },
  readOnly: false,
  timeoutMs: 5000,
};

export const textResult = (t: string): ToolResult => ({ content: [{ type: 'text', text: t }] });

/**
 * Answers a call the way the plugin answers a successful recompile: the domain reloads, the call is carried over and
 * its result comes from the next domain. `beforeRestart` changes what that domain reports (compile time, tools).
 */
export function answerAfterReload(plugin: FakePlugin, call: ToolCall, text: string, beforeRestart?: () => void): undefined {
  void plugin.reload([call.id], 100, () => {
    beforeRestart?.();
    plugin.completed.push({ id: call.id, response: { type: 'response', id: call.id, ok: true, result: textResult(text) } });
  });
  return undefined;
}

export function instanceId(projectPath: string): string {
  return createHash('sha1').update(projectPath).digest('hex').slice(0, 12);
}

export class FakePlugin {
  readonly id: string;
  readonly token = randomBytes(32).toString('hex');
  readonly calls: ToolCall[] = [];
  readonly hellos: Record<string, unknown>[] = [];
  /** Every request received after the handshake: the method, plus the tool name for tools/call. */
  readonly requests: string[] = [];
  /** `sourcesCompiledAt` of the hello and of ping; undefined behaves like a plugin from before the stale code guard. */
  sourcesCompiledAt?: number;
  epoch = 1;
  port = 0;
  tools: PluginTool[];
  toolsHash: string;
  /** Results to hand out in the next hello (`hello.completed`). */
  completed: CompletedEntry[] = [];
  /** Messages written in the same write as the next hello (one TCP chunk), then cleared. */
  afterHello: unknown[] = [];
  ping: Omit<PingResult, 'epoch'> = {
    updates: 100, msSinceUpdate: 5, queue: 0, isCompiling: false, isPlaying: false, isPaused: false, isUpdating: false, signalTick: true,
  };
  onCall: CallHandler;
  /** Serves `dialog/answer`. Unset: a plugin that predates dialogs, which answers `unknown_method`. */
  onAnswer?: (params: Record<string, unknown>) => DialogAnswerResult | { error: ErrorBody };
  /** Params of every `dialog/answer` request received. */
  readonly answers: Record<string, unknown>[] = [];

  private server?: net.Server;
  private disposed = false;
  private readonly sockets = new Set<net.Socket>();

  constructor(private readonly opts: FakePluginOptions) {
    this.id = instanceId(opts.projectPath);
    this.tools = opts.tools ?? [echoTool, mutateTool];
    this.toolsHash = opts.toolsHash ?? 'hash-1';
    this.onCall = opts.onCall ?? ((c) => textResult(`${c.name}:${JSON.stringify(c.args)}`));
  }

  get instanceFile(): string {
    return path.join(this.opts.home, 'instances', `${this.id}.json`);
  }

  get connectionCount(): number {
    return this.sockets.size;
  }

  async start(): Promise<this> {
    const server = net.createServer((s) => this.accept(s));
    await new Promise<void>((resolve, reject) => {
      server.once('error', reject);
      server.listen(this.port, '127.0.0.1', () => resolve());
    });
    this.server = server;
    this.port = (server.address() as net.AddressInfo).port;
    this.writeInstanceFile();
    return this;
  }

  writeInstanceFile(overrides: Partial<InstanceFile> = {}): void {
    const file: InstanceFile = {
      protocol: 1,
      id: this.id,
      projectPath: this.opts.projectPath,
      projectName: path.basename(this.opts.projectPath),
      unityVersion: '6000.3.13f1',
      pluginVersion: '0.1.0',
      pid: this.opts.pid ?? process.pid,
      port: this.port,
      token: this.token,
      epoch: this.epoch,
      startedAt: new Date().toISOString(),
      ...overrides,
    };
    mkdirSync(path.dirname(this.instanceFile), { recursive: true, mode: 0o700 });
    writeFileSync(this.instanceFile + '.tmp', JSON.stringify(file), { mode: 0o600 });
    renameSync(this.instanceFile + '.tmp', this.instanceFile);
  }

  removeInstanceFile(): void {
    rmSync(this.instanceFile, { force: true });
  }

  /** Stops listening and drops every connection, like a crashed or closing Editor. */
  async stop(): Promise<void> {
    for (const s of this.sockets) s.destroy();
    this.sockets.clear();
    const server = this.server;
    this.server = undefined;
    if (server) await new Promise<void>((r) => server.close(() => r()));
  }

  /** Final teardown: also cancels a reload in progress so it cannot restart the server. */
  async dispose(): Promise<void> {
    this.disposed = true;
    await this.stop();
  }

  /** Unexpected disconnect: sockets close without a `reloading` event; the server keeps listening. */
  drop(): void {
    for (const s of this.sockets) s.destroy();
    this.sockets.clear();
  }

  /** Domain reload: announce, go down for `downtimeMs`, come back on the same port with epoch + 1. */
  async reload(carried: string[] = [], downtimeMs = 150, beforeRestart?: () => void): Promise<void> {
    this.broadcast({ type: 'event', event: 'reloading', epoch: this.epoch, carried });
    await new Promise((r) => setTimeout(r, 20));
    await this.stop();
    await new Promise((r) => setTimeout(r, downtimeMs));
    if (this.disposed) return;
    this.epoch++;
    beforeRestart?.();
    await this.start();
  }

  /** Sends a response to every authenticated connection (used for late answers). */
  respond(response: ResponseMessage): void {
    this.broadcast(response);
  }

  broadcast(msg: unknown): void {
    for (const s of this.sockets) s.write(JSON.stringify(msg) + '\n');
  }

  waitForCall(predicate: (c: ToolCall) => boolean = () => true, timeoutMs = 5000): Promise<ToolCall> {
    const started = Date.now();
    return new Promise((resolve, reject) => {
      const check = () => {
        const c = this.calls.find(predicate);
        if (c) return resolve(c);
        if (Date.now() - started > timeoutMs) return reject(new Error('no matching tool call'));
        setTimeout(check, 10);
      };
      check();
    });
  }

  private accept(socket: net.Socket): void {
    socket.setEncoding('utf8');
    socket.on('error', () => {});
    let authed = false;
    let buf = '';
    socket.on('data', (chunk: string) => {
      buf += chunk;
      let nl: number;
      while ((nl = buf.indexOf('\n')) >= 0) {
        const line = buf.slice(0, nl);
        buf = buf.slice(nl + 1);
        if (!authed) {
          authed = this.handshake(socket, line);
          if (!authed) return;
        } else {
          void this.handle(socket, JSON.parse(line) as { id: string; method: string; params?: Record<string, unknown> });
        }
      }
    });
    socket.on('close', () => this.sockets.delete(socket));
  }

  private handshake(socket: net.Socket, line: string): boolean {
    const hello = JSON.parse(line) as Record<string, unknown>;
    this.hellos.push(hello);
    if (hello.type !== 'hello' || hello.token !== (this.opts.acceptToken ?? this.token)) {
      socket.end(JSON.stringify({ type: 'hello', ok: false, error: 'invalid token' }) + '\n');
      return false;
    }
    const completed = this.completed;
    this.completed = [];
    const extra = this.afterHello.map((m) => JSON.stringify(m) + '\n').join('');
    this.afterHello = [];
    socket.write(JSON.stringify({
      type: 'hello', ok: true, epoch: this.epoch, pluginVersion: '0.1.0', unityVersion: '6000.3.13f1',
      projectPath: this.opts.projectPath, toolsHash: this.toolsHash, sourcesCompiledAt: this.sourcesCompiledAt, completed,
    }) + '\n' + extra);
    this.sockets.add(socket);
    return true;
  }

  private async handle(socket: net.Socket, req: { id: string; method: string; params?: Record<string, unknown> }): Promise<void> {
    const reply = (body: object) => socket.write(JSON.stringify({ type: 'response', id: req.id, ...body }) + '\n');
    this.requests.push(req.method === 'tools/call' ? `tools/call ${String(req.params?.name)}` : req.method);
    switch (req.method) {
      case 'ping':
        return void reply({ ok: true, result: { epoch: this.epoch, ...this.ping, sourcesCompiledAt: this.sourcesCompiledAt } });
      case 'tools/list':
        return void reply({ ok: true, result: { tools: this.tools, toolsHash: this.toolsHash } });
      case 'tools/call': {
        const name = String(req.params?.name);
        const call: ToolCall = { id: req.id, name, args: (req.params?.arguments ?? {}) as Record<string, unknown> };
        this.calls.push(call);
        if (!this.tools.some((t) => t.name === name)) {
          return void reply({ ok: false, error: { code: 'unknown_tool', message: `no tool "${name}"` } });
        }
        const result = await this.onCall(call, this);
        if (result && !socket.destroyed) reply({ ok: true, result });
        return;
      }
      case 'dialog/answer': {
        if (!this.onAnswer) return void reply({ ok: false, error: { code: 'unknown_method', message: `unknown method '${req.method}'` } });
        this.answers.push(req.params ?? {});
        const answer = this.onAnswer(req.params ?? {});
        return void reply('error' in answer ? { ok: false, error: answer.error } : { ok: true, result: answer });
      }
      default:
        return void reply({ ok: false, error: { code: 'unknown_method', message: req.method } });
    }
  }
}
