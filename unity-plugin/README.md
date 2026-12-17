# Kensei Unity MCP — Editor plugin (`com.kensei.unitymcp`)

Editor-only UPM package for Unity 6.3+. It runs a small localhost server inside the Unity Editor and exposes Editor
operations as MCP tools to the [`kensei-unity-mcp` bridge](../bridge/README.md), which is what Claude Code (or any
MCP client) actually talks to. The bridge lives outside Unity, so calls survive domain reloads.

- [Installation](#installation)
- [Tool reference](#tool-reference)
- [Scene tools: addressing and values](#scene-tools-addressing-and-values)
- [`run_csharp` guide](#run_csharp-guide)
- [Writing your own tools](#writing-your-own-tools)
- [Limitations](#limitations)

## Installation

Add the package to the project's `Packages/manifest.json`, under `dependencies`.

**From git:**

```json
"com.kensei.unitymcp": "https://github.com/KenseiTheOne/KenseiUnityMCP.git?path=/unity-plugin"
```

`?path=/unity-plugin` is required: the package lives in a subfolder. To pin a version, append `#<commit>` (the
repository has no release tags yet, so a commit hash is the only stable pin):

```json
"com.kensei.unitymcp": "https://github.com/KenseiTheOne/KenseiUnityMCP.git?path=/unity-plugin#<commit-hash>"
```

Unity's package manager runs `git` to fetch the package, so `git` must be installed and on the `PATH`.

**From a local checkout** (the path is relative to the project's `Packages/` folder; this one assumes the project
and the `KenseiUnityMCP` clone are siblings):

```json
"com.kensei.unitymcp": "file:../../KenseiUnityMCP/unity-plugin"
```

**Dependencies** — `com.unity.nuget.newtonsoft-json` 3.2.2 and `com.unity.test-framework` 1.6.0, the versions
built into Unity 6.3.

**After installing**, the plugin starts with the Editor (not in asset-import worker processes). On the first load
of an Editor session it logs `[KenseiUnityMCP] 0.3.1 listening on 127.0.0.1:<port>`; it does not repeat the line
after domain reloads. It writes `~/.kensei-unity-mcp/instances/<id>.json` (port and a per-session token, readable
only by you) on every domain start and deletes it when the Editor quits; that is how the bridge finds it. This
location is fixed: the bridge's `KENSEI_UNITY_MCP_HOME` variable does not affect the plugin.

Then [install and register the bridge](../bridge/README.md#install).

## Tool reference

36 tools. The bridge adds four of its own (`status`, `select_instance`, `wait_ready`, `answer_dialog`) — see the
[bridge README](../bridge/README.md#built-in-tools). Arguments are checked against each tool's JSON Schema before
the tool runs: unknown, missing or mistyped arguments are rejected with `invalid_params`.

**Read-only** tools are retried once by the bridge after an unexpected disconnect; others report that the result is
unknown. **Timeout** is how long the bridge waits for the reply. A timeout does not cancel a call that has already
started.

| Tool | Read-only | Timeout |
|---|---|---|
| [`recompile`](#recompile) | no | 300 s |
| [`get_logs`](#get_logs) | yes | 10 s |
| [`clear_logs`](#clear_logs) | no | 10 s |
| [`set_play_mode`](#set_play_mode) | no | 120 s |
| [`run_tests`](#run_tests) | no | 30 s |
| [`get_job`](#get_job) | yes | 45 s |
| [`cancel_job`](#cancel_job) | no | 45 s |
| [`screenshot`](#screenshot) | yes | 30 s |
| [`record_frames`](#record_frames) | no | 120 s |
| [`get_game_view`](#get_game_view) | yes | 30 s |
| [`set_game_view`](#set_game_view) | no | 30 s |
| [`wait_for`](#wait_for) | no | 120 s |
| [`get_ui`](#get_ui) | yes | 30 s |
| [`simulate_input`](#simulate_input) | no | 60 s |
| [`get_render_stats`](#get_render_stats) | yes | 30 s |
| [`run_csharp`](#run_csharp) | no | 120 s |
| [`execute_menu_item`](#execute_menu_item) | no | 30 s |
| [`get_hierarchy`](#get_hierarchy), [`find_objects`](#find_objects), [`get_object`](#get_object), [`find_assets`](#find_assets), [`get_selection`](#get_selection) | yes | 30 s |
| [`modify_object`](#modify_object), [`create_object`](#create_object), [`instantiate_prefab`](#instantiate_prefab), [`destroy_object`](#destroy_object), [`set_parent`](#set_parent), [`add_component`](#add_component), [`remove_component`](#remove_component), [`set_selection`](#set_selection), [`open_scene`](#open_scene), [`save_scene`](#save_scene), [`open_prefab`](#open_prefab), [`save_prefab`](#save_prefab), [`close_prefab`](#close_prefab), [`save_assets`](#save_assets) | no | 30 s |

Parameters marked **required** must be given; everything else is optional.

Before a tool call the bridge may run `recompile` on its own, when script sources on disk are newer than the loaded
assemblies — see the [stale code guard](../bridge/README.md#stale-code-guard).

### Optional packages

The plugin references uGUI and the Input System only when the project has them: its asmdef sets a scripting define
per package (`versionDefines`), and the code that needs a package is compiled only with its define. A project
without one of them still compiles the plugin, and the tools say what they leave out.

| Package or module | Define | Without it |
|---|---|---|
| uGUI, `com.unity.ugui` 1.0.0+ | `KENSEI_MCP_UGUI` | `get_ui` reads no canvases and says so (`uGUI canvases are not read: …`). `simulate_input` has no `EventSystem` to send pointers through. |
| Input System, `com.unity.inputsystem` 1.7.0+ | `KENSEI_MCP_INPUT_SYSTEM` | `simulate_input` takes the UI-events path; `via: "inputSystem"` is refused. The same happens when the package is installed but Player Settings → Active Input Handling is Input Manager (Old). |
| UI Toolkit module, `com.unity.modules.uielements` | `KENSEI_MCP_UITK` | `get_ui` reads no `UIDocument` and says so; `"Document//path"` ids are not understood. |
| Particle System module, `com.unity.modules.particlesystem` | `KENSEI_MCP_PARTICLES` | `get_render_stats` with `particleSystems: true` reports that the module is not enabled. |

TextMeshPro is read through reflection, so it is neither required nor referenced.

### Dev loop

#### `recompile`

Refresh assets and recompile scripts, then wait for the result: `OK, 3.4 s, 0 errors, 2 warnings`, plus
`file:line: message` for every error and up to 20 warnings. A successful compile is reported after the domain
reload it causes. If a compilation is already running, it waits for that one instead. Answers `busy` while a
[`run_tests`](#run_tests) job is going (a recompile in the middle of a PlayMode run can leave it waiting forever).

| Parameter | Type | Default | Description |
|---|---|---|---|
| `force` | boolean | `false` | Clean build: discard the build cache and recompile every assembly. |
| `editModeOnly` | boolean | `false` | Answer `busy` instead of recompiling when the Editor is in Play Mode or entering it, where a recompile reloads the domain under the running game or is put off. The bridge sets it for the recompile it runs on its own before a tool call. |

The call carries over the domain reload: it is resumed in the new domain and its result is delivered when the
bridge reconnects.

#### `get_logs`

Read the Unity Console messages captured by the plugin. The buffer holds the last 2000 messages; the last 500
survive domain reloads. Errors and exceptions include the first 8 stack lines; a message is cut at 16 384 characters. The reply
states the last `seq`: pass it as `since` next time to get only newer messages.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `level` | `"log"` \| `"warning"` \| `"error"` | `"log"` | Minimum severity: `error` (errors, exceptions, asserts), `warning`, or `log` (everything). |
| `since` | integer | — | Only messages with `seq` greater than this, oldest first. |
| `filter` | string | — | Case-insensitive substring the message must contain. |
| `limit` | integer | `100` | Maximum number of messages (the newest ones unless `since` is given), at least 1. |

```json
{ "level": "error", "since": 1520 }
```

#### `clear_logs`

Clear the plugin's log buffer. The Unity Console is not touched, and `seq` numbers keep growing. No parameters.

#### `set_play_mode`

Enter, exit, pause, resume or step Play Mode. `play` and `stop` wait until the Editor has actually switched,
including the domain reload on entering Play Mode; `pause`, `resume` and `step` return immediately. While a
[`run_tests`](#run_tests) job is going, `play`, `stop` and `pause` answer `busy` (they would break the run), and
so does `step` unless Play Mode is already paused (a step leaves Play Mode paused); `resume` still works, so a run
paused by `Debug.Break()`, Error Pause or the user can be resumed.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `state` **required** | `"play"` \| `"stop"` \| `"pause"` \| `"resume"` \| `"step"` | — | Target state. |

Like `recompile`, the call carries over the domain reload.

#### `run_tests`

Start a Unity Test Framework run as a background **job** and answer at once:

```
{"jobId":"t3f9a1c2e","status":"running","mode":"playMode","hint":"Poll get_job {jobId} until it finishes; cancel_job stops the run."}
```

The result comes from [`get_job`](#get_job); [`cancel_job`](#cancel_job) stops the run. The job lives in the Editor
session (`SessionState`), so it goes on through the domain reloads of a PlayMode run and needs no MCP call to
advance. With `waitSec`, a run that finishes within that many seconds is answered right in this call, exactly as
`get_job` would answer (including `isError`). If `run_tests` itself times out or reports "result unknown", do not
start it again: the run may be going — call `get_job` without `jobId` first (bridge `status` also shows an active job).

**Modes.** `editMode` (default), `playMode`, or `all` — EditMode first, then PlayMode, as two runs (one run with both
modes silently skips the PlayMode tests). The test assembly decides the mode: tests in an Editor-only assembly
are EditMode, all others are PlayMode, so a `[UnityTest]` in an Editor asmdef is an EditMode test. An assembly whose
`includePlatforms` leaves out Editor is not loaded in the Editor, so its tests run in no mode. A PlayMode run
enters and leaves Play Mode as the project's Enter Play Mode Options say (with or without a domain reload); `playMode`
and `all` enter Play Mode even when nothing matches the filter.

**Refusals** (no dialog, no job created): in Play Mode (`set_play_mode stop` first), while scripts are compiling,
while another test run is active (`busy`, with the active `jobId`), while an open scene has unsaved changes
(`save_scene`, or `open_scene … discard=true`) and while Prefab Mode has unsaved changes (`save_prefab`, or
`close_prefab discard=true`) — the Test Framework would otherwise ask in a modal dialog. `playMode` and `all` are
also refused while scripts have compile errors (fix them, then `recompile`) and while
`EditorSceneManager.playModeStartScene` is set (the Test Framework ignores it, so Play Mode would start without the
tests and the run would never begin; the setting is named, not changed). For `all` these checks run again before
the PlayMode part (after waiting for a compilation that started meanwhile); a refusal then ends the job as `error`
with the EditMode result.

**Side effects.** Before a PlayMode run the Test Framework calls `AssetDatabase.SaveAssets()`, so modified assets
are written to disk; it runs the tests in a temporary scene `Assets/InitTestScene….unity` and restores the open
scenes afterwards. Do not edit the scene during a run: edits go to that temporary scene and are undone. While a
job is active, `set_play_mode` `play`/`stop`/`pause`, `recompile`, `open_scene`, `open_prefab`, `close_prefab` and
`save_scene saveAs` answer `busy`.

**Filter.** Several names separated by `|` are exact full names; inside a name write `\|` for a `|` (a case like
`Fix.Check("a|b")`) and `\\` for a backslash (NUnit already shows a backslash in a case argument as `\\`,
so there it becomes `\\\\`). A single value that is the full name of a test method
(`Namespace.Class.Method`, a nested class as `Outer+Inner`) runs only that test, with all its cases if it is
parameterized — not its siblings with longer names (`…Save` does not run `…SaveAll`). Any other single value runs
every test whose full name contains it (a namespace or a fixture); so does a test of a parameterized or generic
fixture, whose full name the plugin cannot resolve. A group filter also runs the `[Explicit]` tests of that group.
Only one run at a time.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `mode` | `"editMode"` \| `"playMode"` \| `"all"` | `"editMode"` | Which tests to run (see above). |
| `filter` | string | — | Full test names separated by `\|` (exact; a pipe or a backslash inside a name is escaped with a backslash, see above); one test's full name runs only that test; any other single value is a substring of full names (namespace, fixture). Omit to run all tests of the selected mode. |
| `category` | string | — | Only tests with this NUnit category. |
| `timeoutSec` | integer | `1800` | Watchdog for the whole job, in **seconds** (10…86400): when it runs out, the run is cancelled and the job ends as `timedOut`. |
| `waitSec` | integer | `0` | **Seconds** (0…20, more is cut to 20) to wait for the run in this call; a finished run is answered as `get_job` would. |

```json
{ "mode": "playMode", "filter": "MyGame.Tests.InventoryTests" }
```

#### `get_job`

State and result of a test job. Waits up to `waitSec` seconds (long poll) for the job to finish, then answers; a
finished job is answered at once. A job's answer starts with a one-line JSON header:

```
{"jobId":"t3f9a1c2e","status":"running","mode":"all","filter":"MyGame.Tests","part":"playMode","phase":"running","elapsedSec":41.2,"finishedTests":7,"totalTests":12,"timeoutSec":1800}
```

`filter` and `category` are there when the run has them. An error of the call itself (unknown job, a timeout,
the store not loaded) has no header: it is plain text with `isError`.

- `status`: `running`, or final — `passed`, `failed` (some tests failed), `cancelled`, `timedOut`, `error` (the run
  failed to start or broke, see `get_logs level=error`).
- While running: `phase` (`starting`, `running`, `finishing` — the result is in, the Test Framework cleans up and
  leaves Play Mode —, `cancelling`), `finishedTests`/`totalTests` of the current part, and `"paused":true` while
  Play Mode is paused (test frames do not run; the watchdog does). Then the text says so instead of "Still
  running": call `set_play_mode resume` (allowed during a run) or `cancel_job`.
- A finished job adds `finishedAgoSec` and `counts` and, after a blank line, the result: per-mode lines with the
  duration, then each failure with its message and the first 15 stack lines (paths relative to the project:
  `Assets/…`, `Packages/…`). At most 50 failures per part are listed; the rest are named on one line, ready for
  `filter` (`+N more failures not shown …; their names, to run them with filter: A|B|…`, at most 500 names, with `|` and `\`
  inside a name escaped; `counts` stay exact). The message and the stack excerpt are each cut at 2048 characters.

```
{"jobId":"t3f9a1c2e","status":"failed","mode":"playMode","elapsedSec":6.8,"finishedAgoSec":0.4,"counts":{"passed":3,"failed":1,"skipped":1,"inconclusive":0}}

PlayMode — FAILED: 3 passed, 1 failed, 1 skipped in 2.41 s (wall 6.8 s, Play Mode with domain reload)

✗ MyGame.Tests.KPTests.Fail
…
```

With the header, `isError` is set for `failed`, `cancelled`, `timedOut` and `error`: it means the tests failed or
the run did not finish normally, not that the call failed. "No EditMode tests matched" is `passed`; with a filter it
hints at the other mode.

Without `jobId` the answer is the active job, else the latest finished one — which may be an earlier run or another
client's: compare its `jobId` with the one `run_tests` returned (`filter`, `category` and `finishedAgoSec` help).

If `get_job` times out or reports "result unknown", call it again: it only reads, and the job is not lost. During
EditMode tests the main thread may be busy for long stretches (a long synchronous test), so a timeout saying
`main thread busy` is normal — poll again. Finished jobs are kept for 30 minutes (at most the 10 latest) and are lost
when the Editor restarts; an older, evicted or mistyped `jobId` answers "Unknown test job". If the store failed to
load, the test tools answer "not initialized": see `get_logs level=error`; a recompile loads it again.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `jobId` | string | active, else latest | Job id from `run_tests`. Omitted: the active job, else the latest finished one (check its `jobId`). |
| `waitSec` | integer | `20` | **Seconds** to wait for the job to finish: 0…20 (more is cut to 20), `0` answers at once. |

#### `cancel_job`

Cancel a test job and wait up to 20 s for the Test Framework to clean up (leave Play Mode, restore the scenes). The
answer is the `get_job` answer (`cancelled`: "Cancelled; Edit Mode restored", plus the results of parts that had
finished), or the header with "Cancel requested; the run is still cleaning up" — then poll `get_job`. A job that
has already finished is left as it is ("Job t… already finished: passed"), except a job that was given up while
its run is still going: then that run is cancelled again. A job that already has its result and is only cleaning up
keeps that result; the PlayMode part of an `all` job is then skipped, and if the cleanup has not ended 30 s later,
the job is given up as `error`. Cancelling twice is harmless: if `cancel_job` times out or reports "result unknown",
call it again. For a given-up job whose run still goes, the answer says whether that run was cancelled again or the
Test Framework is already cancelling it.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `jobId` **required** | string | — | Job id from `run_tests`. |

### Visual

#### `screenshot`

Capture the Game view, the Scene view or a specific camera as an image, downscaled to `maxSize` on the long side.
In Play Mode the Game view is captured with all UI; outside Play Mode the main camera is rendered instead, without
Screen Space - Overlay UI. A rendered camera comes out at the Game view's resolution; with no Game view open, at the
size the scene's canvases and cameras are laid out for (the last Game view's) — the size
[`get_ui`](#get_ui) reports, so its rects fit the picture.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `view` | `"game"` \| `"scene"` \| `"camera"` | `"game"` | What to capture. |
| `camera` | string \| integer | — | Camera object: instance id, hierarchy path (`"Root/Child"`, `"SceneName:Root"`; same addressing as the scene tools' `target`) or a camera's name anywhere in the open scenes. Implies `view: "camera"`. |
| `maxSize` | integer | `1024` | Maximum width/height in pixels of the returned image, 16–8192. |
| `format` | `"jpg"` \| `"png"` | `"jpg"` | Image encoding. |
| `quality` | integer | `80` | JPEG quality, 1–100. |
| `savePath` | string | — | Also save the full-resolution image to this `.png`/`.jpg` path inside the project folder (relative to it); the extension is added from `format` if missing. |
| `target` | `"game"` \| `"scene"` \| `"camera"` | — | Deprecated name of `view` (not an object: the camera object goes in `camera`). |

`camera` together with `view` other than `"camera"`, or `view` and `target` with different values, is rejected as
`invalid_params`.

```json
{ "camera": "Main Camera", "format": "png", "maxSize": 1600, "savePath": "Screenshots/menu.png" }
```

#### `record_frames`

Record the Game view in Play Mode as numbered PNG frames and return one **contact sheet** — a grid of evenly spaced
frames, each labelled `#index` and seconds since the first frame — plus a line of numbers: the share of pixels that
changed in every frame against the one before. The numbers show when the picture starts and stops changing, frames
in which nothing moves, and flicker; the sheet shows what it looked like.

- **Timing.** `Time.captureFramerate` is set to `fps` for the recording and put back after it, so frames are exactly
  1/`fps` of game time apart however slow capturing is. The game does not run in real time meanwhile.
- **Start.** `startCondition` (a C# bool, checked every frame as in [`wait_for`](#wait_for)) delays the start.
  `trigger` (C# statements, e.g. firing an ability) runs once in the first recorded frame, after the scripts'
  `LateUpdate`, so frame #0 is the moment of the trigger. Both follow the code rules of `wait_for`'s `condition`.
- **Pause.** A paused Play Mode is resumed for the recording and paused again after it. A pause that comes during
  the recording (Error Pause, `Debug.Break`, the Pause button, another call) ends it, and the Editor is left paused.
- **Files.** `frame_0000.png`, `frame_0001.png`, …, `sheet.jpg` and, with `video`, `video.mp4` go to
  `Temp/KenseiUnityMCP/Recordings/<yyyyMMdd-HHmmss>` in the project. Unity empties `Temp` when the Editor quits; the
  10 latest recordings are kept, and a folder that got no frame is removed.
- **`outputDir`.** With it the files go there instead. The first recording into a folder leaves a
  `.kensei-recording` marker file in it, and only a folder with that marker has the frames, sheet and video of the
  earlier recording replaced. A folder that already holds `frame_NNNN.png`, `sheet.jpg` or `video.mp4` without the
  marker is refused (`invalid_params`): the tool does not delete files it did not write.
- **Budget.** A call may take 120 s in all, counted from the moment it was queued. A little of that is kept back
  for the sheet (about 1 s with the default sizes, 30 s at most). A recording that does not fit stops early and
  says so (`time ran out: of the 120 s a call may take, N s were left for recording …`); the frames saved so far
  stay. An unfocused Editor runs only about 10 frames a second, so record fewer frames per call there.
- **One recording at a time.** A second call while one is recording answers `busy`: the recording owns
  `Time.captureFramerate` until it ends.

Needs Play Mode. Also answers `busy` while a [`run_tests`](#run_tests) job is going: a recording takes over the
game's clock and pause.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `frames` | integer | — | Number of frames to record, 1…1200. Pass this or `seconds`; neither means 2 seconds. |
| `seconds` | number | — | Game time to record, in seconds: `seconds × fps` frames (1200 at most). |
| `fps` | integer | `30` | Frames per second of game time, 1…120. |
| `outputDir` | string | a new folder under `Temp` | Folder for the frames: absolute, or relative to the project folder; not inside `Assets` or `Packages` (Unity would import every frame) and not a filesystem root. An earlier recording made into it by this tool is replaced; a folder that holds `frame_NNNN.png`, `sheet.jpg` or `video.mp4` from elsewhere is refused. |
| `maxSize` | integer | `512` | Maximum width/height in pixels of the saved frames, 16…4096; larger Game views are downscaled. |
| `trigger` | string | — | C# statements run once in the first recorded frame. |
| `startCondition` | string | — | C# bool expression: recording starts in the first frame where it is true. Default: at once. |
| `startTimeoutMs` | integer | `30000` | How long to wait for `startCondition`, in ms of real time. |
| `sheetFrames` | integer | `12` | How many frames the contact sheet shows, 1…48, evenly spaced with the first and the last. |
| `sheetColumns` | integer | `0` | Frames per row of the sheet, 0…48; `0` picks 4 for landscape frames and 6 for portrait ones. |
| `sheetMaxSize` | integer | `1280` | Longest side of the sheet in pixels, 256…2576: what the sheet costs in tokens. |
| `video` | boolean | `false` | Also write `video.mp4` (H.264) at `fps` from the saved frames. Frame sizes are then rounded down to even numbers. |

```json
{ "seconds": 1.5, "trigger": "GameObject.Find(\"Player\").SendMessage(\"CastFireball\");" }
```

The reply is the sheet as an image and text like this (a 1080×1920 Game view):

```
Recorded 45 frames at 30 fps: 1.467 s of game time (Time.time 12.300…13.767), Time.frameCount 742…786; wall 4630 ms
Frames: /Users/me/Projects/MyGame/Temp/KenseiUnityMCP/Recordings/20261202-141503/frame_0000.png … frame_0044.png (frame_%04d.png), 288×512 from 1080×1920
Source: Game view
Sheet: 12 frames in 6×2, 1276×754, ~1242 tokens, saved as sheet.jpg; shows #0 #4 #8 #12 #16 #20 #24 #28 #32 #36 #40 #44
Change vs the previous frame, % of pixels (#1…#44): 0×3 4 11 18 21 17 12 9 7 5 4 3 3 2×5 1×4 0.6 0.4 0.2 <0.1 0×16
Activity: #4…#28 (0.133…0.933 s), peak 21% at #7; 19 of 44 frames show no change (longest still run #29…#44)
```

- A pixel counts as changed when a colour channel moved by more than 10 of 255. `0×3` is three equal values in a
  row. Past 100 values the line shows groups of frames, each by its largest value; the `Activity` line is always
  computed from every frame.
- When the call is running out of time after the recording, the sheet shows fewer frames than asked for and says
  so, or is left out: `No contact sheet: the call had no time left for it (the frames are saved)`.
- Console messages logged meanwhile follow as `Logs:` (up to 30).
- `Source:` says where the pictures came from. If the Game view is not drawn when the recording begins (its tab is
  hidden, batch mode), the main camera is recorded instead, without Screen Space - Overlay UI, at the size a
  `screenshot` of it would have. If the Game view
  stops being drawn in the middle, or the picture changes size, the recording stops early. Single player frames
  the Game view did not draw are listed (`… they are missing before #12 …`): game time jumps by more than 1/`fps`
  there.
- If the video encoder does not start or refuses a frame, the reply says `No video: …`; the frames and the sheet
  are kept.
- A domain reload during the call ends it with an error (`A domain reload … interrupted the call`); frames saved
  before it stay in the output folder.

#### `get_game_view`

What the Game view renders at: its resolution in pixels, the selected entry of its size list, the zoom scale,
whether the Device Simulator is the active view instead, and the sizes (or simulator devices) that
[`set_game_view`](#set_game_view) can select. Screenshots of the Game view come out at this resolution. No
parameters.

```
Game view: 1080×1920, size 'MCP (1080x1920)' (fixed resolution), scale 0.37x
Sizes of the Standalone list (* = selected; set_game_view preset=<name>):
  Free Aspect
  16:9 Aspect
  Full HD (1920x1080)
  …
* MCP (1080x1920)
```

Unity keeps one size list per platform family (Standalone, iOS, Android…); the list of the active one is shown, up
to 80 entries. With the Device Simulator active the reply is `Device Simulator: 1170×2532, device '<name>'` and
the device list. With no Game view open the reply says so and names the size the tools use meanwhile:

```
Game view: not open (set_game_view opens one). Until then screenshot, record_frames and get_ui use 1080×1920: the size the scene's canvases and cameras are laid out for (the last Game view's)
```

That size is read from a Screen Space - Overlay canvas or a camera that renders the whole view, as in `get_ui`.
Only when the scene has neither is it Unity's default for no Game view, 640×480 (`…: Unity's default, as no
canvas or camera gives a size`).

#### `set_game_view`

Make the Game view render at a target phone's resolution or aspect, so that screenshots and UI checks do not depend
on the size of the window; or switch to the Device Simulator and pick a device. Opens a Game view if none is open.
Returns the resulting state in the first line of `get_game_view`'s format, preceded by what was done:
`Opened a Game view.`, `Added 'MCP (1080x1920)' to the Standalone size list.`, `Switched to the Device Simulator.`

| Parameter | Type | Default | Description |
|---|---|---|---|
| `width`, `height` | integer | — | Fixed resolution in pixels; both together. From 10 up to the largest texture the graphics device takes. |
| `preset` | string | — | An existing entry of the size list by name, e.g. `"Full HD"` or `"16:9 Aspect"`; a unique part of the name is enough. |
| `aspect` | string | — | Aspect ratio `"W:H"`, e.g. `"9:16"` or `"19.5:9"`, or `"free"`; the resolution then follows the size of the Game view window. |
| `view` | `"game"` \| `"simulator"` | — | Switch the active view between the Game view and the Device Simulator. |
| `device` | string | — | Device Simulator device by name (a unique part is enough); switches to the simulator. |
| `restore` | boolean | `false` | Undo `set_game_view`: the view, size and device from before the first call since the last restore come back, and the entries it added are removed. |

```json
{ "width": 1080, "height": 1920 }
```

- Pass one of `width`+`height`, `preset` or `aspect`. `device` goes with the simulator only, the sizes with the Game
  view only, and `restore` with nothing else. A call that changes nothing is `invalid_params`.
- Names are resolved before anything changes: a wrong `preset` or `device` leaves the Editor exactly as it was.
- A fixed resolution or an aspect that is not in the list is **added to the Editor's size list** as
  `MCP (1080x1920)` and reused by later calls.
- **Saving the list.** Unity keeps the size list in one file per user, shared by all Unity projects on the machine.
  Each running Editor holds its own copy from when it started and writes the whole copy when it saves, which would
  drop entries another Editor saved meanwhile. So the tool saves the list only while the file is as this Editor
  knows it: not written since the Editor started, or last written by this tool. Otherwise the added entry lives
  until this Editor quits, and the reply says so (`Added '…' to the … size list until this Editor quits: …`).
- An aspect with decimals is stored in whole numbers (`19.5:9` becomes `13:6`).
- **`restore`** puts back both the Game view's size and the simulator's device, whichever view is active now, and
  ends on the view that was active before. It removes the entries the tool added, except one that is still
  selected, and closes a Game view the tool itself had opened. If the remembered size or device is no longer in
  the list, the reply says so and leaves that selection alone.
- **Changes made by hand.** If the view, size or device was changed by hand after the tool's last call, that
  choice is kept: `restore` then only removes the added entries and answers
  `Nothing to restore: the view was changed by hand …`, and the next `set_game_view` takes the hand-made state as
  the one to go back to.
- After a restore, or an Editor restart, there is nothing to restore
  (`Nothing to restore: set_game_view has not changed the Game view since the last restore`).
- After a device is picked, the tool waits up to 2 s for the simulator window to repaint at the device's
  resolution; a window hidden behind another tab does not, and the reply says it still renders at the old size.
- Unity has no public API for the size list and the simulator's devices: the Editor's internal types are reached
  by reflection (members as of Unity 6000.3). If one is gone in another Unity version, the call fails with a
  message that names it.

### Game checks

Tools for checking the running game: waiting on its state frame by frame, reading its UI, feeding it input and
measuring what a frame costs. `wait_for`, `get_ui` and `get_render_stats` also work in Edit Mode; `simulate_input`
needs Play Mode.

#### `wait_for`

Wait inside the Editor until something happens in the game, checked once per frame, and act in that very frame.
Pass exactly one of:

- `condition` — a C# bool expression (or statements that return a bool), compiled once like
  [`run_csharp`](#run_csharp-guide) code: the same usings and project types, but no `await`;
- `frames` — a number of frames;
- `seconds` — game time (`Time.time`, so scaled: it never ends at `timeScale` 0).

In Play Mode a frame is a player frame, and the check runs right after the scripts' `LateUpdate`, before the frame
is rendered. In Edit Mode a frame is an Editor tick and time is real time.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `condition` | string | — | C# bool evaluated every frame, e.g. `"GameObject.Find(\"Boss\") == null"` or `"Time.time > 12.5f"`. |
| `frames` | integer | — | Instead of `condition`: wait this many frames, 1…100000. |
| `seconds` | number | — | Instead of `condition`: wait this many seconds of game time, above 0 and at most 3600. |
| `onMet` | `"none"` \| `"pause"` \| `"screenshot"` \| `"pause+screenshot"` | `"none"` | What to do in the frame the wait is met. `pause` stops Play Mode on that frame — no later frame runs — and needs Play Mode. `screenshot` returns the Game view as that frame shows it. |
| `watch` | string[] | — | Up to 8 C# expressions sampled every frame; the reply lists the frames where each value changed. |
| `timeoutMs` | integer | `60000` | Give up after this many ms of real time, 1…115000. |
| `maxSize` | integer | `1024` | Maximum width/height in pixels of the screenshot, 16…8192. |

```json
{
  "condition": "GameObject.Find(\"Boss\") == null",
  "onMet": "pause+screenshot",
  "watch": ["GameObject.FindGameObjectsWithTag(\"Enemy\").Length"],
  "timeoutMs": 30000
}
```

```
Met after 212 frames, 3.533 s of game time (Time.time 8.217 → 11.750); wall 3604 ms; Time.frameCount 1894; paused on that frame
Watch GameObject.FindGameObjectsWithTag("Enemy").Length: 3
  frame 87, 1.450 s: 3 → 2
  frame 150, 2.500 s: 2 → 1
  frame 212, 3.533 s: 1 → 0
  range 0 … 3
Screenshot: 576×1024, ~777 tokens, Game view
```

- **Reply.** Met or timed out, frames and time waited, the watched changes, the Console messages logged meanwhile
  (`Logs:`, up to 30) and the screenshot (JPEG). With `frames` or `seconds` the first line starts with `Waited`.
  In Play Mode the time is the game time the counted frames added: `Time.time` from the last frame before the
  call to the frame the wait ended in, each frame adding its `Time.deltaTime`. Time spent paused before the call
  adds nothing, but an unfocused Editor runs about 10 frames a second, so `frames: 3` there may well be 0.2 s.
  A timeout, a failed condition and leaving Play Mode are errors (`isError`) that still carry the watches and logs.
- **Condition errors.** The wait stops at the first exception of the condition and reports it with the snippet's
  stack. A condition that returns something other than a bool fails the wait in its first frame. Code that does
  not compile, or uses `await`, is rejected before anything is waited for.
- **Watches** replace step-and-read loops. Each value is shown as compact JSON on one line, cut at 80 characters;
  the first 12 changes are listed, then the number of further ones and the last change, and for a number its
  range. An expression that throws is a value like any other (`<NullReferenceException: …>`), so a watch can show
  when an object appeared.
- **Paused Play Mode** is resumed for the wait and paused again when it ends, so `frames: N` on a paused game steps
  N frames. `Application.runInBackground` is on for the duration, so an unfocused Editor keeps running frames.
- **Screenshot.** The Game view is read at the end of the met frame. If the Game view did not draw that frame, the
  picture comes from a later one and the reply says how many frames later; if it is not drawn at all (hidden tab,
  batch mode), and always in Edit Mode, the main camera is rendered instead, without Screen Space - Overlay UI.
  Without a picture the reply says `No screenshot: …` and is not an error.
- **Play Mode.** Leaving Play Mode ends the wait, and so does a pause that is not this call's own (Error Pause,
  `Debug.Break`, the Pause button, another call): no frame would follow it, so the wait ends at once with an error
  that says so, and the Editor is left paused. `onMet: "pause"`, and any wait on a game that is already paused,
  answer `busy` while a [`run_tests`](#run_tests) job is going.
- **Time.** The whole call has 120 s, counted from the moment it was queued and with compiling the snippets
  included, which is why `timeoutMs` stops at 115000. With a screenshot, 2 s of that are kept back for the
  picture. Each distinct snippet is compiled once per domain and cached, like `run_csharp` code.
- **Domain reload.** A reload during the wait (a script recompile, or entering Play Mode with domain reload on)
  ends the call with an error, `A domain reload … interrupted the call …`: what it was waiting for is gone with
  the old domain. Call it again.

#### `get_ui`

Read the screen as structure instead of pixels: the visible UI elements of every active uGUI Canvas (overlay,
camera and world space) and every UI Toolkit `UIDocument`, in Edit Mode and Play Mode. One line per element,
indented by nesting:

```
Game view 1080x1920 px, Play Mode. Rects: x,y,w,h in Game view pixels, origin top-left, y down. 7 elements, 4 interactable
Canvas Hud #24810 (overlay, scale 2.5)
  Score #24836 Text 40,60,400,90 "Score: 120"
  Pause #24852 Button 920,40,120,120 "II"
    Label #24860 Text 920,40,120,120 "II"
  Fire #24870 Button 780,1560,240,240 [blocked by Tutorial #24902]
  Tutorial #24902 Image 0,0,1080,1920
UIDocument Menu #24950 (panel 432x768 pt, scale 2.5) — element ids: "Menu//<path>"
  #volume Slider 140,900,800,60 value=0.8
  #quit Button 390,1100,300,120 "Quit" [disabled]
```

- **uGUI line:** name, `#instanceId`, kind (the control or graphic type; `TMP_` is dropped), rect, `"text"`, value
  and flags. The id, or the hierarchy path, addresses the element in the scene tools and in
  [`simulate_input`](#simulate_input).
- **UI Toolkit line:** `#name` when the name is unique in the document, else the chain of steps down to it — from
  the nearest ancestor with a unique name, or from the document root — where each step is `#name`, `Type` or
  `Type[n]` (n-th sibling of that kind, from 0); then the type, rect, text, value and flags. The element's id is
  `"Document//path"`, with the document's GameObject as the header shows it: `"Menu//#quit"`. The rows of a
  `ListView` or `TreeView` are listed through its inner ScrollView, e.g. `#list/ScrollView/Label[1]`: the n-th row
  that exists right now, so the id of a row changes as the list scrolls and recycles its rows.
- **Rects** are `x,y,w,h` in Game view pixels with the origin in the **top-left** corner, y down — the convention
  `simulate_input` takes.
- **The size** in the first line is the one the UI is laid out for: the Game view's render resolution (not the size
  of its window), in Edit Mode too. It is read from the engine itself — the pixel rect of a Screen Space - Overlay
  root canvas, else of a camera that renders the whole Game view, else the Game view size Unity reports. With no
  Game view open it is the last one's, and a note says so (`No Game view is open: …`); `set_game_view` opens one.
  `screenshot` and `record_frames` render a camera at that same size then, so the rects fit their pictures.
- **When it reads.** In a running Play Mode the reading is made inside the next game frame, where the
  `EventSystem`'s raycasts are right, so the call takes one frame. If no frame comes within 2 s, or the game is
  paused, it reads at once and a note says that pointer checks were computed from geometry. In Edit Mode, right
  after the Game view was resized or opened, it waits up to 0.5 s for the canvases to follow.
- **Not listed:** objects under a nested Canvas whose component is disabled (the usual way to hide a panel).
- **Values:** `on` / `off` for a toggle, `value=` for a slider or scrollbar and for a UI Toolkit field,
  `scroll=x,y` for a scroll view. A uGUI input field or dropdown shows its content as its text. Text is cut at 60
  characters. A control without text of its own shows the first text inside it.
- **Flags:** `[disabled]`, `[invisible]` (drawn with zero alpha but still a raycast target) and, for an enabled
  control, why a pointer pressed at the centre of its visible part would not reach it:
  `[blocked by <element>]`, `[not a raycast target here: the pointer goes to <element>]`,
  `[no raycast target …]` (no graphic with `raycastTarget`, or a `CanvasGroup` with `blocksRaycasts` off),
  `[no raycast reaches it …]` (a raycast filter, or a camera that does not see it),
  `[canvas <name> has no GraphicRaycaster]`, `[off-screen]`, `[fully clipped by <mask>]`; for UI Toolkit also
  `[nothing is picked there …]` and `[not picked: the pointer goes to its ancestor <element>]`.
- **Headers** name the canvas (render mode, sorting order, scale factor, a missing `GraphicRaycaster`, a layout
  a layout still for another size marked `STALE: still laid out for another Game view size …`) or the document
  (panel size in points, scale, sorting order, `STALE` the same way). In Edit Mode `get_ui` first brings canvases and
  panels up to date for the current size; one it cannot is marked `STALE` and left out of the audit. Notes follow the first line when something is not
  read or not as usual (a missing package, no Game view, `No active EventSystem: uGUI gets no pointer input.`).

| Parameter | Type | Default | Description |
|---|---|---|---|
| `interactableOnly` | boolean | `false` | Only elements that take pointer input (buttons, toggles, sliders, input fields, scroll views, custom pointer handlers), enabled or not; each with its label text. |
| `root` | string \| integer | — | Only this element and what is inside it: a GameObject (instance id or hierarchy path, as in the scene tools) or a UI Toolkit id `"Document//path"`. A document's GameObject stands for everything in the document. |
| `nameFilter` | string | — | Only elements whose name or text matches: a case-insensitive substring, or a glob with `*` and `?` matching the whole name or text. |
| `limit` | integer | `200` | Maximum number of elements listed, 1…5000. |
| `audit` | boolean | `false` | Append the audit findings (below). |
| `minTouchSize` | integer | `0` | Audit: smallest acceptable touch target in Game view pixels, applied to width and height, 0…4096. `0` = auto: 44 pt on a 390 pt wide phone scaled to the Game view's short side (122 px at 1080×1920). |

```json
{ "interactableOnly": true, "audit": true }
```

**Audit.** `audit: true` appends measured findings, each with element ids and the numbers behind it (at most 15
per rule are listed):

```
Audit: 2 findings
unreachable (an enabled control whose tap point something else takes): 1
  Fire #24870 Button at 900,1680: blocked by Tutorial #24902
touch target under 122 px (auto: 44 pt on a 390 pt wide phone): 1
  Pause #24852 Button: hit area 120x120 px
```

| Rule | A finding is |
|---|---|
| unreachable | An enabled control whose tap point is taken by something else. |
| overlap | Two reachable controls, neither inside the other in the hierarchy, sharing 10–95% of the smaller one's area. A control wholly inside another is layering, not a defect. Only the first 400 reachable controls are compared. |
| off-screen | A control or text with 2% or more of its rect outside the Game view. Content of scroll views and images are exempt. |
| clipped by a mask | A control or text with 2% or more of its rect cut by a `Mask`, `RectMask2D` or `overflow: hidden` ancestor. Content of scroll views and images are exempt. |
| text does not fit | Preferred size larger than the rect, or text reported as truncated. Measured only with `audit`. |
| touch target | A hit area smaller than `minTouchSize` on either side. Scrollbars are exempt. |
| invisible blocker | A raycast target with alpha 0 and no pointer handler, or a `CanvasGroup` at alpha 0 that still blocks raycasts; with the controls it blocks. |

Limits:

- Pointer checks ask the running `EventSystem` only inside a game frame of Play Mode. In Edit Mode, while paused,
  when no frame came, and without an active `EventSystem`, the same rules are computed from geometry; 2D/3D
  blocking objects and raycasters other than `GraphicRaycaster` are not modelled there. A raycast filter that
  throws outside Play Mode is noted once, and the graphics it guards are treated as hit.
- A world-space canvas without an event camera and without a MainCamera is listed with `rects unknown`. A
  world-space UI Toolkit panel is listed as `not measured`, and a document whose layout has not been computed
  (no frame was drawn yet) as such.
- UI Toolkit keeps no public list of an element's callbacks, so "interactable" there means a `Button` or any
  focusable element. The inner parts of composite controls (a field, a scroller) are not listed.
- Only runtime UI is read: uGUI canvases in the loaded scenes (`DontDestroyOnLoad` included) and `UIDocument`
  panels, not IMGUI and not Editor windows.

#### `simulate_input`

Play input into the running game, frame by frame from inside the game loop, so a sequence does not depend on call
round trips. Play Mode only, and not while it is paused.

| `action` | Does | Fields | Default length |
|---|---|---|---|
| `tap` | Pointer down, then up. | `target` or `x`,`y`; `frames` or `durationMs` | 2 frames |
| `long_press` | The same, held longer. | `target` or `x`,`y`; `frames` or `durationMs` | 600 ms |
| `drag` | A pointer travelling from one point to another (swipes, joysticks), optionally resting at the end for `holdMs`. | `target` or `x`,`y`; `to` or `toX`,`toY`; `frames` or `durationMs` for the travel; `holdMs` | 10 frames |
| `key` | A key: `press` (down, then up), `hold` (down, stays down after the call) or `release`. | `key`; `state`; `frames` or `durationMs` for `press` | 2 frames |
| `sequence` | A list of such steps and waits. | `steps` | — |

| Parameter | Type | Default | Description |
|---|---|---|---|
| `action` **required** | `"tap"` \| `"long_press"` \| `"drag"` \| `"key"` \| `"sequence"` | — | What to do. |
| `target` | string \| integer | — | Pointer target: a UI element from [`get_ui`](#get_ui) — instance id, hierarchy path, or `"Document//path"` for UI Toolkit — pressed at the centre of its visible part. For `drag`: where it starts. |
| `x`, `y` | number | — | Pointer position instead of `target`: Game view pixels from the left and from the **top** edge (y down, as `get_ui` prints them). |
| `to` | string \| integer | — | `drag`: the element where it ends (same addressing as `target`). |
| `toX`, `toY` | number | — | `drag`: end position instead of `to`. |
| `frames` | integer | per action | Length in game frames, 1…3600, instead of `durationMs`. |
| `durationMs` | integer | per action | Length in milliseconds of real time, 0…30000, instead of `frames`. |
| `holdMs` | integer | — | `drag`: keep the pointer down at the end point for this many ms (0…30000) before releasing. |
| `key` | string | — | `key`: the key by Input System or `KeyCode` name, case-insensitive: `space`, `enter`, `escape`, `tab`, `a`, `1`, `f5`, `leftArrow`, `leftShift`… |
| `state` | `"press"` \| `"hold"` \| `"release"` | `"press"` | `key`: what to do with it. |
| `steps` | object[] | — | `sequence`: up to 100 steps, each an object with `action` (`tap`, `long_press`, `drag`, `key`, `wait`) and that action's own fields, plus `atFrame` or `atMs`. |
| `pointer` | `"touch"` \| `"mouse"` | `"touch"` | The device a pointer is played as on the Input System path: touch (steps may overlap as several fingers) or mouse (left button; one pointer at a time). |
| `via` | `"auto"` \| `"inputSystem"` \| `"uiEvents"` | `"auto"` | Injection path, see below. |

```json
{ "action": "tap", "target": "Hud/Fire" }
```

```json
{
  "action": "sequence",
  "steps": [
    { "action": "drag", "x": 200, "y": 1500, "toX": 320, "toY": 1400, "holdMs": 1500 },
    { "action": "tap", "target": "Hud/Fire", "atMs": 500 },
    { "action": "wait", "frames": 30 },
    { "action": "key", "key": "escape" }
  ]
}
```

```
simulate_input via Input System (virtual Touchscreen): 4 steps, 107 frames, 1.78 s
1. drag at 200,1500 → at 320,1400 → Joystick #24920 (OnScreenStick)
2. tap Fire #24870 at 900,1680 → Fire #24870 (Button)
3. wait 30 frames
4. key escape press
```

**Targets.** A UI element is looked up when its step starts and pressed at the centre of its visible part; a step
whose element is inactive, off-screen or fully clipped fails. Any other scene object is taken at the centre of its
renderer bounds (else its position) as the main camera sees it. `x`,`y` are used as given.

**Sequences.** A step starts on the frame after the previous one ended. With `atFrame` (0…3600) or `atMs`
(0…30000), counted from the start of the sequence, it starts then, whatever else is going on — that is how two
fingers overlap. `wait` exists only as a step and needs `frames` or `durationMs`.

**Injection paths** (`via`). The first line of the result names the one used.

| Path | When | How | Reaches | Does not reach |
|---|---|---|---|---|
| Input System | `auto` with the Input System installed (1.7.0+) and enabled in Player Settings → Active Input Handling; `inputSystem` | State events queued on a virtual Touchscreen (or Mouse) and Keyboard, processed by the normal input update. | Everything that reads the Input System: actions, `PlayerInput`, device polling, EnhancedTouch, uGUI through `InputSystemUIInputModule`, UI Toolkit. | The legacy `Input` class (`Input.GetMouseButton`, `GetKey`, `touches`); a uGUI `EventSystem` that runs `StandaloneInputModule` (the result then says so). |
| UI events | `auto` otherwise; `uiEvents` | The pointer is raycast through the `EventSystem` and the uGUI handlers under it are called with `ExecuteEvents` (enter/exit, down/up/click, drag begin/drag/end, drop), in the order `StandaloneInputModule` calls them for a touch. UI Toolkit panels take part through their `PanelEventHandler`; without an `EventSystem` pointer events are sent to the panel. | uGUI and UI Toolkit handlers. | Everything else: `Input.GetMouseButton`/`GetKey`/`touches`, Input System state, `OnMouseDown`. A key reaches only submit (`enter`, `space`) and cancel (`escape`) on the selected uGUI object and key events on UI Toolkit panels. |

**Result.** Per step that started: what it did and what was under the pointer or took the events — `nothing hit`,
or on the Input System path `no UI under it (game code reading the Input System still gets it)`, is a result, not
an error. On the UI-events path a release adds its outcome (`click → Play #24852`, `dragged …`,
`no click: released over …`). The first line gives the frames and time taken; the keys left held and notes about
what the path cannot reach in this scene come last. A run that stops early is an error that says why and which
steps were cut short or not run.

Limits and side effects:

- **Plan limits,** checked before anything is injected: at most 100 steps, and a plan of about 40 s by its own
  numbers, with frames counted at 10 per second, the rate of an unfocused Editor. Split a longer plan into several
  calls.
- **Run limits.** A run stops when it has taken 50 s, when the game produces no frame for 5 s (a breakpoint, a
  blocked main loop), when Play Mode is paused or ends, and when a step fails. At most 10 pointers can be down at
  once; a step that would press an eleventh fails.
- **Pointers** are always released by the end of the call, also when it stops early, and so is a key press that a
  failed or stopped run cut short (its line then ends with `(cut short: key released)`). A key held with
  `state: "hold"` stays down until `state: "release"`, the end of Play Mode or a domain reload; while keys are
  held, `via` and `pointer` cannot be changed.
- **One run at a time:** a second call during a run answers `busy`.
- **Focus.** While it runs, `Application.runInBackground` is on, so the game runs in an unfocused Editor; it is
  the same counted override the screenshot and frame tools use, and it is undone after a domain reload too. On the
  Input System path two Input System settings are also overridden — `backgroundBehavior` (ignore focus) and
  `editorInputBehaviorInPlayMode` (all device input goes to the Game view) — and the virtual devices
  `KenseiMcpTouchscreen`, `KenseiMcpMouse` and `KenseiMcpKeyboard` are added as they are needed. Settings and
  devices are put back at the end of the call; with keys held, at the end of the call that leaves none held, when
  Play Mode ends, or at a domain reload.
- **UI Toolkit without an `EventSystem`** ignores device input while the Editor is unfocused; on the Input System
  path the pointer events are then also sent straight to its panel, and the result says so.
- **Mouse.** `pointer: "mouse"` is one pointer: overlapping steps fail with a message that asks for touch.
- Without an `EventSystem`, pointer events are sent to screen-space UI Toolkit panels only, not to world-space
  ones.

#### `get_render_stats`

Rendering, frame time and memory numbers sampled over several frames, as min / median / max per metric plus the
worst frame. A budget check after a VFX or UI change: run it in Play Mode before and after and compare.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `frames` | integer | `30` | How many frames to sample, 1…600. Sampling stops after 20 s with what it has. |
| `particleSystems` | boolean | `false` | Also list the 10 active ParticleSystems with the most particles: alive now, peak while sampling, Max Particles, and whether the material is lit and transparent (an overdraw hint). |

```
Render stats: Play Mode, Game view 1080×1920, 30 frames in 0.6 s
                        min   median      max
draw calls               42       44       61
batches                  38       40       57
setpass calls            21       22       30
triangles             18240    18612    25104
vertices              24380    24806    33010
…
frame ms              16.61    16.68    33.40
player loop ms         3.10     3.42    14.87
gc alloc per frame      0 B   1.2 KB  18.4 KB
…
Worst frame: #17 of 30 (Time.frameCount 2214), player loop ms 14.87; draw calls 61, batches 57, setpass calls 30, triangles 25104, frame ms 33.40, gc alloc per frame 18.4 KB
0 in every frame: dynamic batches, dynamic batched draw calls, static batches, static batched draw calls
Not available here: gpu ms
Editor numbers are relative: compare runs with each other, not with a device.
```

- **Metrics:** draw calls, batches, SetPass calls, triangles, vertices; dynamic, static and instanced batching,
  shadow casters, skinned meshes, render target switches, used textures and render textures with their memory;
  frame, PlayerLoop, CPU main thread, CPU render thread and GPU time; GC allocation per frame, GC used memory and
  total used memory. They are profiler counters under their Unity 6000.3 names. A counter this Unity version or
  platform does not have is listed under `Not available here`; a breakdown row that is 0 in every frame is folded
  into the `0 in every frame` line.
- **Worst frame** is the sampled frame with the largest `player loop ms`. In the Editor `frame ms` also holds the
  Editor's own loop and its idle wait; `player loop ms` is the game's share.
- **Median** is the lower median, so a count stays a value that was actually seen. A row marked `(N frames)` had
  data for only that many of the sampled frames.
- **Edit Mode.** The Game view is repainted every Editor tick and that is measured: scripts and particles do not
  run and the timings are the Editor's. A Game view must be open (`set_game_view` opens one).
- **Play Mode.** Frames are game frames: an Editor tick in which the game rendered no new frame is not counted. A
  paused Play Mode is refused (`set_play_mode resume` first), also while another call (`screenshot`,
  `record_frames`, `wait_for`) has resumed a paused game for its own frames: that call pauses it again when it
  ends. With no Game view open the first line says `no Game view open, size W×H`. `Application.runInBackground` is on while sampling. If the Editor is not focused
  it runs about 10 frames a second: `frame ms` then shows that throttle, `player loop ms` and the CPU/GPU rows show
  the work.
- **Frame timing.** The CPU main thread, CPU render thread and GPU rows come from counters that report four frames
  late; they are read on every frame and matched to the sampled frames afterwards.
- `Nothing was drawn` in the reply, in either mode, means that draw calls were 0 in every frame: the Game view is
  probably hidden behind another tab, or no camera is enabled.
- Sampling that is cut short (the 20 s limit, Play Mode ending or pausing, a domain reload) reports the frames it
  got: `Sampled 12 of 30 frames: …`.
- The numbers come from the Editor and are relative: compare runs with each other, not with a device.

### Scenes and objects

All scene tools share one [addressing scheme](#addressing) for `target`, `parent`, `root` and `targets`, and one
[value format](#values). Each call that changes something is one Undo step and marks the scene or asset modified
without saving it.

#### `get_hierarchy`

The scene hierarchy as compact indented text: `name #instanceId [components, Transform omitted] (inactive)
(prefab: Assets/…)`. Without `root`: every loaded scene (header: name, path, modified) and Prefab Mode if open.
Cut-offs by depth or limit are marked `… N more`. A name shown in quotes cannot be spelled in a path; use the id.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `root` | string \| integer | — | Show only this object's subtree (instance id, hierarchy path or prefab asset path). |
| `depth` | integer | `3` | Tree levels to show, counting the roots as level 1 (1–100). |
| `includeInactive` | boolean | `true` | Include inactive objects (and their children). |
| `showComponents` | boolean | `true` | Append each object's component list `[Comp1, Comp2]`. |
| `limit` | integer | `300` | Maximum number of objects listed (1–5000). |

```json
{ "root": "Assets/Prefabs/Enemy.prefab", "depth": 5 }
```

#### `find_objects`

Find objects in the loaded scenes (and Prefab Mode) by name, component, tag and/or layer. All given filters must
match; at least one is required. Lists `path #id [components]`.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `name` | string | — | A case-insensitive substring, or a glob with `*` and `?` matching the whole name. |
| `component` | string | — | Component type, short or full name; a base type such as `Collider` or `MonoBehaviour` matches subclasses. |
| `tag` | string | — | Tag (must be defined). |
| `layer` | string \| integer | — | Layer name or number (0–31). |
| `includeInactive` | boolean | `true` | Include inactive objects. |
| `limit` | integer | `50` | Maximum number of results listed (1–5000). |

```json
{ "name": "Enemy*", "component": "Rigidbody", "layer": "Characters" }
```

#### `get_object`

Read a scene object, component or asset: a header (path, id, active, tag, layer, prefab link, children) and, per
component, its visible serialized properties as `propertyPath: value` in compact JSON. Works for ScriptableObjects,
materials and prefab assets too. Property paths are what `modify_object` takes; arrays print as `name[i]`.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `target` **required** | string \| integer | — | Object or asset, see [addressing](#addressing). |
| `components` | string[] | all | GameObjects only: just these components — `"Transform"`, `"Namespace.Type"`, `"Collider"` (every one of that type or base type), `"BoxCollider#1"` (second of that type), `"GameObject"` (name/active/tag/layer/static fields). |
| `depth` | integer | `2` | How deep nested serialized structs/arrays inside a property are expanded (not the hierarchy), 0–10. |
| `maxArray` | integer | `20` | Array elements shown per array (1–1000); longer arrays are cut with a marker. |

```json
{ "target": "Player", "components": ["Transform", "Health"] }
```

Output is capped at 60 000 characters / 5000 values per call.

#### `modify_object`

Change serialized properties (private `[SerializeField]` ones too) through `SerializedObject`, as the Inspector does.
Every change is validated before anything is written: one bad change → an error listing each problem, nothing
changed. The whole call is one Undo step. The reply shows the new values.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `target` **required** | string \| integer | — | Object or asset, see [addressing](#addressing). |
| `changes` **required** | array of `{component?, property, value}` | — | Up to 1000 changes. `component`: `"Transform"`, `"Type#1"`, `"GameObject"`; omit for an asset or when only one component has the property. `property`: `"m_LocalPosition"`, `"items[2].x"`; `"localPosition"` finds `m_LocalPosition`. `value`: see [values](#values). |

```json
{
  "target": "Player",
  "changes": [
    { "component": "Transform", "property": "m_LocalPosition", "value": { "y": 2 } },
    { "component": "Transform", "property": "m_LocalRotation", "value": { "euler": { "x": 0, "y": 90, "z": 0 } } },
    { "component": "Health", "property": "maxHealth", "value": 150 },
    { "component": "GameObject", "property": "m_Layer", "value": 8 }
  ]
}
```

Scenes are marked modified (by Undo, so undoing back makes them clean again); assets are marked dirty but **not
saved** — save with `save_scene`, `save_prefab` or `save_assets` (the reply names the call).

#### `create_object`

Create a GameObject (empty or a primitive), optionally with components, under a parent or in a scene. Default
location: the active scene, or the prefab root in Prefab Mode. Returns its path and id.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `name` **required** | string | — | Name of the new object. |
| `parent` | string \| integer | — | Parent object (same addressing as `target`). |
| `primitive` | `"cube"` \| `"sphere"` \| `"capsule"` \| `"cylinder"` \| `"plane"` \| `"quad"` | — | Create a primitive with its mesh and collider. |
| `components` | string[] | — | Component types to add (short or full names). |
| `position` | `{x, y, z}` | — | World position. |
| `scene` | string | — | Loaded scene for a root object: name as in `get_hierarchy` headers (`"Untitled"` for a never-saved one) or path. Not with `parent`. |

```json
{ "name": "Crate", "primitive": "cube", "components": ["Rigidbody"], "position": { "x": 0, "y": 3, "z": 0 } }
```

#### `instantiate_prefab`

Instantiate a prefab asset as a linked prefab instance (`PrefabUtility.InstantiatePrefab`) under a parent, in a
scene, or in the active scene (in Prefab Mode: under the prefab root).

| Parameter | Type | Default | Description |
|---|---|---|---|
| `asset` **required** | string \| integer | — | Prefab (or model) asset path (`"Assets/Prefabs/Enemy.prefab"`) or instance id. |
| `parent` | string \| integer | — | Parent object (same addressing as `target`). |
| `position` | `{x, y, z}` | as saved in the prefab | World position. |
| `scene` | string | — | Loaded scene for a root object (name or path). Not with `parent`. |

Placing a prefab inside its own Prefab Mode (itself, a variant of it, or a prefab that nests it) is refused.

#### `destroy_object`

Delete a GameObject with its children from a scene or Prefab Mode. Assets are not deleted this way; components are
removed with `remove_component`. The prefab root cannot be deleted in Prefab Mode.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `target` **required** | string \| integer | — | The object, see [addressing](#addressing). |

#### `set_parent`

Move an object under another parent, or to the scene root with `parent: null`. In Prefab Mode every object stays
under the prefab root (`parent: null` is refused, and the root itself cannot be moved); objects cannot move between
Prefab Mode and a scene.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `target` **required** | string \| integer | — | The object to move. |
| `parent` **required** | string \| integer \| null | — | New parent (same addressing), or `null` for the scene root. |
| `worldPositionStays` | boolean | `true` | Keep the world position/rotation/scale (`true`) or the local ones (`false`). |

#### `add_component`

Add a component (`Undo.AddComponent`; components it requires are added too). Fails with Unity's reason when the
type cannot be added (abstract, `[DisallowMultipleComponent]`, conflicts).

| Parameter | Type | Default | Description |
|---|---|---|---|
| `target` **required** | string \| integer | — | The GameObject. |
| `component` **required** | string | — | Component type, short or full name, e.g. `"Rigidbody"` or `"MyGame.Health"`. |

#### `remove_component`

Remove a component (`Undo.DestroyObjectImmediate`). Refused, with the reason, when other components require it
(`[RequireComponent]`) or it is the Transform.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `target` **required** | string \| integer | — | The GameObject. |
| `component` **required** | string | — | `"Type"`, `"Namespace.Type"` or `"Type#1"` (second of that type); a base type such as `"Collider"` only when one component matches it (or with `#n`). |

#### `get_selection`

What is selected in the Editor (scene objects and assets), active object first. No parameters.

#### `set_selection`

Select scene objects and/or assets in the Editor.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `targets` **required** | (string \| integer)[] | — | Instance ids, asset paths or hierarchy paths; the first one becomes the active object. An empty list clears the selection. Up to 1000. |

### Assets, scenes and prefabs

#### `find_assets`

Search the AssetDatabase with `AssetDatabase.FindAssets` syntax and list `path (Type)`.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `filter` **required** | string | — | Search filter, e.g. `"t:ScriptableObject"`, `"t:Scene"`, `"player t:Prefab"`, `"l:Label"`. |
| `folders` | string[] | — | Only in these folders (and below), e.g. `["Assets/Prefabs"]`. Each must be an existing folder. |
| `limit` | integer | `100` | Maximum number of results listed (1–5000). |

#### `open_scene`

Open a scene asset. `mode: "single"` replaces the open scenes and is refused (no dialog) while any open scene or
Prefab Mode has unsaved changes, unless `saveDirty: true` saves them first or `discard: true` drops them.
`mode: "additive"` adds it next to the open ones (not next to a never-saved scene). Not available in Play Mode;
`busy` while a [`run_tests`](#run_tests) job is going.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `path` **required** | string | — | Scene asset path, e.g. `"Assets/Scenes/Main.unity"`. |
| `mode` | `"single"` \| `"additive"` | `"single"` | Replace the open scenes or add to them. |
| `saveDirty` | boolean | `false` | Save modified scenes (and Prefab Mode) before replacing them. Not with `discard`. |
| `discard` | boolean | `false` | Drop unsaved changes of the open scenes (and Prefab Mode) instead of refusing. Not with `saveDirty`. |

#### `save_scene`

Save scenes without any dialog: by default every modified loaded scene, or one scene by name/path. `saveAs` writes a
scene (e.g. a never-saved one) to a new path under `Assets/`. Not available in Play Mode; `saveAs` answers `busy`
while a [`run_tests`](#run_tests) job is going. Prefab Mode is saved with `save_prefab`, assets with `save_assets`.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `scene` | string | all modified scenes | Loaded scene: name as in `get_hierarchy` headers (`"Untitled"` for a never-saved one) or path. |
| `saveAs` | string | — | New path, e.g. `"Assets/Scenes/New.unity"` (the folder must exist). Needs one scene: `scene`, or the only loaded one. |
| `overwrite` | boolean | `false` | With `saveAs`: replace a scene file that already exists there (its content is lost). |

```json
{ "scene": "Untitled", "saveAs": "Assets/Scenes/Sandbox.unity" }
```

#### `open_prefab`

Open a prefab asset in Prefab Mode. Its contents are then addressed by hierarchy paths starting with the prefab
root's name, and every scene tool works on them; finish with `save_prefab` and `close_prefab`. Refused while another
open prefab has unsaved changes; `busy` while a [`run_tests`](#run_tests) job is going.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `asset` **required** | string \| integer | — | Prefab asset path (`"Assets/Prefabs/Enemy.prefab"`) or instance id. |

#### `save_prefab`

Save the prefab open in Prefab Mode to its asset (no dialogs). No parameters.

#### `close_prefab`

Leave Prefab Mode and return to the scenes. Refused (no dialog) while it has unsaved changes, unless `discard: true`.
`busy` while a [`run_tests`](#run_tests) job is going.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `discard` | boolean | `false` | Discard unsaved changes instead of refusing. |

With the Editor's Prefab Mode auto-save on, every change is saved by itself; `save_prefab` and the "unsaved
changes" refusals matter when auto-save is off.

#### `save_assets`

Save modified assets (ScriptableObjects, materials, prefab assets changed with `modify_object`, …) to disk, no
dialogs: one asset with `target`, otherwise every modified asset (`AssetDatabase.SaveAssets`).

| Parameter | Type | Default | Description |
|---|---|---|---|
| `target` | string \| integer | all modified assets | One asset (path or instance id). |

### Hooks

#### `run_csharp`

Compile and run C# in the Editor on the main thread and return the result. See the [guide](#run_csharp-guide).

| Parameter | Type | Default | Description |
|---|---|---|---|
| `code` **required** | string | — | C# statements or a single expression, optionally preceded by `using` directives. |
| `timeoutMs` | integer | `60000` | How long to wait for an async result, in ms (at most 115000). Only the wait is limited: code running on the main thread cannot be stopped. |

#### `execute_menu_item`

Run an Editor menu item by its path.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `path` **required** | string | — | Menu path as shown in the Editor menus, segments separated by `/`, e.g. `"Assets/Refresh"`, `"GameObject/Create Empty"`. |

An item that opens a modal dialog or window blocks the Editor main thread until someone closes it, and the call
times out; avoid such items. The bridge's `status` then reports `blocked by a modal dialog` with its title and
buttons (on macOS and Windows, not in batch mode; elsewhere `main thread busy`). A message box can be answered with the bridge's
[`answer_dialog`](../bridge/README.md#answer_dialog); a modal Editor window or a file picker has to be closed by
the user.

## Scene tools: addressing and values

The scene, object and asset tools are thin, token-cheap wrappers: plain text instead of JSON where a line is enough,
long output cut with `… N more`, and every change goes through Undo and `SerializedObject` like an edit in the
Inspector. Anything unusual is `run_csharp`'s job.

### Addressing

One scheme for `target`, `parent`, `root`, `targets` and `screenshot`'s `camera`:

| Form | Meaning |
|---|---|
| `12345`, `"-8812"` | Instance id, as printed after `#` (may be negative; number or digit string). |
| `"Assets/…"`, `"Packages/…"` | An asset. A prefab path means its root GameObject. |
| `"Root/Child/Leaf"` | Hierarchy path in the loaded scenes — inside Prefab Mode first, when it is open. |
| `"SceneName:Root/Child"` | Hierarchy path in one scene. A never-saved scene is `Untitled`. Paths are printed with this prefix when several scenes are loaded or Prefab Mode is open. |
| `"Player"` | A bare name matches root objects only. |

- An ambiguous path fails with the list of matches (path + id). A missing one fails with the children of the
  deepest existing parent and similar names (suggestions are computed for the first 3 misses per call).
- A path not found in Prefab Mode falls back to the scenes; changes made that way say so in the reply.
- Objects inside a prefab asset have no path of their own: read them by id (from `get_hierarchy root=<prefab path>`)
  or open the prefab with `open_prefab`.
- Names a path cannot spell — with `/`, leading or trailing spaces, empty, or (for a root) all digits,
  `Assets`/`Packages`, or `Scene:`-like — are printed JSON-quoted in listings; address such objects by id.

**Components** — `"BoxCollider"`, a full name, `"BoxCollider#1"` for the second one of that type (counted from 0),
or a base type (`"Collider"`, `"Collider#1"`). A base type that several components match is an error when changing
(`modify_object`, `remove_component` name the matches) and selects all of them in `get_object`. `"GameObject"` is a
pseudo-component with `m_Name`, `m_IsActive`, `m_TagString`, `m_Layer` and `m_StaticEditorFlags` only.

### Values

`get_object` output and `modify_object` input use the same compact JSON:

| Kind | Format |
|---|---|
| Numbers, strings, booleans | As is. Numbers beyond the float range are refused rather than stored as Infinity. |
| Enums | Name or a defined number. `[Flags]` enums and `m_StaticEditorFlags` as `"A\|B"` (a list of names or a number without unknown bits works too). |
| Vectors, rects, bounds | `{x,y,z}`, `{x,y,width,height}`, `{center,size}`. Members you leave out keep their value. |
| Colors | `{r,g,b,a}` in 0…1 (above 1 only for HDR), `"#RRGGBB[AA]"`, or a name such as `"red"`. |
| Rotations | Printed as `{"euler":{x,y,z}}` in degrees. Taken as that, or as a quaternion with all four of `x,y,z,w`; a partial `{x,y,z}` is refused. |
| Layer masks | Layer names. |
| Object references | Output: `{"ref": "Assets/…" or id, "type"}`. Input: a target, `{"ref": target}` or `null`. A GameObject given for a component field picks the component; a texture given for a sprite field picks its sprite. References across scenes, or from a scene into Prefab Mode, are refused because Unity would drop them on save. |
| Arrays | A JSON array (sets the size) or `{"size": n}`. Single elements by path: `items[2]`. |
| Structs, `[SerializeReference]` | Objects of fields. |

**Property paths** — `m_LocalPosition`, `items[2].x` (the canonical `items.Array.data[2].x` works too);
`localPosition` finds `m_LocalPosition`.

**Cut values** — what `get_object` did not show is printed as a marker: `"… N more"` at the end of an array,
`"{…}"` / `"[N items]"` past `depth`, `"… (N chars)"` at the end of a long string, `"… (output limit)"`. Passed back to
`modify_object`, a marker is refused; raise `depth` / `maxArray`, or change single elements by path.

### Common rules

- **Undo** — one group per call, named `MCP: <tool>`. `Undo.PerformUndo()` (e.g. via `run_csharp`) reverts the whole
  call.
- **No modal dialogs** — whatever the Editor would ask about (replacing scenes with unsaved changes, saving a
  never-saved scene, leaving Prefab Mode with unsaved changes, overwriting a scene file) is refused with an
  explanation; `saveDirty`, `discard`, `saveAs`, `overwrite` and `save_prefab` are the explicit ways forward.
  A dialog opened by something else (project code, a menu item, the user) is reported by the bridge — see
  [modal dialogs](../bridge/README.md#modal-dialogs).
- **Saving** — scene changes are marked modified, asset changes are marked dirty; nothing is written to disk until
  `save_scene`, `save_prefab` or `save_assets`.
- **Play Mode** — changes to scene objects work, but the reply warns that they are lost when Play Mode ends;
  `open_scene` and `save_scene` are refused.

## `run_csharp` guide

`run_csharp` compiles a snippet with Roslyn inside the Editor and runs it on the main thread.

**Shape of the snippet**

- Leading `using X;`, `using static X;` and `using A = B;` lines (each on its own line, before any code; blank and
  comment lines may be between them) become file usings. `System`, `System.Linq`, `System.Collections.Generic`,
  `UnityEngine` and `UnityEditor` are always imported, and `Object` / `Random` mean the `UnityEngine` ones unless you
  alias them yourself.
- The rest is the body of `static object Run()`. A single expression is returned; statements return `null` unless
  they `return` a value. A missing trailing `;` is added.
- Code containing `await` runs as `async Task<object> Run()` and is awaited on the main thread; a returned
  `Task` / `Task<T>` / `ValueTask<T>` is awaited too.
- Statements, expressions, lambdas and local functions work. Type declarations (`class`, `struct`, `record`,
  `enum`…), `global using`, `dynamic` and `unsafe` code, and a bare `return;` end in compile errors.
- All loaded assemblies are referenced, so project, package and Editor types are available. The code is compiled
  with the project's current scripting defines, so `#if` and `[Conditional]` methods behave as in project code.

**Examples**

A single expression:

```json
{ "code": "Application.unityVersion" }
```

Usings and statements:

```json
{ "code": "using System.Text;\nvar sb = new StringBuilder();\nforeach (var s in EditorBuildSettings.scenes) sb.AppendLine(s.path);\nreturn sb.ToString();" }
```

Querying the scene, returned as JSON:

```json
{ "code": "Object.FindObjectsByType<Camera>(FindObjectsSortMode.None).Select(c => new { c.name, c.fieldOfView, c.depth }).ToList()" }
```

Async, waiting a few Editor frames:

```json
{ "code": "using System.Threading.Tasks;\nfor (var i = 0; i < 3; i++) await Task.Yield();\nreturn EditorApplication.timeSinceStartup;", "timeoutMs": 10000 }
```

Undoing the last scene-tool call:

```json
{ "code": "Undo.PerformUndo();" }
```

**Reply**

- `Result:` — strings verbatim, other values as JSON, `UnityEngine.Object` as `{name, type, instanceId}`. Returning a
  `ToolResult` passes it through as is (e.g. an image).
- `Logs:` — everything written to the Console during the run, from any source (error stacks trimmed to the
  snippet's frames; up to 200 entries).
- Compile and run times: `Compile: N ms with Roslyn X (…)` or `Compile: cached (same code compiled earlier in this
  domain)`, then `run: N ms`.
- Compile errors are reported as `line:col: error CSxxxx: message` with the snippet's own line numbers (up to 20);
  exceptions with type, message, stack (up to 15 lines) and the logs.

**Caching** — the same code again (trailing whitespace ignored) under the same defines reuses the already loaded
assembly. Assemblies cannot be unloaded until the next domain reload; the bridge's `status` shows the count as
`csharpAssemblies`. Failed compilations are not cached. The C# given to `wait_for` and `record_frames` is compiled
and cached the same way.

**Time limits** — the tool's whole budget is 120 s. `timeoutMs` (default 60000, at most 115000) only limits how long
the reply waits for an async result; compilation counts against the budget, and the code is not started once the
budget is spent. An async result that is not ready in time is reported as `The code did not finish within N ms; it
keeps running in the background and its result is lost.`

**Safety** — the code runs on the main thread and cannot be interrupted: an endless loop freezes the Editor, and
endless recursion overflows the stack, which crashes the Editor (Mono cannot catch it) and loses unsaved changes.
It is not sandboxed: it can do anything the Editor can.

**Roslyn** — if `Microsoft.CodeAnalysis.CSharp` 3.8+ is already loaded in the Editor (some packages bring it), that
one is used. Otherwise the package's own Roslyn 4.8.0 from `Roslyn~/` is loaded on first use (Unity does not import
`~` folders, so it never clashes with other copies). If those DLLs are missing, the error suggests
`unity-plugin/Roslyn~/fetch.sh`, which downloads them from nuget.org and checks them against pinned SHA-256 hashes
(`fetch.sh --check` verifies the files in place). Licences: `Roslyn~/THIRD-PARTY-NOTICES.txt`.

## Writing your own tools

Any static method in an Editor assembly marked `[UnityTool]` becomes an MCP tool. An ordinary script in an `Editor`
folder needs nothing else (the package's assembly `Kensei.UnityMcp.Editor` is auto-referenced); a script in a
project asmdef needs a reference to `Kensei.UnityMcp.Editor`. After the next compile the tool appears in the client's
list without restarting anything: the bridge sends `tools/list_changed`.

### Minimal example

```csharp
using System.ComponentModel;
using System.Linq;
using Kensei.UnityMcp;
using UnityEngine;

public static class MyTools
{
    [UnityTool("count_objects", "Count GameObjects whose name contains a substring.", ReadOnly = true)]
    public static int CountObjects([Description("Substring to look for.")] string part = "") =>
        Object.FindObjectsByType<GameObject>(FindObjectsSortMode.None).Count(g => g.name.Contains(part));
}
```

The schema the client sees: one optional string parameter `part` with default `""` and its description.

### A richer example: async, validation, an image

```csharp
using System.ComponentModel;
using System.Threading.Tasks;
using Kensei.UnityMcp;
using UnityEngine;

public static class CaptureTools
{
    [UnityTool("capture_main_camera", "Render the main camera to a PNG after a short delay.",
        ReadOnly = true, TimeoutMs = 60000)]
    public static async Task<ToolResult> CaptureMainCamera(
        ToolCall call,
        [Description("Width in pixels, 16-4096.")] int width = 512,
        [Description("Height in pixels, 16-4096.")] int height = 512,
        [Description("Milliseconds to wait before rendering.")] int delayMs = 0)
    {
        if (width < 16 || width > 4096 || height < 16 || height > 4096)
            throw new InvalidParamsException("width and height must be within 16-4096");

        if (delayMs > 0) await Task.Delay(delayMs);   // continues on the main thread

        var cam = Camera.main;
        if (cam == null) throw new ToolException("No camera tagged MainCamera in the open scenes.");

        var rt = RenderTexture.GetTemporary(width, height, 24);
        var prevTarget = cam.targetTexture;
        var prevActive = RenderTexture.active;
        try
        {
            cam.targetTexture = rt;
            cam.Render();
            RenderTexture.active = rt;
            var tex = new Texture2D(width, height, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            tex.Apply();
            var png = tex.EncodeToPNG();
            Object.DestroyImmediate(tex);
            return ToolResult.Image(png).AddText($"{cam.name}, {width}x{height} (call {call.Id})");
        }
        finally
        {
            cam.targetTexture = prevTarget;
            RenderTexture.active = prevActive;
            RenderTexture.ReleaseTemporary(rt);
        }
    }
}
```

A working example in the repository: `TestProject~/Assets/Editor/SampleTools.cs` (`sample_echo`,
`sample_scene_stats`, `sample_fail`).

### API

All public types are in the `Kensei.UnityMcp` namespace.

| Type | Members |
|---|---|
| `UnityToolAttribute(string name, string description)` | `ReadOnly` (bool, default `false`), `TimeoutMs` (int, default `30000`), `CarryOverReload` (bool, default `false`). Applies to methods. |
| `ToolResult` | `ToolResult.Text(string)`, `ToolResult.Error(string)`, `ToolResult.Image(byte[] data, string mimeType = null)`; chainable `AddText(string)`, `AddImage(byte[] data, string mimeType = null)`; `IsError`. MIME type `image/png` or `image/jpeg`, detected from the bytes when `null`. |
| `ToolCall` | Call context, injected when declared as a parameter (not part of the schema): `Id`, `Resumed`, `StartedAtUtc`. |
| `ToolException(string message)` | Expected failure: the model sees just the message, as an error result. |
| `InvalidParamsException(string message)` | Bad arguments: reported as a protocol error `invalid_params`. |

### Rules

- **Method** — `static`, non-generic, any visibility, with a non-empty description and `TimeoutMs > 0`.
- **Name** — matches `^[a-z][a-z0-9_]{0,63}$` and is unique. Rejected: an invalid name, the name of a built-in tool
  (the built-in keeps it) or of a bridge tool (`status`, `select_instance`, `wait_ready`, `answer_dialog`), and a
  name that several project methods claim (none of them is registered). Each rejection logs
  `[KenseiUnityMCP] [UnityTool("<name>")] <Type.Method> is not registered: <problem>` to the Console, and the
  bridge's `status` shows `Rejected tools: N`.
- **Test code** — methods in a type that has NUnit attributes, or `[Test]`/`[UnityTest]` methods, or that is nested
  in such a type, are treated as test data and skipped silently.
- **Parameters** form the JSON Schema:

  | C# type | JSON Schema |
  |---|---|
  | `string` | string |
  | `bool` | boolean |
  | `int`, `long`, `short`, `byte`, `uint`, `ulong`, `ushort`, `sbyte` | integer |
  | `float`, `double`, `decimal` | number |
  | enums | string enum of camelCase member names |
  | `Nullable<T>` of the above | same type |
  | `T[]`, `List<T>` of the above | array |
  | `JObject` | object |
  | `JToken` | any JSON value (`null` arrives as C# `null`) |

  Any other type makes the tool rejected. A default value makes a parameter optional and appears as `default`;
  `[System.ComponentModel.Description]` documents it. The schema has `additionalProperties: false`: unknown, missing
  or mistyped arguments are rejected before the method runs.
- **Return** — `void` (replies `OK`), `string` (verbatim), `ToolResult` (as is), any other object (JSON), or
  `Task` / `Task<T>` / `ValueTask` / `ValueTask<T>` of these, awaited on the main thread.
- **JSON** — members are chosen as Newtonsoft would (public fields and properties; `[JsonIgnore]`, `[JsonProperty]`
  and its name apply), but converters and serializer settings are not used. A struct with public fields
  (`Vector3`, `float3`…) is written as its fields only, `UnityEngine.Object` becomes `{name, type, instanceId}`.
  Cycles, depth (8), sequences (200 items), members (64) and the total size (10 000 values) are cut with
  placeholders; a throwing getter or lazy sequence becomes `"<Exception: message>"`, an unfinished `Task` inside a
  value becomes `"<Task: status>"`.
- **Errors** — throw `ToolException` for an expected failure or `InvalidParamsException` for bad arguments. Any other
  exception is reported as an error with its type, message and up to 10 stack lines of your code.

### `ReadOnly`, timeouts and reloads

| Option | Effect |
|---|---|
| `ReadOnly = true` | Marked read-only for the client (`readOnlyHint`). After an unexpected disconnect the bridge retries the call once, and a timeout reply does not warn that the call may still be running. Set it only for tools that change nothing. |
| `TimeoutMs` | How long the bridge waits for the reply (default 30000). On timeout the bridge reports it with a diagnosis; a call that has started keeps running in Unity. |
| `CarryOverReload = true` | A call interrupted by a domain reload is persisted and run again in the new domain with `ToolCall.Resumed == true`; the result reaches the client when the bridge reconnects. Use `Resumed` to continue rather than restart (this is how `recompile`, `set_play_mode`, `run_tests`, `get_job` and `cancel_job` work). `wait_for` and `record_frames` use it only to answer that the reload interrupted them, instead of leaving the client with "result unknown". |

Tools run on the Editor main thread, one Editor update at a time, like any Editor code. While a call is in flight
and the Editor window is not focused, the plugin also runs `EditorApplication.delayCall` callbacks, which an
unfocused Editor otherwise holds back until it is focused.

## Limitations

- Editor only, Unity 6.3+. One TCP port per Editor on `127.0.0.1`, guarded by a per-session token.
- Tools run on the main thread: a modal dialog, a long import or a blocking call stalls them (`status` then says
  `blocked by a modal dialog` or `main thread busy`). Calls cannot be cancelled.
- Modal dialogs are detected in macOS and Windows Editors only, not on Linux and not in batch mode. macOS was
  checked on a live Editor; the Windows code has never been run. Only message boxes can be answered; see
  [modal dialogs](../bridge/README.md#modal-dialogs).
- `run_tests` runs one test job at a time; a job lives in the Editor session and is lost when the Editor restarts.
- Outside Play Mode, a Game-view `screenshot` renders the main camera and misses Screen Space - Overlay UI.
- `wait_for` and `record_frames` do not survive a domain reload: the call ends with an error and has to be made
  again. `record_frames` needs Play Mode, makes one recording at a time and records at most 1200 frames, within
  120 s, per call.
- `simulate_input` works in Play Mode only and cannot feed the legacy `Input` class
  (`Input.GetMouseButton`/`GetKey`/`touches`) or `OnMouseDown` on either path; see its
  [injection paths](#simulate_input).
- `get_ui` reads runtime uGUI and UI Toolkit only. In Edit Mode and while paused, pointer checks are computed from
  geometry, without 2D/3D blocking objects; world-space UI Toolkit panels are not measured.
- `get_render_stats` numbers come from the Editor: they compare runs with each other, not with a device.
- `get_game_view` and `set_game_view` reach the Game view's size list and the Device Simulator through internal
  Editor types (as of Unity 6000.3). A size added by `set_game_view` stays in the Editor's size list, which all
  Unity projects of the user share, until `set_game_view restore` removes it.
- uGUI, the Input System, UI Toolkit and the Particle System module are optional; see
  [optional packages](#optional-packages) for what is skipped without them.
- `run_csharp` code is not sandboxed: it can do anything the Editor can.
- `modify_object` does not set `ExposedReference`/`EntityId` properties or change the type of a
  `[SerializeReference]` object. `[Flags]` names are read through an internal Unity API (`ScriptAttributeUtility`)
  and fall back to numbers if it changes.
- Objects inside a prefab instance are deleted or re-parented by editing the prefab (`open_prefab`).
- Searches over the hierarchy (`find_objects`, "similar" suggestions, the `… N more` count) stop after 50 000
  objects.
