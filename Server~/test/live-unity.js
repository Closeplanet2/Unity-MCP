// Opt-in integration check against an isolated project running McpIntegrationHost.
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import net from 'node:net';
import { fileURLToPath } from 'node:url';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import { projectRoot, health, exchange, readDescriptor } from '../src/bridge.js';

const project = await projectRoot(process.argv[2]);
const cycles = Number(process.argv[3] ?? 3);
if (!Number.isInteger(cycles) || cycles < 1 || cycles > 100) throw new Error('cycles must be 1–100');
if (!project.includes('UnityMCPValidation')) throw new Error('Use the isolated validation project.');
const directory = path.join(project, 'Library/UnityMCP');
await fs.mkdir(directory, { recursive: true });
async function control(action, extra = {}) {
  const file = path.join(directory, 'integration-control.json');
  await fs.writeFile(file + '.tmp', JSON.stringify({ action, ...extra })); await fs.rename(file + '.tmp', file);
}
const waitFor = async (predicate, label, timeout = 90000) => {
  const deadline = Date.now() + timeout;
  while (Date.now() < deadline) {
    const result = await predicate();
    if (result) return result;
    await new Promise(resolve => setTimeout(resolve, 250));
  }
  throw new Error(`Timed out: ${label}`);
};
const client = new Client({ name: 'unity-live-validation', version: '1' });
await client.connect(new StdioClientTransport({ command: process.execPath,
  args: [fileURLToPath(new URL('../src/index.js', import.meta.url)), '--project', project], stderr: 'pipe' }));
const results = [];
try {
  const ready = () => health(project).then(h => h.connected && h.responsive && h.state === 'ready' ? h : false);
  let current = await waitFor(ready, 'initial editor readiness');
  assert.equal(current.selectedProject, project);
  let tools = await client.listTools();
  assert.ok(tools.tools.some(t => t.name === 'unity_qa_validate'));
  const resources = await client.listResources();
  assert.ok(resources.resources.some(resource => resource.uri === 'unity://skills/unity-qa'));
  const initial = await client.callTool({ name: 'unity_qa_list_rules', arguments: {} });
  assert.equal(initial.isError, false);
  const id = initial.structuredContent.id;
  const pollReceipt = async operation => {
    const value = (await client.callTool({ name: 'unity_mcp_get_operation', arguments: { operationId: operation } })).structuredContent;
    return value.state === 'completed' ? value : value.state === 'failed' ? Promise.reject(new Error(JSON.stringify(value))) : false;
  };
  const receipt = await waitFor(() => pollReceipt(id), 'rules receipt');
  assert.ok(receipt.result.rules.some(rule => rule.id === 'QA-UNITY-001'));
  results.push({ check: 'stdio SDK -> real Unity -> QA rule registry', passed: true, rules: receipt.result.rules.length });
  const validation = await client.callTool({ name: 'unity_qa_validate', arguments: { targets: ['Project'] } });
  const report = await waitFor(() => pollReceipt(validation.structuredContent.id), 'QA validation receipt');
  assert.equal(report.result.targetsValidated, 1);
  results.push({ check: 'QA validation through MCP', passed: true });
  await control('lockDescriptor');
  const lockedGeneration = current.generation;
  for (let index = 0; index < 16; index++) {
    await new Promise(resolve => setTimeout(resolve, 250));
    const status = await health(project);
    assert.ok(status.connected && status.responsive, JSON.stringify(status));
    assert.equal(status.generation, lockedGeneration);
  }
  results.push({ check: 'Windows discovery file contention preserves the connection', passed: true });
  const beforeFault = current.generation;
  await control('breakListener');
  current = await waitFor(async () => {
    const h = await ready(); return h && h.generation !== beforeFault ? h : false;
  }, 'unexpected listener failure recovery');
  assert.deepEqual((await pollReceipt(id)).result, receipt.result);
  assert.ok((await client.listTools()).tools.some(tool => tool.name === 'unity_qa_list_rules'));
  results.push({ check: 'unexpected listener failure recovers without restarting the MCP client', passed: true });
  for (const disableDomainReload of [false, true]) {
    await control('play', { disableDomainReload });
    await waitFor(async () => { const h = await ready(); return h?.playing ? h : false; }, 'entered play mode');
    const rejected = await client.callTool({ name: 'unity_qa_list_rules', arguments: {} });
    assert.equal(rejected.isError, false); // Accepted receipt; execution enforces the mode contract.
    const failed = await waitFor(async () => {
      const value = (await client.callTool({ name: 'unity_mcp_get_operation', arguments: { operationId: rejected.structuredContent.id } })).structuredContent;
      return value.state === 'failed' ? value : false;
    }, 'edit-only tool rejected');
    assert.equal(failed.error.code, 'PLAY_MODE_UNSUPPORTED');
    await control('stop');
    current = await waitFor(async () => { const h = await ready(); return h && !h.playing ? h : false; }, 'returned to edit mode');
    results.push({ check: `play and stop, domain reload ${disableDomainReload ? 'disabled' : 'enabled'}`, passed: true });
  }
  for (let index = 0; index < cycles; index++) {
    const generation = current.generation;
    const start = Date.now();
    await control('compile');
    current = await waitFor(async () => { const h = await ready(); return h && h.generation !== generation ? h : false; }, `reload ${index + 1}`);
    tools = await client.listTools();
    assert.ok(tools.tools.some(t => t.name === 'unity_qa_list_rules'));
    const retained = await pollReceipt(id);
    assert.deepEqual(retained.result, receipt.result);
    results.push({ check: `domain reload ${index + 1}`, passed: true, elapsedMs: Date.now() - start });
  }
  // Real listener rejects wrong identity and invalid credentials; descriptor remains unchanged.
  const descriptor = await readDescriptor(project);
  assert.equal(descriptor.generation, current.generation);
  assert.ok((await exchange(project, 'catalog')).modules.some(module => module.id === 'qa'));
  for (const [override, code] of [[{ token: 'b'.repeat(64) }, 'AUTH_FAILED'], [{ project: project + '-wrong' }, 'PROJECT_MISMATCH'], [{ generation: '0'.repeat(32) }, 'EDITOR_RELOADED']]) {
    const response = await new Promise((resolve, reject) => {
      const socket = net.connect(descriptor.port, '127.0.0.1'); let data = '';
      const timer = setTimeout(() => { socket.destroy(); reject(new Error('Raw bridge timed out')); }, 3000);
      socket.on('error', reject); socket.on('close', () => clearTimeout(timer));
      socket.on('connect', () => socket.write(JSON.stringify({ protocol: 1, project, generation: descriptor.generation, token: descriptor.token, method: 'health', ...override }) + '\n'));
      socket.on('data', chunk => { data += chunk; if (data.includes('\n')) { socket.destroy(); resolve(JSON.parse(data)); } });
    });
    assert.equal(response.error.code, code);
    results.push({ check: `listener rejects ${code}`, passed: true });
  }
  await fs.writeFile(path.join(project, 'live-results.json'), JSON.stringify({ project, results }, null, 2));
  console.log(JSON.stringify(results, null, 2));
} finally {
  await client.close();
  await control('exit');
}
