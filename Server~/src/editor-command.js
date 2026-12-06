// Small JSON-only helper for the Unity window. Reuses the server's skill discovery and installer.
import { projectRoot } from './bridge.js';
import { inspectSkills, installSkills } from './skills.js';
import path from 'node:path';
try {
  const [command, selected] = process.argv.slice(2);
  const project = await projectRoot(selected);
  if (command === 'install-skills') await installSkills(project, path.join(project, '.agents', 'skills'));
  else if (command !== 'skills') throw new Error('Unknown editor command.');
  process.stdout.write(JSON.stringify(await inspectSkills(project)));
} catch (error) { process.stderr.write(error.message + '\n'); process.exitCode = 1; }
