import { fileURLToPath } from 'node:url';
import { setTimeout as sleep } from 'node:timers/promises';
import { Server } from '@modelcontextprotocol/sdk/server/index.js';
import { CallToolRequestSchema, ListToolsRequestSchema, RootsListChangedNotificationSchema, } from '@modelcontextprotocol/sdk/types.js';
import { matchInstances, readInstance, readInstances } from './instances.js';
import { LinkError, UnityLink } from './link.js';
import { stderrLogger } from './log.js';
import { canonicalPath, defaultHome, pathKey, rootMatchesProject } from './paths.js';
import { parseStaleMode, RECOMPILE_TOOL, STALE_GUARD_ENV, StaleGuard, withNote } from './staleGuard.js';
import { isPluginTool, matchToolsCaches, readToolsCache, writeToolsCache } from './toolsCache.js';
import { BRIDGE_NAME, BRIDGE_VERSION, CLIENT_ID } from './version.js';
const DEFAULT_TOOL_TIMEOUT_MS = 30_000;
const BUSY_THRESHOLD_MS = 5000;
const DIAGNOSE_TIMEOUT_MS = 3000;
const DEFAULT_RECOMPILE_TIMEOUT_MS = 300_000;
/** How often the guard looks for a modal dialog while its recompile runs. */
const GUARD_DIALOG_POLL_MS = 2000;
const BUILTIN_TOOLS = [
    {
        name: 'status',
        description: 'Bridge and Unity status: the selected Unity instance (or why none is selected), all known instances, ' +
            'plugin ping and a diagnosis (ready / main thread busy / blocked by a modal dialog, with its title, message and ' +
            'buttons / not responding / reloading / Unity not running).',
        inputSchema: { type: 'object', properties: {}, additionalProperties: false },
        annotations: { readOnlyHint: true },
    },
    {
        name: 'select_instance',
        description: 'Pick the Unity Editor instance to talk to when automatic selection by session roots finds none or several. ' +
            'Without arguments lists running instances; id "auto" returns to automatic selection.',
        inputSchema: {
            type: 'object',
            properties: {
                id: { type: 'string', description: 'Editor instance id as listed by status/select_instance (not an object instanceId), or "auto" to select automatically again' },
                projectPath: { type: 'string', description: 'Absolute path of the Unity project' },
            },
            additionalProperties: false,
        },
        annotations: { readOnlyHint: false },
    },
    {
        name: 'wait_ready',
        description: 'Wait until Unity is connected, neither compiling nor importing assets, and its main thread is responsive.',
        inputSchema: {
            type: 'object',
            properties: {
                timeoutMs: { type: 'integer', minimum: 0, default: 60000, description: 'How long to wait, in milliseconds' },
            },
            additionalProperties: false,
        },
        annotations: { readOnlyHint: true },
    },
    {
        name: 'answer_dialog',
        description: 'Press a button of the modal dialog that blocks the Unity Editor (status and timeout diagnoses report it as ' +
            '"blocked by a modal dialog" with its title, message and buttons). Works while the main thread is blocked. ' +
            'Choose the button by its label, or by its 1-based position in the listed buttons. Only message boxes can be ' +
            'answered: a modal Editor window or a file picker lists no buttons, and the user has to close it. Press only a ' +
            'button that clearly fits what the user asked for; ask first before one that discards work (such as "Don\'t Save").',
        inputSchema: {
            type: 'object',
            properties: {
                button: { type: 'string', description: 'Button label as listed in the diagnosis (case-insensitive)' },
                index: { type: 'integer', minimum: 1, description: 'Instead of button: 1-based position in the listed buttons' },
                title: { type: 'string', description: 'Title of the dialog you mean to answer; nothing is pressed if another dialog is in front' },
            },
            additionalProperties: false,
        },
        annotations: { readOnlyHint: false },
    },
];
const BUILTIN_NAMES = new Set(BUILTIN_TOOLS.map((t) => t.name));
const text = (t, isError = false) => ({ content: [{ type: 'text', text: t }], ...(isError ? { isError } : {}) });
export class Bridge {
    server;
    home;
    log;
    connectTimeoutMs;
    baseRoots;
    clientRoots = [];
    manualId;
    link;
    staleMode;
    staleScan;
    staleDialogPollMs;
    guards = new WeakMap();
    plugin = { hash: '', tools: [] };
    /** In-flight tools/list after a handshake; calls to not-yet-known tools wait for it. */
    toolsFetch;
    rescanTimer;
    constructor(opts = {}) {
        this.home = opts.home ?? defaultHome();
        this.log = opts.log ?? stderrLogger;
        this.connectTimeoutMs = opts.connectTimeoutMs ?? 60_000;
        this.baseRoots = unique((opts.roots ?? []).map(canonicalPath));
        this.staleMode = opts.staleGuard ?? parseStaleMode(process.env[STALE_GUARD_ENV], this.log);
        this.staleScan = opts.staleScan ?? {};
        this.staleDialogPollMs = opts.staleDialogPollMs ?? GUARD_DIALOG_POLL_MS;
        this.server = new Server({ name: BRIDGE_NAME, version: BRIDGE_VERSION }, { capabilities: { tools: { listChanged: true } } });
        this.server.setRequestHandler(ListToolsRequestSchema, () => ({ tools: this.listTools() }));
        this.server.setRequestHandler(CallToolRequestSchema, (req) => this.callTool(req.params.name, req.params.arguments ?? {}));
        this.server.setNotificationHandler(RootsListChangedNotificationSchema, () => this.fetchClientRoots());
        this.server.oninitialized = () => {
            if (this.server.getClientCapabilities()?.roots)
                void this.fetchClientRoots();
        };
        this.refreshSelection();
        this.rescanTimer = setInterval(() => this.refreshSelection(), opts.rescanMs ?? 2000);
        this.rescanTimer.unref();
    }
    get roots() {
        return unique([...this.baseRoots, ...this.clientRoots]);
    }
    async close() {
        clearInterval(this.rescanTimer);
        this.link?.dispose();
        this.link = undefined;
        await this.server.close();
    }
    // --- selection ---
    select() {
        const all = readInstances(this.home);
        const candidates = matchInstances(all, this.roots);
        // The Editor deletes its instance file on quit: a manual choice of a closed Editor falls back to auto.
        if (this.manualId && !all.some((i) => i.id === this.manualId)) {
            this.log(`manually selected instance ${this.manualId} is gone; selecting automatically`);
            this.manualId = undefined;
        }
        if (this.manualId)
            return { id: this.manualId, manual: true, all, candidates };
        if (candidates.length === 1)
            return { id: candidates[0].id, manual: false, all, candidates };
        // Another matching Editor starting later does not take the session (and its calls in flight) away.
        const current = this.link && candidates.find((c) => c.id === this.link.id);
        if (current)
            return { id: current.id, manual: false, all, candidates };
        const reason = candidates.length === 0
            ? `no running Unity instance matches the session roots (${this.roots.join(', ') || 'none'})`
            : `${candidates.length} running Unity instances match the session roots: ${candidates.map((c) => c.projectPath).join(', ')}`;
        return { manual: false, reason, all, candidates };
    }
    /** Re-evaluates the selection and keeps the link and tool list in line with it. */
    refreshSelection() {
        const sel = this.select();
        if (sel.id !== this.link?.id) {
            this.link?.dispose();
            this.link = sel.id ? this.createLink(sel.id) : undefined;
            if (sel.id)
                this.log(`selected Unity instance ${sel.id}${sel.manual ? ' (manual)' : ''}`);
            this.loadCachedTools(sel.id);
        }
        else if (!sel.id && !this.plugin.hash) {
            this.loadCachedTools(undefined); // roots may have changed since the last look
        }
        return sel;
    }
    createLink(id) {
        const link = new UnityLink({
            home: this.home,
            id,
            client: CLIENT_ID,
            log: this.log,
            onHello: (hello, inst) => {
                this.toolsFetch = this.onHello(link, hello, inst);
                guard.onHello(inst.projectPath, hello.sourcesCompiledAt);
            },
        });
        const guard = new StaleGuard(this.staleMode, {
            ping: () => this.guardPing(link),
            blockedByDialog,
            recompile: (budgetMs) => this.guardRecompile(link, budgetMs),
            recompileTimeoutMs: () => this.plugin.tools.find((t) => t.name === RECOMPILE_TOOL)?.timeoutMs ?? DEFAULT_RECOMPILE_TIMEOUT_MS,
        }, this.staleScan);
        this.guards.set(link, guard);
        return link;
    }
    /** Unlike a diagnostic ping, waits for the connection as long as the call it precedes would. */
    async guardPing(link) {
        const r = await link.request('ping', {}, { timeoutMs: DIAGNOSE_TIMEOUT_MS, connectTimeoutMs: this.connectTimeoutMs, readOnly: true });
        if (!r.ok)
            throw new Error(r.error.message);
        return r.result;
    }
    /**
     * The recompile a guarded call runs first: the plugin's own tool, carried over the domain reload like any call of
     * it. A modal dialog (one that was open, or one the asset refresh raises: "scene changed on disk") would hold it
     * until the budget runs out, with every later guarded call queued behind, so the wait ends when one shows up.
     */
    async guardRecompile(link, budgetMs) {
        // The plugin refuses it in Play Mode, also on the way in, which the ping before this call may have missed.
        const schema = this.plugin.tools.find((t) => t.name === RECOMPILE_TOOL)?.inputSchema.properties;
        const args = schema && 'editModeOnly' in schema ? { editModeOnly: true } : {};
        const request = link.request('tools/call', { name: RECOMPILE_TOOL, arguments: args }, {
            timeoutMs: budgetMs,
            connectTimeoutMs: this.connectTimeoutMs,
            readOnly: false,
        });
        const watch = new AbortController();
        try {
            const first = await Promise.race([request, this.waitForDialog(link, watch.signal)]);
            if (typeof first === 'string') {
                request.catch(() => { }); // abandoned: Unity runs it once the dialog is gone
                return { kind: 'failed', message: `${first} The recompile is still due in Unity and runs once the dialog is closed.` };
            }
            if (!first.ok)
                return { kind: 'refused', message: `[${first.error.code}] ${first.error.message}` };
            return { kind: 'result', result: first.result };
        }
        catch (e) {
            if (!(e instanceof LinkError))
                throw e;
            return { kind: 'failed', message: await this.describeLinkError(RECOMPILE_TOOL, link, e, budgetMs, false) };
        }
        finally {
            watch.abort();
        }
    }
    /** Resolves with the dialog diagnosis once a ping lists a modal dialog; never resolves after `signal` aborts. */
    async waitForDialog(link, signal) {
        for (;;) {
            try {
                await sleep(this.staleDialogPollMs, undefined, { signal });
            }
            catch {
                return new Promise(() => { }); // aborted: the recompile ended first
            }
            try {
                const blocked = blockedByDialog(await link.ping(DIAGNOSE_TIMEOUT_MS));
                if (blocked && !signal.aborted)
                    return blocked;
            }
            catch {
                // reloading or busy: the recompile's own timeout covers a plugin that never comes back
            }
        }
    }
    async fetchClientRoots() {
        try {
            const { roots } = await this.server.listRoots();
            this.clientRoots = roots.filter((r) => r.uri.startsWith('file:')).map((r) => canonicalPath(fileURLToPath(r.uri)));
            this.refreshSelection();
        }
        catch (e) {
            this.log(`roots/list failed: ${e.message}`);
        }
    }
    // --- tool list ---
    /** Never fails: plugin tools are validated when they arrive, and anything unexpected falls back to the built-ins. */
    listTools() {
        try {
            const plugin = this.plugin.tools
                .filter((t) => !BUILTIN_NAMES.has(t.name))
                .map((t) => ({
                name: t.name,
                description: t.description,
                inputSchema: { ...t.inputSchema, type: 'object' },
                annotations: { readOnlyHint: t.readOnly === true },
            }));
            return [...BUILTIN_TOOLS, ...plugin];
        }
        catch (e) {
            this.log(`listing plugin tools failed: ${e.message}`);
            return BUILTIN_TOOLS;
        }
    }
    loadCachedTools(id) {
        const entry = id
            ? readToolsCache(this.home, id)
            : matchToolsCaches(this.home, this.roots).sort((a, b) => b.savedAt.localeCompare(a.savedAt))[0];
        if (entry)
            this.setPluginTools(entry.toolsHash, entry.tools);
    }
    setPluginTools(hash, tools) {
        if (hash === this.plugin.hash)
            return;
        this.plugin = { hash, tools };
        this.server.sendToolListChanged().catch(() => { }); // not connected yet: the client will list anyway
    }
    async onHello(link, hello, inst) {
        const cached = readToolsCache(this.home, inst.id);
        if (cached?.toolsHash === hello.toolsHash && this.plugin.hash === hello.toolsHash)
            return;
        try {
            const r = await link.request('tools/list', {}, { timeoutMs: 10_000, connectTimeoutMs: 10_000, readOnly: true });
            if (!r.ok)
                throw new Error(r.error.message);
            const { tools: listed, toolsHash } = r.result;
            if (!Array.isArray(listed) || typeof toolsHash !== 'string')
                throw new Error('malformed tools/list result');
            const tools = listed.filter(isPluginTool);
            if (tools.length < listed.length)
                this.log(`tools/list: ignored ${listed.length - tools.length} malformed tool entries`);
            writeToolsCache(this.home, { id: inst.id, projectPath: inst.projectPath, toolsHash, tools, savedAt: new Date().toISOString() });
            if (link === this.link)
                this.setPluginTools(toolsHash, tools);
        }
        catch (e) {
            this.log(`tools/list failed: ${e.message}`);
        }
    }
    // --- tool calls ---
    async callTool(name, args) {
        try {
            const builtin = BUILTIN_TOOLS.find((t) => t.name === name);
            const invalid = builtin && checkArgs(builtin, args);
            if (invalid)
                return text(`Invalid arguments for "${name}": ${invalid}`, true);
            switch (name) {
                case 'status':
                    return await this.status();
                case 'select_instance':
                    return this.selectInstance(args);
                case 'wait_ready':
                    return await this.waitReady(typeof args.timeoutMs === 'number' ? args.timeoutMs : 60_000);
                case 'answer_dialog':
                    return await this.answerDialog(args);
                default:
                    return await this.callPluginTool(name, args);
            }
        }
        catch (e) {
            return text(`Bridge error: ${e.message}`, true);
        }
    }
    async callPluginTool(name, args) {
        const sel = this.refreshSelection();
        const link = this.link;
        if (!sel.id || !link)
            return text(`No Unity instance selected: ${sel.reason}. Call select_instance to list instances and pick one.`, true);
        if (!(await link.waitConnected(this.connectTimeoutMs))) {
            if (link.rejected)
                return text(`"${name}" failed: Unity rejected the connection (${link.lastError}). ${REJECTED_HINT}`, true);
            const d = await this.diagnose(link);
            const why = link.lastError ? ` (${link.lastError})` : '';
            return text(`"${name}" failed: could not connect to Unity within ${this.connectTimeoutMs} ms${why}. Diagnosis: ${d.summary}`, true);
        }
        // Tool metadata (readOnly, timeout) arrives with tools/list right after the handshake.
        if (!this.plugin.tools.some((t) => t.name === name))
            await this.toolsFetch;
        // Script sources newer than the loaded assemblies: recompile first, or say that the code is old.
        const guard = this.guards.get(link);
        const known = this.plugin.tools.find((t) => t.name === name);
        const pre = (await guard?.check(name, known?.readOnly === true)) ?? {};
        if (pre.blocked)
            return pre.blocked;
        if (pre.recompiled)
            await this.toolsFetch; // the new domain may have changed the tool list
        const beforeRecompile = name === RECOMPILE_TOOL ? await guard?.beforeRecompile() : undefined;
        const tool = this.plugin.tools.find((t) => t.name === name);
        const timeoutMs = tool?.timeoutMs ?? DEFAULT_TOOL_TIMEOUT_MS;
        const readOnly = tool?.readOnly ?? false;
        try {
            const r = await link.request('tools/call', { name, arguments: args }, { timeoutMs, connectTimeoutMs: this.connectTimeoutMs, readOnly });
            if (!r.ok)
                return withNote(text(`Unity plugin error [${r.error.code}]: ${r.error.message}`, true), pre.note);
            const result = r.result;
            if (name === RECOMPILE_TOOL)
                guard?.afterRecompile(beforeRecompile, result);
            return withNote(result, pre.note);
        }
        catch (e) {
            if (!(e instanceof LinkError))
                throw e;
            return withNote(text(await this.describeLinkError(name, link, e, timeoutMs, readOnly), true), pre.note);
        }
    }
    async describeLinkError(name, link, e, timeoutMs, readOnly) {
        if (e.code === 'timeout') {
            const d = await this.diagnose(link);
            // The plugin drops a call still queued past its timeout, but one that already started keeps running.
            const pending = readOnly
                ? ''
                : ' The call may still be running in Unity, so its result is unknown: check the state (status, get_logs) before retrying.';
            return `"${name}" timed out after ${timeoutMs} ms.${pending} Diagnosis: ${d.summary}`;
        }
        if (e.code === 'unreachable') {
            const d = await this.diagnose(link);
            return `"${name}" failed: ${e.message}. Diagnosis: ${d.summary}`;
        }
        return e.message;
    }
    async diagnose(link) {
        const inst = readInstance(this.home, link.id);
        if (!inst)
            return { summary: 'Unity not running (no instance file)' };
        if (!inst.alive)
            return { summary: `Unity not running (pid ${inst.pid} is gone)` };
        try {
            if (!(await link.probe(DIAGNOSE_TIMEOUT_MS)))
                throw new Error(link.lastError ?? 'cannot connect');
            const ping = await link.ping(DIAGNOSE_TIMEOUT_MS);
            // Read off the main thread, so it is current even when that thread is busy (a long EditMode test).
            const job = ping.testJob ? `test job ${ping.testJob.jobId} running (${ping.testJob.mode}, ${ping.testJob.phase})` : '';
            // The plugin reports a dialog only while the main thread is not updating, so one listed here is what blocks it.
            const blocked = blockedByDialog(ping);
            if (blocked)
                return { ping, summary: `${blocked}${job ? `; ${job}` : ''}` };
            if (ping.msSinceUpdate > BUSY_THRESHOLD_MS) {
                // The plugin looked for a dialog and found none, or the main thread runs code instead of waiting in one.
                const looked = Array.isArray(ping.dialogs) || ping.dialogProbe === 'unanswered';
                const why = looked ? 'no modal dialog found: asset import, compilation or a long operation' : 'modal dialog, asset import or a long operation';
                return {
                    ping,
                    summary: `main thread busy: no editor update for ${(ping.msSinceUpdate / 1000).toFixed(1)} s (${why})${job ? `; ${job}` : ''}`,
                };
            }
            const flags = [
                ping.isCompiling && 'compiling',
                ping.isUpdating && 'importing assets',
                ping.isPlaying && (ping.isPaused ? 'play mode, paused' : 'play mode'),
                job,
            ].filter(Boolean);
            return { ping, summary: flags.length ? `ready (${flags.join(', ')})` : 'ready' };
        }
        catch (e) {
            if (link.reloading)
                return { summary: 'reloading (domain reload in progress)' };
            if (link.rejected)
                return { summary: `connection rejected by the plugin (${link.lastError}). ${REJECTED_HINT}` };
            const why = link.lastError ?? e.message;
            return { summary: `not responding: Unity pid ${inst.pid} is alive but the plugin does not answer (${why})` };
        }
    }
    async status() {
        const sel = this.refreshSelection();
        const lines = [`Bridge ${CLIENT_ID}`, `Session roots: ${this.roots.join(', ') || '(none)'}`];
        if (sel.id) {
            const inst = sel.all.find((i) => i.id === sel.id);
            lines.push(`Selected: ${sel.id} ${inst?.projectPath ?? '(instance file missing)'} (${sel.manual ? 'manual' : 'auto'})`);
        }
        else {
            lines.push(`Selected: none — ${sel.reason}. Use select_instance.`);
        }
        lines.push(sel.all.length ? 'Instances:' : 'Instances: none found');
        for (const i of sel.all)
            lines.push(`  ${describeInstance(i, sel, this.roots)}`);
        if (this.link) {
            const d = await this.diagnose(this.link);
            lines.push(`Diagnosis: ${d.summary}`);
            if (d.ping)
                lines.push(`Ping: ${JSON.stringify(d.ping)}`);
            if (d.ping?.rejectedTools) {
                lines.push(`Rejected tools: ${d.ping.rejectedTools} [UnityTool] method(s) not registered; the Unity Console (get_logs level=error) says why`);
            }
            const h = this.link.lastHello;
            if (h)
                lines.push(`Plugin: ${h.pluginVersion}, Unity ${h.unityVersion}, epoch ${h.epoch}`);
            const guard = this.guards.get(this.link);
            if (guard)
                lines.push(await guard.describe(d.ping));
        }
        else {
            const dead = sel.all.filter((i) => !i.alive && this.roots.some((r) => rootMatchesProject(r, i.canonicalProject)));
            if (dead.length)
                lines.push(`Diagnosis: Unity not running (stale instance file for ${dead.map((i) => i.projectPath).join(', ')})`);
        }
        lines.push(`Plugin tools: ${this.plugin.tools.length ? this.plugin.tools.map((t) => t.name).join(', ') : 'unknown yet'}`);
        return text(lines.join('\n'));
    }
    selectInstance(args) {
        const all = readInstances(this.home);
        const { id, projectPath } = args;
        if (id === 'auto') {
            this.manualId = undefined;
            const sel = this.refreshSelection();
            return text(sel.id ? `Automatic selection: ${sel.id} ${sel.all.find((i) => i.id === sel.id)?.projectPath ?? ''}` : `Automatic selection: none — ${sel.reason}`);
        }
        if (typeof id !== 'string' && typeof projectPath !== 'string') {
            const sel = this.select();
            if (!all.length)
                return text('No Unity instances found. Is Unity running with the KenseiUnityMCP plugin?');
            return text(['Unity instances:', ...all.map((i) => `  ${describeInstance(i, sel, this.roots)}`)].join('\n'));
        }
        let found;
        if (typeof id === 'string') {
            found = all.find((i) => i.id === id);
        }
        else {
            const key = pathKey(canonicalPath(projectPath));
            found = all.find((i) => pathKey(i.canonicalProject) === key);
        }
        if (!found) {
            const known = all.map((i) => `${i.id} ${i.projectPath}`).join('; ') || 'none';
            return text(`No Unity instance matches ${JSON.stringify(args)}. Known instances: ${known}`, true);
        }
        this.manualId = found.id;
        this.refreshSelection();
        const note = found.alive ? '' : ` (warning: Unity pid ${found.pid} is not running)`;
        return text(`Selected ${found.id} ${found.projectPath}${note}`);
    }
    async answerDialog(args) {
        const { button, index, title } = args;
        if ((button === undefined || button === null) === (index === undefined || index === null)) {
            return text('Invalid arguments for "answer_dialog": give either \'button\' (a label) or \'index\' (1-based), not both and not neither', true);
        }
        const sel = this.refreshSelection();
        const link = this.link;
        if (!sel.id || !link)
            return text(`No Unity instance selected: ${sel.reason}. Call select_instance to list instances and pick one.`, true);
        try {
            // Not a tools/call: the plugin serves it on its socket thread, because the dialog holds the main thread.
            const r = await link.request('dialog/answer', { button: button ?? undefined, index: index ?? undefined, title: title ?? undefined }, {
                timeoutMs: ANSWER_TIMEOUT_MS,
                connectTimeoutMs: ANSWER_CONNECT_TIMEOUT_MS,
                readOnly: false,
            });
            if (!r.ok) {
                if (r.error.code === 'unknown_method') {
                    const version = link.lastHello?.pluginVersion ?? 'unknown version';
                    return text(`answer_dialog needs a newer Unity plugin: the running one (${version}) cannot look at dialogs. Ask the user to answer the dialog in Unity.`, true);
                }
                return text(`answer_dialog failed [${r.error.code}]: ${r.error.message}`, true);
            }
            const a = r.result;
            const pressed = `Pressed "${a.pressed}" in "${a.title}"`;
            if (!a.closed) {
                return text(`${pressed}, but the dialog is still open (or one that looks the same opened). Check with status before pressing again.`, true);
            }
            const next = Array.isArray(a.dialogs) && a.dialogs[0];
            return text(next
                ? `${pressed}: the dialog closed. Another modal dialog is open now: ${describeDialog(next)}`
                : `${pressed}: the dialog closed.`);
        }
        catch (e) {
            if (!(e instanceof LinkError))
                throw e;
            const d = await this.diagnose(link);
            const pending = e.code === 'timeout' || e.code === 'lost' ? ' The button may have been pressed: check with status before pressing again.' : '';
            return text(`answer_dialog failed: ${e.message}.${pending} Diagnosis: ${d.summary}`, true);
        }
    }
    async waitReady(timeoutMs) {
        const started = Date.now();
        const deadline = started + timeoutMs;
        let last = 'not connected';
        for (;;) {
            const link = this.refreshSelection().id ? this.link : undefined;
            if (link) {
                try {
                    const ping = await link.ping(Math.max(1, Math.min(DIAGNOSE_TIMEOUT_MS, deadline - Date.now())));
                    // The flags are a snapshot from the main thread's last update: stale if that thread is stuck.
                    const busy = ping.msSinceUpdate > BUSY_THRESHOLD_MS;
                    // A dialog does not go away by waiting: say so now instead of after the timeout.
                    const blocked = blockedByDialog(ping);
                    if (blocked)
                        return text(`Unity not ready: ${blocked}`, true);
                    if (!busy && !ping.isCompiling && !ping.isUpdating)
                        return text(`Unity ready after ${Date.now() - started} ms (epoch ${ping.epoch})`);
                    last = busy
                        ? `main thread busy: no editor update for ${(ping.msSinceUpdate / 1000).toFixed(1)} s`
                        : ping.isCompiling ? 'compiling' : 'importing assets';
                }
                catch (e) {
                    // A ping cut short by the deadline says nothing new; keep the previous reason.
                    if (Date.now() < deadline)
                        last = link.reloading ? 'reloading' : e.message;
                    if (link.rejected)
                        return text(`Unity not ready: it rejected the connection (${link.lastError}). ${REJECTED_HINT}`, true);
                }
            }
            else {
                last = this.select().reason ?? 'no instance selected';
            }
            const left = deadline - Date.now();
            if (left <= 0)
                return text(`Unity not ready after ${timeoutMs} ms: ${last}`, true);
            await sleep(Math.min(250, left));
        }
    }
}
/** How long the plugin may take to press and to see the dialog go away (it waits up to 2 s for that). */
const ANSWER_TIMEOUT_MS = 10_000;
const ANSWER_CONNECT_TIMEOUT_MS = 5000;
const DIALOG_MESSAGE_MAX = 300;
/** `"Title" — message [Button1 | Button2]`, on one line. */
export function describeDialog(d) {
    const oneLine = (s) => (typeof s === 'string' ? s : '').replace(/\s+/g, ' ').trim();
    let message = oneLine(d.message);
    if (message.length > DIALOG_MESSAGE_MAX)
        message = `${message.slice(0, DIALOG_MESSAGE_MAX)}…`;
    const buttons = (Array.isArray(d.buttons) ? d.buttons : []).map(oneLine).filter(Boolean);
    return `"${oneLine(d.title)}"${message ? ` — ${message}` : ''}${buttons.length ? ` [${buttons.join(' | ')}]` : ''}`;
}
/** The diagnosis for a ping that lists modal dialogs, or undefined when it lists none. */
function blockedByDialog(ping) {
    const dialogs = Array.isArray(ping.dialogs) ? ping.dialogs.filter((d) => d && typeof d === 'object') : [];
    const front = dialogs[0];
    if (!front)
        return undefined;
    const more = dialogs.length > 1 ? ` (and ${dialogs.length - 1} more modal window(s) behind it)` : '';
    const how = Array.isArray(front.buttons) && front.buttons.length
        ? 'Answer it with answer_dialog, or ask the user to.'
        : 'It has no button answer_dialog can press (a modal Editor window or a file picker): ask the user to close it.';
    return `blocked by a modal dialog: ${describeDialog(front)}${more}. ${how}`;
}
const REJECTED_HINT = 'The token or protocol in the instance file does not match the running plugin: restart the bridge, ' +
    'or update the bridge and the plugin to matching versions.';
