import { readdirSync, readFileSync, realpathSync, statSync, type Dirent, type Stats } from 'node:fs';
import path from 'node:path';
import { setImmediate as yieldToEventLoop } from 'node:timers/promises';
import { canonicalPath, isWithin, pathKey } from './paths.js';

/** Bounds of one walk over a project's script sources. */
export interface ScanLimits {
  /** Directories read per scan. */
  maxDirs: number;
  /** Source files looked at per scan. */
  maxFiles: number;
  /** Wall-clock budget of one scan. */
  maxMs: number;
  /**
   * A scan is reused, instead of walking again, for this many times as long as it took: a cheap walk is repeated on
   * nearly every call, an expensive one is throttled. An edit made while a scan is being reused is seen later.
   */
  reuseCostFactor: number;
  /** Upper bound of that reuse time. */
  maxReuseMs: number;
}

export const DEFAULT_SCAN_LIMITS: ScanLimits = { maxDirs: 20_000, maxFiles: 50_000, maxMs: 2000, reuseCostFactor: 10, maxReuseMs: 2000 };

export interface SourceScan {
  /**
   * When the compilation inputs last changed, in Unix ms: the newest modification time among them, or the time a
   * scan noticed a change that leaves no newer mtime behind (a file removed, moved in or replaced by an older one).
   * 0 when there are no sources.
   */
  changedAt: number;
  /** The file behind `changedAt`, relative to the project, for messages. */
  changedFile?: string;
  files: number;
  /** A limit cut the walk short: `changedAt` covers only the files seen. */
  truncated: boolean;
  durationMs: number;
}

/** Files that take part in script compilation: sources, assembly definitions and references, compiler response files. */
const SOURCE_FILE = /\.(cs|asmdef|asmref|rsp)$/i;
/** Generated folders at the top of a package kept outside the project (e.g. a repository root). */
const GENERATED_DIRS = new Set(['library', 'temp', 'logs', 'obj']);
/** The walk hands the event loop back after this long, so a big project does not stall the connection. */
const SLICE_MS = 15;
/** Inside one folder the clock is read once per this many files, so a huge folder cannot outrun the limits. */
const CLOCK_EVERY_FILES = 64;
/** A modification time this far ahead of the clock says nothing about when the file changed. */
const FUTURE_SLACK_MS = 2000;

interface FileStamp {
  mtimeMs: number;
  size: number;
}

/**
 * Folders of local packages: `file:` dependencies in Packages/manifest.json, which Unity resolves against the
 * Packages folder. Tarballs and missing folders are left out.
 */
export function localPackageRoots(projectPath: string): string[] {
  const packagesDir = path.join(projectPath, 'Packages');
  let dependencies: unknown;
  try {
    const manifest = JSON.parse(readFileSync(path.join(packagesDir, 'manifest.json'), 'utf8').replace(/^﻿/, '')) as { dependencies?: unknown };
    dependencies = manifest?.dependencies;
  } catch {
    return [];
  }
  if (typeof dependencies !== 'object' || dependencies === null) return [];
  const roots: string[] = [];
  for (const version of Object.values(dependencies)) {
    if (typeof version !== 'string' || !version.startsWith('file:')) continue;
    const dir = canonicalPath(path.resolve(packagesDir, version.slice('file:'.length)));
    try {
      if (statSync(dir).isDirectory()) roots.push(dir);
    } catch {
      // not there (yet): Unity reports it
    }
  }
  return roots;
}

/**
 * Watches the files that affect a Unity project's script compilation by walking them on demand: Assets, Packages
 * (embedded packages) and the folders of local `file:` packages. Folders Unity does not import (hidden, `~` suffix)
 * are skipped, and so are Library, Temp and the like, which are never entered.
 */
export class SourceWatcher {
  /** Walks done so far. */
  scans = 0;
  readonly projectPath: string;
  private readonly limits: ScanLimits;
  private last?: SourceScan;
  private reuseUntil = 0;
  private running?: Promise<SourceScan>;
  /** The previous walk, to notice changes that leave no newer mtime behind. */
  private previous?: { files: Map<string, FileStamp>; startedAt: number; complete: boolean };
  private noticedAt = 0;
  private noticedFile?: string;

  constructor(projectPath: string, limits: Partial<ScanLimits> = {}) {
    this.projectPath = canonicalPath(projectPath);
    this.limits = { ...DEFAULT_SCAN_LIMITS, ...limits };
  }

  /** The latest finished scan, however old, without walking. */
  get lastScan(): SourceScan | undefined {
    return this.last;
  }

  /** The current state of the sources; a recent scan is reused unless `force` asks for one started from now on. */
  async scan(force = false): Promise<SourceScan> {
    while (this.running) {
      const shared = await this.running;
      if (!force) return shared;
    }
    if (!force && this.last && performance.now() < this.reuseUntil) return this.last;
    this.running = this.walk().finally(() => {
      this.running = undefined;
    });
    return this.running;
  }

  /** `packageTop`: the top folder of a local package kept outside Assets and Packages. */
  private roots(): Array<{ dir: string; packageTop: boolean }> {
    const own = [path.join(this.projectPath, 'Assets'), path.join(this.projectPath, 'Packages')];
    const local = localPackageRoots(this.projectPath).filter((dir) => !own.some((o) => isWithin(dir, o)));
    return [...own.map((dir) => ({ dir, packageTop: false })), ...local.map((dir) => ({ dir, packageTop: true }))];
  }

