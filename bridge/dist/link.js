import { randomUUID } from 'node:crypto';
import { HandshakeError, PluginConnection } from './connection.js';
import { readInstance } from './instances.js';
const BACKOFF_MIN_MS = 100;
const BACKOFF_MAX_MS = 2000;
export const LOST_MESSAGE = 'Unity domain reloaded/connection lost during the call; result unknown';
export class LinkError extends Error {
    code;
    constructor(code, message) {
        super(message);
        this.code = code;
    }
}
/**
 * Keeps one connection to a Unity instance alive across domain reloads and owns the requests
 * in flight, so a request survives a reload when the plugin carries it over.
 */
export class UnityLink {
    opts;
    id;
    /** Set by a `reloading` event, cleared by the next successful handshake. */
    reloading = false;
    lastHello;
    lastError;
    /**
     * The plugin refused the last handshake (token or protocol mismatch). Waiting does not help, so callers fail
     * after one more attempt (which re-reads the instance file) instead of waiting out the connect timeout.
     */
    rejected = false;
    conn;
    connecting = false;
    retryTimer;
    backoffMs = BACKOFF_MIN_MS;
    disposed = false;
    pending = new Map();
    readyWaiters = new Set();
    attemptWaiters = new Set();
    constructor(opts) {
        this.opts = opts;
        this.id = opts.id;
        this.connectNow();
    }
    get connected() {
        return this.conn?.isOpen === true;
    }
    request(method, params, opts) {
        if (this.disposed)
            return Promise.reject(new LinkError('disposed', 'connection closed'));
        return new Promise((resolve, reject) => {
            const p = { id: randomUUID(), method, params, opts, sent: false, carried: false, retried: false, resolve, reject };
            this.pending.set(p.id, p);
            // A reloading domain is about to drop the socket: hold new requests for the next one.
            if (this.connected && !this.reloading)
                this.send(p);
            else
                this.awaitConnection(p);
        });
    }
    async ping(timeoutMs = 2000) {
        const r = await this.request('ping', {}, { timeoutMs, connectTimeoutMs: timeoutMs, readOnly: true });
        if (!r.ok)
            throw new LinkError('unreachable', `ping failed: ${r.error.message}`);
        return r.result;
    }
    /** Resolves with the outcome of the next connection attempt (true at once if connected). */
    probe(timeoutMs) {
        if (this.connected)
            return Promise.resolve(true);
        return new Promise((resolve) => {
            const done = (ok) => {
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
    waitConnected(timeoutMs) {
        if (this.connected)
            return Promise.resolve(true);
        if (this.rejected)
            return this.probe(timeoutMs);
        this.connectNow();
        return new Promise((resolve) => {
            const done = (ok) => {
                clearTimeout(timer);
                this.readyWaiters.delete(done);
                resolve(ok);
            };
            const timer = setTimeout(() => done(false), timeoutMs);
            this.readyWaiters.add(done);
        });
    }
    dispose() {
        if (this.disposed)
            return;
        this.disposed = true;
        clearTimeout(this.retryTimer);
        this.conn?.close();
        this.conn = undefined;
        for (const p of [...this.pending.values()]) {
            // A mutating request already sent may have run: say so rather than invite a blind retry.
            const ran = (p.sent || p.carried) && !p.opts.readOnly;
            this.settle(p, ran ? new LinkError('lost', LOST_MESSAGE) : new LinkError('disposed', 'Unity instance was deselected'));
        }
        for (const w of [...this.readyWaiters])
            w(false);
        for (const w of [...this.attemptWaiters])
            w(false);
    }
    // --- connection management ---
    /** Attempts a connection right away instead of waiting out the backoff. */
    connectNow() {
        if (this.disposed || this.connected || this.connecting)
            return;
        clearTimeout(this.retryTimer);
        this.retryTimer = undefined;
        void this.tryConnect();
    }
    scheduleConnect() {
        if (this.disposed || this.connected || this.connecting || this.retryTimer)
            return;
        const delay = this.backoffMs;
        this.backoffMs = Math.min(this.backoffMs * 2, BACKOFF_MAX_MS);
        this.retryTimer = setTimeout(() => {
            this.retryTimer = undefined;
            void this.tryConnect();
        }, delay);
        this.retryTimer.unref();
    }
    async tryConnect() {
        this.connecting = true;
        try {
            // Re-read on every attempt: port and token change when the Editor restarts.
            const inst = readInstance(this.opts.home, this.id);
            if (!inst)
                throw new Error('instance file not found (Unity not running?)');
            if (!inst.alive)
                throw new Error(`Unity process ${inst.pid} is not running`);
            await PluginConnection.open({ port: inst.port, token: inst.token, client: this.opts.client }, {
                onOpen: (conn, hello) => (this.disposed ? conn.close() : this.onConnected(conn, hello, inst)),
                onMessage: (m) => this.onMessage(m),
                onClose: (c) => this.onClose(c),
            });
        }
        catch (e) {
            this.lastError = e.message;
            this.rejected = e instanceof HandshakeError && e.rejected;
            if (this.rejected)
                this.failWaiting();
        }
        finally {
            this.connecting = false;
        }
        for (const w of [...this.attemptWaiters])
            w(this.connected);
        if (!this.connected)
            this.scheduleConnect();
    }
    onConnected(conn, hello, inst) {
        this.conn = conn;
        this.backoffMs = BACKOFF_MIN_MS;
        this.reloading = false;
        this.rejected = false;
        this.lastError = undefined;
        this.lastHello = hello;
        this.opts.log(`connected to ${inst.projectPath} (epoch ${hello.epoch}, port ${inst.port})`);
        for (const c of hello.completed ?? [])
            this.onResponse({ ...c.response, id: c.id });
        for (const p of this.pending.values()) {
            // A carried request not finished yet is answered on this connection; if it drops without another
            // `reloading` that carries it again, the usual lost/retry rules apply.
            if (p.carried)
                p.carried = false;
            else if (!p.sent)
                this.send(p);
        }
        for (const w of [...this.readyWaiters])
            w(true);
        this.opts.onHello?.(hello, inst);
    }
    /** After a rejected handshake: fail what waits for a connection instead of letting it time out. */
    failWaiting() {
        const message = `Unity rejected the connection (${this.lastError}); the instance file does not match the running plugin`;
        for (const p of [...this.pending.values()])
            if (!p.sent && !p.carried)
                this.settle(p, new LinkError('unreachable', message));
        for (const w of [...this.readyWaiters])
            w(false);
    }
    onClose(conn) {
        if (conn !== this.conn)
            return;
        this.conn = undefined;
        this.opts.log(this.reloading ? 'plugin is reloading the domain' : 'connection to Unity lost');
        for (const p of [...this.pending.values()]) {
            if (!p.sent || p.carried)
                continue; // still waiting to be sent, or answered by the next domain
            if (p.opts.readOnly && !p.retried) {
                p.retried = true;
                p.sent = false;
                this.awaitConnection(p);
            }
            else {
                this.settle(p, new LinkError('lost', LOST_MESSAGE));
            }
        }
        this.backoffMs = BACKOFF_MIN_MS;
        this.scheduleConnect();
    }
    onMessage(msg) {
        if (msg.type === 'response')
            return this.onResponse(msg);
        if (msg.event !== 'reloading')
            return; // playModeChanged and others are informational
        this.reloading = true;
        for (const id of Array.isArray(msg.carried) ? msg.carried : []) {
            const p = this.pending.get(id);
            if (p)
                p.carried = true;
        }
    }
    onResponse(r) {
        const p = this.pending.get(r.id);
        if (p)
            this.settle(p, r);
    }
    // --- requests ---
    send(p) {
        clearTimeout(p.timer);
        p.sent = this.conn?.send({ type: 'request', id: p.id, method: p.method, params: p.params }) ?? false;
        if (!p.sent)
            return this.awaitConnection(p);
        p.timer = setTimeout(() => this.settle(p, new LinkError('timeout', `no answer from Unity within ${p.opts.timeoutMs} ms`)), p.opts.timeoutMs);
    }
    awaitConnection(p) {
        clearTimeout(p.timer);
        p.timer = setTimeout(() => {
            const why = this.lastError ? `: ${this.lastError}` : '';
            this.settle(p, new LinkError('unreachable', `could not connect to Unity within ${p.opts.connectTimeoutMs} ms${why}`));
        }, p.opts.connectTimeoutMs);
        this.connectNow();
    }
    settle(p, outcome) {
        if (!this.pending.delete(p.id))
            return;
        clearTimeout(p.timer);
        if (outcome instanceof LinkError)
            p.reject(outcome);
        else
            p.resolve(outcome);
    }
}
