// Wire protocol between the bridge and the Unity plugin (see docs/protocol.md).

export const PROTOCOL_VERSION = 1;

/** Max line length the bridge accepts from the plugin (screenshots arrive as base64). */
export const MAX_LINE_BYTES = 32 * 1024 * 1024;

export interface InstanceFile {
  protocol: number;
  id: string;
  projectPath: string;
  projectName: string;
  unityVersion: string;
  pluginVersion: string;
  pid: number;
  port: number;
  token: string;
  epoch: number;
  startedAt: string;
}

export interface HelloRequest {
  type: 'hello';
  protocol: number;
  token: string;
  client: string;
}

export interface CompletedEntry {
  id: string;
  response: ResponseMessage;
}

export interface HelloOk {
  type: 'hello';
  ok: true;
  epoch: number;
  pluginVersion: string;
  unityVersion: string;
  projectPath: string;
  toolsHash: string;
  /**
   * Unix ms up to which script sources are compiled into the loaded assemblies: a source file saved at or before it
   * is part of the running code. 0 when unknown (the project did not compile when the Editor started). Absent from
   * plugins that predate the stale code guard.
   */
  sourcesCompiledAt?: number;
  completed?: CompletedEntry[];
}

export interface HelloFail {
  type: 'hello';
  ok: false;
  error: string;
}

export interface RequestMessage {
  type: 'request';
  id: string;
  method: string;
  params?: unknown;
}

export interface ErrorBody {
  code: string;
  message: string;
}

export type ResponseMessage =
  | { type: 'response'; id: string; ok: true; result: unknown }
  | { type: 'response'; id: string; ok: false; error: ErrorBody };

export type EventMessage =
  | { type: 'event'; event: 'reloading'; epoch: number; carried?: string[] }
  | { type: 'event'; event: 'playModeChanged'; state: string }
  | { type: 'event'; event: string; [key: string]: unknown };

export type ServerMessage = ResponseMessage | EventMessage | HelloOk | HelloFail;

export interface PingResult {
  epoch: number;
  updates: number;
  msSinceUpdate: number;
  queue: number;
  isCompiling: boolean;
  isPlaying: boolean;
  isPaused: boolean;
  isUpdating: boolean;
  signalTick: boolean;
  /**
   * In Play Mode or on the way into it (`isPlaying` turns true only once it is entered). Like the other flags, a
   * snapshot of the main thread's last update. Absent from plugins that predate the field.
   */
  isPlayingOrWillChangePlaymode?: boolean;
  /** [UnityTool] methods the plugin refused to register (bad or duplicate name, unsupported signature). */
  rejectedTools?: number;
  /** Assemblies loaded by run_csharp in the current domain. */
  csharpAssemblies?: number;
  /** The run_tests job in progress (absent when none, or from an older plugin). */
  testJob?: { jobId: string; mode: string; phase: string };
  /** Same as in the hello, as of now: it also moves without a domain reload (a compile that rebuilt nothing). */
  sourcesCompiledAt?: number;
  /**
   * Modal windows that hold the main thread, frontmost first, read off the main thread while it is not updating.
   * An empty array means the plugin looked and found none. Absent when the main thread is updating, when the plugin
   * cannot look (older plugin, Linux, batch mode) or when the look failed.
   */
  dialogs?: ModalDialogInfo[];
  /** "unanswered": the main thread did not serve the look, so it is running code, not waiting in a dialog. */
  dialogProbe?: string;
}

/** A modal dialog as the operating system shows it. `buttons` are the ones `dialog/answer` can press (maybe none). */
export interface ModalDialogInfo {
  title: string;
  message: string;
  buttons: string[];
}

/** Params of the `dialog/answer` request, which the plugin serves off the main thread. */
export interface DialogAnswerParams {
  /** Button label (case-insensitive). Exactly one of `button` and `index` is given. */
  button?: string;
  /** 1-based position in `ModalDialogInfo.buttons`. */
  index?: number;
  /** The press is refused unless the frontmost dialog has this title. */
  title?: string;
}

export interface DialogAnswerResult {
  pressed: string;
  title: string;
  /** False when the same dialog was still open two seconds after the press. */
  closed: boolean;
  /** Modal dialogs open after the press. */
  dialogs: ModalDialogInfo[];
}

export interface PluginTool {
  name: string;
  description: string;
  inputSchema: Record<string, unknown>;
  readOnly: boolean;
  timeoutMs: number;
}

export interface ToolsListResult {
  tools: PluginTool[];
  toolsHash: string;
}

/** MCP CallToolResult as produced by the plugin. */
export interface ToolResult {
  content: Array<
    | { type: 'text'; text: string }
    | { type: 'image'; data: string; mimeType: string }
  >;
  isError?: boolean;
  [key: string]: unknown;
}
