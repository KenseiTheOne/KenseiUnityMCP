import { randomUUID } from 'node:crypto';
import { HandshakeError, PluginConnection } from './connection.js';
import { readInstance, type Instance } from './instances.js';
import type { Logger } from './log.js';
import type { EventMessage, HelloOk, PingResult, ResponseMessage } from './protocol.js';

const BACKOFF_MIN_MS = 100;
const BACKOFF_MAX_MS = 2000;

export const LOST_MESSAGE = 'Unity domain reloaded/connection lost during the call; result unknown';

export type LinkErrorCode = 'unreachable' | 'timeout' | 'lost' | 'disposed';

export class LinkError extends Error {
  constructor(readonly code: LinkErrorCode, message: string) {
    super(message);
  }
}

export interface RequestOptions {
  /** Time for the plugin to answer once the request is sent. */
  timeoutMs: number;
  /** Time to wait for a usable connection before sending. */
  connectTimeoutMs: number;
  /** Read-only requests are re-sent once after an unexpected disconnect. */
  readOnly: boolean;
}

interface Pending {
  id: string;
  method: string;
  params: unknown;
  opts: RequestOptions;
  /** Sent on the current connection. */
  sent: boolean;
  /** Announced in a `reloading` event: the answer comes from the next domain. */
  carried: boolean;
  retried: boolean;
  timer?: NodeJS.Timeout;
  resolve(r: ResponseMessage): void;
  reject(e: LinkError): void;
}

export interface LinkOptions {
  home: string;
  id: string;
  client: string;
  log: Logger;
  onHello?(hello: HelloOk, instance: Instance): void;
}

/**
 * Keeps one connection to a Unity instance alive across domain reloads and owns the requests
 * in flight, so a request survives a reload when the plugin carries it over.
 */
export class UnityLink {
  readonly id: string;
  /** Set by a `reloading` event, cleared by the next successful handshake. */
  reloading = false;
  lastHello?: HelloOk;
  lastError?: string;
  /**
   * The plugin refused the last handshake (token or protocol mismatch). Waiting does not help, so callers fail
   * after one more attempt (which re-reads the instance file) instead of waiting out the connect timeout.
   */
  rejected = false;

  private conn?: PluginConnection;
  private connecting = false;
  private retryTimer?: NodeJS.Timeout;
  private backoffMs = BACKOFF_MIN_MS;
  private disposed = false;
  private readonly pending = new Map<string, Pending>();
  private readonly readyWaiters = new Set<(ok: boolean) => void>();
  private readonly attemptWaiters = new Set<(ok: boolean) => void>();

  constructor(private readonly opts: LinkOptions) {
    this.id = opts.id;
    this.connectNow();
  }

  get connected(): boolean {
    return this.conn?.isOpen === true;
  }

  request(method: string, params: unknown, opts: RequestOptions): Promise<ResponseMessage> {
    if (this.disposed) return Promise.reject(new LinkError('disposed', 'connection closed'));
    return new Promise((resolve, reject) => {
      const p: Pending = { id: randomUUID(), method, params, opts, sent: false, carried: false, retried: false, resolve, reject };
      this.pending.set(p.id, p);
      // A reloading domain is about to drop the socket: hold new requests for the next one.
      if (this.connected && !this.reloading) this.send(p);
      else this.awaitConnection(p);
    });
  }

  async ping(timeoutMs = 2000): Promise<PingResult> {
    const r = await this.request('ping', {}, { timeoutMs, connectTimeoutMs: timeoutMs, readOnly: true });
    if (!r.ok) throw new LinkError('unreachable', `ping failed: ${r.error.message}`);
    return r.result as PingResult;
  }

  /** Resolves with the outcome of the next connection attempt (true at once if connected). */
  probe(timeoutMs: number): Promise<boolean> {
    if (this.connected) return Promise.resolve(true);
    return new Promise((resolve) => {
      const done = (ok: boolean) => {
        clearTimeout(timer);
        this.attemptWaiters.delete(done);
        resolve(ok);
      };
      const timer = setTimeout(() => done(false), timeoutMs);
      this.attemptWaiters.add(done);
      this.connectNow();
    });
  }

  /** Resolves true once connected, false on timeout or when the plugin rejects the handshake. */
  waitConnected(timeoutMs: number): Promise<boolean> {
    if (this.connected) return Promise.resolve(true);
    if (this.rejected) return this.probe(timeoutMs);
    this.connectNow();
    return new Promise((resolve) => {
      const done = (ok: boolean) => {
        clearTimeout(timer);
        this.readyWaiters.delete(done);
        resolve(ok);
      };
      const timer = setTimeout(() => done(false), timeoutMs);
      this.readyWaiters.add(done);
    });
  }

  dispose(): void {
    if (this.disposed) return;
    this.disposed = true;
    clearTimeout(this.retryTimer);
    this.conn?.close();
    this.conn = undefined;
    for (const p of [...this.pending.values()]) {
      // A mutating request already sent may have run: say so rather than invite a blind retry.
      const ran = (p.sent || p.carried) && !p.opts.readOnly;
      this.settle(p, ran ? new LinkError('lost', LOST_MESSAGE) : new LinkError('disposed', 'Unity instance was deselected'));
    }
    for (const w of [...this.readyWaiters]) w(false);
    for (const w of [...this.attemptWaiters]) w(false);
  }

  // --- connection management ---

