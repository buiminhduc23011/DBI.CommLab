import assert from 'node:assert/strict';
import { test } from 'node:test';
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { runChild } from '../../tooling/owned-electron.mjs';

test('normal close, refusal and process tree timeout', async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'commlab-child-'));
  try {
    await runChild(process.execPath, ['-e', 'process.exit(0)'], { cwd: root });
    await assert.rejects(runChild(process.execPath, ['-e', 'process.exit(2)'], { cwd: root }), /exit 2/);
    await assert.rejects(runChild(process.execPath, ['-e', 'process.exit(124)'], { cwd: root }), /exit 124/);
    const hang = 'const fs = require("node:fs"); const child = require("node:child_process").spawn(' +
      'process.execPath, ["-e","setInterval(() => {}, 60000)"], { windowsHide: true }); ' +
      'fs.writeFileSync("child.pid", String(child.pid));setInterval(() => {}, 60000)';
    await assert.rejects(runChild(process.execPath, ['-e', hang], { cwd: root, seconds: 2 }), /timed out/);
    const pid = Number(fs.readFileSync(path.join(root, 'child.pid'), 'utf8'));
    assert.throws(() => process.kill(pid, 0), { code: 'ESRCH' });
    const orphan = hang.replace('setInterval(() => {}, 60000)"], { windowsHide: true }',
      'setTimeout(() => {}, 5000)"], { windowsHide: true, detached: true, stdio: "ignore" }')
      .replace(';setInterval(() => {}, 60000)', ';setTimeout(() => process.exit(2), 500)');
    await assert.rejects(runChild(process.execPath, ['-e', orphan], { cwd: root }), /exit 2/);
    const earlyChild = Number(fs.readFileSync(path.join(root, 'child.pid'), 'utf8'));
    assert.notEqual(earlyChild, pid);
    assert.throws(() => process.kill(earlyChild, 0), { code: 'ESRCH' });
    assert.equal(fs.readdirSync(root).length, 1);
  } finally {
    await fs.promises.rm(root, { recursive: true });
  }
});
