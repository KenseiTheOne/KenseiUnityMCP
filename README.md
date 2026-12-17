# KenseiUnityMCP

An [MCP](https://modelcontextprotocol.io) server that lets Claude Code (or any MCP client) drive an open Unity
Editor: recompile and get the compiler errors back in one call, enter and leave Play Mode, take screenshots, read
the Console, run EditMode and PlayMode tests, run arbitrary C#, read and edit scenes, prefabs and assets, read the
UI as structure, play input into the running game and record what the Game view shows frame by frame.

It has two parts:

| Part | What it is | Docs |
|---|---|---|
| [`unity-plugin/`](unity-plugin/README.md) | Editor-only UPM package `com.kensei.unitymcp` (Unity 6.3+). Runs a small localhost server inside the Editor and implements the tools. | Install, full tool reference, `run_csharp`, writing your own tools |
| [`bridge/`](bridge/README.md) | stdio MCP server `kensei-unity-mcp` (Node 20+). Claude Code talks to it; it talks to the plugin. | Install, registration, instance selection, diagnostics |

## Why

Most Editor operations that matter to an agent break the connection they are called over: a recompile or entering
Play Mode reloads the scripting domain and tears down anything running inside Unity. Unity MCP servers that host the
server in the Editor, or relay calls without tracking reloads, tend to answer such calls with a dropped connection or
a timeout, leaving the agent to guess whether the compile succeeded. Here the MCP server lives **outside** Unity, and
calls that cause a reload are carried across it, so the agent gets a real answer:

- `recompile` returns `OK, 3.4 s, 0 errors, 2 warnings` or the list of `file:line: message` errors in a single call,
  after the reload has finished.
- `set_play_mode play` returns once the Editor is actually in Play Mode.
- `run_tests` starts a background job that survives the domain reloads of a PlayMode run; `get_job` returns its
  result (long poll), `cancel_job` stops it.
- A busy, reloading or closed Editor is reported as such (`main thread busy`, `reloading`, `Unity not running`)
  instead of a bare timeout. An Editor stopped by a modal dialog is reported with the dialog's title, message and
  buttons, and a message box can be answered with `answer_dialog` while the main thread is blocked.
- Before a tool call the bridge checks that Unity has compiled the script sources as they are on disk, and
  recompiles first if it has not (in Play Mode it only warns).

## Highlights

- **Dev loop** — recompile with errors, Console logs with paging, Play Mode control, EditMode and PlayMode tests
  as background jobs with failure stacks.
- **Visual** — Game view, Scene view or any camera as an image the model can see; a recording of the Game view as
  numbered frames with one contact sheet and the share of pixels that changed in every frame; the Game view set to
  a phone's resolution or aspect.
- **Game checks** — wait inside the Editor until a C# condition holds, checked every frame, and pause or take the
  screenshot in that very frame; taps, drags and keys played into Play Mode frame by frame; the UI (uGUI and
  UI Toolkit) as a list of elements with rects, texts and what blocks a tap, with an optional layout audit; draw
  calls, frame time and memory sampled over several frames.
- **Scenes and objects** — hierarchy as compact text, read and write any serialized property (private
  `[SerializeField]` too) through `SerializedObject`, create/instantiate/destroy/re-parent objects, add and remove
  components. Every change is one Undo step; nothing ever opens a modal dialog.
- **Assets** — search the AssetDatabase, open/save scenes, Prefab Mode, save modified assets, Editor selection.
- **Escape hatches** — run C# snippets compiled with Roslyn inside the Editor, execute menu items, and expose your
  own static methods as tools with a `[UnityTool]` attribute. New tools appear in the client without a restart.
- **Modal dialogs** — a dialog that blocks the Editor is named in `status`, `wait_ready` and timeout errors;
  `answer_dialog` presses a button of a message box. Verified on macOS; the Windows code has never been run, and
  Linux is not supported.
- **Stale code guard** — script sources newer than the loaded assemblies are recompiled before the tool runs, so
  a call made right after an edit does not run the old code.
- **One registration for all projects** — the bridge picks the Editor whose project matches the Claude Code
  session directory.

## Requirements

| | |
|---|---|
| Unity | 6.3 or newer (`"unity": "6000.3"`), Editor only. Tested on 6000.3.13f1 on macOS. |
| Node.js | 20 or newer (for the bridge) |
| MCP client | Claude Code, or any MCP client that can start a stdio server |
| Optional in the Unity project | uGUI (`com.unity.ugui`), the Input System (`com.unity.inputsystem` 1.7.0+), the UI Toolkit and Particle System modules. The plugin compiles without them; `get_ui`, `simulate_input` and `get_render_stats` say what they skip — see [optional packages](unity-plugin/README.md#optional-packages). |

## Quick start

**1. Register the bridge in Claude Code.** Every tagged commit carries the built bridge, so npx runs it straight
from GitHub — no clone, no build:

```sh
claude mcp add --scope user unity -- npx -y github:KenseiTheOne/KenseiUnityMCP#v0.3.1
```

One user-scope registration serves every project. Tools show up in Claude Code as `mcp__unity__<tool>`. The first
start installs the bridge into npx's cache (a few seconds); later starts reuse it. To run the bridge from a local
clone instead (offline, fastest start), see [bridge installation](bridge/README.md#install).

The same registration as a project-scoped `.mcp.json` in the Unity project root (the second form runs a local clone;
replace the path with yours):

```json
{
  "mcpServers": {
    "unity": { "command": "npx", "args": ["-y", "github:KenseiTheOne/KenseiUnityMCP#v0.3.1"] }
  }
}
```

```json
{
  "mcpServers": {
    "unity": { "command": "node", "args": ["/path/to/KenseiUnityMCP/bridge/dist/index.js"] }
  }
}
```

**2. Add the plugin to your Unity project.** In the project's `Packages/manifest.json`, under `dependencies`:

```json
"com.kensei.unitymcp": "https://github.com/KenseiTheOne/KenseiUnityMCP.git?path=/unity-plugin"
```

Or, from a local checkout (the path is relative to the project's `Packages/` folder):

```json
"com.kensei.unitymcp": "file:../../KenseiUnityMCP/unity-plugin"
```

See [plugin installation](unity-plugin/README.md#installation) for pinning a commit.

**3. Open the project in Unity and start Claude Code inside the project folder.** The Console shows
`[KenseiUnityMCP] 0.3.1 listening on 127.0.0.1:<port>` (once per Editor session). Then ask, for example:

> Recompile and fix any errors, then enter Play Mode and show me a screenshot of the Game view.

If something does not work, ask Claude to call `status` first — see [Troubleshooting](#troubleshooting).

## How it works

<p align="center">
  <img src="docs/diagrams/how-it-works.svg" alt="How it works: Claude Code talks MCP over stdio to the bridge; the bridge talks to the plugin inside the Unity Editor over localhost TCP and finds it through ~/.kensei-unity-mcp/instances; calls survive domain reloads" width="100%">
</p>

- **Discovery.** Each Editor running the plugin writes `~/.kensei-unity-mcp/instances/<id>.json` with its project
  path, pid, port and a per-session token, and deletes it on quit. `<id>` is derived from the project path.
- **Transport.** The bridge connects to `127.0.0.1:<port>`, authenticates with the token and exchanges
  newline-delimited JSON. Tool calls run on the Editor's main thread.
- **Domain reloads.** The plugin's server restarts after each reload on the same port, and the bridge reconnects on
  its own (backoff 100 ms → 2 s; a call waits up to 60 s for the connection). `recompile`, `set_play_mode`,
  `run_tests`, `get_job` and `cancel_job` are marked to carry over a reload: the plugin persists the call, resumes
  it in the new domain and delivers the result when the bridge reconnects. `run_tests` itself answers at once with a
  `jobId` (or waits up to `waitSec`); the test run is a job kept in the Editor session, and `get_job` returns its
  state across any number of reloads. `wait_for` and `record_frames` are carried over only to answer that the
  reload interrupted them: what they were waiting for is gone with the old domain. Read-only calls interrupted by
  a disconnect are retried once; other calls report that the result is unknown rather than run twice.
- **Instance selection.** The session roots are `CLAUDE_PROJECT_DIR`, the bridge's working directory and the
  client's `roots/list`. An Editor matches when a root lies inside its project or its project lies inside a root.
  Exactly one running match is selected automatically; with none or several, `select_instance` picks one by id or
  path. A git worktree is a different path: a session started in a worktree matches an Editor opened on that
  worktree, not one opened on the main checkout (pick that one with `select_instance` if that is what you want).
  Details: [bridge README](bridge/README.md#choosing-the-unity-instance).
- **Tool list.** The bridge caches each project's tool list in `~/.kensei-unity-mcp/tools-cache/`, so tools are
  listed before Unity starts. When the plugin's list changes (for example a new `[UnityTool]` method after a
  recompile) the bridge sends `tools/list_changed`.
- **Stale code.** The plugin reports the time up to which script sources are compiled into the loaded assemblies;
  the bridge compares it with the modification times of the sources before a tool call. Newer sources are
  recompiled first in Edit Mode and only reported in Play Mode; `KENSEI_UNITY_MCP_STALE_GUARD=auto|warn|off`
  chooses. Details: [stale code guard](bridge/README.md#stale-code-guard).
- **Modal dialogs.** A dialog blocks the main thread, so the plugin looks for it from its socket thread, through
  the operating system, and adds what it finds to the ping answer. Details:
  [modal dialogs](bridge/README.md#modal-dialogs).

## Tools

40 tools: 4 implemented by the bridge, 36 by the plugin, plus any `[UnityTool]` methods in your project. Full
parameters: [plugin tool reference](unity-plugin/README.md#tool-reference) and
[bridge tools](bridge/README.md#built-in-tools).

| Group | Tool | Purpose |
|---|---|---|
| Bridge | `status` | Selected Editor (or why none), known Editors, plugin ping and a diagnosis. |
| | `select_instance` | List Editors, pick one by `id` / `projectPath`, or `id: "auto"`. |
| | `wait_ready` | Wait until Unity is connected, not compiling or importing, and responsive. |
| | `answer_dialog` | Press a button of the message box that blocks the Editor. |
| Dev loop | `recompile` | Refresh and compile, return errors and warnings after the domain reload. |
| | `get_logs` | Console messages captured by the plugin, filtered by level/substring, paged by `since`. |
| | `clear_logs` | Clear the plugin's log buffer (the Unity Console is untouched). |
| | `set_play_mode` | `play` / `stop` / `pause` / `resume` / `step`. |
| | `run_tests` | Start an EditMode, PlayMode or both-modes test run as a background job; returns a `jobId`. |
| | `get_job` | State and result of a test job (long poll): counts, failures with messages and stacks. |
| | `cancel_job` | Cancel a test job and wait for the Editor to be back in Edit Mode. |
| Visual | `screenshot` | Game view, Scene view or a camera as an image. |
| | `record_frames` | Record the Game view in Play Mode as PNG frames; returns a contact sheet and per-frame change numbers. |
| | `get_game_view` / `set_game_view` | Read or set what the Game view renders at: resolution, aspect, size preset, Device Simulator device. |
| Game checks | `wait_for` | Wait for a C# condition, a number of frames or game seconds, checked every frame; pause or screenshot in the frame it is met. |
| | `get_ui` | Visible uGUI and UI Toolkit elements with rects, texts, values and what blocks a tap; optional layout audit. |
| | `simulate_input` | Taps, long presses, drags and keys played into Play Mode, timed in game frames. |
| | `get_render_stats` | Draw calls, batches, triangles, frame time, GC allocation and memory as min / median / max over sampled frames. |
| Scene and objects | `get_hierarchy` | Loaded scenes (and Prefab Mode) as an indented tree with ids and components. |
| | `find_objects` | Find objects by name, component, tag and/or layer. |
| | `get_object` | Serialized properties of an object, component or asset. |
| | `modify_object` | Set serialized properties, validated all-or-nothing, one Undo step. |
| | `create_object` | Create an empty or primitive GameObject, optionally with components. |
| | `instantiate_prefab` | Instantiate a prefab as a linked instance. |
| | `destroy_object` | Delete a GameObject and its children. |
| | `set_parent` | Re-parent an object or move it to the scene root. |
| | `add_component` / `remove_component` | Add or remove a component, with Unity's reason on refusal. |
| | `get_selection` / `set_selection` | Read or set the Editor selection. |
| Assets | `find_assets` | AssetDatabase search (`t:Material`, `l:Label`, names). |
| | `open_scene` / `save_scene` | Open (single/additive) and save scenes, without dialogs. |
| | `open_prefab` / `save_prefab` / `close_prefab` | Edit a prefab in Prefab Mode with the same tools. |
| | `save_assets` | Save one or all modified assets. |
| Hooks | `run_csharp` | Compile and run a C# snippet in the Editor. |
| | `execute_menu_item` | Run an Editor menu item by path. |
| | your own | Any static method marked `[UnityTool]` — see [writing your own tools](unity-plugin/README.md#writing-your-own-tools). |

## Security model

> **`run_csharp` runs arbitrary C# in your Editor**, with the same rights as Unity itself: it can read and write any
> file your user can, start processes and open network connections. It exists so an agent can inspect and fix a
> project you trust. Use KenseiUnityMCP on your own machine, with projects and MCP clients you trust; never expose the
> plugin's port beyond `127.0.0.1`.

- The plugin listens on `127.0.0.1` only, on one port per Editor.
- Every connection must present a 64-hex-character token generated per Editor session from a cryptographic RNG.
  The token is in the instance file, written with mode `0600` in a `0700` directory. Before authentication the
  plugin accepts at most 64 KiB per line.
- This protects against other users and remote hosts, not against processes running as you: anything that can read
  your home directory can connect.
- Tools can do what the Editor can do. `run_csharp` and `execute_menu_item` are not sandboxed, the C# given to
  `wait_for` and `record_frames` is compiled and run the same way, and `[UnityTool]` methods are ordinary Editor
  code. Treat MCP access to Unity like shell access to the project.
- `answer_dialog` presses buttons of the Editor's own dialogs, including one that discards unsaved work
  ("Don't Save"). The plugin reads and presses only windows of its own process: on macOS through the
  Accessibility API applied to itself, which needs no Accessibility permission and raises no prompt.
- For the stale code guard the bridge walks the project's `Assets/`, `Packages/` and local `file:` packages and
  reads file names, sizes and modification times of script sources, and `Packages/manifest.json`. It does not
  read the sources themselves.

## Troubleshooting

Start with the `status` tool: it shows the session roots, every known Editor, which one is selected and a diagnosis.

**The Unity tools do not show up in Claude Code.**
Check that the server is registered (`claude mcp list`) and that its command starts: run it by hand with
`< /dev/null` (for example `npx -y github:KenseiTheOne/KenseiUnityMCP#v0.3.1 < /dev/null`) — it should print
`[kensei-unity-mcp] started` and exit. A git error there means npm cannot clone the repository (check network
access to GitHub); for a local clone, run `npm install` in `bridge/`. Node must be 20 or newer. The plugin's tools are listed
once the bridge has seen them, from a running Editor or from the cache of an earlier session; `status`,
`select_instance` and `wait_ready` are always there.

**`No Unity instance selected: no running Unity instance matches the session roots (…)`.**
Claude Code was started outside the Unity project (or in a worktree of it, or in a parent folder like `~` that
never matches on its own), or Unity is not running with the plugin. Start Claude Code inside the project folder,
or call `select_instance` with no arguments and then with the `id` or `projectPath` you want.

**`N running Unity instances match the session roots: …` (two Editors).**
Both projects are under the session directory. Pick one with `select_instance`. Once a matching Editor is linked,
it stays selected even if another matching Editor starts later.

**`Unity not running` while Unity is open.**
The plugin is not installed in that project or failed to start. Look for `[KenseiUnityMCP]` errors in the Unity
Console. Note that the `listening on` line is printed only once per Editor session, not after each reload.

**`blocked by a modal dialog: "Title" — message [Button | Button]`.**
A dialog holds the Editor's main thread, and no tool runs until it is closed. If it lists buttons, it is a message
box: call `answer_dialog` with one of them (ask the user before a button that discards work), or let the user
answer it. A dialog listed without buttons is a modal Editor window or a file picker, which only the user can
close. Avoid `execute_menu_item` items that open a modal window. This needs a macOS or Windows Editor (the Windows
code is untested); on Linux and in batch mode dialogs are not detected.

**`main thread busy: no editor update for X s (…)`.**
Tools run on the main thread, and it has not updated for more than 5 s. What the brackets say:

- `no modal dialog found: asset import, compilation or a long operation` — the plugin looked and no dialog is
  open. Wait; `wait_ready` returns when the Editor responds again.
- `modal dialog, asset import or a long operation` — the plugin could not look (Linux, batch mode, an older
  plugin), so it may be a dialog: check the Unity window.

**A result starts with `Recompiled first (sources changed): …` or `Warning: script sources changed …`.**
That is the stale code guard: script sources on disk were newer than the code Unity had loaded. In Edit Mode the
bridge recompiled before running the tool. If that compile failed, a tool that runs project code or changes the
scene was not run and the reply is the compiler output; a read-only tool or a save still ran on the old code, with
the compiler output in front of its result. In Play Mode nothing is recompiled and the tool ran against the old
code; a few tools (`get_logs`, `get_game_view`, `set_game_view`, `record_frames`, `simulate_input`) only ever get
the warning. If a modal dialog is open, the reply is that dialog instead of a recompile. Set
`KENSEI_UNITY_MCP_STALE_GUARD=warn` or `off` in the bridge's environment to change this — see
[stale code guard](bridge/README.md#stale-code-guard).

**`simulate_input` ran, but the game did not react.**
The first line of the result names the path the input took. Through the Input System it does not reach code that
reads the legacy `Input` class (`Input.GetMouseButton`, `Input.GetKey`, `Input.touches`) or a uGUI `EventSystem`
that runs `StandaloneInputModule`. Through UI events (`via: "uiEvents"`, and the only path when the Input System is
not installed or not enabled) it reaches uGUI and UI Toolkit handlers only. Nothing feeds the legacy `Input` class:
for such code call the game's own methods with `run_csharp`.

**`wait_for` or `record_frames` answers `A domain reload … interrupted the call`.**
Scripts were recompiled, or Play Mode was entered with domain reload on, while the call was waiting. The compiled
condition is gone with the old domain; call the tool again.

**The Editor window is not focused (macOS).**
An unfocused Editor processes work slowly. While a call is in flight the plugin keeps the Editor ticking, so calls
complete; there is nothing to do.

**`Unity rejected the connection` / `connection rejected by the plugin`.**
The token or protocol in the instance file does not match the running plugin — usually a bridge and plugin of
different versions, or a stale instance file. Restart the bridge (restart the Claude Code session) or update both
parts to the same version.

**A timed-out call says `The call may still be running in Unity`.**
The bridge stopped waiting, but a call that changes state may still finish. Check with `status` and `get_logs`
before retrying.

**The Game view screenshot is missing UI.**
Outside Play Mode the Game view is rendered from the main camera, without Screen Space - Overlay UI. Enter Play
Mode (`set_play_mode play`) and take the screenshot again. `wait_for` and `record_frames` fall back to the main
camera in the same way when the Game view is not drawn (its tab is hidden); their reply names the source.

**Screenshots come out at the size of the Game view window.**
With Free Aspect the Game view renders at whatever size its window has. `set_game_view` with `width` and `height`
fixes the resolution; `get_game_view` shows the current one.

More: [bridge diagnostics](bridge/README.md#diagnostics).

## Repository layout

```
package.json         npm package of the bridge for npx installs by tag (bin → bridge/dist/index.js)
bridge/              stdio MCP server (TypeScript)
  src/               entry, MCP server and selection, TCP link, instance files, tools cache, stale code guard
  dist/              tsc output, committed
  test/              vitest tests against a fake plugin (no Unity needed)
  scripts/           end-to-end scripts against a live Editor: smoke.mjs, explore*.mjs; check-dist.mjs
unity-plugin/        UPM package com.kensei.unitymcp
  Editor/Core/       plugin lifecycle, dispatcher, main thread, log buffer, instance file
  Editor/Transport/  TCP server, handshake, line framing
  Editor/Dialogs/    modal dialog detection and answering (macOS, Windows)
  Editor/Tools/      public API ([UnityTool], ToolResult, ...), registry, schema builder
  Editor/Tools/BuiltIn/        recompile, logs, play mode, tests, screenshot, run_csharp, menu items,
                               render stats, Game view size
  Editor/Tools/BuiltIn/Scene/  scene, object and asset tools
  Editor/Tools/BuiltIn/Frames/ per-frame hook, wait_for, record_frames
  Editor/Tools/BuiltIn/UI/     get_ui: uGUI and UI Toolkit readers, layout audit
  Editor/Tools/BuiltIn/Input/  simulate_input: Input System and UI-events paths
  Tests/Editor/      EditMode tests
  Roslyn~/           Roslyn 4.8.0 DLLs, fetch.sh, THIRD-PARTY-NOTICES.txt
TestProject~/        Unity 6000.3.13f1 project used for end-to-end checks
docs/                wire protocol, "How it works" diagram and its generator
```

## Development and testing

```sh
cd bridge
npm test             # build + vitest against a fake plugin; no Unity needed
npm run smoke        # end-to-end walk against a live Editor on TestProject~
```

- `TestProject~/` references the plugin as `file:../../unity-plugin` and lists it in `testables`, so the plugin's
  EditMode tests (`unity-plugin/Tests/Editor/`) run there via `run_tests` (it returns a `jobId`; the result comes
  from `get_job`) or the Test Runner window.
- `npm run smoke` and `bridge/scripts/explore*.mjs` need a built `dist/` and Unity running on `TestProject~` with
  the plugin. They create and remove temporary assets in that project. See
  [bridge development](bridge/README.md#development).
- `bridge/dist/` is committed, because installs by tag run it without a build step: commit it rebuilt together
  with every change in `bridge/src/`, and run `npm run check-dist` in `bridge/` before tagging. The root
  `package.json` (the npm package npx installs) keeps the same name, version and dependencies as
  `bridge/package.json`.

## Documentation

| Document | Content |
|---|---|
| [unity-plugin/README.md](unity-plugin/README.md) | Installation, tool reference, `run_csharp`, custom tools, limitations |
| [bridge/README.md](bridge/README.md) | Install, registration, instance selection, environment, modal dialogs, stale code guard, diagnostics, development |
| [docs/protocol.md](docs/protocol.md) | Bridge ↔ plugin wire protocol: discovery, handshake, messages, domain reloads |

## License

[MIT](LICENSE) — both the bridge and the Unity plugin. `unity-plugin/Roslyn~/` contains unmodified Microsoft Roslyn 4.8.0 and System.* DLLs from NuGet under their own
licenses — see [`unity-plugin/Roslyn~/THIRD-PARTY-NOTICES.txt`](unity-plugin/Roslyn~/THIRD-PARTY-NOTICES.txt).

## Author

Kensei, Unity/C# developer — [kenseitheone.github.io](https://kenseitheone.github.io).
