import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import net from 'node:net';
import { once } from 'node:events';
import { exchange, health, discoverProjects, operationId, identifyClient } from '../src/bridge.js';
import { createServer } from '../src/server.js';
import { discoverSkills, installSkills, inspectSkills } from '../src/skills.js';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { InMemoryTransport } from '@modelcontextprotocol/sdk/inMemory.js';

async function fixture(t, handler = () => ({ ok: true, value: {} })) {
  const project = await fs.mkdtemp(path.join(os.tmpdir(), 'unity-mcp-'));
  await fs.mkdir(path.join(project, 'ProjectSettings'));
  await fs.writeFile(path.join(project, 'ProjectSettings/ProjectVersion.txt'), 'm_EditorVersion: fixture');
  await fs.mkdir(path.join(project, 'Library/UnityMCP'), { recursive: true });
  const sockets = new Set();
  const server = net.createServer(socket => {
    sockets.add(socket); socket.on('close', () => sockets.delete(socket));
    let input = '';
    socket.on('data', chunk => {
      input += chunk;
      if (input.includes('\n')) {
        const response = handler(JSON.parse(input.split('\n')[0]), socket);
        if (response !== undefined) socket.end(JSON.stringify(response) + '\n');
      }
    });
  });
  server.listen(0, '127.0.0.1'); await once(server, 'listening');
  const descriptor = { protocol: 1, project, port: server.address().port, generation: operationId(),
    processId: process.pid, token: 'a'.repeat(64), heartbeatAt: Date.now(), state: 'ready' };
  const publish = () => fs.writeFile(path.join(project, 'Library/UnityMCP/editor.json'), JSON.stringify(descriptor));
  await publish();
  t.after(async () => { for (const socket of sockets) socket.destroy(); await new Promise(resolve => server.close(resolve)); await fs.rm(project, { recursive: true, force: true }); });
  return { project, descriptor, publish, server, sockets };
}

test('connection closes before response: caller settles and submit is never replayed', async t => {
  let calls = 0;
  const f = await fixture(t, (_request, socket) => { calls++; socket.destroy(); });
  const id = operationId();
  await assert.rejects(exchange(f.project, 'submit', { operationId: id }, { timeout: 200 }), error => error.code === 'OUTCOME_UNKNOWN' && error.operationId === id);
  assert.equal(calls, 1);
  await assert.rejects(exchange(f.project, 'catalog', {}, { timeout: 200 }), { code: 'CONNECTION_LOST' });
});

test('deadline bounds silent peer and releases socket', async t => {
  const f = await fixture(t, () => undefined);
  await assert.rejects(exchange(f.project, 'catalog', {}, { timeout: 40 }), { code: 'EDITOR_UNRESPONSIVE' });
  await new Promise(resolve => setTimeout(resolve, 30));
  assert.equal(f.sockets.size, 0);
});

test('new request reloads generation and token; wrong project descriptor is rejected', async t => {
  const seen = [];
  const f = await fixture(t, request => { seen.push(request); return { ok: true, value: { received: request.generation } }; });
  await exchange(f.project, 'catalog');
  f.descriptor.generation = operationId(); f.descriptor.token = 'b'.repeat(64); await f.publish();
  await exchange(f.project, 'catalog');
  assert.notEqual(seen[0].generation, seen[1].generation);
  assert.equal(seen[1].token, 'b'.repeat(64));
  f.descriptor.project = path.join(f.project, 'wrong'); await f.publish();
  await assert.rejects(exchange(f.project, 'catalog'), { code: 'PROJECT_MISMATCH' });
  assert.equal(seen.length, 2);
});

test('application identity handshake rejects a different editor', async t => {
  const f = await fixture(t, () => ({ ok: true, value: { project: 'wrong', generation: 'wrong', processId: -1 } }));
  assert.equal((await health(f.project)).error.code, 'PROJECT_MISMATCH');
});

test('a live socket with a stale main-thread heartbeat is not reported ready', async t => {
  const f = await fixture(t, () => ({ ok: true, value: { ...f.descriptor, token: undefined, heartbeatAt: Date.now() - 30000 } }));
  const value = await health(f.project);
  assert.equal(value.connected, true);
  assert.equal(value.responsive, false);
  assert.equal(value.state, 'unresponsive');
});

test('discovery is pinned, reports offline projects, and does not leak tokens', async t => {
  const f = await fixture(t);
  const result = await discoverProjects(f.project, [f.project]);
  assert.equal(result.projects.length, 1);
  assert.equal(result.projects[0].selected, true);
  assert.ok(!JSON.stringify(result).includes(f.descriptor.token));
  await fs.unlink(path.join(f.project, 'Library/UnityMCP/editor.json'));
  assert.equal((await health(f.project)).error.code, 'EDITOR_OFFLINE');
});

