// Actual 1.0.10 renderer, isolated throwaway data and no HTTP requests.
const fs = require('node:fs');
const path = require('node:path');
const { app, BrowserWindow } = require('electron');
const root = process.env.COMMLAB_FIXTURE_DIR;
if (!root || !fs.existsSync(path.join(root, '.fixture'))) throw Error('Expected isolated tag build.');
const data = fs.mkdtempSync(path.join(root, 'density-'));
app.setPath('userData', data);
app.setPath('sessionData', data);
app.disableHardwareAcceleration();
app.on('window-all-closed', () => { /* Each viewport gets its own window. */ });
app.whenReady().then(async () => {
  for (const [width, height] of [[1280, 800],[1024, 640]]) {
    // Mount at the requested size. The 1.x renderer can retain stale layout after a resize.
    const window = new BrowserWindow({ show: false, width, height, useContentSize: true,
      webPreferences: { partition: 'sample-' + width, sandbox: true, contextIsolation: true, nodeIntegration: false, backgroundThrottling: false } });
    const wc = window.webContents;
    wc.session.webRequest.onBeforeRequest({ urls: ['http://*/*','https://*/*','ws://*/*','wss://*/*'] },
      (_, callback) => callback({ cancel: true }));
    await window.loadFile(path.join(root, 'empty.html'));
    await wc.executeJavaScript('localStorage.setItem("dbi_onboarding_completed", "true")');
    await window.loadFile(path.join(root, 'frontend', 'dist', 'index.html'));
    for (const dark of [false, true]) {
      if (dark) await wc.executeJavaScript('document.querySelector(".anticon-bulb").closest("button").click()');
      const data = await wc.executeJavaScript('(' + (async isDark => {
        const until = Date.now() + 20000;
        do {
          const rows = document.querySelectorAll('.ant-table-row');
          const add = document.querySelector('#tour-bulk-add');
          const body = document.querySelector('.ant-table-body');
          if (rows.length === 2 && body && add && document.body.classList.contains('dark-mode') === isDark) {
            await new Promise(r => setTimeout(r, 500));
            return { width: innerWidth, height: innerHeight, rows: rows.length, rowHeight: rows[0].getBoundingClientRect().height,
              addTop: add.getBoundingClientRect().top, gap: add.getBoundingClientRect().top - rows[1].getBoundingClientRect().bottom,
              clientHeight: body.clientHeight, scrollHeight: body.scrollHeight, scroll: getComputedStyle(body).overflowY };
          }
          await new Promise(r => setTimeout(r, 50));
        } while (Date.now() < until);
        throw Error('Expected two rendered rows.');
      }).toString() + ')(' + dark + ')');
      if (data.width !== width || data.height !== height || data.rows !== 2 || data.addTop >= height)
        throw Error('Unexpected viewport');
      const until = Date.now() + 5000;
      let png, previous;
      do {
        await new Promise(r => setTimeout(r, 250));
        const frame = await wc.capturePage();
        if (frame.isEmpty()) continue;
        const pixels = frame.toBitmap();
        // The DOM can be ready while the hidden window still contains a blank or stale frame.
        const expectedBackground = dark ? pixels[0] < 64 : pixels[0] > 180;
        if (!expectedBackground || !pixels.some((v, i) => i % 4 === 0 && Math.abs(v - pixels[0]) > 96)) continue;
        const current = frame.toPNG();
        if (previous?.equals(current)) { png = current; break; }
        previous = current;
      } while (Date.now() < until);
      if (!png) throw Error('Missing stable non-empty legacy capture.');
      const label = 'legacy-' + (dark ? 'dark' : 'light') + '-' + width;
      fs.writeFileSync(path.join(root, label + '.png'), png);
      fs.writeFileSync(path.join(root, label + '.json'), JSON.stringify(data));
    }
    window.destroy();
  }
  fs.writeFileSync(path.join(root, 'density-complete'), '4');
  app.quit();
}).catch(error => { console.error(error.message); app.exit(1); });
