import net from 'node:net';
import {
  MAX_LINE_BYTES,
  PROTOCOL_VERSION,
  type EventMessage,
  type HelloOk,
  type HelloRequest,
  type RequestMessage,
  type ResponseMessage,
  type ServerMessage,
} from './protocol.js';

export interface ConnectionHandlers {
  /**
   * Called synchronously with the server's hello, before any message that follows it on the wire, so state set
   * here (e.g. clearing "reloading") cannot overwrite an event that arrived in the same chunk.
   */
  onOpen?(conn: PluginConnection, hello: HelloOk): void;
  onMessage(msg: ResponseMessage | EventMessage): void;
  onClose(conn: PluginConnection): void;
}

export interface OpenOptions {
  port: number;
  token: string;
  client: string;
  /** Covers TCP connect plus the hello exchange. */
  handshakeTimeoutMs?: number;
}

export class HandshakeError extends Error {
  /** The plugin answered and refused (wrong token or protocol): retrying with the same input cannot succeed. */
  constructor(message: string, readonly rejected = false) {
    super(message);
  }
}

/** One authenticated TCP connection to the plugin, framed as newline-delimited JSON. */
export class PluginConnection {
  private buf = '';
  private scanFrom = 0;
  private closed = false;
  private onLine: (line: string) => void = () => {};

  private constructor(
    private readonly socket: net.Socket,
    private handlers: ConnectionHandlers | undefined,
  ) {
    socket.setNoDelay(true);
    socket.setEncoding('utf8');
    socket.on('data', (chunk: string) => this.onData(chunk));
    socket.on('error', () => {}); // 'close' follows and carries the outcome
    socket.on('close', () => {
      this.closed = true;
      this.handlers?.onClose(this);
    });
  }

  get isOpen(): boolean {
    return !this.closed;
  }

  /** Connects, performs the hello handshake and resolves with the server's hello. */
  static open(opts: OpenOptions, handlers: ConnectionHandlers): Promise<{ conn: PluginConnection; hello: HelloOk }> {
    return new Promise((resolve, reject) => {
      const socket = net.connect({ host: '127.0.0.1', port: opts.port });
      const conn = new PluginConnection(socket, undefined);
      let settled = false;
      const fail = (err: Error) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        socket.destroy();
        reject(err);
      };
      const timer = setTimeout(() => fail(new HandshakeError('handshake timed out')), opts.handshakeTimeoutMs ?? 3000);
      socket.once('error', (e) => fail(e));
      socket.once('close', () => fail(new HandshakeError('connection closed during handshake')));
      socket.once('connect', () => {
        const hello: HelloRequest = { type: 'hello', protocol: PROTOCOL_VERSION, token: opts.token, client: opts.client };
        socket.write(JSON.stringify(hello) + '\n');
      });
      conn.onLine = (line) => {
        const msg = parseMessage(line);
        if (msg?.type !== 'hello') return fail(new HandshakeError('unexpected handshake reply'));
        if (!msg.ok) return fail(new HandshakeError(`handshake rejected: ${msg.error}`, true));
        settled = true;
        clearTimeout(timer);
        conn.handlers = handlers;
        conn.onLine = (l) => conn.dispatch(l);
        handlers.onOpen?.(conn, msg);
        resolve({ conn, hello: msg });
      };
    });
  }

  send(msg: RequestMessage): boolean {
    if (this.closed) return false;
    this.socket.write(JSON.stringify(msg) + '\n');
    return true;
  }

  close(): void {
    this.socket.destroy();
  }

  private onData(chunk: string): void {
    this.buf += chunk;
    let nl: number;
    while (!this.closed && (nl = this.buf.indexOf('\n', this.scanFrom)) >= 0) {
      const line = this.buf.slice(0, nl);
      this.buf = this.buf.slice(nl + 1);
      this.scanFrom = 0;
      if (line.trim()) this.onLine(line);
    }
    this.scanFrom = this.buf.length;
    if (this.buf.length > MAX_LINE_BYTES) this.socket.destroy(); // runaway line: protocol violation
  }

  private dispatch(line: string): void {
    const msg = parseMessage(line);
    if (msg && (msg.type === 'response' || msg.type === 'event')) this.handlers?.onMessage(msg);
  }
}

function parseMessage(line: string): ServerMessage | undefined {
  try {
    const v: unknown = JSON.parse(line);
    return typeof v === 'object' && v !== null && 'type' in v ? (v as ServerMessage) : undefined;
  } catch {
    return undefined;
  }
}
