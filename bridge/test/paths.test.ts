import { mkdirSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { isPidAlive, readInstances } from '../src/instances.js';
import { canonicalPath, isWithin, rootMatchesProject } from '../src/paths.js';
import { DEAD_PID, sandbox, type Sandbox } from './helpers.js';

describe('path matching', () => {
  it('matches equal, nested and containing paths only', () => {
    expect(isWithin('/a/b', '/a/b')).toBe(true);
    expect(isWithin('/a/b/c', '/a/b')).toBe(true);
    expect(isWithin('/a/bc', '/a/b')).toBe(false);
    expect(isWithin('/a', '/a/b')).toBe(false);
    expect(isWithin('/a/b', '/')).toBe(true);
    expect(rootMatchesProject('/repo', '/repo/Client/Game')).toBe(true);
    expect(rootMatchesProject('/repo/Client/Game/Assets', '/repo/Client/Game')).toBe(true);
    expect(rootMatchesProject('/repo/Server', '/repo/Client/Game')).toBe(false);
  });

  it('does not let a session at / or in the home directory match every project below it', () => {
    const home = canonicalPath(homedir());
    expect(rootMatchesProject('/', '/repo/Client/Game')).toBe(false);
    expect(rootMatchesProject(home, path.join(home, 'Projects/Game'))).toBe(false);
    expect(rootMatchesProject(path.join(home, 'Projects'), path.join(home, 'Projects/Game'))).toBe(true);
    expect(rootMatchesProject(path.join(home, 'Projects/Game/Assets'), path.join(home, 'Projects/Game'))).toBe(true);
  });
});

describe('instance files', () => {
  let box: Sandbox;
  beforeEach(() => {
    box = sandbox();
  });
  afterEach(() => box.cleanup());

  it('skips malformed files and flags dead pids', () => {
    const dir = path.join(box.home, 'instances');
    mkdirSync(dir, { recursive: true });
    const base = { protocol: 1, projectName: 'G', unityVersion: 'u', pluginVersion: 'p', port: 1, token: 't', epoch: 1, startedAt: '' };
    writeFileSync(path.join(dir, 'a.json'), JSON.stringify({ ...base, id: 'a', projectPath: '/x/A', pid: process.pid }));
    writeFileSync(path.join(dir, 'b.json'), JSON.stringify({ ...base, id: 'b', projectPath: '/x/B', pid: DEAD_PID }));
    writeFileSync(path.join(dir, 'c.json'), '{ half-written');
    writeFileSync(path.join(dir, 'd.json.tmp'), '{}');
    const found = readInstances(box.home);
    expect(found.map((i) => [i.id, i.alive])).toEqual([['a', true], ['b', false]]);
  });

  it('checks pid liveness', () => {
    expect(isPidAlive(process.pid)).toBe(true);
    expect(isPidAlive(DEAD_PID)).toBe(false);
    expect(isPidAlive(0)).toBe(false);
  });
});
