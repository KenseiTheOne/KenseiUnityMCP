# kensei-unity-mcp — MCP bridge

A stdio MCP server that connects an MCP client such as Claude Code to Unity Editors running the
[`com.kensei.unitymcp` plugin](../unity-plugin/README.md).

The bridge runs outside Unity, so it stays up through domain reloads. It:

- finds running Editors through their instance files and picks the one that belongs to the session's project;
- connects to the plugin over TCP on `127.0.0.1` with the Editor's per-session token, and reconnects after every
  domain reload;
- lists the plugin's tools (cached per project, so they are available before Unity starts) and forwards calls, so
  `recompile` and `set_play_mode` return their final result in one call, and `run_tests` returns a `jobId` whose
  result `get_job` delivers across the domain reloads of a PlayMode run;
- checks before a tool call that Unity has compiled the script sources as they are on disk, and recompiles first
  if it has not (see [Stale code guard](#stale-code-guard));
- adds four tools of its own (`status`, `select_instance`, `wait_ready`, `answer_dialog`) and reports a busy,
  reloading or closed Editor as such instead of a bare timeout — including an Editor stopped by a modal dialog,
  which it names and, for a message box, can answer (see [Modal dialogs](#modal-dialogs)).

## Requirements

- Node.js 20 or newer.
- git, for installing by tag (npm clones the repository).
- The only runtime dependency is `@modelcontextprotocol/sdk`.

## Install

**By git tag (recommended)** — nothing to clone or build. Every tagged commit carries the built `dist/`, and the
repository root holds the npm package (`package.json` with `bin` → `bridge/dist/index.js`), so npx can run the
bridge straight from GitHub:

```sh
npx -y github:KenseiTheOne/KenseiUnityMCP#v0.3.1
```

- The first start downloads the tagged commit and `@modelcontextprotocol/sdk` into npx's cache (a few seconds);
  later starts reuse the cache (about a second). Only the bridge is installed — the package holds `bridge/dist/*.js`
  and the two `package.json` files, not the Unity plugin or `TestProject~`.
- Always pin a tag: without one npx follows the default branch and can silently pick up a new commit. To update,
  register again with the new tag. Tags from v0.2.1 on carry the build; v0.2.0 and older need a local clone.

**From a local clone (alternative)** — works offline and starts fastest:

```sh
git clone https://github.com/KenseiTheOne/KenseiUnityMCP.git
cd KenseiUnityMCP/bridge
npm install          # the SDK; dist/ is already in the checkout
```

`dist/` is committed, so a checkout of a tag runs as is. After changing `src/`, rebuild:

```sh
npm run build        # tsc, then chmod +x → dist/index.js
```

## Register in Claude Code

**User scope (recommended)** — one registration serves every project:

```sh
claude mcp add --scope user unity -- npx -y github:KenseiTheOne/KenseiUnityMCP#v0.3.1
# or, from a local clone:
claude mcp add --scope user unity -- node /abs/path/to/KenseiUnityMCP/bridge/dist/index.js
```

Each session picks the Editor whose project contains the session directory, or is contained in it (see
[below](#choosing-the-unity-instance)). Tools appear as `mcp__unity__<tool>`.

**Project scope (alternative)** — run inside a project to share the registration through that project's `.mcp.json`:

```sh
claude mcp add --scope project unity -- npx -y github:KenseiTheOne/KenseiUnityMCP#v0.3.1
```

With npx the command has no machine-specific path, so a committed `.mcp.json` works for everyone who has access to
the repository. A `node /abs/path/…/dist/index.js` registration works only on machines with the same layout.

Check the registration with `claude mcp list`. Any other MCP client can start the bridge the same way (either
command above), speaking MCP over stdin/stdout.

## Choosing the Unity instance

Every running Editor with the plugin writes `~/.kensei-unity-mcp/instances/<id>.json` (`<id>` = first 12 hex chars
of the SHA-1 of the project path) with its project path, Unity and plugin versions, pid, port and token, and deletes
it on quit.

**Session roots**, in order:

1. `CLAUDE_PROJECT_DIR` (set by Claude Code to the directory the session started in);
2. the bridge's working directory;
3. the client's `roots/list` (`file:` URIs only), fetched after initialization when the client advertises roots and
   again on `roots/list_changed`.

All paths are canonicalised with `realpath` (so `/tmp` and `/private/tmp` match) and compared case-insensitively on
macOS and Windows.

**Matching.** An Editor is a candidate when it is running (its pid is alive) and a root lies inside its project or
its project lies inside a root. A root that is the filesystem root `/` or your home directory only matches projects
it lies inside, never every project below it.

**Selection.**

| Candidates | Result |
|---|---|
| exactly one | Selected automatically. |
| one already linked, another one starts later | The linked one stays selected (calls in flight are not taken away). |
| none | No selection: `No Unity instance selected: no running Unity instance matches the session roots (…). Call select_instance to list instances and pick one.` |
| several | No selection: `… N running Unity instances match the session roots: …` |

The bridge rescans every 2 s, so an Editor started after the session is picked up without a restart.

**Git worktrees.** A worktree is a separate directory: a session started in a worktree matches an Editor opened on
that worktree's project, not an Editor opened on the main checkout. Use `select_instance` with that Editor's
`projectPath` if you want to drive it from the worktree session.

**Manual choice.** `select_instance` with `id` or `projectPath` pins an Editor (even one that is not running, with a
warning). `id: "auto"` returns to automatic selection. When a manually chosen Editor quits (its instance file
disappears), the bridge falls back to automatic selection.

## Built-in tools

### `status`

Read-only. No parameters. Shows:

```
Bridge kensei-unity-mcp/0.3.1
Session roots: /Users/me/Projects/MyGame
Selected: b6291df043fb /Users/me/Projects/MyGame (auto)
Instances:
  b6291df043fb /Users/me/Projects/MyGame — Unity 6000.3.13f1, pid 25917 [selected, matches roots]
Diagnosis: ready
Ping: {"epoch":351,"updates":…,"msSinceUpdate":…,"queue":0,"isCompiling":false,…}
Plugin: 0.3.1, Unity 6000.3.13f1, epoch 351
Stale guard: auto — sources are compiled; 59 source files watched
Plugin tools: recompile, get_logs, …
```

With no selection the `Selected:` line gives the reason. When `[UnityTool]` methods were rejected it adds
`Rejected tools: N [UnityTool] method(s) not registered; the Unity Console (get_logs level=error) says why`.
`Ping` fields: `epoch`, `updates`, `msSinceUpdate`, `queue`, `isCompiling`, `isPlaying`, `isPaused`, `isUpdating`,
`isPlayingOrWillChangePlaymode` (also true while Play Mode is being entered), `signalTick`, `rejectedTools`,
`csharpAssemblies`, `sourcesCompiledAt` (see [Stale code guard](#stale-code-guard)), `testJob`
(`{jobId, mode, phase}`) while a `run_tests` job is active, and — only while the main thread has not
updated for a second or more — `dialogs` (the modal windows open now, frontmost first, each
`{title, message, buttons}`) or `dialogProbe: "unanswered"` (see [Modal dialogs](#modal-dialogs)). Plugins before
these fields omit them.

When a modal dialog holds the Editor, the diagnosis names it:

```
Diagnosis: blocked by a modal dialog: "Scene(s) Have Been Modified" — Do you want to save the changes you made in the scenes: Assets/Main.unity Your changes will be lost if you don't save them. [Save | Don't Save | Cancel]. Answer it with answer_dialog, or ask the user to.
Ping: {"epoch":351,…,"msSinceUpdate":8412,…,"dialogs":[{"title":"Scene(s) Have Been Modified","message":"…","buttons":["Save","Don't Save","Cancel"]}]}
```

### `select_instance`

| Parameter | Type | Description |
|---|---|---|
| `id` | string | Editor instance id as listed by `status` / `select_instance` (not an object instanceId), or `"auto"` to select automatically again. |
| `projectPath` | string | Absolute path of the Unity project. |

Without arguments it lists the known Editors:

```
Unity instances:
  b6291df043fb /Users/me/Projects/MyGame — Unity 6000.3.13f1, pid 25917 [selected, matches roots]
  4c0a17e2d9b1 /Users/me/Projects/Other — Unity 6000.3.13f1, pid 31002
```

or `No Unity instances found. Is Unity running with the KenseiUnityMCP plugin?`

### `wait_ready`

Read-only. Waits until Unity is connected, neither compiling nor importing assets, and its main thread has updated
within the last 5 s. Polls every 250 ms.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `timeoutMs` | integer ≥ 0 | `60000` | How long to wait, in milliseconds. |

Replies `Unity ready after N ms (epoch E)`, or an error `Unity not ready after N ms: <last reason>`. A modal
dialog does not go away by waiting: when the plugin reports one, `wait_ready` fails at once with
`Unity not ready: blocked by a modal dialog: …`.

### `answer_dialog`

Press a button of the modal dialog that blocks the Unity Editor — the one `status` and timeout diagnoses report as
`blocked by a modal dialog`, with its title, message and buttons. It works while the main thread is blocked: the
plugin serves it on its socket thread. Only message boxes can be answered; a modal Editor window or a file picker
lists no buttons, and the user has to close it. See [Modal dialogs](#modal-dialogs) for the platforms.

| Parameter | Type | Description |
|---|---|---|
| `button` | string | Button label as listed in the diagnosis (case-insensitive). |
| `index` | integer ≥ 1 | Instead of `button`: 1-based position in the listed buttons. |
| `title` | string | Title of the dialog you mean to answer; nothing is pressed if another dialog is in front. |

Exactly one of `button` and `index` is given.

```json
{ "button": "Save", "title": "Scene(s) Have Been Modified" }
```

| Reply | Meaning |
|---|---|
| `Pressed "Save" in "Scene(s) Have Been Modified": the dialog closed.` | Done. If another modal dialog opened, the reply adds `Another modal dialog is open now: "…" — … […]`. |
| `Pressed "…" in "…", but the dialog is still open (or one that looks the same opened). Check with status before pressing again.` (error) | The same title, message and buttons were still in front 2 s after the press. |
| `answer_dialog failed [no_dialog]: …` | No modal dialog is open, or the main thread is running code and not waiting in one. |
| `answer_dialog failed [dialog_changed]: …` | The dialog in front is not the one `title` names, or it changed or closed before the press. Nothing was pressed. |
| `answer_dialog failed [button_not_found]: …` | No button with that label, several with that label (choose by `index`), an `index` out of range, or a dialog without buttons that can be pressed. The message lists the buttons. Nothing was pressed. |
| `answer_dialog failed [dialog_unsupported]: …` | This Editor cannot look for modal dialogs (Linux, batch mode). |
| `answer_dialog failed [dialog_failed]: …` | The operating system refused or failed, or the main thread took the look and had not finished it in time; the dialog may still be open. |
| `answer_dialog needs a newer Unity plugin: …` | The running plugin predates dialog support. |
| `answer_dialog failed: … The button may have been pressed: check with status before pressing again. Diagnosis: …` | The answer did not arrive (10 s timeout, connection lost). |

The call waits up to 5 s for a connection to the Editor, not the 60 s of a plugin tool call. The press is made only
while the dialog in front still shows the title, message and buttons that were read right before it. The tool's
description tells the model to press only a button that clearly fits what the user asked for, and to ask first
before one that discards work (such as "Don't Save").

Arguments of the built-in tools are validated: an unknown key or a wrong type fails with
`Invalid arguments for "<name>": …`. The plugin's tools are documented in the
[plugin README](../unity-plugin/README.md#tool-reference).

## Environment variables

| Variable | Meaning |
|---|---|
| `CLAUDE_PROJECT_DIR` | First session root. Set by Claude Code; you normally do not set it. |
| `KENSEI_UNITY_MCP_STALE_GUARD` | What to do when script sources changed after Unity last compiled them: `auto` (default) recompiles before the tool call, `warn` only puts a warning in front of the result, `off` disables the check. Case-insensitive; any other value is logged and treated as `auto`. See [Stale code guard](#stale-code-guard). |
| `KENSEI_UNITY_MCP_HOME` | State directory, default `~/.kensei-unity-mcp`. For tests only: the plugin ignores it and always uses `~/.kensei-unity-mcp`, so changing it in normal use makes the bridge miss every Editor. |

## State files

| Path | Written by | Content |
|---|---|---|
| `~/.kensei-unity-mcp/instances/<id>.json` | plugin, on every domain start; deleted on quit | `protocol`, `id`, `projectPath`, `projectName`, `unityVersion`, `pluginVersion`, `pid`, `port`, `token`, `epoch`, `startedAt` |
| `~/.kensei-unity-mcp/tools-cache/<id>.json` | bridge | The project's last tool list (`id`, `projectPath`, `toolsHash`, `tools`, `savedAt`) |

Both directories are `0700`, the files `0600`, written atomically. An instance file whose pid is gone is treated as
dead; malformed files are ignored.

## Connection, reloads and retries

| What | Behaviour |
|---|---|
| Waiting for a connection | A plugin tool call waits up to 60 s for Unity to be connected (reconnect backoff 100 ms → 2 s, handshake timeout 3 s). If it still cannot connect, the reply includes a diagnosis. |
| Call timeout | The plugin tool's own timeout (default 30 s; e.g. `recompile` 300 s, `run_csharp`, `set_play_mode`, `wait_for` and `record_frames` 120 s, `simulate_input` 60 s, `get_job` and `cancel_job` 45 s, `run_tests` 30 s — it only starts the test job). Reply: `"<name>" timed out after N ms. … Diagnosis: …`. For tools that change state it adds `The call may still be running in Unity, so its result is unknown: check the state (status, get_logs) before retrying.` The diagnosis names an active test job, so a timed-out `run_tests` shows the job it started; there is no per-tool hint. |
| Domain reload during a call | `recompile`, `set_play_mode`, `run_tests`, `get_job` and `cancel_job` carry over: the plugin persists the call, resumes it in the new domain and the bridge receives the result on reconnect. `wait_for` and `record_frames` carry over too, but only to answer with an error that the reload interrupted them. Other read-only calls are retried once. Other calls fail with `Unity domain reloaded/connection lost during the call; result unknown` — they are never run twice. |
| Plugin errors | `Unity plugin error [<code>]: <message>` (for example `invalid_params`, `unknown_tool`). |
| Tool list changes | When the plugin's `toolsHash` changes (e.g. a new `[UnityTool]` method after a recompile), the bridge re-fetches the list, updates the cache and sends `notifications/tools/list_changed`. |
| No instance selected | The tool list comes from the newest cache that matches the session roots, so the tools are visible before Unity starts. |

## Modal dialogs

A modal dialog — `EditorUtility.DisplayDialog`, the prompt to save modified scenes, a dialog of project code — runs
its own event loop on the Editor's main thread. The Editor stops updating, and every tool call times out until
someone answers. The bridge names the dialog instead of reporting a busy main thread, and can answer a message box.

**Detection.** The plugin answers `ping` on its socket thread. When the main thread has not updated for a second
or more, that thread also looks for modal windows of the Editor process, through the operating system and without
touching Unity API, and adds the result to the ping:

| In the ping | Meaning | Diagnosis |
|---|---|---|
| `dialogs` with entries | Modal windows are open, frontmost first. | `blocked by a modal dialog: "Title" — message [Button \| Button]`, plus `(and N more modal window(s) behind it)`, then `Answer it with answer_dialog, or ask the user to.` |
| `dialogs: []` | The plugin looked and found none. | `main thread busy: … (no modal dialog found: asset import, compilation or a long operation)` once the main thread has been still for 5 s. |
| `dialogProbe: "unanswered"` | The main thread did not serve the look: it is running code (an import, a compilation, a long call), not waiting in a dialog. | The same. |
| neither | The plugin cannot look (Linux, batch mode, an older plugin), the look failed, or the main thread took the look and has not finished it yet, which says nothing either way. | `main thread busy: … (modal dialog, asset import or a long operation)` |

The diagnosis appears in `status`, in the `Diagnosis:` of every timed-out or unreachable plugin tool call, and in
`wait_ready`, which fails at once instead of waiting for its timeout. A dialog is reported about a second after it
opens, without waiting for the 5 s of `main thread busy`. One look serves all pings of the next 250 ms. The message
is shown up to 300 characters, on one line.

**Platforms.**

| Editor | How | State |
|---|---|---|
| macOS | The Editor reads its own windows through the Accessibility API: windows marked modal, their static texts, and their titled, enabled buttons; a press is the `AXPress` action. Buttons are offered only for a window built like a message box: every direct child is a static text, a button, an image or a check box (the "don't ask again" box of an alert). Any other child — a text field, a list, a group, one whose role cannot be read, as in a file picker — and the window is reported by its title and texts alone. Accessibility calls about one's own process run AppKit code on the calling thread, and AppKit belongs to the main thread, so the socket thread only signals a run loop source installed on the main run loop for the common modes, which include the modal-panel mode. The main thread then reads the windows, and presses the button, from inside the dialog's own event loop. A process asking about itself needs no Accessibility permission, and no permission prompt appears. | Verified on a live Editor. |
| Windows | Win32: a window holds the main thread when that thread made it and it is visible and enabled while its owner is disabled; a window another thread made does not count. Texts are read with `SendMessageTimeout`, a button is pressed by posting `WM_COMMAND`. Buttons are offered only for a dialog-class window (`#32770`) whose every control is a text or a button. | Written from the Win32 documentation and never run. Treat it as untested. |
| Linux; any platform in batch mode | — | Not supported: dialogs are not reported, and `answer_dialog` answers `dialog_unsupported`. Batch mode shows no dialogs. |

**What can be answered.** A message box: a window that holds nothing but its texts and buttons. Whether a window
is one is decided by an allow-list of what it may contain (see the table), so a kind of window never seen before
does not become one whose buttons get pressed. A modal Editor window, a file picker or a form is reported without
buttons — pressing its Save or OK would submit whatever it holds at that moment — and the diagnosis then ends
with `It has no button answer_dialog can press …: ask the user to close it.` On macOS a modal window with neither
a title nor a button — the splash screen shown while a project opens — is ignored, and disabled buttons are not
listed.

**Limits.**

- The plugin sees only windows of the Editor process. A dialog of another process (a system permission prompt, a
  crash reporter) is not reported.
- Two dialogs with the same title, message and buttons cannot be told apart: after a press, a new one that looks
  exactly the same counts as the old one still being open.
- If the plugin cannot set detection up (the system libraries are not as expected), it is off, as on Linux.

## Stale code guard

An agent edits scripts with its own file tools, and an unfocused Editor does not notice until something refreshes
it. A tool called right after such an edit would run the old assemblies. Before every guarded tool call the bridge
checks whether script sources are newer than the code Unity has loaded:

- **The plugin** reports `sourcesCompiledAt` (in its hello and in `ping`): the Unix time in ms up to which sources
  are compiled into the loaded assemblies. A compilation is dated by its start, never by its end, and `recompile`
  dates its own even earlier, right before the asset refresh that feeds it. The date moves when the compiled code is
  actually loaded: after the domain reload, or at once when nothing had to be rebuilt. A failed compilation does not
  move it.
- **The bridge** walks the sources and takes the newest modification time: `.cs`, `.asmdef`, `.asmref` and `.rsp`
  files in `Assets/`, `Packages/` (embedded packages) and the folders of local `file:` packages from
  `Packages/manifest.json`. Hidden folders, `…~` folders and `node_modules` are skipped; the project's `Library/`,
  `Temp/`, `Logs/` and `obj/` are never entered, nor those at the top of a local package. A file removed, renamed,
  or replaced by an older one leaves no newer modification time, so the bridge compares each walk with the previous
  one and dates such a change by the walk that noticed it.
- Sources are **stale** when they changed after `sourcesCompiledAt`. A file saved while Unity compiles is newer than
  that compilation's date, so it counts as stale. Both times come from the same machine's clock.

What happens when the sources are stale, by mode (`KENSEI_UNITY_MCP_STALE_GUARD`):

| Mode | Edit Mode | Play Mode |
|---|---|---|
| `auto` (default) | Runs `recompile` first (the plugin's tool, through the domain reload), then the tool, and puts one line in front of the result: `Recompiled first (sources changed): OK, 2.1 s, 0 errors, 0 warnings (domain reloaded)`. If compilation fails, a tool that runs project code or changes the scene is **not run** and the reply is an error with the compiler output: `"<tool>" was not run: script sources changed (<file>) and the recompile failed.`; a read-only tool or a save still runs, with a warning (see *Standing compile errors* below). | Never recompiles (that would end or corrupt the session): runs the tool and puts a warning in front: `Warning: script sources changed since the last compile (<file>), so Unity still runs the old code. Not recompiled in Play Mode.` |
| `warn` | Runs the tool with the warning (`… Call recompile.`); never recompiles. | Same, with `… Call recompile after leaving Play Mode.` |
| `off` | No check. | No check. |

Which calls are guarded:

| Tools | Policy |
|---|---|
| `status`, `select_instance`, `wait_ready`, `answer_dialog` (bridge tools), `recompile`, `get_job`, `cancel_job`, `clear_logs` | Exempt: never checked. |
| `get_logs`, `get_game_view`, `set_game_view`, `record_frames`, `simulate_input` | Warning only (`… Call recompile.`, in Play Mode `… Call recompile after leaving Play Mode.`), also in `auto` mode — not worth a domain reload: a passive read; the Game view's own state; tools that work only in Play Mode, where nothing is recompiled anyway (in Edit Mode they just say that they need Play Mode). |
| Everything else — `run_tests`, `set_play_mode`, `run_csharp`, `screenshot`, `wait_for`, `get_ui`, `get_render_stats`, the scene, object and asset tools, and the project's own `[UnityTool]` methods | Guarded as in the table above. Read-only tools are included: what they show (components, serialized fields, a rendered frame) depends on the compiled code. |

Details:

- **No extra traffic when nothing changed.** The bridge keeps the last `sourcesCompiledAt` it saw; only when the
  sources look newer does it send one `ping` for the current value (Unity may have compiled on its own) and the
  play state. If Auto Refresh already picked the change up, nothing else happens.
- **Cost of the walk.** About 10 ms for a project with 1,300 scripts. A walk is reused for ten times as long as it
  took, 2 s at most: a small project is walked on nearly every call, a huge one about every 2 s. It runs in slices
  that keep the connection responsive and is limited to 20,000 folders, 50,000 source files and 2 s, also inside one
  huge folder; `status` says when a limit cut it short, and does not wait for a walk longer than 200 ms (it then
  reports the previous one). The first walk starts with the handshake, so a file deleted or renamed before the
  first tool call is noticed too.
- **Play Mode.** The play state comes from the ping (`isPlayingOrWillChangePlaymode`, so entering Play Mode counts),
  which is a snapshot. The plugin therefore checks again when the guard's recompile reaches the main thread (the
  guard calls `recompile` with `editModeOnly`): in Play Mode, or on the way in, it answers `busy` and the tool runs
  with a warning.
- **Modal dialogs.** A modal dialog holds the Editor's main thread, so neither a recompile nor the tool can run.
  If one is open when stale sources are found, the reply is the dialog at once:
  `"<tool>" was not run: script sources changed (<file>), and Unity is blocked by a modal dialog: "Title" — message [Button | Button]. Answer it with answer_dialog, or ask the user to.`
  While the guard's recompile runs, the bridge pings every 2 s; if a dialog comes up (the asset refresh itself can
  raise one: "scene changed on disk"), the call ends with that diagnosis instead of waiting out the 300 s and
  holding later calls behind it. The recompile stays due in Unity and runs once the dialog is answered (see
  [Modal dialogs](#modal-dialogs)).
- **Time budget.** The guard's recompiles share one budget, the `recompile` tool's own timeout (300 s); the tool
  then runs with its own timeout. If the recompile does not finish, the tool is not run and the reply says why.
- **A file that keeps changing.** `OK` from `recompile` is not taken as proof: the reported compile time decides. A
  file saved while Unity compiled — also when Unity was already compiling before the call and `recompile` only
  waited for that — gets one more recompile (two per call at most); after that the tool runs with the note and a
  warning that it changed again while Unity recompiled.
- **A held-back reload.** When Unity compiles but does not reload the domain (locked assemblies, a hot-reload
  tool), more recompiles do not help. After the two rounds of the first call the bridge remembers it for these
  sources: later calls do not recompile and only carry
  `Warning: … They compile, but Unity has not reloaded the domain to load the result …` — until a new domain loads,
  the sources change, or `recompile` is called.
- **Standing compile errors.** Unity keeps running the last assemblies that compiled. A tool that runs project code
  or changes the scene is held back with the errors. A read-only tool and `save_scene`, `save_assets`, `save_prefab`
  still run on the old code, with `Warning: … They do not compile:` and the compiler output in front of the result —
  so one session's half-done refactor does not break another session's screenshots, reads and saves. While the
  sources stay as they are, later calls reuse the errors without compiling again; an edit, or an explicit
  `recompile`, compiles anew.
- **When Unity refuses to recompile** (`busy`: a `run_tests` job is going, or Play Mode is being entered), the tool
  runs with a warning.
- Calls that arrive together recompile once.
- `status` shows the state: `Stale guard: auto — sources are compiled; 59 source files watched`, or
  `… — STALE: sources changed since the last compile (Assets/Foo.cs); …`.

Limits:

- A plugin older than this feature does not send `sourcesCompiledAt`; the guard is then inactive (`status` says so).
- An edit made while a walk is being reused (see the cost above) is seen by the next call that walks again.
- A file *created* while Unity refreshes assets on its own (Auto Refresh), after that refresh listed its folder and
  before the compilation it starts, is older than that compilation's date and yet not part of it; it is noticed with
  the next change or `recompile`. Edits of existing files and the guard's own recompiles are not affected.
- `Packages/manifest.json` and precompiled DLLs are not watched: a changed dependency needs an explicit refresh in
  Unity.
- File systems that keep modification times in whole seconds (HFS+, FAT) can hide an edit made in the same second
  as a compilation.

## Diagnostics

Call `status` first. Its `Diagnosis:` line is one of:

| Diagnosis | Meaning and what to do |
|---|---|
| `ready`, `ready (compiling, importing assets, play mode[, paused], test job t… running (mode, phase))` | Connected and responsive. A test job is shown while one is active (also after `main thread busy: …; `): after a `run_tests` that timed out or was lost, it is the run that call started — read it with `get_job` instead of starting another. |
| `Unity not running (no instance file)` / `(pid N is gone)` / `(stale instance file for …)` | No Editor for this project is running, or the plugin is not installed or failed to start. Look for `[KenseiUnityMCP]` errors in the Unity Console. |
| `blocked by a modal dialog: "Title" — message [Button \| Button]. Answer it with answer_dialog, or ask the user to.` | A modal dialog holds the main thread; nothing runs until it is closed. Call [`answer_dialog`](#answer_dialog) with one of the listed buttons, or let the user answer. Without listed buttons (`It has no button answer_dialog can press …`) it is a modal Editor window or a file picker: only the user can close it. See [Modal dialogs](#modal-dialogs). |
| `main thread busy: no editor update for X.X s (no modal dialog found: asset import, compilation or a long operation)` | Tools run on the main thread, and it has not updated for more than 5 s. The plugin looked and no dialog is open: wait. `wait_ready` waits for the Editor to respond again. |
| `main thread busy: no editor update for X.X s (modal dialog, asset import or a long operation)` | The same, but the plugin could not look for dialogs (Linux, batch mode, an older plugin), so it may be one: close it in Unity, or wait. |
| `reloading (domain reload in progress)` | Transient; calls wait for the reconnect. |
| `connection rejected by the plugin (…)` | The token or protocol in the instance file does not match the running plugin. Restart the bridge, or update the bridge and the plugin to matching versions. |
| `not responding: Unity pid N is alive but the plugin does not answer (…)` | The Editor process exists but the plugin's server does not answer; check the Unity Console. |

Other hints:

- An unfocused Editor on macOS processes work slowly; while a call is in flight the plugin keeps it ticking.
- The `[KenseiUnityMCP] 0.3.1 listening on 127.0.0.1:<port>` Console line is printed only once per Editor session,
  not after each reload. Its absence after a reload is normal.
- Diagnostics go to stderr, prefixed `[kensei-unity-mcp] `; stdout carries only the MCP protocol. Claude Code shows
  the server's stderr with `claude --debug` and in its MCP logs.

## Development

```
src/
  index.ts        entry: session roots, stdio transport
  bridge.ts       MCP server, instance selection, built-in tools, diagnosis
  link.ts         TCP link to one Editor: reconnect, retries, carried-over calls
  connection.ts   one TCP connection and handshake
  instances.ts    instance files, liveness, matching
  paths.ts        canonical paths, root matching
  toolsCache.ts   per-project tool list cache
  sources.ts      bounded walk over the files that affect script compilation
  staleGuard.ts   stale code guard: policy per tool, recompile before a call
  protocol.ts     wire types (protocol version 1)
  log.ts          stderr logger
  version.ts      bridge name and version from package.json
dist/             tsc output, committed (see "Committed build" below)
test/             vitest; fakePlugin.ts is a TCP fake of the Unity plugin
scripts/          end-to-end scripts against a live Editor; check-dist.mjs
```

**Unit tests** — no Unity needed:

```sh
npm test             # npm run build && tsc -p tsconfig.test.json && vitest run
```

Tests cover paths, the protocol, instance selection, the source scan, the stale code guard, the modal dialog
diagnoses with `answer_dialog`, and the stdio server, against `test/fakePlugin.ts`.

**Committed build.** Installs by tag run `dist/` exactly as committed, with no build step, so every change in `src/`
is committed together with the rebuilt `dist/` (`npm run build`). The npm package is the repository root's
`package.json`; its `name`, `version` and `dependencies` must match `bridge/package.json`, which `version.ts` reads
at runtime. Before tagging, on a clean tree:

```sh
npm run check-dist   # compiles src/ to a temp dir and compares it with dist/; checks both package.json files
```

It fails on a stale, missing or extra file in `dist/`, on uncommitted changes in `dist/`, and on a mismatch between
the two `package.json` files.

**End-to-end scripts** need a built `dist/` and the Unity Editor running on the repository's `TestProject~` with the
plugin (the scripts start the bridge with `TestProject~` as its working directory). They create temporary assets in
that project and remove them at the end.

| Script | Covers | Temporary assets | Options |
|---|---|---|---|
| `npm run smoke` (`scripts/smoke.mjs`) | M1 walk: status → get_logs → broken script → recompile error → fix → recompile → play → screenshot → stop → scene screenshot → run_tests + get_job polling → status | `Assets/KenseiSmoke` | `SMOKE_VERBOSE=1` |
| `scripts/explore.mjs` | All M1/M2 tools in depth | `Assets/KenseiExplore`, `Temp/kx*` | `EXPLORE_VERBOSE=1`, `EXPLORE_ONLY=a,b` (`run_tests` is polled with `get_job`; its timeout case uses `timeoutSec` and takes seconds) |
| `scripts/explore-m2.mjs` | `run_csharp`, menu items, `[UnityTool]` | `Assets/KenseiM2` | `M2_VERBOSE=1`, `M2_ONLY=a,b` |
| `scripts/explore-m3.mjs` | Scene, object and asset tools; the open scene is reverted through Undo | `Assets/KenseiM3Tmp` | `M3_VERBOSE=1`, `M3_ONLY=a,b` |
| `scripts/explore-playmode.mjs` | M5 test jobs: `run_tests` modes, `get_job`, `cancel_job`, PlayMode runs with and without a domain reload on entering Play Mode (the Enter Play Mode Options are switched back at the end) | `Assets/KenseiPlayModeE2E` | `EXPLORE_VERBOSE=1`, `EXPLORE_ONLY=1,2,12` (scenario numbers in the script), `EXPLORE_CONFIGS=reload\|noreload` |
| `scripts/explore-m3b.mjs` | More scene tools; recreates a default Untitled scene at the end | `Assets/KenseiM3bTmp` | `M3B_VERBOSE=1`, `M3B_ONLY=a,b`, `M3B_KEEP=1` (skip cleanup) |

```sh
npm run build
node scripts/explore-m3.mjs
node scripts/explore-m3.mjs call get_hierarchy '{"depth":2}'   # one ad-hoc call (explore-m2/m3/m3b)
```

The Roslyn-fallback sections of `explore.mjs` and `explore-m2.mjs` rename
`TestProject~/Assets/Plugins/Editor/RoslynOld`, which is gitignored and therefore absent in a fresh clone; those
sections fail there.

`smoke.mjs`, `explore.mjs`, `explore-m2.mjs` and `explore-m3.mjs` pass `KENSEI_UNITY_MCP_HOME` through to the bridge;
`explore-m3b.mjs` does not (its bridge always uses `~/.kensei-unity-mcp`).
