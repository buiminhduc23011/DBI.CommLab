// Launched only by legacy-export.mjs with an isolated working copy.
const fs = require('node:fs');
const path = require('node:path');
const { app, BrowserWindow, session } = require('electron');
const work = process.env.COMMLAB_EXPORT_TEMP;
if (!work || !fs.existsSync(path.join(work, '.export-copy'))) throw Error('Isolated copy required.');
const profile = path.join(work, 'copy');
app.setPath('userData', profile);
app.setPath('sessionData', profile);
app.disableHardwareAcceleration();
app.whenReady().then(async () => {
  session.defaultSession.webRequest.onBeforeRequest({ urls: ['http://*/*', 'https://*/*'] },
    (_, done) => done({ cancel: true }));
  const window = new BrowserWindow({ show: false, webPreferences: {
    sandbox: true, nodeIntegration: false, contextIsolation: true, webSecurity: true
  } });
  // A blank local document reads the same packaged file origin without running old shell code.
  const html = path.join(work, 'read.html');
  fs.writeFileSync(html, '<!doctype html><title>CommTest profile export</title>', { flag: 'wx' });
  await window.loadFile(html);
  const snapshot = await window.webContents.executeJavaScript('({origin: location.origin, ' +
    'v1: localStorage.getItem("plc-test-studio.profiles.v1"), v2: localStorage.getItem("plc-test-studio.profiles.v2")})');
  if (snapshot.origin !== 'file://' || (snapshot.v1 === null && snapshot.v2 === null))
    throw Error('No CommTest profile keys at the packaged file origin.');
  fs.writeFileSync(path.join(work, 'keys.json'), JSON.stringify(snapshot), { flag: 'wx' });
  window.destroy();
  app.quit();
}).catch(e => { console.error(e.message); app.exit(1); });
