import { Server } from '@modelcontextprotocol/sdk/server/index.js';
import { CallToolRequestSchema, ListToolsRequestSchema, ListResourcesRequestSchema, ReadResourceRequestSchema } from '@modelcontextprotocol/sdk/types.js';
import Ajv from 'ajv';
import { BridgeError, exchange, health, discoverProjects, operationId, identifyClient } from './bridge.js';
import { discoverSkills } from './skills.js';

const empty = { type: 'object', properties: {}, additionalProperties: false };
const idSchema = { type: 'object', properties: { operationId: { type: 'string', pattern: '^[a-f0-9]{32}$' } }, required: ['operationId'], additionalProperties: false };
const builtins = [
  ['unity_mcp_health', 'Check the explicitly selected project, editor identity and main-thread readiness. Works when Unity is offline.', empty],
  ['unity_mcp_list_projects', 'Discover Unity projects under configured roots. Does not switch the selected project; advertised endpoints are not proof of health.', empty],
  ['unity_mcp_list_modules', 'List installed library tools, module versions, registration errors and connection status.', empty],
  ['unity_mcp_get_operation', 'Read a retained operation receipt after a timeout, disconnect or long-running tool call. Never assume an unknown operation did not execute.', idSchema],
  ['unity_mcp_cancel_operation', 'Cancel a queued operation. Running synchronous Unity operations cannot be interrupted; inspect cancellationApplied.', idSchema],
].map(([name, description, inputSchema]) => ({ name, description, inputSchema, annotations: { readOnlyHint: name !== 'unity_mcp_cancel_operation', destructiveHint: false, openWorldHint: false } }));

export function createServer(project, roots = [], { pollInterval = 2000 } = {}) {
  const server = new Server({ name: 'UnityMCP', version: '0.1.0' }, { capabilities: { tools: { listChanged: true }, resources: {} } });
  server.oninitialized = () => identifyClient(server.getClientVersion()?.name);
  const ajv = new Ajv({ strict: false, allErrors: true, validateFormats: false });
  const builtValidators = new Map(builtins.map(tool => [tool.name, ajv.compile(tool.inputSchema)]));
  let catalog = { modules: [], errors: [] }, moduleTools = [], validators = new Map(), lastHealth;
  let refreshing, timer, closing = false;

  async function refresh() {
    if (refreshing) return refreshing;
    refreshing = (async () => {
      lastHealth = await health(project);
      if (!lastHealth.connected) return; // Keep known tool names during a reload, but calls still check readiness.
      try {
        const next = await exchange(project, 'catalog');
        if (!Array.isArray(next.modules) || !Array.isArray(next.errors)) throw new Error('Invalid module catalog.');
        const tools = [], valid = new Map(), errors = [...next.errors];
        for (const module of next.modules) {
          const batch = [];
          try {
            for (const tool of module.tools) {
              if (!new RegExp(`^unity_${module.id}_[a-z0-9_]+$`).test(tool.name) || builtValidators.has(tool.name) || valid.has(tool.name) || batch.some(item => item.tool.name === tool.name))
                throw new Error('Invalid or duplicate tool name.');
              batch.push({ tool, validate: ajv.compile(tool.inputSchema) });
            }
            for (const { tool, validate } of batch) { tools.push(tool); valid.set(tool.name, validate); }
          } catch (error) { errors.push(`${module.id}: ${error.message}`); }
        }
        const changed = JSON.stringify(tools) !== JSON.stringify(moduleTools);
        moduleTools = tools; validators = valid; catalog = { ...next, errors };
        if (changed) await server.notification({ method: 'notifications/tools/list_changed' }).catch(() => {});
      } catch (error) { lastHealth = { ...lastHealth, catalogError: error.message }; }
    })().finally(() => { refreshing = undefined; });
    return refreshing;
  }

  server.setRequestHandler(ListToolsRequestSchema, async () => {
    await refresh();
    return { tools: [...builtins, ...moduleTools.map(({ allowPlayMode, ...tool }) => tool)] };
  });
  server.setRequestHandler(CallToolRequestSchema, async (request, extra) => {
    const name = request.params.name, args = request.params.arguments ?? {};
    try {
      if (!builtValidators.has(name)) await refresh();
      const validate = builtValidators.get(name) ?? validators.get(name);
      if (!validate) throw new BridgeError('UNKNOWN_TOOL', `Tool is not currently registered: ${name}`);
      if (!validate(args)) throw new BridgeError('INVALID_ARGUMENT', ajv.errorsText(validate.errors));
      let value;
      const options = { signal: extra.signal };
      switch (name) {
        case 'unity_mcp_health': value = await health(project, options); break;
        case 'unity_mcp_list_projects': value = await discoverProjects(project, roots); break;
        case 'unity_mcp_list_modules': await refresh(); value = { ...catalog, health: lastHealth }; break;
        case 'unity_mcp_get_operation': value = await exchange(project, 'operation', args, options); break;
        case 'unity_mcp_cancel_operation': value = await exchange(project, 'cancel', args, options); break;
        default: {
          const state = await health(project, options);
          if (!state.connected || !state.responsive || state.state !== 'ready') throw new BridgeError(state.error?.code ?? 'EDITOR_BUSY', state.error?.message ?? 'Editor is not ready.');
          const id = operationId();
          value = await exchange(project, 'submit', { operationId: id, tool: name, arguments: args, deadline: Date.now() + 120000 }, options);
          // Always return the durable receipt promptly. The agent explicitly polls long jobs.
          value = { ...value, selectedProject: project, nextStep: 'Use unity_mcp_get_operation with this id until terminal. Do not repeat the original tool to poll.' };
        }
      }
      return { content: [{ type: 'text', text: JSON.stringify(value) }], structuredContent: value,
        isError: ['failed', 'unknown'].includes(value.state) };
    } catch (error) {
      const value = { error: { code: error.code ?? 'INTERNAL_ERROR', message: error.message }, ...(error.operationId ? { operationId: error.operationId } : {}) };
      return { isError: true, content: [{ type: 'text', text: JSON.stringify(value) }], structuredContent: value };
    }
  });
  server.setRequestHandler(ListResourcesRequestSchema, async () => ({ resources: (await discoverSkills(project)).map(skill => ({ uri: skill.uri, name: skill.name, description: 'Library-owned agent skill; reading this resource does not install it.', mimeType: 'text/markdown' })) }));
  server.setRequestHandler(ReadResourceRequestSchema, async request => {
    const skill = (await discoverSkills(project)).find(item => item.uri === request.params.uri);
    if (!skill) throw new Error('Unknown skill resource.');
    return { contents: [{ uri: skill.uri, mimeType: 'text/markdown', text: skill.text }] };
  });
  return {
    server, refresh,
    startPolling() {
      const poll = async () => { if (closing) return; await refresh(); if (!closing) { timer = setTimeout(poll, pollInterval); timer.unref(); } };
      void poll();
    },
    async close() { closing = true; clearTimeout(timer); await refreshing; await server.close(); },
  };
}
