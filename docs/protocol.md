# Bridge ↔ plugin protocol

The bridge (`bridge/`, Node) and the Editor plugin (`unity-plugin/`, C#) talk over one TCP connection on
`127.0.0.1`. This page describes that wire protocol (version `1`). The types are in
[`bridge/src/protocol.ts`](../bridge/src/protocol.ts) and
[`unity-plugin/Editor/Core/Messages.cs`](../unity-plugin/Editor/Core/Messages.cs).

## Discovery

On every domain start the plugin binds a TCP listener on `127.0.0.1`. The first start in an Editor session takes an
ephemeral port; later domain reloads rebind the same port (kept in `SessionState`). The plugin then writes
`~/.kensei-unity-mcp/instances/<id>.json` (mode `0600`, directory `0700`), where `<id>` is derived from the SHA-1 of
the project path:

```json
{
  "protocol": 1,
  "id": "b6291df043fb",
  "projectPath": "/path/to/MyGame",
  "projectName": "MyGame",
  "unityVersion": "6000.3.13f1",
  "pluginVersion": "0.3.1",
  "pid": 25917,
  "port": 53120,
  "token": "<64 hex characters>",
  "epoch": 3,
  "startedAt": "2026-10-01T12:00:00Z"
}
```

The token is generated per Editor session from a cryptographic RNG. `epoch` grows with every domain reload. The file
is deleted when the Editor quits. Asset import worker processes do not start the plugin.

## Framing

Newline-delimited JSON: one UTF-8 JSON object per line. Before authentication the plugin accepts at most 64 KiB per
line, at most four unauthenticated connections and a 3 s handshake; after it, lines of up to 32 MiB (screenshots
travel as base64). A connection whose first bytes look like an HTTP request is closed at once, so a web page cannot
reach the plugin through a cross-protocol write.

## Handshake

The first line from the bridge must be a hello with the token from the instance file:

```json
{"type":"hello","protocol":1,"token":"…","client":"kensei-unity-mcp/0.3.1"}
```

The plugin answers with:

```json
{"type":"hello","ok":true,"epoch":3,"pluginVersion":"0.3.1","unityVersion":"6000.3.13f1",
 "projectPath":"/path/to/MyGame","toolsHash":"…","sourcesCompiledAt":1759320000000,"completed":[…]}
```

- `toolsHash` changes when the tool list changes; the bridge then refetches it and sends MCP `tools/list_changed`.
- `sourcesCompiledAt` (Unix ms) is the time up to which script sources are compiled into the loaded assemblies. The
  bridge's stale code guard compares it with the modification times of the sources on disk.
- `completed` holds the responses of calls that were carried over a domain reload and finished while the bridge was
  disconnected (see below).

A wrong token or protocol gets `{"type":"hello","ok":false,"error":"…"}` and the connection is closed; anything that
is not a hello is closed without an answer.

## Requests and responses

```json
{"type":"request","id":"9b1e…","method":"tools/call","params":{"name":"recompile","arguments":{}}}
{"type":"response","id":"9b1e…","ok":true,"result":{"content":[{"type":"text","text":"OK, 3.4 s, 0 errors"}]}}
{"type":"response","id":"c47a…","ok":false,"error":{"code":"busy","message":"…"}}
```

| Method | Served on | Result |
|---|---|---|
| `ping` | socket thread | Main-thread health: `epoch`, `updates`, `msSinceUpdate`, `queue`, compile and play state, the running test job, and the modal dialogs that block the main thread (if any). |
| `tools/list` | main thread | `{ tools: [{ name, description, inputSchema, readOnly, timeoutMs }], toolsHash }` |
| `tools/call` | main thread | An MCP `CallToolResult`: `content` (text and image items) and `isError`. |
| `dialog/answer` | socket thread | Presses a button of the modal message box that blocks the main thread. |

Error codes: `unknown_method`, `unknown_tool`, `invalid_params`, `busy`, `tool_error`, `timeout`, `internal`, and for
`dialog/answer` also `dialog_unsupported`, `no_dialog`, `dialog_changed`, `button_not_found`, `dialog_failed`.

## Events

The plugin also sends unsolicited events:

```json
{"type":"event","event":"reloading","epoch":3,"carried":["9b1e…"]}
{"type":"event","event":"playModeChanged","state":"EnteredPlayMode"}
```

## Domain reloads

A domain reload (a recompile, or entering Play Mode with domain reload on) destroys the plugin's server and every
connection. Before it, the plugin sends `reloading` with the ids of in-flight calls whose tools are marked to carry
over a reload (`recompile`, `set_play_mode`, `run_tests`, `get_job`, `cancel_job`, and `wait_for` and
`record_frames`, which only report that the reload interrupted them). Those calls are persisted in `SessionState`,
resumed in the new domain, and their responses are delivered in the `completed` field of the next hello.

The bridge reconnects on its own with a backoff from 100 ms to 2 s; a call waits up to 60 s for the connection.
Read-only calls interrupted by a disconnect are retried once; other calls report that their result is unknown rather
than run twice.
