#!/usr/bin/env node
// Release check for the committed build: `npx github:KenseiTheOne/KenseiUnityMCP#<tag>` runs bridge/dist as committed,
// with no build step, so a tag must carry a dist/ that matches src/ and the two package.json files must agree.
// Compiles src/ into a temp dir and compares it with dist/, then checks that dist/ has no uncommitted changes.
// Usage: npm run check-dist   (run before tagging; exits 1 with the list of problems)
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readdirSync, readFileSync, rmSync } from 'node:fs';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const bridgeDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repo = path.resolve(bridgeDir, '..');
const distDir = path.join(bridgeDir, 'dist');
const problems = [];

const tmp = mkdtempSync(path.join(os.tmpdir(), 'kensei-dist-'));
try {
  const tsc = createRequire(import.meta.url).resolve('typescript/bin/tsc');
  execFileSync(process.execPath, [tsc, '-p', path.join(bridgeDir, 'tsconfig.json'), '--outDir', tmp], { stdio: 'inherit' });
  const built = readdirSync(tmp).filter((f) => f.endsWith('.js')).sort();
  const committed = readdirSync(distDir).filter((f) => f.endsWith('.js')).sort();
  for (const f of built) {
    if (!committed.includes(f)) problems.push(`dist/${f} is missing`);
    else if (readFileSync(path.join(tmp, f), 'utf8') !== readFileSync(path.join(distDir, f), 'utf8').replace(/\r\n/g, '\n'))
      problems.push(`dist/${f} is stale`);
  }
  for (const f of committed) if (!built.includes(f)) problems.push(`dist/${f} has no source in src/`);
} finally {
  rmSync(tmp, { recursive: true, force: true });
}

// The root package.json is what npx installs; bridge/package.json is what version.ts reads at runtime.
const rootPkg = JSON.parse(readFileSync(path.join(repo, 'package.json'), 'utf8'));
const bridgePkg = JSON.parse(readFileSync(path.join(bridgeDir, 'package.json'), 'utf8'));
for (const key of ['name', 'version']) {
  if (rootPkg[key] !== bridgePkg[key]) problems.push(`package.json ${key}: root ${rootPkg[key]} != bridge ${bridgePkg[key]}`);
}
if (JSON.stringify(rootPkg.dependencies) !== JSON.stringify(bridgePkg.dependencies)) {
  problems.push('package.json dependencies differ between the root and bridge/');
}

const dirty = execFileSync('git', ['status', '--porcelain', '--', 'dist'], { cwd: bridgeDir, encoding: 'utf8' }).trim();
if (dirty) problems.push(`dist/ has uncommitted changes:\n${dirty}`);

if (problems.length) {
  console.error(`check-dist: FAIL\n- ${problems.join('\n- ')}\nRun npm run build and commit dist/ together with src/.`);
  process.exit(1);
}
console.log('check-dist: OK (dist/ matches src/ and is committed; package.json files agree)');
