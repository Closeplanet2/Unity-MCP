import path from 'node:path';
import { projectRoot } from './bridge.js';
import { installSkills } from './skills.js';

try {
  const project = await projectRoot(process.argv[2] ?? '.');
  const destination = path.resolve(process.argv[3] ?? path.join(project, '.agents', 'skills'));
  console.log(JSON.stringify(await installSkills(project, destination), null, 2));
} catch (error) { console.error(error.message); process.exitCode = 1; }
