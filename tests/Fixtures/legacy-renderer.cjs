// Test fixture only. Run a renderer built from the 1.x tag, with a throwaway Chromium profile.
const { app, BrowserWindow, session } = require('electron');
const fs = require('node:fs');
const path = require('node:path');
const root = process.env.COMMLAB_FIXTURE_DIR;
if (!root || !fs.existsSync(path.join(root, '.fixture'))) throw Error('No isolated Chromium fixture.');
const control = process.argv.includes('--negative-control');
const rollback = process.argv.includes('--verify-rollback') || control;
const expected = [['Van_Thử_17', '00017', '1'], ['Torque_QA_82', '40082', '3721']];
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
    const compatible = control ? '[]' : fs.readFileSync(path.join(restored, 'profiles-v2-compatible.json'), 'utf8');
    await wc.executeJavaScript('localStorage.setItem("plc-test-studio.profiles.v2",' + JSON.stringify(compatible) + ')');
  }
  await window.loadFile(path.join(root, 'frontend', 'dist', 'index.html'));
  const ready = await wc.executeJavaScript('new Promise(resolve => { const until=Date.now()+20000; function wait() { ' +
    'if (document.querySelector(".anticon-save") && document.querySelector("#tour-start-engine")) return resolve(true); ' +
    'if(Date.now()>until) return resolve(false); setTimeout(wait,50); } wait(); })');
  if (!ready) throw Error('CommTest 1.x did not render Save and Start.');
  if (!rollback) {
    // Populate actual controlled inputs through React. No PLC or blur/write event is used.
    await wc.executeJavaScript('(' + (async rows => {
      const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
      const until = Date.now() + 20000;
      while (!Array.from(document.querySelectorAll('input')).some(e => e.value === 'Line_Speed')) {
        if (Date.now() > until) throw Error('Legacy tag controls missing');
        await new Promise(resolve => setTimeout(resolve, 50));
      }
      for (const [index, values] of rows.entries()) {
        const initial = ['Motor_Run', 'Line_Speed'][index];
        const row = Array.from(document.querySelectorAll('input')).find(e => e.value === initial).closest('tr');
        const fields = [...row.querySelectorAll('input')].filter(e => !e.closest('.ant-select'));
        if (fields.length !== 3) throw Error('Expected name, address and value inputs. Got ' + fields.length);
        for (const [column, value] of values.entries()) {
          setter.call(fields[column], value);
          fields[column].dispatchEvent(new Event('input', { bubbles: true }));
          await new Promise(resolve => requestAnimationFrame(resolve));
        }
      }
    }).toString() + ')(' + JSON.stringify(expected) + ')');
    await wc.executeJavaScript('document.querySelector(".anticon-save").closest("button").click()');
    const raw = await wc.executeJavaScript(read);
    const tuples = JSON.parse(raw)[0].watchTables[0].registers.map(row => [row.tagName, row.address, row.value]);
    if (JSON.stringify(tuples) !== JSON.stringify(expected)) throw Error('1.x Save did not preserve the test rows.');
    fs.writeFileSync(path.join(root, 'expected-v2.json'), raw, { flag: 'wx' });
  } else {
    const rendered = await wc.executeJavaScript('(' + (async () => {
      const until = Date.now() + 20000;
      do {
        const rows = Array.from(document.querySelectorAll('tr'), row =>
          Array.from(row.querySelectorAll('input')).filter(e => !e.closest('.ant-select')).map(e => e.value))
          .filter(row => row.length === 3);
        if (rows.length >= 2) return rows;
        await new Promise(resolve => setTimeout(resolve, 50));
      } while (Date.now() < until);
      throw Error('Missing rendered rows.');
    }).toString() + ')()');
    const exact = JSON.stringify(rendered) === JSON.stringify(expected);
    if (control) {
      if (exact || rendered[0][0] !== 'Motor_Run' || rendered[1][0] !== 'Line_Speed')
        throw Error('Negative control did not detect fallback.');
      console.log('Empty projection failed the tuple comparison as required.');
    } else if (!exact) throw Error('Restored names, addresses or values differ from the 1.x fixture.');
    else console.log('Verified 1.x tuple identity', expected);
  }
  console.log('1.x fixture', rollback ? 'rollback read' : 'Save', await wc.executeJavaScript('location.origin'),
    'own userData:', app.getPath('userData') === data);
  session.defaultSession.flushStorageData();
  window.destroy();
  app.quit();
}).catch(e => { console.error(e.message); app.exit(1); });
