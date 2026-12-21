// Test fixture only. Run a renderer built from the 1.x tag, with a throwaway Chromium profile.
const { app, BrowserWindow, session } = require('electron');
const fs = require('node:fs');
const path = require('node:path');
const root = process.env.COMMLAB_FIXTURE_DIR;
if (!root || !fs.existsSync(path.join(root, '.fixture'))) throw Error('No isolated Chromium fixture.');
const rollback = process.argv.includes('--verify-rollback');
const data = rollback ? fs.mkdtempSync(path.join(root, 'rollback-chromium-')) : path.join(root, 'first-chromium');
if (!rollback) fs.mkdirSync(data);
app.setPath('userData', data);
app.setPath('sessionData', data);
app.disableHardwareAcceleration();
app.whenReady().then(async () => {
  session.defaultSession.webRequest.onBeforeRequest({ urls: ['http://*/*', 'https://*/*'] },
    (_, done) => done({ cancel: true }));
  const window = new BrowserWindow({ show: false, width: 1280, height: 800,
    webPreferences: { sandbox: true, contextIsolation: true, nodeIntegration: false, backgroundThrottling: false } });
  const wc = window.webContents;
  const first = path.join(root, 'empty.html');
  if (!rollback) fs.writeFileSync(first, '<!doctype html><title>Isolated fixture</title>', { flag: 'wx' });
  await window.loadFile(first);
  const read = 'localStorage.getItem("plc-test-studio.profiles.v2")';
  if (await wc.executeJavaScript(read) !== null) throw Error('Profile is not fresh.');
  await wc.executeJavaScript('localStorage.setItem("dbi_onboarding_completed", "true")');
  if (rollback) {
    const restored = fs.readFileSync(path.join(root, 'rollback.path'), 'utf8');
    const { v1, v2 } = JSON.parse(fs.readFileSync(path.join(restored, 'commtest.json'), 'utf8'));
    for (const [key, raw] of Object.entries({ v1, v2 })) {
      if (raw != null) await wc.executeJavaScript('localStorage.setItem("plc-test-studio.profiles.' + key + '",' + JSON.stringify(raw) + ')');
    }
    if (await wc.executeJavaScript(read) !== fs.readFileSync(path.join(root, 'expected-v2.json'), 'utf8')) throw Error('Restored string mismatch.');
    const compatible = fs.readFileSync(path.join(restored, 'profiles-v2-compatible.json'), 'utf8');
    await wc.executeJavaScript('localStorage.setItem("plc-test-studio.profiles.v2",' + JSON.stringify(compatible) + ')');
  }
  await window.loadFile(path.join(root, 'frontend', 'dist', 'index.html'));
  const ready = await wc.executeJavaScript('new Promise(resolve => { const until=Date.now()+20000; function wait() { ' +
    'if (document.querySelector(".anticon-save") && document.querySelector("#tour-start-engine")) return resolve(true); ' +
    'if(Date.now()>until) return resolve(false); setTimeout(wait,50); } wait(); })');
  if (!ready) throw Error('CommTest 1.x did not render Save and Start.');
  if (!rollback) {
    await wc.executeJavaScript('document.querySelector(".anticon-save").closest("button").click()');
    const raw = await wc.executeJavaScript(read);
    if (typeof raw !== 'string' || JSON.parse(raw)[0].watchTables[0].registers[0].address !== '00001')
      throw Error('1.x Save did not preserve fixture coil.');
    fs.writeFileSync(path.join(root, 'expected-v2.json'), raw, { flag: 'wx' });
  } else {
    const rendered = await wc.executeJavaScript('new Promise(resolve => { const until=Date.now()+20000; function wait() {' +
      'const fields = Array.from(document.querySelectorAll("input"), input => input.value); ' +
      'if (fields.includes("Motor_Run") && fields.includes("Line_Speed") || Date.now()>until) return resolve(fields);' +
      'setTimeout(wait,50); } wait(); })');
    if (!rendered.includes('Line_Speed') || !rendered.includes('Motor_Run')) throw Error('Restored 1.x tags not visible.');
    if (!rendered.includes('00001') || !rendered.includes('40001')) throw Error('1.x displayed the wrong address.');
    console.log('1.x displayed address fields after its normalization:', rendered.filter(s => /^\d{5}$/.test(s)).join(','));
  }
  console.log('1.x fixture', rollback ? 'rollback read' : 'Save', await wc.executeJavaScript('location.origin'),
    'own userData:', app.getPath('userData') === data);
  session.defaultSession.flushStorageData();
  window.destroy();
  app.quit();
}).catch(e => { console.error(e.message); app.exit(1); });
