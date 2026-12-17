import net from 'node:net';
import { MAX_LINE_BYTES, PROTOCOL_VERSION, } from './protocol.js';
export class HandshakeError extends Error {
    rejected;
    /** The plugin answered and refused (wrong token or protocol): retrying with the same input cannot succeed. */
    constructor(message, rejected = false) {
        super(message);
        this.rejected = rejected;
    }
}
/** One authenticated TCP connection to the plugin, framed as newline-delimited JSON. */
export class PluginConnection {
    socket;
    handlers;
    buf = '';
    scanFrom = 0;
    closed = false;
    onLine = () => { };
    constructor(socket, handlers) {
        this.socket = socket;
        this.handlers = handlers;
        socket.setNoDelay(true);
        socket.setEncoding('utf8');
        socket.on('data', (chunk) => this.onData(chunk));
        socket.on('error', () => { }); // 'close' follows and carries the outcome
        socket.on('close', () => {
            this.closed = true;
            this.handlers?.onClose(this);
        });
    }
    get isOpen() {
        return !this.closed;
    }
    /** Connects, performs the hello handshake and resolves with the server's hello. */
    static open(opts, handlers) {
        return new Promise((resolve, reject) => {
            const socket = net.connect({ host: '127.0.0.1', port: opts.port });
            const conn = new PluginConnection(socket, undefined);
            let settled = false;
            const fail = (err) => {
                if (settled)
                    return;
                settled = true;
                clearTimeout(timer);
                socket.destroy();
                reject(err);
            };
            const timer = setTimeout(() => fail(new HandshakeError('handshake timed out')), opts.handshakeTimeoutMs ?? 3000);
            socket.once('error', (e) => fail(e));
            socket.once('close', () => fail(new HandshakeError('connection closed during handshake')));
            socket.once('connect', () => {
                const hello = { type: 'hello', protocol: PROTOCOL_VERSION, token: opts.token, client: opts.client };
                socket.write(JSON.stringify(hello) + '\n');
            });
            conn.onLine = (line) => {
                const msg = parseMessage(line);
                if (msg?.type !== 'hello')
                    return fail(new HandshakeError('unexpected handshake reply'));
                if (!msg.ok)
                    return fail(new HandshakeError(`handshake rejected: ${msg.error}`, true));
                settled = true;
                clearTimeout(timer);
                conn.handlers = handlers;
                conn.onLine = (l) => conn.dispatch(l);
                handlers.onOpen?.(conn, msg);
                resolve({ conn, hello: msg });
            };
        });
    }
    send(msg) {
        if (this.closed)
            return false;
        this.socket.write(JSON.stringify(msg) + '\n');
        return true;
    }
    close() {
        this.socket.destroy();
    }
    onData(chunk) {
        this.buf += chunk;
        let nl;
        while (!this.closed && (nl = this.buf.indexOf('\n', this.scanFrom)) >= 0) {
            const line = this.buf.slice(0, nl);
            this.buf = this.buf.slice(nl + 1);
            this.scanFrom = 0;
            if (line.trim())
                this.onLine(line);
        }
        this.scanFrom = this.buf.length;
        if (this.buf.length > MAX_LINE_BYTES)
            this.socket.destroy(); // runaway line: protocol violation
    }
    dispatch(line) {
        const msg = parseMessage(line);
        if (msg && (msg.type === 'response' || msg.type === 'event'))
            this.handlers?.onMessage(msg);
    }
}
function parseMessage(line) {
    try {
        const v = JSON.parse(line);
        return typeof v === 'object' && v !== null && 'type' in v ? v : undefined;
    }
    catch {
        return undefined;
    }
}