/** Checks arguments of a built-in tool against its (flat) schema; returns the problem or undefined. */
function checkArgs(tool, args) {
    const props = (tool.inputSchema.properties ?? {});
    for (const [key, value] of Object.entries(args)) {
        const schema = props[key];
        if (!schema)
            return `unknown argument '${key}' (expected: ${Object.keys(props).join(', ') || 'none'})`;
        if (value === undefined || value === null)
            continue;
        const ok = schema.type === 'integer' ? Number.isInteger(value) && (schema.minimum === undefined || value >= schema.minimum)
            : schema.type === 'string' ? typeof value === 'string'
                : true;
        if (!ok)
            return `'${key}' must be ${schema.type === 'integer' ? `an integer${schema.minimum !== undefined ? ` >= ${schema.minimum}` : ''}` : `a ${schema.type}`}`;
    }
    return undefined;
}
function describeInstance(i, sel, roots) {
    const marks = [
        i.id === sel.id ? 'selected' : '',
        i.alive ? '' : 'not running',
        roots.some((r) => rootMatchesProject(r, i.canonicalProject)) ? 'matches roots' : '',
    ].filter(Boolean);
    return `${i.id} ${i.projectPath} — Unity ${i.unityVersion}, pid ${i.pid}${marks.length ? ` [${marks.join(', ')}]` : ''}`;
}
function unique(paths) {
    const seen = new Set();
    return paths.filter((p) => !seen.has(pathKey(p)) && seen.add(pathKey(p)));
}
