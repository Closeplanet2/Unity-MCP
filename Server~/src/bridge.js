import fs from 'node:fs/promises';
import path from 'node:path';
import net from 'node:net';
import { randomUUID } from 'node:crypto';

export class BridgeError extends Error {
  constructor(code, message, operationId) { super(message); this.code = code; this.operationId = operationId; }
}
export const operationId = () => randomUUID().replaceAll('-', '');
const clientIdentity = { clientId: operationId(), clientName: 'UnityMCP', clientProcessId: process.pid };
export function identifyClient(name) { clientIdentity.clientName = String(name || 'UnityMCP').replace(/[\r\n\t]/g, ' ').slice(0, 120); }
export const samePath = (a, b) => {
  const normalize = value => path.resolve(value).replaceAll('\\', '/').replace(/\/$/, '');
  return process.platform === 'win32' ? normalize(a).toLowerCase() === normalize(b).toLowerCase() : normalize(a) === normalize(b);
};

export async function projectRoot(value) {
  const root = await fs.realpath(path.resolve(value));
  await fs.access(path.join(root, 'ProjectSettings', 'ProjectVersion.txt'));
  return root;
}

export async function readDescriptor(project) {
  try {
    const file = path.join(project, 'Library', 'UnityMCP', 'editor.json');
    if ((await fs.stat(file)).size > 16384) throw new Error('Oversized endpoint descriptor.');
    const descriptor = JSON.parse(await fs.readFile(file, 'utf8'));
    if (!samePath(descriptor.project, project)) throw new BridgeError('PROJECT_MISMATCH', 'Endpoint belongs to a different project.');
    if (descriptor.protocol !== 1) throw new BridgeError('VERSION_MISMATCH', 'Expected bridge protocol 1.');
    if (!Number.isInteger(descriptor.port) || descriptor.port < 1 || descriptor.port > 65535 ||
        !/^[a-f0-9]{64}$/.test(descriptor.token) || !/^[a-f0-9]{32}$/.test(descriptor.generation) ||
        !Number.isInteger(descriptor.processId)) throw new Error('Invalid endpoint descriptor.');
    return descriptor;
  } catch (error) {
    if (error instanceof BridgeError) throw error;
    throw new BridgeError('EDITOR_OFFLINE', error.code === 'ENOENT'
      ? 'No UnityMCP endpoint. Open this project in Unity with the bridge installed.' : `Cannot read endpoint: ${error.message}`);
  }
}

/** Each exchange owns and closes its socket and timer. Never replays an ambiguous submit. */
export async function exchange(project, method, params = {}, { timeout = 2500, signal } = {}) {
  const descriptor = await readDescriptor(project);
  if (signal?.aborted) throw new BridgeError('CANCELLED', 'Request cancelled before dispatch.');
  const message = JSON.stringify({ ...params, ...clientIdentity, protocol: 1, project, generation: descriptor.generation, token: descriptor.token, method }) + '\n';
  if (Buffer.byteLength(message) > 65536) throw new BridgeError('PAYLOAD_TOO_LARGE', 'Bridge requests are limited to 64 KiB.');
  return new Promise((resolve, reject) => {
    let settled = false, sent = false, size = 0;
    const chunks = [];
    const socket = new net.Socket();
    const finish = (error, value) => {
      if (settled) return;
      settled = true; clearTimeout(timer); signal?.removeEventListener('abort', abort); socket.destroy();
      if (error) reject(error); else resolve(value);
    };
    const failure = (code, message) => finish(new BridgeError(method === 'submit' && sent ? 'OUTCOME_UNKNOWN' : code,
      message, method === 'submit' ? params.operationId : undefined));
    const abort = () => failure('CANCELLED', 'Request cancelled; query the operation receipt if dispatch began.');
    const timer = setTimeout(() => failure('EDITOR_UNRESPONSIVE', 'Bridge response deadline exceeded.'), timeout);
    signal?.addEventListener('abort', abort, { once: true });
    socket.on('error', error => failure('EDITOR_OFFLINE', `Bridge connection failed: ${error.code ?? error.message}`));
    socket.on('close', () => { if (!settled) failure('CONNECTION_LOST', 'Bridge closed before returning a complete response.'); });
    socket.on('data', chunk => {
      size += chunk.length;
      if (size > 2 * 1024 * 1024) return failure('PAYLOAD_TOO_LARGE', 'Bridge response exceeded 2 MiB.');
      chunks.push(chunk);
      if (!chunk.includes(10)) return;
      try {
        const response = JSON.parse(Buffer.concat(chunks).toString('utf8').split('\n')[0]);
        if (response.ok !== true) {
          if (!response.error?.code) throw new Error('Invalid error envelope.');
          return finish(new BridgeError(response.error.code, response.error.message, params.operationId));
        }
        if (method === 'health' && (!samePath(response.value.project, project) ||
            response.value.generation !== descriptor.generation || response.value.processId !== descriptor.processId))
          return finish(new BridgeError('PROJECT_MISMATCH', 'Editor handshake does not match the endpoint descriptor.'));
        finish(null, response.value);
      } catch (error) { failure('INVALID_RESPONSE', `Invalid bridge response: ${error.message}`); }
    });
    socket.connect(descriptor.port, '127.0.0.1', () => { sent = true; socket.write(message); });
  });
}

export async function health(project, options) {
  try {
    const value = await exchange(project, 'health', {}, options);
    const responsive = Date.now() - value.heartbeatAt < 10000;
    return { ...value, responsive, state: !responsive && value.state === 'ready' ? 'unresponsive' : value.state,
      selectedProject: project, connected: true };
  } catch (error) {
    return { selectedProject: project, connected: false, state: 'offline', error: { code: error.code ?? 'BRIDGE_ERROR', message: error.message } };
  }
}

/** Discovery is bounded to explicit roots and their immediate children; never selects another project. */
export async function discoverProjects(selected, roots = []) {
  selected = await projectRoot(selected);
  const candidates = new Set([selected]);
  for (const root of roots) {
    candidates.add(path.resolve(root));
    const children = await fs.readdir(root, { withFileTypes: true }).catch(() => []);
    for (const child of children.slice(0, 256)) if (child.isDirectory()) candidates.add(path.join(root, child.name));
  }
  const found = new Map();
  for (const candidate of candidates) {
    try {
      const project = await projectRoot(candidate);
      const key = process.platform === 'win32' ? project.toLowerCase() : project;
      if (found.has(key)) continue;
      let endpoint;
      try {
        const descriptor = await readDescriptor(project);
        endpoint = { lastAdvertisedState: descriptor.state, heartbeatAt: descriptor.heartbeatAt,
          fresh: Date.now() - descriptor.heartbeatAt < 10000, generation: descriptor.generation, processId: descriptor.processId };
      } catch (error) { endpoint = { error: error.code }; }
      found.set(key, { project, selected: samePath(project, selected), endpoint });
    } catch { /* Not a Unity project. */ }
  }
  return { selectedProject: selected, projects: [...found.values()] };
}
