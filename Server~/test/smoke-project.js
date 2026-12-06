// Read-only end-to-end smoke test. Does not reload, enter play mode or close the editor.
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import { projectRoot } from '../src/bridge.js';

const project = await projectRoot(process.argv[2]);
const client = new Client({ name: 'unity-project-smoke', version: '1' });
await client.connect(new StdioClientTransport({ command: process.execPath,
  args: [fileURLToPath(new URL('../src/index.js', import.meta.url)), '--project', project, '--discover-root', path.dirname(project)], stderr: 'pipe' }));
try {
  const call = async (name, args = {}) => {
    const response = await client.callTool({ name, arguments: args });
    assert.ok(!response.isError, JSON.stringify(response));
    return response.structuredContent;
  };
  let health;
  const readyDeadline = Date.now() + 60000;
  do {
    health = await call('unity_mcp_health');
    if (health.connected && health.responsive && health.state === 'ready') break;
    await new Promise(resolve => setTimeout(resolve, 250));
  } while (Date.now() < readyDeadline);
  assert.ok(health.connected && health.responsive && health.state === 'ready', JSON.stringify(health));
  const modules = await call('unity_mcp_list_modules');
  assert.deepEqual(modules.errors, []);
  const discovery = await call('unity_mcp_list_projects');
  assert.equal(discovery.projects.filter(p => p.selected).length, 1);
  const resources = await client.listResources();
  assert.ok(resources.resources.some(resource => resource.uri === 'unity://skills/unity-qa'));
  const skill = await client.readResource({ uri: 'unity://skills/unity-qa' });
  assert.ok(skill.contents[0].text.includes('unity_qa_validate'));
  const complete = async receipt => {
    const deadline = Date.now() + 15000;
    do {
      receipt = await call('unity_mcp_get_operation', { operationId: receipt.id });
      if (receipt.state === 'completed') return receipt.result;
      assert.ok(!['failed', 'unknown', 'cancelled'].includes(receipt.state), JSON.stringify(receipt));
      await new Promise(resolve => setTimeout(resolve, 100));
    } while (Date.now() < deadline);
    throw new Error('Operation did not complete within smoke-test deadline.');
  };
  const rules = await complete(await call('unity_qa_list_rules'));
  const validation = await complete(await call('unity_qa_validate', { targets: ['Project'] }));
  assert.ok(rules.rules.some(rule => rule.id === 'QA-UNITY-001'));
  assert.equal(validation.targetsValidated, 1);
  const result = { health, modules: modules.modules.map(module => module.id), ruleCount: rules.rules.length,
    discoveredProjects: discovery.projects.length, skills: resources.resources.map(resource => resource.name), validation };
  const output = path.join(project, 'Assets/TestResults/UnityMCP');
  await fs.mkdir(output, { recursive: true });
  await fs.writeFile(path.join(output, 'main-smoke.json'), JSON.stringify(result, null, 2));
  console.log(JSON.stringify(result, null, 2));
} finally { await client.close(); }
