import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { parseArgs } from 'node:util';
import { fileURLToPath } from 'node:url';

const { values } = parseArgs({ options: Object.fromEntries(
  ['electron', 'user-data', 'database', 'out'].map(key => [key, { type: 'string' }])) });
for (const name of ['electron', 'user-data', 'database', 'out'])
  if (!values[name]) throw Error('Required --' + name);
const app = fs.realpathSync(values.electron);
const source = fs.realpathSync(values['user-data']);
const db = fs.realpathSync(values.database);
const destination = path.resolve(values.out);
const storage = path.join(source, 'Local Storage');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'commlab-export-'));
const hash = file => {
  const sha = createHash('sha256');
  const fd = fs.openSync(file, 'r');
  try {
    const block = Buffer.alloc(65536);
    for (let n; (n = fs.readSync(fd, block)) > 0;) sha.update(block.subarray(0, n));
    return sha.digest('hex');
  } finally { fs.closeSync(fd); }
};

function copyClosedFolder(from, to) {
  const item = fs.lstatSync(from);
  if (item.isSymbolicLink()) throw Error('Unexpected link in profile copy.');
  if (item.isDirectory()) {
    fs.mkdirSync(to);
    for (const file of fs.readdirSync(from)) copyClosedFolder(path.join(from, file), path.join(to, file));
  } else if (item.isFile()) {
    fs.copyFileSync(from, to, fs.constants.COPYFILE_EXCL);
    if (hash(from) !== hash(to)) throw Error('Profile copy verification failed.');
  } else throw Error('Unexpected object in profile copy.');
}

async function readExport() {
  if (fs.existsSync(destination) || fs.existsSync(db + '-journal'))
    throw Error('Expected a new output directory and a clean, closed database copy.');
  const parent = fs.realpathSync(path.dirname(destination));
  if (parent === source || parent.startsWith(source + path.sep))
    throw Error('Output must be outside the Chromium source.');
  const profile = path.join(work, 'copy');
  fs.mkdirSync(profile);
  fs.writeFileSync(path.join(work, '.export-copy'), '', { flag: 'wx' });
  copyClosedFolder(storage, path.join(profile, 'Local Storage'));
  const env = { ...process.env, COMMLAB_EXPORT_TEMP: work };
  delete env.ELECTRON_RUN_AS_NODE;
  const result = spawnSync(app, [fileURLToPath(new URL('./legacy-read.cjs', import.meta.url)),
    '--user-data-dir=' + profile, '--disable-background-networking'], { cwd: work, env, windowsHide: true, stdio: 'inherit' });
  if (result.error || result.status !== 0) throw result.error ?? Error('Chromium extraction failed.');
  const keys = JSON.parse(fs.readFileSync(path.join(work, 'keys.json'), 'utf8'));
  for (const key of [keys.v1, keys.v2]) {
    if (key === null) continue;
    let array;
    try { array = JSON.parse(key); } catch { throw Error('Malformed source profile JSON. Preserve the original.'); }
    if (!Array.isArray(array)) throw Error('Expected profile arrays.');
  }
  return { keys, parent };
}

const { keys, parent } = await readExport().finally(async () => {
  // Windows can hold Chromium cache files briefly after the main process exits.
  await fs.promises.rm(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 250 });
});

const stage = fs.mkdtempSync(path.join(parent, '.incomplete-export-'));
  try {
    function verifiedCopy(suffix) {
      const file = db + suffix;
      const target = path.join(stage, 'plc-test-studio.db' + suffix);
      const digest = hash(file);
      fs.copyFileSync(file, target, fs.constants.COPYFILE_EXCL);
      if (hash(target) !== digest || hash(file) !== digest) throw Error('Database copy verification failed.');
      return digest;
    }
    const databaseSha256 = verifiedCopy('');
    const walSha256 = fs.existsSync(db + '-wal') ? verifiedCopy('-wal') : null;
    if (hash(db) !== databaseSha256 || fs.existsSync(db + '-wal') !== (walSha256 !== null) ||
        (walSha256 && hash(db + '-wal') !== walSha256) || fs.existsSync(db + '-journal'))
      throw Error('Database changed during export. Stop CommTest and retry on a fresh copy.');
    const exported = JSON.stringify({ schemaVersion: 1, ...keys, databaseSha256, walSha256 });
    fs.writeFileSync(path.join(stage, 'commtest.json'), exported, { flag: 'wx' });
    if (fs.readFileSync(path.join(stage, 'commtest.json'), 'utf8') !== exported) throw Error('Export verification failed.');
    fs.renameSync(stage, destination);
    console.log('Exported file origin. Keys present:', ['v1', 'v2'].filter(key => keys[key] !== null).join(', '));
  } finally {
    if (fs.existsSync(stage)) await fs.promises.rm(stage, { recursive: true, force: true });
  }
