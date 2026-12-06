import fs from 'node:fs/promises';
import path from 'node:path';
import { createHash } from 'node:crypto';

const within = (root, file) => { const relative = path.relative(root, file); return relative !== '..' && !relative.startsWith(`..${path.sep}`) && !path.isAbsolute(relative); };
export const hashText = text => createHash('sha256').update(text).digest('hex');

/** Shared skill discovery plus local installation state for the Unity Editor window. */
export async function inspectSkills(project) {
  const skills = await discoverSkills(project);
  const destination = path.join(project, '.agents', 'skills');
  let receipt = {};
  try { receipt = JSON.parse(await fs.readFile(path.join(destination, '.unity-mcp-skills.json'), 'utf8')); }
  catch (error) { if (error.code !== 'ENOENT') throw error; }
  const inspected = [];
  for (const skill of skills) {
    const installedFile = path.join(destination, skill.name, 'SKILL.md');
    let installedHash;
    try { installedHash = hashText(await fs.readFile(installedFile, 'utf8')); }
    catch (error) { if (error.code !== 'ENOENT') throw error; }
    inspected.push({ ...skill, installedFile, installedState: installedHash === undefined ? 'Not installed' :
      installedHash === skill.hash ? 'Up to date' : installedHash === receipt[skill.name]?.hash ? 'Update available' : 'Local edits / unmanaged' });
  }
  // Project-local third-party skills are previews only; our installer must never own or overwrite them.
  const folders = await fs.readdir(destination, { withFileTypes: true }).catch(error => {
    if (error.code === 'ENOENT') return []; throw error;
  });
  for (const folder of folders.sort((a, b) => a.name.localeCompare(b.name)).slice(0, 256)) {
    if (!folder.isDirectory() || inspected.some(skill => skill.name === folder.name)) continue;
    const file = path.join(destination, folder.name, 'SKILL.md');
    try {
      if ((await fs.lstat(file)).isSymbolicLink() || (await fs.stat(file)).size > 65536) continue;
      const text = await fs.readFile(file, 'utf8');
      const name = /^name:\s*([a-z0-9-]+)\s*$/m.exec(text)?.[1];
      if (!text.startsWith('---') || name !== folder.name) continue;
      inspected.push({ name, text, file, package: 'Project-local skill', version: '',
        installedFile: file, installedState: 'Installed locally', sourceKind: 'local' });
    } catch (error) { if (error.code !== 'ENOENT') throw error; }
  }
  return { skills: inspected, destination, stale: Object.keys(receipt).filter(name => !skills.some(skill => skill.name === name)) };
}

/** Skills are explicitly declared by package.json, never inferred from arbitrary project Markdown. */
export async function discoverSkills(project) {
  const found = new Map();
  const packageNames = new Set();
  for (const directory of ['Assets', 'Packages', 'Library/PackageCache']) {
    const base = path.join(project, directory);
    const folders = await fs.readdir(base, { withFileTypes: true }).catch(() => []);
    for (const folder of folders.sort((a, b) => a.name.localeCompare(b.name))) {
      if (!folder.isDirectory()) continue;
      const root = await fs.realpath(path.join(base, folder.name));
      let manifest;
      try { manifest = JSON.parse(await fs.readFile(path.join(root, 'package.json'), 'utf8')); } catch { continue; }
      if (!manifest.unityMcp?.skills || packageNames.has(manifest.name)) continue;
      packageNames.add(manifest.name);
      if (!Array.isArray(manifest.unityMcp.skills)) throw new Error(`Invalid skills manifest in ${manifest.name}`);
      for (const relative of manifest.unityMcp.skills) {
        if (typeof relative !== 'string') throw new Error('Skill path must be a string.');
        const file = await fs.realpath(path.resolve(root, relative, 'SKILL.md'));
        if (!within(root, file)) throw new Error(`Skill path escapes package: ${manifest.name}`);
        if ((await fs.stat(file)).size > 65536) throw new Error(`Skill exceeds 64 KiB: ${file}`);
        const text = await fs.readFile(file, 'utf8');
        const name = /^name:\s*([a-z0-9-]+)\s*$/m.exec(text)?.[1];
        if (!text.startsWith('---') || !name || !/^description:\s*\S+/m.test(text)) throw new Error(`Invalid skill metadata: ${file}`);
        if (found.has(name)) throw new Error(`Duplicate skill name: ${name}`);
        found.set(name, { name, text, file, package: manifest.name, version: manifest.version,
          uri: `unity://skills/${name}`, hash: hashText(text) });
      }
    }
  }
  return [...found.values()];
}

/** Only self-contained skills are installed in v0.1. Edited/unowned destinations are never overwritten. */
export async function installSkills(project, destination) {
  const skills = await discoverSkills(project);
  await fs.mkdir(destination, { recursive: true });
  destination = await fs.realpath(destination);
  const receiptPath = path.join(destination, '.unity-mcp-skills.json');
  let prior = {};
  try { prior = JSON.parse(await fs.readFile(receiptPath, 'utf8')); } catch (error) { if (error.code !== 'ENOENT') throw error; }
  const plans = [];
  for (const skill of skills) {
    const folder = path.join(destination, skill.name);
    try { if ((await fs.lstat(folder)).isSymbolicLink()) throw new Error(`Refusing linked destination: ${folder}`); }
    catch (error) { if (error.code !== 'ENOENT') throw error; }
    const file = path.join(folder, 'SKILL.md');
    let existing;
    try { existing = await fs.readFile(file, 'utf8'); } catch (error) { if (error.code !== 'ENOENT') throw error; }
    if (existing !== undefined && hashText(existing) !== prior[skill.name]?.hash && existing !== skill.text)
      throw new Error(`Skill is user-owned or edited: ${skill.name}. Resolve it before installation.`);
    if (existing !== undefined && (await fs.lstat(file)).isSymbolicLink()) throw new Error(`Refusing linked file: ${file}`);
    plans.push({ skill, folder, file });
  }
  const receipt = { ...prior };
  for (const { skill, folder, file } of plans) {
    await fs.mkdir(folder, { recursive: true });
    await fs.writeFile(file + '.tmp', skill.text, { flag: 'wx' });
    await fs.rename(file + '.tmp', file);
    receipt[skill.name] = { hash: skill.hash, package: skill.package, version: skill.version };
  }
  await fs.writeFile(receiptPath + '.tmp', JSON.stringify(receipt, null, 2), { flag: 'wx' });
  await fs.rename(receiptPath + '.tmp', receiptPath);
  return { installed: skills.map(skill => skill.name), stale: Object.keys(prior).filter(name => !skills.some(skill => skill.name === name)) };
}
