import { mkdirSync, readdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { canonicalPath, rootMatchesProject } from './paths.js';
import type { PluginTool } from './protocol.js';

/** Last known plugin tool list per instance id, so tools are listed before Unity starts. */
export interface ToolsCacheEntry {
  id: string;
  projectPath: string;
  toolsHash: string;
  tools: PluginTool[];
  savedAt: string;
}

function cacheDir(home: string): string {
  return path.join(home, 'tools-cache');
}

/** A tool entry the bridge can list: a name and an object schema; other fields fall back to defaults when used. */
export function isPluginTool(v: unknown): v is PluginTool {
  const t = v as Partial<PluginTool> | null;
  return (
    typeof t === 'object' && t !== null && typeof t.name === 'string' && t.name.length > 0 &&
    typeof t.inputSchema === 'object' && t.inputSchema !== null && !Array.isArray(t.inputSchema) &&
    (t.description === undefined || typeof t.description === 'string') &&
    (t.readOnly === undefined || typeof t.readOnly === 'boolean') &&
    (t.timeoutMs === undefined || (typeof t.timeoutMs === 'number' && t.timeoutMs > 0))
  );
}

/** The file may be half-written, from another version or hand-edited: anything off rejects the whole entry. */
function parse(file: string): ToolsCacheEntry | undefined {
  try {
    const e = JSON.parse(readFileSync(file, 'utf8')) as Partial<ToolsCacheEntry> | null;
    if (
      typeof e !== 'object' || e === null ||
      typeof e.id !== 'string' || typeof e.projectPath !== 'string' || typeof e.toolsHash !== 'string' ||
      typeof e.savedAt !== 'string' || !Array.isArray(e.tools) || !e.tools.every(isPluginTool)
    ) {
      return undefined;
    }
    return e as ToolsCacheEntry;
  } catch {
    return undefined;
  }
}

export function readToolsCache(home: string, id: string): ToolsCacheEntry | undefined {
  return parse(path.join(cacheDir(home), `${id}.json`));
}

/** Cached entries whose project matches one of the roots (used when Unity is not running). */
export function matchToolsCaches(home: string, roots: string[]): ToolsCacheEntry[] {
  let names: string[];
  try {
    names = readdirSync(cacheDir(home));
  } catch {
    return [];
  }
  return names
    .filter((n) => n.endsWith('.json'))
    .map((n) => parse(path.join(cacheDir(home), n)))
    .filter((e): e is ToolsCacheEntry => e !== undefined)
    .filter((e) => roots.some((r) => rootMatchesProject(r, canonicalPath(e.projectPath))));
}

export function writeToolsCache(home: string, entry: ToolsCacheEntry): void {
  const dir = cacheDir(home);
  mkdirSync(dir, { recursive: true, mode: 0o700 });
  const file = path.join(dir, `${entry.id}.json`);
  const tmp = `${file}.${process.pid}.tmp`;
  writeFileSync(tmp, JSON.stringify(entry, null, 2), { mode: 0o600 });
  renameSync(tmp, file);
}
