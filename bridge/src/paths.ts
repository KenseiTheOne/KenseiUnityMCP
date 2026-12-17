import { realpathSync } from 'node:fs';
import { homedir } from 'node:os';
import path from 'node:path';

/** Root of the bridge/plugin shared state; overridable for tests. */
export function defaultHome(): string {
  return process.env.KENSEI_UNITY_MCP_HOME ?? path.join(homedir(), '.kensei-unity-mcp');
}

const caseInsensitive = process.platform === 'darwin' || process.platform === 'win32';

/** Resolves symlinks (e.g. /tmp → /private/tmp); falls back to a plain resolve for missing paths. */
export function canonicalPath(p: string): string {
  let resolved: string;
  try {
    resolved = realpathSync.native(p);
  } catch {
    resolved = path.resolve(p);
  }
  if (resolved.length > 1 && resolved.endsWith(path.sep)) resolved = resolved.slice(0, -1);
  return resolved;
}

/** Comparison key for a canonical path. */
export function pathKey(canonical: string): string {
  return caseInsensitive ? canonical.toLowerCase() : canonical;
}

/** True when `inner` equals `outer` or lies inside it (both canonical). */
export function isWithin(inner: string, outer: string): boolean {
  const a = pathKey(inner);
  const b = pathKey(outer);
  if (a === b) return true;
  return a.startsWith(b.endsWith(path.sep) ? b : b + path.sep);
}

/** Roots so broad that "project lies inside the root" would match every Unity project. */
function isTooBroad(root: string): boolean {
  const key = pathKey(root);
  return key === pathKey(path.parse(root).root) || key === pathKey(canonicalPath(homedir()));
}

/**
 * A session root and a Unity project match if either contains the other; a session started at `/` or in the home
 * directory only matches projects it is inside of, not every project below it.
 */
export function rootMatchesProject(root: string, projectPath: string): boolean {
  return isWithin(root, projectPath) || (!isTooBroad(root) && isWithin(projectPath, root));
}
