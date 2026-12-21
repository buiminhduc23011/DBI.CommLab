import { spawn, spawnSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';
import path from 'node:path';

// Allow the desktop smoke's 20s startup, 20s renderer check and a 10s clean shutdown.
// Use one process-level deadline, including navigation and JavaScript execution.
export function runChild(file, args, { cwd, env = process.env, seconds = Number(env.COMMLAB_ELECTRON_SECONDS ?? 50) }) {
  if (!Number.isInteger(seconds) || seconds <= 0 || seconds * 1000 > 2 ** 31 - 1)
    throw Error('Invalid COMMLAB_ELECTRON_SECONDS.');
  if (process.platform !== 'win32') throw Error('Expected Windows x64.');
  const start = performance.now();
  const child = spawn(file, args, { cwd, env, windowsHide: true, stdio: 'inherit' });
  return new Promise((resolve, reject) => {
    let timeout;
    const deadline = setTimeout(() => {
      if (!child.pid || child.exitCode !== null || child.signalCode !== null) return;
      timeout = Error('Owned process timed out after ' + seconds + ' seconds.');
      const result = spawnSync(path.join(process.env.SystemRoot, 'System32', 'taskkill.exe'),
        ['/PID', String(child.pid), '/T', '/F'], { windowsHide: true, stdio: 'ignore' });
      if (result.status !== 0) {
        child.kill();
        timeout = Error('Owned process timed out. Verify shutdown of its children before retrying.');
      }
    }, seconds * 1000);
    child.on('error', error => { clearTimeout(deadline); reject(error); });
    child.on('close', code => {
      clearTimeout(deadline);
      console.log('Owned helper elapsed', Math.round(performance.now() - start), 'ms');
      if (timeout) reject(timeout);
      else if (code !== 0) reject(Error('Owned process exit ' + code));
      else resolve();
    });
  });
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
  const [, , electron, renderer, mode] = process.argv;
  const cwd = process.env.COMMLAB_FIXTURE_DIR;
  if (!cwd || !['--seed', '--verify-rollback', '--negative-control'].includes(mode))
    throw Error('Isolated renderer fixture and mode required.');
  await runChild(electron, [renderer, mode, '--user-data-dir=' + path.join(cwd, 'isolated'),
    '--disable-background-networking'], { cwd });
}