  /** Attempts a connection right away instead of waiting out the backoff. */
  private connectNow(): void {
    if (this.disposed || this.connected || this.connecting) return;
    clearTimeout(this.retryTimer);
    this.retryTimer = undefined;
    void this.tryConnect();
  }

  private scheduleConnect(): void {
    if (this.disposed || this.connected || this.connecting || this.retryTimer) return;
    const delay = this.backoffMs;
    this.backoffMs = Math.min(this.backoffMs * 2, BACKOFF_MAX_MS);
    this.retryTimer = setTimeout(() => {
      this.retryTimer = undefined;
      void this.tryConnect();
    }, delay);
    this.retryTimer.unref();
  }

  private async tryConnect(): Promise<void> {
    this.connecting = true;
    try {
      // Re-read on every attempt: port and token change when the Editor restarts.
      const inst = readInstance(this.opts.home, this.id);
      if (!inst) throw new Error('instance file not found (Unity not running?)');
      if (!inst.alive) throw new Error(`Unity process ${inst.pid} is not running`);
      await PluginConnection.open(
        { port: inst.port, token: inst.token, client: this.opts.client },
        {
          onOpen: (conn, hello) => (this.disposed ? conn.close() : this.onConnected(conn, hello, inst)),
          onMessage: (m) => this.onMessage(m),
          onClose: (c) => this.onClose(c),
        },
      );
    } catch (e) {
      this.lastError = (e as Error).message;
      this.rejected = e instanceof HandshakeError && e.rejected;
      if (this.rejected) this.failWaiting();
    } finally {
      this.connecting = false;
    }
    for (const w of [...this.attemptWaiters]) w(this.connected);
    if (!this.connected) this.scheduleConnect();
  }

  private onConnected(conn: PluginConnection, hello: HelloOk, inst: Instance): void {
    this.conn = conn;
    this.backoffMs = BACKOFF_MIN_MS;
    this.reloading = false;
    this.rejected = false;
    this.lastError = undefined;
    this.lastHello = hello;
    this.opts.log(`connected to ${inst.projectPath} (epoch ${hello.epoch}, port ${inst.port})`);
    for (const c of hello.completed ?? []) this.onResponse({ ...c.response, id: c.id });
    for (const p of this.pending.values()) {
      // A carried request not finished yet is answered on this connection; if it drops without another
      // `reloading` that carries it again, the usual lost/retry rules apply.
      if (p.carried) p.carried = false;
      else if (!p.sent) this.send(p);
    }
    for (const w of [...this.readyWaiters]) w(true);
    this.opts.onHello?.(hello, inst);
  }

  /** After a rejected handshake: fail what waits for a connection instead of letting it time out. */
  private failWaiting(): void {
    const message = `Unity rejected the connection (${this.lastError}); the instance file does not match the running plugin`;
    for (const p of [...this.pending.values()]) if (!p.sent && !p.carried) this.settle(p, new LinkError('unreachable', message));
    for (const w of [...this.readyWaiters]) w(false);
  }

  private onClose(conn: PluginConnection): void {
    if (conn !== this.conn) return;
    this.conn = undefined;
    this.opts.log(this.reloading ? 'plugin is reloading the domain' : 'connection to Unity lost');
    for (const p of [...this.pending.values()]) {
      if (!p.sent || p.carried) continue; // still waiting to be sent, or answered by the next domain
      if (p.opts.readOnly && !p.retried) {
        p.retried = true;
        p.sent = false;
        this.awaitConnection(p);
      } else {
        this.settle(p, new LinkError('lost', LOST_MESSAGE));
      }
    }
    this.backoffMs = BACKOFF_MIN_MS;
    this.scheduleConnect();
  }

  private onMessage(msg: ResponseMessage | EventMessage): void {
    if (msg.type === 'response') return this.onResponse(msg);
    if (msg.event !== 'reloading') return; // playModeChanged and others are informational
    this.reloading = true;
    for (const id of Array.isArray(msg.carried) ? (msg.carried as string[]) : []) {
      const p = this.pending.get(id);
      if (p) p.carried = true;
    }
  }

  private onResponse(r: ResponseMessage): void {
    const p = this.pending.get(r.id);
    if (p) this.settle(p, r);
  }

  // --- requests ---

  private send(p: Pending): void {
    clearTimeout(p.timer);
    p.sent = this.conn?.send({ type: 'request', id: p.id, method: p.method, params: p.params }) ?? false;
    if (!p.sent) return this.awaitConnection(p);
    p.timer = setTimeout(
      () => this.settle(p, new LinkError('timeout', `no answer from Unity within ${p.opts.timeoutMs} ms`)),
      p.opts.timeoutMs,
    );
  }

  private awaitConnection(p: Pending): void {
    clearTimeout(p.timer);
    p.timer = setTimeout(() => {
      const why = this.lastError ? `: ${this.lastError}` : '';
      this.settle(p, new LinkError('unreachable', `could not connect to Unity within ${p.opts.connectTimeoutMs} ms${why}`));
    }, p.opts.connectTimeoutMs);
    this.connectNow();
  }

  private settle(p: Pending, outcome: ResponseMessage | LinkError): void {
    if (!this.pending.delete(p.id)) return;
    clearTimeout(p.timer);
    if (outcome instanceof LinkError) p.reject(outcome);
    else p.resolve(outcome);
  }
}
