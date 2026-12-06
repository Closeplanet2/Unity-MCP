import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import { projectRoot } from './bridge.js';
import { createServer } from './server.js';

const args = process.argv.slice(2);
let selected;
const roots = [];
for (let index = 0; index < args.length; index++) {
  if (args[index] === '--project' && args[index + 1]) selected = args[++index];
  else if (args[index] === '--discover-root' && args[index + 1]) roots.push(args[++index]);
  else { process.stderr.write(`Unknown or incomplete argument: ${args[index]}\n`); process.exit(2); }
}
if (!selected) { process.stderr.write('Usage: node src/index.js --project <Unity project> [--discover-root <parent folder>]\n'); process.exit(2); }
try {
  const project = await projectRoot(selected);
  const host = createServer(project, roots);
  await host.server.connect(new StdioServerTransport());
  host.startPolling();
  let closing = false;
  const close = async () => { if (closing) return; closing = true; await host.close(); process.exit(0); };
  process.stdin.on('end', close);
  process.on('SIGINT', close); process.on('SIGTERM', close);
} catch (error) { process.stderr.write(`UnityMCP: ${error.message}\n`); process.exitCode = 1; }