test('MCP initializes offline, discovers a later provider and validates schemas before submit', async t => {
  let online = false, submits = 0;
  const f = await fixture(t, request => {
    if (!online) return { ok: false, error: { code: 'EDITOR_RELOADED', message: 'Reloading' } };
    if (request.method === 'health') return { ok: true, value: { ...f.descriptor, token: undefined } };
    if (request.method === 'catalog') return { ok: true, value: { errors: [], modules: [{ id: 'fixture', version: '1', tools: [{
      name: 'unity_fixture_echo', description: 'Echo', inputSchema: { type: 'object', properties: { text: { type: 'string' } }, required: ['text'], additionalProperties: false }, annotations: { readOnlyHint: true },
    }] }] } };
    if (request.method === 'submit') { submits++; return { ok: true, value: { id: request.operationId, state: 'queued' } }; }
  });
  const host = createServer(f.project), client = new Client({ name: 'test', version: '1' });
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  await host.server.connect(serverTransport); await client.connect(clientTransport);
  t.after(async () => { await client.close(); await host.close(); });
  assert.equal((await client.listTools()).tools.length, 5);
  const offline = await client.callTool({ name: 'unity_mcp_health', arguments: {} });
  assert.equal(offline.structuredContent.connected, false);
  online = true;
  assert.ok((await client.listTools()).tools.some(tool => tool.name === 'unity_fixture_echo'));
  assert.equal((await client.callTool({ name: 'unity_fixture_echo', arguments: { text: 1 } })).isError, true);
  assert.equal(submits, 0);
  const receipt = await client.callTool({ name: 'unity_fixture_echo', arguments: { text: 'hello' } });
  assert.equal(receipt.structuredContent.state, 'queued');
  assert.equal(submits, 1);
  online = false;
  assert.ok((await client.listTools()).tools.some(tool => tool.name === 'unity_fixture_echo'));
  assert.equal((await client.callTool({ name: 'unity_fixture_echo', arguments: { text: 'hello' } })).isError, true);
  assert.equal(submits, 1);
});

test('library skill discovery and installation preserve user edits', async t => {
  const f = await fixture(t);
  const packageRoot = path.join(f.project, 'Assets/Example');
  await fs.mkdir(path.join(packageRoot, 'AgentSkills~/example'), { recursive: true });
  await fs.writeFile(path.join(packageRoot, 'package.json'), JSON.stringify({ name: 'com.example', version: '1', unityMcp: { skills: ['AgentSkills~/example'] } }));
  const text = '---\nname: example\ndescription: Example skill.\n---\nDo the example.\n';
  await fs.writeFile(path.join(packageRoot, 'AgentSkills~/example/SKILL.md'), text);
  assert.equal((await discoverSkills(f.project))[0].name, 'example');
  const destination = path.join(f.project, '.agents/skills');
  assert.equal((await inspectSkills(f.project)).skills[0].installedState, 'Not installed');
  assert.deepEqual((await installSkills(f.project, destination)).installed, ['example']);
  assert.equal((await inspectSkills(f.project)).skills[0].installedState, 'Up to date');
  await fs.writeFile(path.join(packageRoot, 'AgentSkills~/example/SKILL.md'), text + 'Updated instructions.');
  assert.equal((await inspectSkills(f.project)).skills[0].installedState, 'Update available');
  await installSkills(f.project, destination);
  await fs.writeFile(path.join(destination, 'example/SKILL.md'), 'my edits');
  assert.equal((await inspectSkills(f.project)).skills[0].installedState, 'Local edits / unmanaged');
  await assert.rejects(installSkills(f.project, destination), /user-owned or edited/);
  assert.equal(await fs.readFile(path.join(destination, 'example/SKILL.md'), 'utf8'), 'my edits');
});

test('local third-party skills appear in inspection but remain outside library installer ownership', async t => {
  const f = await fixture(t);
  const folder = path.join(f.project, '.agents/skills/local-skill');
  await fs.mkdir(path.join(folder, 'references'), { recursive: true });
  const text = '---\nname: local-skill\ndescription: >-\n  Local instructions.\n---\nRead references/guide.md.';
  await fs.writeFile(path.join(folder, 'SKILL.md'), text);
  await fs.writeFile(path.join(folder, 'references/guide.md'), 'Keep this reference.');
  const inspected = await inspectSkills(f.project);
  assert.equal(inspected.skills[0].name, 'local-skill');
  assert.equal(inspected.skills[0].sourceKind, 'local');
  assert.equal(inspected.skills[0].installedState, 'Installed locally');
  assert.deepEqual(await discoverSkills(f.project), []);
  await installSkills(f.project, path.dirname(folder));
  assert.equal(await fs.readFile(path.join(folder, 'SKILL.md'), 'utf8'), text);
  assert.equal(await fs.readFile(path.join(folder, 'references/guide.md'), 'utf8'), 'Keep this reference.');
});

test('bridge exchanges carry a stable client identity and sanitized name', async t => {
  const seen = [];
  const f = await fixture(t, request => { seen.push(request); return { ok: true, value: {} }; });
  identifyClient('Codex\nclient');
  await exchange(f.project, 'catalog');
  await exchange(f.project, 'catalog');
  assert.match(seen[0].clientId, /^[a-f0-9]{32}$/);
  assert.equal(seen[0].clientId, seen[1].clientId);
  assert.equal(seen[0].clientName, 'Codex client');
  assert.equal(seen[0].clientProcessId, process.pid);
});

test('cancelled exchange never dispatches', async t => {
  let calls = 0;
  const f = await fixture(t, () => { calls++; return { ok: true, value: {} }; });
  const abort = new AbortController(); abort.abort();
  await assert.rejects(exchange(f.project, 'catalog', {}, { signal: abort.signal }), { code: 'CANCELLED' });
  assert.equal(calls, 0);
});
