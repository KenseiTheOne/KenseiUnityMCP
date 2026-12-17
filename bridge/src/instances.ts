import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { canonicalPath, rootMatchesProject } from './paths.js';
import type { InstanceFile } from './protocol.js';

export interface Instance extends InstanceFile {
  /** Canonical projectPath, for comparisons. */
  canonicalProject: string;
  alive: boolean;
}

export function instancesDir(home: string): string {
  return path.join(home, 'instances');
}

export function isPidAlive(pid: number): boolean {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (e) {
    // EPERM: the process exists but belongs to someone else.
    return (e as NodeJS.ErrnoException).code === 'EPERM';
  }
}

function isInstanceFile(v: unknown): v is InstanceFile {
  const o = v as Partial<InstanceFile> | null;
  return (
    typeof o === 'object' && o !== null &&
    typeof o.id === 'string' && typeof o.projectPath === 'string' &&
    typeof o.pid === 'number' && typeof o.port === 'number' && typeof o.token === 'string'
  );
}

function parseInstance(file: string): Instance | undefined {
  try {
    const data: unknown = JSON.parse(readFileSync(file, 'utf8'));
    if (!isInstanceFile(data)) return undefined;
    return { ...data, canonicalProject: canonicalPath(data.projectPath), alive: isPidAlive(data.pid) };
  } catch {
    return undefined; // missing, half-written or foreign file
  }
}

/** All parseable instance files, dead ones included (callers decide). */
export function readInstances(home: string): Instance[] {
  const dir = instancesDir(home);
  let names: string[];
  try {
    names = readdirSync(dir);
  } catch {
    return [];
  }
  return names
    .filter((n) => n.endsWith('.json'))
    .map((n) => parseInstance(path.join(dir, n)))
    .filter((i): i is Instance => i !== undefined)
    .sort((a, b) => a.projectPath.localeCompare(b.projectPath));
}

export function readInstance(home: string, id: string): Instance | undefined {
  return parseInstance(path.join(instancesDir(home), `${id}.json`));
}

/** Live instances whose project matches any of the session roots. */
export function matchInstances(instances: Instance[], roots: string[]): Instance[] {
  return instances.filter((i) => i.alive && roots.some((r) => rootMatchesProject(r, i.canonicalProject)));
}
