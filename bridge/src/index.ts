#!/usr/bin/env node
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import { Bridge } from './bridge.js';
import { stderrLogger } from './log.js';

const roots = [process.env.CLAUDE_PROJECT_DIR, process.cwd()].filter((r): r is string => !!r);
const bridge = new Bridge({ roots, log: stderrLogger });

let closing = false;
async function shutdown(): Promise<void> {
  if (closing) return;
  closing = true;
  await bridge.close().catch(() => {});
  process.exit(0);
}

process.stdin.on('end', shutdown);
process.stdin.on('close', shutdown);
process.on('SIGINT', shutdown);
process.on('SIGTERM', shutdown);

await bridge.server.connect(new StdioServerTransport());
stderrLogger(`started (roots: ${bridge.roots.join(', ')})`);
