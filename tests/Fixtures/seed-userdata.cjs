// Test-only writer for an empty synthetic profile. Never run against an existing directory.
const fs = require('node:fs');
const path = require('node:path');
const { app, BrowserWindow, session } = require('electron');
const root = process.env.COMMLAB_FIXTURE_DIR;
const profile = root && path.join(root, 'chromium');
if (!root || !fs.existsSync(path.join(root, '.fixture')) || !fs.existsSync(path.join(root, 'seed.json')) ||
    app.commandLine.getSwitchValue('user-data-dir') !== profile || fs.existsSync(path.join(profile, 'Local Storage')))
  throw Error('New isolated Chromium profile required.');
const raw = fs.readFileSync(path.join(root, 'seed.json'), 'utf8');
const profiles = JSON.parse(raw);
if (!profiles.length || profiles.some(p => p.host !== '127.0.0.1' || p.protocol !== 'Modbus TCP'))
  throw Error('Only loopback fixtures are allowed.');
app.setPath('userData', profile);
app.setPath('sessionData', profile);
app.disableHardwareAcceleration();
app.whenReady().then(async () => {
  session.defaultSession.webRequest.onBeforeRequest({ urls: ['http://*/*', 'https://*/*'] }, (_, f) => f({ cancel: true }));
  const win = new BrowserWindow({ show: false, webPreferences: { sandbox: true, nodeIntegration: false, contextIsolation: true } });
  const page = path.join(root, 'seed.html');
  fs.writeFileSync(page, '<!doctype html><title>Isolated lab sample</title>', { flag: 'wx' });
  await win.loadFile(page);
  const wc = win.webContents;
  if (await wc.executeJavaScript('localStorage.length !== 0 || location.origin !== "file://"'))
    throw Error('Unexpected storage state');
  await wc.executeJavaScript('localStorage.setItem("dbi_onboarding_completed","true");' +
    'localStorage.setItem("plc-test-studio.profiles.v2",' + JSON.stringify(raw) + ')');
  if (await wc.executeJavaScript('localStorage.getItem("plc-test-studio.profiles.v2")') !== raw)
    throw Error('Seed bytes differ');
  session.defaultSession.flushStorageData();
  fs.writeFileSync(path.join(root, 'seeded'), 'file://', { flag: 'wx' });
  win.destroy();
  app.quit();
}).catch(error => { console.error(error.message); app.exit(1); });
