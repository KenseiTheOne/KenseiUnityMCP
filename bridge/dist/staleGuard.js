import { setTimeout as delay } from 'node:timers/promises';
import { canonicalPath, pathKey } from './paths.js';
import { SourceWatcher } from './sources.js';
export const STALE_GUARD_ENV = 'KENSEI_UNITY_MCP_STALE_GUARD';
export const RECOMPILE_TOOL = 'recompile';
export function parseStaleMode(value, log) {
    const v = value?.trim().toLowerCase();
    if (!v)
        return 'auto';
    if (v === 'off' || v === 'warn' || v === 'auto')
        return v;
    log(`${STALE_GUARD_ENV}="${value}" is not one of off, warn, auto; using auto`);
    return 'auto';
}
const EXEMPT_TOOLS = new Set([RECOMPILE_TOOL, 'get_job', 'cancel_job', 'clear_logs']);
const WARN_ONLY_TOOLS = new Set([
    // A passive read of what was already logged.
    'get_logs',
    // Only the Game view's own state (size, scale), no project code.
    'get_game_view', 'set_game_view',
    // Need Play Mode, where the guard never recompiles; in Edit Mode they only say so.
    'record_frames', 'simulate_input',
]);
/** Not read-only, but they only write out what is already in memory: old assemblies do that as well as new ones. */
const SAVE_TOOLS = new Set(['save_scene', 'save_assets', 'save_prefab']);
export function stalePolicy(tool, mode) {
    if (mode === 'off' || EXEMPT_TOOLS.has(tool))
        return 'exempt';
    return mode === 'warn' || WARN_ONLY_TOOLS.has(tool) ? 'warn' : 'recompile';
}
/**
 * Whether a tool still runs, with a warning, when the sources do not compile: Unity keeps the last assemblies that
 * compiled, and a tool that only reads Editor state or saves it works on those (another session may be mid-refactor).
 * A tool that executes project code or changes the scene is held back instead, with the compile errors.
 */
export function runsOnOldCode(tool, readOnly) {
    return readOnly || SAVE_TOOLS.has(tool);
}
/** A second recompile covers a file saved while the first one ran; a file that keeps changing does not get a third. */
const MAX_RECOMPILES = 2;
/** Less time than this left of the budget is not worth another recompile. */
const MIN_ROUND_MS = 1000;
/** How long `status` waits for a walk before it reports from the previous one. */
const STATUS_WALK_MS = 200;
const errorResult = (text) => ({ content: [{ type: 'text', text }], isError: true });
const textOf = (r) => (r.content ?? []).map((c) => (c.type === 'text' ? c.text : '')).filter(Boolean).join('\n');
export function withNote(result, note) {
    return note ? { ...result, content: [{ type: 'text', text: note }, ...(result.content ?? [])] } : result;
}
/**
 * Keeps tool calls from silently running against script assemblies older than the sources, for one Unity instance.
 *
 * Detection is split. The plugin knows when its assemblies were compiled and reports the moment up to which sources
 * are in the loaded code (`sourcesCompiledAt`, in the hello and in ping). The bridge knows the project path, survives
 * domain reloads and walks the sources; it compares what the walk finds with that moment. Both are wall-clock times
 * of the same machine. The plugin dates a compilation by its start (recompile: before the asset refresh that feeds
 * it), so a file saved while Unity compiles is newer than the date and counts as stale. Whatever the file dates
 * say, sources that a walk saw before the guard asked for a recompile are compiled once the plugin reports a
 * compilation dated after that request.
 */
