import { existsSync } from 'node:fs';
import path from 'node:path';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import { afterEach, describe, expect, it } from 'vitest';
import { FakePlugin } from './fakePlugin.js';
import { sandbox, type Sandbox } from './helpers.js';

const entry = path.resolve(import.meta.dirname, '../dist/index.js');

// Exercises the built entry point; run `npm run build` first.
describe.skipIf(!existsSync(entry))('stdio entry point', () => {
  let box: Sandbox | undefined;
  let plugin: FakePlugin | undefined;
  afterEach(async () => {
    await plugin?.dispose();
    box?.cleanup();
  });

  it('serves MCP over stdio and selects the instance by cwd', async () => {
    box = sandbox();
    const project = box.project('Game');
    plugin = await new FakePlugin({ home: box.home, projectPath: project }).start();
    const transport = new StdioClientTransport({
      command: process.execPath,
      args: [entry],
      cwd: path.join(project, 'Assets'),
      env: { PATH: process.env.PATH ?? '', KENSEI_UNITY_MCP_HOME: box.home },
      stderr: 'ignore',
    });
    const client = new Client({ name: 'stdio-test', version: '0.0.0' });
    await client.connect(transport);
    const r = await client.callTool({ name: 'echo', arguments: { a: 1 } });
    expect(r.content).toEqual([{ type: 'text', text: 'echo:{"a":1}' }]);
    await client.close();
  });
});
