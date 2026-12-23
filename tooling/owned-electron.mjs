import { spawn } from 'node:child_process';
import { pathToFileURL, fileURLToPath } from 'node:url';
import path from 'node:path';

// Allow the desktop smoke's 20s startup, 20s renderer check and a 10s clean shutdown.
// Use one process-level deadline, including navigation and JavaScript execution.
export function runChild(file, args, { cwd, env = process.env, seconds = Number(env.COMMLAB_ELECTRON_SECONDS ?? 50) }) {
  if (!Number.isInteger(seconds) || seconds <= 0 || seconds * 1000 > 2 ** 31 - 1)
    throw Error('Invalid COMMLAB_ELECTRON_SECONDS.');
  if (process.platform !== 'win32') throw Error('Expected Windows x64.');
  const start = performance.now();
  // Quote each Windows argument including trailing backslashes, without invoking a command shell.
  const quote = input => '"' + input.replace(/(\\*)"/g, '$1$1\\"').replace(/(\\+)$/, '$1$1') + '"';
  const job = JSON.stringify({ file, cwd, command: [file, ...args].map(quote).join(' '), milliseconds: seconds * 1000 });
  const supervisor = path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
  const child = spawn(supervisor, ['-NoProfile', '-NonInteractive', '-File',
    fileURLToPath(new URL('./Invoke-OwnedProcess.ps1', import.meta.url))],
    { cwd, env: { ...env, COMMLAB_OWNED_PROCESS: job }, windowsHide: true, stdio: ['ignore', 'pipe', 'inherit'] });
  let result = '';
  child.stdout.setEncoding('utf8');
  child.stdout.on('data', data => { result += data; });
  return new Promise((resolve, reject) => {
    child.on('error', reject);
    child.on('close', code => {
      console.log('Owned helper elapsed', Math.round(performance.now() - start), 'ms');
      const status = /COMMLAB_RESULT (timeout|exit \d+)\s*$/.exec(result)?.[1];
      if (code !== 0 || !status) reject(Error('Owned process supervisor failed.'));
      else if (status === 'timeout') reject(Error('Owned process timed out after ' + seconds + ' seconds.'));
      else if (status !== 'exit 0') reject(Error('Owned process ' + status));
      else resolve();
    });
  });
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
  const [, , electron, renderer, mode] = process.argv;
  const cwd = process.env.COMMLAB_FIXTURE_DIR;
  if (!cwd || !['--seed', '--verify-rollback', '--negative-control', '--density'].includes(mode))
    throw Error('Isolated renderer fixture and mode required.');
  await runChild(electron, [renderer, mode, '--user-data-dir=' + path.join(cwd, 'isolated'),
    '--disable-background-networking'], { cwd });
}