  private async walk(): Promise<SourceScan> {
    const startedAt = Date.now();
    const clockStart = performance.now();
    const { maxDirs, maxFiles, maxMs } = this.limits;
    const files = new Map<string, FileStamp>();
    const projectKey = pathKey(this.projectPath);
    // A stack walks depth-first; reversed so that Assets comes first when a limit cuts the walk short.
    const stack = this.roots().reverse();
    // Real paths a symlinked folder must not lead into again: the roots and every link target taken, against cycles.
    const linkedDirs = new Set(stack.map((root) => canonicalPath(root.dir)));
    let dirs = 0;
    let truncated = false;
    let sliceEnd = startedAt + SLICE_MS;

    walk: while (stack.length > 0) {
      const now = Date.now();
      if (dirs >= maxDirs || now - startedAt > maxMs) {
        truncated = true;
        break;
      }
      if (now >= sliceEnd) {
        await yieldToEventLoop();
        sliceEnd = Date.now() + SLICE_MS;
      }
      const { dir, packageTop } = stack.pop()!;
      dirs++;
      let entries: Dirent[];
      try {
        entries = readdirSync(dir, { withFileTypes: true });
      } catch {
        continue; // missing or unreadable: nothing to compile there
      }
      let looked = 0;
      for (const entry of entries) {
        const name = entry.name;
        // Unity does not import hidden and "~" folders and files either.
        if (name.startsWith('.') || name.endsWith('~') || name === 'node_modules') continue;
        // One folder can hold tens of thousands of sources: keep to the budget and the slices inside it too.
        if (++looked % CLOCK_EVERY_FILES === 0) {
          const inside = Date.now();
          if (inside - startedAt > maxMs) {
            truncated = true;
            break walk;
          }
          if (inside >= sliceEnd) {
            await yieldToEventLoop();
            sliceEnd = Date.now() + SLICE_MS;
          }
        }
        const full = path.join(dir, name);
        let isDir = entry.isDirectory();
        let isFile = entry.isFile();
        let stats: Stats | undefined;
        if (entry.isSymbolicLink()) {
          try {
            stats = statSync(full);
            isDir = stats.isDirectory();
            isFile = stats.isFile();
            if (isDir) {
              const real = realpathSync(full);
              if (linkedDirs.has(real)) continue;
              linkedDirs.add(real);
            }
          } catch {
            continue; // dangling link
          }
        }
        if (isDir) {
          if (packageTop && GENERATED_DIRS.has(name.toLowerCase())) continue;
          // A local package whose folder contains the project: its Assets and Packages are walked on their own.
          if (pathKey(full) === projectKey) continue;
          stack.push({ dir: full, packageTop: false });
        } else if (isFile && SOURCE_FILE.test(name)) {
          if (files.size >= maxFiles) {
            truncated = true;
            break walk;
          }
          try {
            stats ??= statSync(full);
          } catch {
            continue; // deleted meanwhile
          }
          files.set(full, { mtimeMs: stats.mtimeMs, size: stats.size });
        }
      }
    }

    let newest = 0;
    let newestFile: string | undefined;
    const previous = this.previous;
    const comparable = previous?.complete === true && !truncated;
    let noticed: string | undefined;
    let known = 0;
    for (const [file, stamp] of files) {
      const future = stamp.mtimeMs > startedAt + FUTURE_SLACK_MS;
      if (!future && stamp.mtimeMs > newest) {
        newest = stamp.mtimeMs;
        newestFile = file;
      }
      if (!comparable || noticed) continue;
      const before = previous.files.get(file);
      if (before) known++;
      if (!before) {
        // New with a date from before the previous walk (moved or copied in), or one that cannot be trusted.
        if (future || stamp.mtimeMs <= previous.startedAt) noticed = `${this.relative(file)} (added)`;
      } else if (stamp.mtimeMs < before.mtimeMs || (future && stamp.mtimeMs !== before.mtimeMs) ||
                 (stamp.mtimeMs === before.mtimeMs && stamp.size !== before.size)) {
        noticed = `${this.relative(file)} (replaced)`;
      }
    }
    if (comparable && !noticed && known < previous.files.size) {
      for (const file of previous.files.keys()) {
        if (files.has(file)) continue;
        noticed = `${this.relative(file)} (removed)`;
        break;
      }
    }
    const finishedAt = Date.now();
    if (noticed) {
      // The change happened at some point before this walk ended.
      this.noticedAt = finishedAt;
      this.noticedFile = noticed;
    }
    this.previous = { files, startedAt, complete: !truncated };

    const byNotice = this.noticedAt > newest;
    const clockEnd = performance.now();
    const scan: SourceScan = {
      changedAt: byNotice ? this.noticedAt : newest,
      changedFile: byNotice ? this.noticedFile : newestFile && this.relative(newestFile),
      files: files.size,
      truncated,
      durationMs: clockEnd - clockStart,
    };
    this.last = scan;
    this.reuseUntil = clockEnd + Math.min(this.limits.maxReuseMs, this.limits.reuseCostFactor * scan.durationMs);
    this.scans++;
    return scan;
  }

  private relative(file: string): string {
    return path.relative(this.projectPath, file).split(path.sep).join('/');
  }
}
