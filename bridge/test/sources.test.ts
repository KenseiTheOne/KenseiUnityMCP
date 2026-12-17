import { mkdirSync, renameSync, rmSync, symlinkSync, utimesSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { localPackageRoots, SourceWatcher } from '../src/sources.js';
import { sandbox, type Sandbox } from './helpers.js';

/** A base in the past, so file dates set from it are never ahead of the clock. */
const T0 = Math.floor(Date.now() / 1000) * 1000 - 600_000;

let box: Sandbox;
let project: string;

beforeEach(() => {
  box = sandbox();
  project = box.project('Game');
});

afterEach(() => box.cleanup());

/** Writes a file below the sandbox (relative to the project unless absolute) with the given modification time. */
function file(rel: string, mtimeMs: number, content = '// x'): string {
  const full = path.isAbsolute(rel) ? rel : path.join(project, rel);
  mkdirSync(path.dirname(full), { recursive: true });
  writeFileSync(full, content);
  utimesSync(full, mtimeMs / 1000, mtimeMs / 1000);
  return full;
}

function manifest(dependencies: Record<string, string>): void {
  mkdirSync(path.join(project, 'Packages'), { recursive: true });
  writeFileSync(path.join(project, 'Packages', 'manifest.json'), JSON.stringify({ dependencies }));
}

describe('source scan', () => {
  it('finds the newest compilation input in Assets and embedded packages', async () => {
    file('Assets/Scripts/A.cs', T0 + 1000);
    file('Assets/Scripts/Game.asmdef', T0 + 2000);
    file('Packages/com.me.tools/Editor/Tool.cs', T0 + 5000);
    file('Assets/csc.rsp', T0 + 3000);
    file('Assets/Scripts/Ref.asmref', T0 + 4000);
    const scan = await new SourceWatcher(project).scan();
    expect(scan.changedAt).toBe(T0 + 5000);
    expect(scan.changedFile).toBe('Packages/com.me.tools/Editor/Tool.cs');
    expect(scan.files).toBe(5);
    expect(scan.truncated).toBe(false);
  });

  it('ignores files that do not affect compilation and folders Unity does not import', async () => {
    file('Assets/A.cs', T0 + 1000);
    file('Assets/A.cs.meta', T0 + 9000);
    file('Assets/Art/hero.png', T0 + 9000);
    file('Assets/Scenes/Main.unity', T0 + 9000);
    file('Packages/manifest.json', T0 + 9000, '{}');
    file('Assets/.hidden/B.cs', T0 + 9000);
    file('Assets/Samples~/C.cs', T0 + 9000);
    file('Assets/Tools/node_modules/pkg/d.cs', T0 + 9000);
    // Outside Assets and Packages nothing is read at all.
    file('Library/PackageCache/com.unity.x/E.cs', T0 + 9000);
    file('Temp/F.cs', T0 + 9000);
    file('obj/G.cs', T0 + 9000);
    const scan = await new SourceWatcher(project).scan();
    expect(scan.changedAt).toBe(T0 + 1000);
    expect(scan.files).toBe(1);
  });

  it('keeps a folder named like a generated one when it is inside Assets', async () => {
    file('Assets/Scripts/Library/Shelf.cs', T0 + 3000);
    file('Assets/Scripts/Logs/CombatLog.cs', T0 + 2000);
    const scan = await new SourceWatcher(project).scan();
    expect(scan.files).toBe(2);
    expect(scan.changedFile).toBe('Assets/Scripts/Library/Shelf.cs');
  });

  it('reports no change time for a project without sources', async () => {
    const scan = await new SourceWatcher(project).scan();
    expect(scan).toMatchObject({ changedAt: 0, files: 0, truncated: false });
    expect(scan.changedFile).toBeUndefined();
    expect((await new SourceWatcher(path.join(box.dir, 'missing')).scan()).changedAt).toBe(0);
  });

  it('does not count a modification time from the future as the newest change', async () => {
    file('Assets/A.cs', T0 + 1000);
    file('Assets/FromAnotherClock.cs', Date.now() + 3_600_000);
    const scan = await new SourceWatcher(project).scan();
    expect(scan.changedAt).toBe(T0 + 1000);
    expect(scan.files).toBe(2);
  });

  it('follows a symlinked folder once, even when links form a cycle', async () => {
    const shared = path.join(box.dir, 'shared');
    file(path.join(shared, 'S.cs'), T0 + 7000);
    file('Assets/A.cs', T0 + 1000);
    symlinkSync(shared, path.join(project, 'Assets', 'Shared'), 'dir');
    symlinkSync(path.join(project, 'Assets'), path.join(shared, 'Back'), 'dir');
    const scan = await new SourceWatcher(project).scan();
    expect(scan.changedAt).toBe(T0 + 7000);
    expect(scan.changedFile).toBe('Assets/Shared/S.cs');
    expect(scan.truncated).toBe(false);
  });
});

describe('local packages', () => {
  it('discovers file: dependencies relative to Packages, and absolute ones', () => {
    const sibling = path.join(box.dir, 'pkg-sibling');
    const absolute = path.join(box.dir, 'pkg-absolute');
    mkdirSync(sibling);
    mkdirSync(absolute);
    writeFileSync(path.join(box.dir, 'pkg.tgz'), '');
    manifest({
      'com.me.sibling': 'file:../../pkg-sibling',
      'com.me.absolute': `file:${absolute}`,
      'com.me.tarball': 'file:../../pkg.tgz',
      'com.me.missing': 'file:../../nowhere',
      'com.unity.ugui': '2.0.0',
      'com.me.git': 'https://example.com/repo.git#v1',
    });
    expect(localPackageRoots(project)).toEqual([sibling, absolute]);
  });

  it('tolerates a missing or malformed manifest', () => {
    expect(localPackageRoots(project)).toEqual([]);
    mkdirSync(path.join(project, 'Packages'));
    writeFileSync(path.join(project, 'Packages', 'manifest.json'), '{ not json');
    expect(localPackageRoots(project)).toEqual([]);
    writeFileSync(path.join(project, 'Packages', 'manifest.json'), '{"dependencies":["x"]}');
    expect(localPackageRoots(project)).toEqual([]);
  });

  it('scans the sources of a local package, without the generated folders at its top', async () => {
    const pkg = path.join(box.dir, 'repo');
    file(path.join(pkg, 'Editor', 'Plugin.cs'), T0 + 4000);
    file(path.join(pkg, 'Editor', 'Kensei.asmdef'), T0 + 2000);
    file(path.join(pkg, 'Library', 'Cached.cs'), T0 + 9000);
    file(path.join(pkg, 'obj', 'Generated.cs'), T0 + 9000);
    file(path.join(pkg, 'Tests~', 'Skipped.cs'), T0 + 9000);
    file(path.join(pkg, 'Runtime', 'Library', 'Kept.cs'), T0 + 3000);
    file('Assets/A.cs', T0 + 1000);
    manifest({ 'com.me.repo': 'file:../../repo' });
    const scan = await new SourceWatcher(project).scan();
    expect(scan.changedAt).toBe(T0 + 4000);
    expect(scan.changedFile).toBe('../repo/Editor/Plugin.cs');
    expect(scan.files).toBe(4);
  });

  it('does not walk into the project through a local package that contains it', async () => {
    const repo = path.join(box.dir, 'mono');
    project = path.join(repo, 'Demo');
    file('Assets/A.cs', T0 + 1000);
    file('Library/PackageCache/com.unity.x/E.cs', T0 + 9000);
    file(path.join(repo, 'Runtime', 'R.cs'), T0 + 2000);
    manifest({ 'com.me.mono': 'file:../..' });
    const scan = await new SourceWatcher(project).scan();
    expect(scan.changedAt).toBe(T0 + 2000);
    expect(scan.files).toBe(2);
  });

  it('picks up a local package added to the manifest later', async () => {
    file('Assets/A.cs', T0 + 1000);
    file(path.join(box.dir, 'late', 'L.cs'), T0 + 500);
    const watcher = new SourceWatcher(project, { maxReuseMs: 0 });
    expect((await watcher.scan()).files).toBe(1);
    manifest({ 'com.me.late': 'file:../../late' });
    const before = Date.now();
    const scan = await watcher.scan();
    expect(scan.files).toBe(2);
    // Its files are older than the last scan, so the change is dated by when it was noticed.
    expect(scan.changedAt).toBeGreaterThanOrEqual(before);
    expect(scan.changedFile).toBe('../late/L.cs (added)');
  });
});

describe('scan throttling and limits', () => {
  it('reuses a recent scan and walks again when forced or when it is old', async () => {
    const a = file('Assets/A.cs', T0 + 1000);
    const watcher = new SourceWatcher(project, { maxReuseMs: 300, reuseCostFactor: 1e9 });
    const first = await watcher.scan();
    utimesSync(a, (T0 + 2000) / 1000, (T0 + 2000) / 1000);
    expect(await watcher.scan()).toBe(first);
    expect(watcher.scans).toBe(1);

    expect((await watcher.scan(true)).changedAt).toBe(T0 + 2000);
    expect(watcher.scans).toBe(2);

    utimesSync(a, (T0 + 3000) / 1000, (T0 + 3000) / 1000);
    await new Promise((r) => setTimeout(r, 350));
    expect((await watcher.scan()).changedAt).toBe(T0 + 3000);
    expect(watcher.scans).toBe(3);
  });

  it('reuses a scan in proportion to what it cost, so a cheap walk is repeated almost at once', async () => {
    const a = file('Assets/A.cs', T0 + 1000);
    const watcher = new SourceWatcher(project); // default: ten times the duration, here a few ms
    const first = await watcher.scan();
    expect(first.durationMs).toBeLessThan(20);
    utimesSync(a, (T0 + 2000) / 1000, (T0 + 2000) / 1000);
    await new Promise((r) => setTimeout(r, 10 * first.durationMs + 20));
    expect((await watcher.scan()).changedAt).toBe(T0 + 2000);

    const never = new SourceWatcher(project, { reuseCostFactor: 0 });
    await never.scan();
    await never.scan();
    expect(never.scans).toBe(2);
  });

  it('shares one walk between concurrent callers', async () => {
    file('Assets/A.cs', T0 + 1000);
    const watcher = new SourceWatcher(project, { maxReuseMs: 0 });
    const [a, b, c] = await Promise.all([watcher.scan(), watcher.scan(), watcher.scan()]);
    expect(a).toBe(b);
    expect(b).toBe(c);
    expect(watcher.scans).toBe(1);
  });

  it('stops at the file limit and says so', async () => {
    for (let i = 0; i < 30; i++) file(`Assets/Many/F${i}.cs`, T0 + i);
    const scan = await new SourceWatcher(project, { maxFiles: 10 }).scan();
    expect(scan.files).toBe(10);
    expect(scan.truncated).toBe(true);
  });

  it('stops at the folder limit and says so', async () => {
    for (let i = 0; i < 30; i++) file(`Assets/Deep/D${i}/F.cs`, T0 + i);
    const scan = await new SourceWatcher(project, { maxDirs: 8 }).scan();
    expect(scan.truncated).toBe(true);
    expect(scan.files).toBeLessThan(30);
    expect((await new SourceWatcher(project).scan()).files).toBe(30);
  });

  it('keeps to the time budget inside one huge folder', async () => {
    for (let i = 0; i < 400; i++) file(`Assets/Generated/F${i}.cs`, T0 + i);
    // A slow disk: every look at the clock finds it 1 ms later.
    let now = Date.now();
    const clock = vi.spyOn(Date, 'now').mockImplementation(() => ++now);
    try {
      const scan = await new SourceWatcher(project, { maxMs: 6 }).scan();
      expect(scan.truncated).toBe(true);
      expect(scan.files).toBeGreaterThan(0);
      expect(scan.files).toBeLessThan(400);
    } finally {
      clock.mockRestore();
    }
    expect((await new SourceWatcher(project).scan()).files).toBe(400);
  });

  it('stops when the time budget runs out', async () => {
    for (let i = 0; i < 50; i++) file(`Assets/Slow/D${i}/F.cs`, T0 + i);
    const scan = await new SourceWatcher(project, { maxMs: -1 }).scan();
    expect(scan.truncated).toBe(true);
  });
});

describe('changes that leave no newer modification time', () => {
  it('dates a removed file by the scan that noticed it', async () => {
    file('Assets/A.cs', T0 + 1000);
    const b = file('Assets/B.cs', T0 + 500);
    const watcher = new SourceWatcher(project, { maxReuseMs: 0 });
    expect((await watcher.scan()).changedAt).toBe(T0 + 1000);

    rmSync(b);
    const before = Date.now();
    const scan = await watcher.scan();
    expect(scan.changedAt).toBeGreaterThanOrEqual(before);
    expect(scan.changedFile).toBe('Assets/B.cs (removed)');
    // Noticed once: the date stays put on later scans.
    expect((await watcher.scan()).changedAt).toBe(scan.changedAt);
  });

  it('notices a renamed file, which keeps its old date', async () => {
    const a = file('Assets/A.cs', T0 + 1000);
    const watcher = new SourceWatcher(project, { maxReuseMs: 0 });
    await watcher.scan();
    renameSync(a, path.join(project, 'Assets', 'Renamed.cs'));
    const before = Date.now();
    const scan = await watcher.scan();
    expect(scan.changedAt).toBeGreaterThanOrEqual(before);
    expect(scan.changedFile).toMatch(/^Assets\/(Renamed\.cs \(added\)|A\.cs \(removed\))$/);
  });

  it('notices a file replaced by an older version or by one of the same date and another size', async () => {
    const a = file('Assets/A.cs', T0 + 5000);
    file('Assets/B.cs', T0 + 6000);
    const watcher = new SourceWatcher(project, { maxReuseMs: 0 });
    expect((await watcher.scan()).changedAt).toBe(T0 + 6000);

    file('Assets/A.cs', T0 + 2000, '// restored from a backup');
    let before = Date.now();
    let scan = await watcher.scan();
    expect(scan.changedAt).toBeGreaterThanOrEqual(before);
    expect(scan.changedFile).toBe('Assets/A.cs (replaced)');

    await new Promise((r) => setTimeout(r, 5));
    writeFileSync(a, '// same date, other content');
    utimesSync(a, (T0 + 2000) / 1000, (T0 + 2000) / 1000);
    before = Date.now();
    scan = await watcher.scan();
    expect(scan.changedAt).toBeGreaterThanOrEqual(before);
  });

  it('dates an ordinary edit or a new file by its modification time', async () => {
    file('Assets/A.cs', T0 + 1000);
    const watcher = new SourceWatcher(project, { maxReuseMs: 0 });
    await watcher.scan();
    await new Promise((r) => setTimeout(r, 100));
    const recent = Date.now() - 20;
    file('Assets/A.cs', recent, '// edited');
    file('Assets/New.cs', recent - 10);
    const scan = await watcher.scan();
    expect(Math.abs(scan.changedAt - recent)).toBeLessThan(2); // the file system keeps the date, give or take rounding
    expect(scan.changedFile).toBe('Assets/A.cs');
  });
});
