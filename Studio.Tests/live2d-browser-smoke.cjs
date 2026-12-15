// Requires a built Studio, Playwright on NODE_PATH, Chrome, and CUBISM_WEB_SDK_DIR.
// Uses a disposable copy of the SDK's Haru sample; never changes the real persona or starts a broadcast.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const net = require('node:net');
const { spawn } = require('node:child_process');
const { chromium } = require('playwright');

async function freePort() {
  const server = net.createServer();
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;
  await new Promise(resolve => server.close(resolve));
  return port;
}
async function waitForServer(base) {
  for (let i = 0; i < 100; i++) {
    try { if ((await fetch(base + '/api/session')).ok) return; } catch { /* starting */ }
    await new Promise(resolve => setTimeout(resolve, 200));
  }
  throw new Error('Studio did not start');
}

async function main() {
  const sdk = process.env.CUBISM_WEB_SDK_DIR;
  if (!sdk) throw new Error('Set CUBISM_WEB_SDK_DIR to the official SDK directory.');
  const sample = path.join(sdk, 'Samples', 'Resources', 'Haru');
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'aituber-live2d-smoke-'));
  const persona = path.join(root, 'persona');
  const model = path.join(persona, 'assets', 'live2d');
  fs.mkdirSync(path.join(root, 'data'), { recursive: true });
  fs.cpSync(sample, model, { recursive: true });
  fs.copyFileSync(path.join(model, 'Haru.model3.json'), path.join(model, 'potofu.model3.json'));
  fs.writeFileSync(path.join(persona, 'persona.json'), JSON.stringify({ schemaVersion: 1, name: 'Test', slug: 'potofu', voice: { speakerId: 3, emotionStyles: {} } }));
  fs.writeFileSync(path.join(persona, 'soul.md'), 'Test persona');
  fs.writeFileSync(path.join(root, 'data', 'studio.json'), JSON.stringify({ personaDir: persona, freetalkEnabled: false }));
  const port = await freePort();
  const base = `http://127.0.0.1:${port}`;
  const dll = path.resolve(__dirname, '../Studio/bin/Debug/net10.0-windows10.0.19041.0/Medoz.Studio.dll');
  const studio = spawn('dotnet', [dll], { cwd: root, env: { ...process.env, STUDIO_PORT: String(port) }, stdio: 'ignore' });
  let browser;
  try {
    await waitForServer(base);
    assert.equal((await fetch(base + '/api/live2d/manifest')).status, 200);
    assert.equal((await fetch(base + '/api/live2d/core.js')).status, 200);
    assert.equal((await fetch(base + '/api/live2d/model/not-referenced.json')).status, 404);
    browser = await chromium.launch({
      executablePath: process.env.CHROME_PATH || 'C:/Program Files/Google/Chrome/Application/chrome.exe',
      headless: true,
      args: ['--use-angle=swiftshader', '--enable-unsafe-swiftshader'],
    });
    const page = await browser.newPage({ viewport: { width: 512, height: 768 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.goto(base + '/potofu-live2d.html?obs=1');
    await page.waitForFunction(() => document.querySelector('#status').dataset.state, { timeout: 60000 });
    assert.equal(await page.locator('#status').getAttribute('data-state'), 'ready');
    assert.equal(await page.locator('#status').evaluate(el => getComputedStyle(el).display), 'none');
    assert.equal(await page.locator('canvas').count(), 1);
    assert.deepEqual(errors, []);
    await page.screenshot({ path: path.join(root, 'sample.png'), omitBackground: true });
    console.log(`Live2D SDK sample rendered; screenshot: ${path.join(root, 'sample.png')}`);
  } finally {
    await browser?.close();
    studio.kill();
  }
}
main().catch(error => { console.error(error); process.exitCode = 1; });