export class StaleGuard {
    mode;
    host;
    limits;
    watcher;
    /** Latest `sourcesCompiledAt`; undefined until a hello brings one (older plugins never do). */
    compiledAt;
    /** `changedAt` of sources walked before a recompile whose compilation is dated after the request for it. */
    provenAt = 0;
    /** The compile errors of the sources as they were at `changedAt`. */
    failure;
    /** `changedAt` of sources that compile but whose result Unity has not loaded: the domain reload is held back. */
    heldBackAt;
    queue = Promise.resolve();
    constructor(mode, host, limits = {}) {
        this.mode = mode;
        this.host = host;
        this.limits = limits;
    }
    /** Whether the plugin reports what the guard needs. */
    get active() {
        return this.mode !== 'off' && this.watcher !== undefined && this.compiledAt !== undefined;
    }
    onHello(projectPath, sourcesCompiledAt) {
        if (this.mode === 'off')
            return;
        const project = canonicalPath(projectPath);
        if (!this.watcher || pathKey(this.watcher.projectPath) !== pathKey(project))
            this.watcher = new SourceWatcher(project, this.limits);
        this.compiledAt = typeof sourcesCompiledAt === 'number' ? sourcesCompiledAt : undefined;
        // A new domain: Unity may have compiled on its own, and a reload that was held back has happened.
        this.failure = undefined;
        this.heldBackAt = undefined;
        // The first walk is the baseline for noticing a removed or renamed file, so do not leave it to the first call.
        if (this.compiledAt !== undefined)
            void this.watcher.scan().catch(() => { });
    }
    observe(ping) {
        if (this.compiledAt !== undefined && typeof ping.sourcesCompiledAt === 'number')
            this.compiledAt = ping.sourcesCompiledAt;
    }
    /** Decides what happens before `tool` runs; recompiles when the policy says so. */
    async check(tool, readOnly = false) {
        const policy = stalePolicy(tool, this.mode);
        if (policy === 'exempt' || !this.active)
            return {};
        if (policy === 'warn') {
            const { scan, stale, ping } = await this.look();
            if (!stale)
                return {};
            // In Play Mode a recompile is not what to do next: it would reload the domain under the running game.
            return { note: warning(scan, playing(ping) ? 'Call recompile after leaving Play Mode.' : 'Call recompile.') };
        }
        // One at a time: a second call finds the sources compiled by the first one's recompile.
        const run = this.queue.then(() => this.recompileIfStale(tool, runsOnOldCode(tool, readOnly)));
        this.queue = run.catch(() => { });
        return run;
    }
    /** The sources as they are before an explicit recompile call. */
    async beforeRecompile() {
        return this.active ? this.watcher.scan() : undefined;
    }
    /** Remembers the outcome of an explicit recompile call, so the next guarded call does not repeat it. */
    afterRecompile(before, result) {
        if (!before)
            return;
        const report = textOf(result);
        this.failure = result.isError && report.startsWith('FAILED') ? { changedAt: before.changedAt, report } : undefined;
        this.heldBackAt = undefined; // asked to check again
    }
    /** One line for `status`. */
    async describe(ping) {
        if (this.mode === 'off')
            return `Stale guard: off (${STALE_GUARD_ENV})`;
        if (!this.watcher)
            return `Stale guard: ${this.mode} — waiting for Unity`;
        if (this.compiledAt === undefined)
            return `Stale guard: inactive — this plugin version does not report when it compiled the sources`;
        if (ping)
            this.observe(ping);
        // A walk over a huge project takes up to its time limit: status answers from the previous one meanwhile.
        const waited = new AbortController();
        const walk = this.watcher.scan().finally(() => waited.abort());
        const fresh = await Promise.race([walk, delay(STATUS_WALK_MS, undefined, { signal: waited.signal }).catch(() => undefined)]);
        const scan = fresh ?? this.watcher.lastScan;
        if (!scan)
            return `Stale guard: ${this.mode} — walking the sources for the first time`;
        const state = this.covers(scan)
            ? 'sources are compiled'
            : `STALE: sources changed since the last compile (${scan.changedFile ?? 'unknown file'})`;
        const cut = scan.truncated ? ', scan cut short by its limits' : '';
        const old = fresh ? '' : ' (as of the previous walk; a new one is running)';
        return `Stale guard: ${this.mode} — ${state}; ${scan.files} source files watched${cut}${old}`;
    }
    covers(scan) {
        return scan.changedAt <= Math.max(this.compiledAt ?? 0, this.provenAt);
    }
    /**
     * Walks the sources (a recent walk is reused) and, only when what is known does not cover them, asks the plugin
     * for its current compile time: a call on fresh code costs no traffic.
     */
    async look() {
        const scan = await this.watcher.scan();
        if (this.covers(scan))
            return { scan, stale: false };
        let ping;
        try {
            ping = await this.host.ping();
        }
        catch {
            return { scan, stale: false }; // not reachable: the call itself reports that
        }
        this.observe(ping);
        return { scan, ping, stale: !this.covers(scan) };
    }
    /** @param lenient The tool runs on the old code when the sources do not compile (`runsOnOldCode`). */
    async recompileIfStale(tool, lenient) {
        const first = await this.look();
        if (!first.stale || !first.ping)
            return {};
        let scan = first.scan;
        // A modal dialog holds the main thread: neither a recompile nor the tool can run, and waiting does not help.
        const dialog = this.host.blockedByDialog(first.ping);
        if (dialog)
            return { blocked: errorResult(`"${tool}" was not run: script sources changed (${changed(scan)}), and Unity is ${dialog}`) };
        // Recompiling would end or corrupt the Play Mode session. The flag is a snapshot of the main thread's last
        // update, so the plugin checks again when it runs the guard's recompile.
        if (playing(first.ping))
            return { note: warning(scan, 'Not recompiled in Play Mode.') };
        if (this.failure?.changedAt === scan.changedAt) {
            if (lenient)
                return { note: `${warning(scan, 'They do not compile:')}\n${this.failure.report}` };
            return {
                blocked: errorResult(`"${tool}" was not run: script compilation fails and the sources have not changed since ` +
                    `(call recompile to check again).\n${this.failure.report}`),
            };
        }
        if (this.heldBackAt === scan.changedAt)
            return { note: warning(scan, HELD_BACK) };
        const deadline = Date.now() + this.host.recompileTimeoutMs();
        let note = '';
        for (let round = 1;; round++) {
            const requestedAt = Date.now();
            const outcome = await this.host.recompile(Math.max(1, deadline - Date.now()));
            if (outcome.kind === 'refused') {
                const warn = warning(scan, `Unity did not recompile: ${outcome.message}`);
                return { note: note ? `${note}\n${warn}` : warn, recompiled: round > 1 };
            }
            if (outcome.kind === 'failed') {
                return {
                    recompiled: true,
                    blocked: errorResult(`"${tool}" was not run: script sources changed (${changed(scan)}) and the recompile before it did not finish: ${outcome.message}`),
                };
            }
            const report = textOf(outcome.result);
            if (outcome.result.isError) {
                const compileErrors = report.startsWith('FAILED');
                if (compileErrors)
                    this.failure = { changedAt: scan.changedAt, report };
                // Unity keeps the assemblies that compiled last: a read or a save still works on them.
                if (compileErrors && lenient)
                    return { recompiled: true, note: `${warning(scan, 'They do not compile:')}\n${report}` };
                return {
                    recompiled: true,
                    blocked: errorResult(`"${tool}" was not run: script sources changed (${changed(scan)}) and the recompile failed.\n${report}`),
                };
            }
            this.failure = undefined;
            note = `Recompiled first (sources changed): ${report.split('\n')[0]}`;
            // "OK" alone does not say that these sources were compiled: recompile only waits when Unity is already
            // compiling, and that compilation may have started before the edit. The compile time decides.
            const walked = scan.changedAt;
            const confirm = () => {
                // Dated after the request, so fed by a refresh that followed the walk: what the walk saw is compiled.
                if ((this.compiledAt ?? 0) >= requestedAt)
                    this.provenAt = Math.max(this.provenAt, walked);
            };
            const after = await this.watcher.scan(true);
            confirm(); // the hello after the domain reload has brought the new compile time
            if (!this.covers(after)) {
                // No reload (nothing had to be rebuilt), or something was saved while Unity worked.
                try {
                    this.observe(await this.host.ping());
                }
                catch {
                    // keep the last known compile time
                }
                confirm();
            }
            if (this.covers(after))
                return { note, recompiled: true };
            if (round >= MAX_RECOMPILES || deadline - Date.now() < MIN_ROUND_MS) {
                if (after.changedAt > walked)
                    return { note: `${note}\n${warning(after, 'It changed again while Unity recompiled.')}`, recompiled: true };
                // Nothing changed meanwhile and Unity compiled, yet the loaded code is not from that compilation. More
                // recompiles do not help: remember it for these sources, until a new domain loads.
                this.heldBackAt = after.changedAt;
                return { note: `${note}\n${warning(after, HELD_BACK)}`, recompiled: true };
            }
            scan = after;
        }
    }
}
const changed = (scan) => scan.changedFile ?? 'unknown file';
/** In Play Mode or on the way into it; plugins that predate the wider flag only report the first. */
const playing = (ping) => (ping?.isPlayingOrWillChangePlaymode ?? ping?.isPlaying) === true;
const HELD_BACK = 'They compile, but Unity has not reloaded the domain to load the result (the reload is held back, e.g. by locked ' +
    'assemblies or a hot-reload tool).';
function warning(scan, rest) {
    return `Warning: script sources changed since the last compile (${changed(scan)}), so Unity still runs the old code. ${rest}`;
}
