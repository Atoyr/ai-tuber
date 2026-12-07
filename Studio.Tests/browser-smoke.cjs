// Build Studio first. Requires Playwright on NODE_PATH and installed Google Chrome.
// Runs an isolated local Studio; never invokes LLM/TTS, real comments, apps, or publishing.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const net = require("node:net");
const { spawn } = require("node:child_process");
const { chromium } = require("playwright");

async function freePort() {
  const server = net.createServer();
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  const port = server.address().port;
  await new Promise(resolve => server.close(resolve));
  return port;
}

async function waitFor(check, timeoutMs = 15000) {
  const until = Date.now() + timeoutMs;
  while (Date.now() < until) {
    try { if (await check()) return; } catch { /* startup / refresh */ }
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  throw new Error("Timed out waiting for browser smoke condition");
}

(async () => {
  const root = path.resolve(__dirname, "..");
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "aituber-browser-smoke-"));
  const personaDir = path.join(dir, "persona");
  fs.cpSync(path.join(root, "personas", "default"), personaDir, { recursive: true });
  const port = await freePort();
  const url = `http://127.0.0.1:${port}`;
  const dll = path.join(root, "Studio", "bin", "Debug", "net10.0-windows10.0.19041.0", "Medoz.Studio.dll");
  const child = spawn("dotnet", [dll], {
    cwd: dir, windowsHide: true, stdio: "ignore",
    env: { ...process.env, STUDIO_PORT: String(port), PERSONA_DIR: personaDir,
      LLM_PROVIDER: "claude", ANTHROPIC_API_KEY: "", GEMINI_API_KEY: "", OPENAI_API_KEY: "",
      YOUTUBE_API_KEY: "", VOICEVOX_URL: "http://127.0.0.1:1", LIVE_LOW_LATENCY_SPEECH: "0" },
  });
  const results = [];
  let browser;
  try {
    console.log(`Isolated Studio: ${url}; artifacts: ${dir}`);
    await waitFor(async () => (await fetch(`${url}/api/session`, { signal: AbortSignal.timeout(1500) })).ok);
    console.log("Studio ready; launching browser");
    browser = await chromium.launch({ channel: process.env.STUDIO_SMOKE_BROWSER || "chrome", headless: true, timeout: 20000 });
    console.log("Browser ready");
    const context = await browser.newContext({ viewport: { width: 1440, height: 1100 } });
    console.log("Context ready");
    const page = await context.newPage();
    console.log("Page ready");
    page.setDefaultTimeout(15000);
    const errors = [];
    page.on("pageerror", error => errors.push(error.message));
    await page.goto(url, { waitUntil: "domcontentloaded", timeout: 15000 });
    console.log("Page loaded");
    await page.locator("#conn-dot.connected").waitFor();
    assert.match(await page.locator("#persona-name").innerText(), /サンプル/);
    assert.match(await page.locator("#badge-live").innerText(), /停止/);
    results.push("Studio page, selected persona, status and SSE connected in Chromium");
    console.log("UI initialized");

    const anonymous = await context.request.post(`${url}/api/live/stop`, { data: {} });
    assert.equal(anonymous.status(), 403);
    const session = await (await context.request.get(`${url}/api/session`)).json();
    const hostileOrigin = await context.request.post(`${url}/api/live/stop`, {
      headers: { Origin: "https://example.invalid", [session.header]: session.token }, data: {},
    });
    assert.equal(hostileOrigin.status(), 403);
    const hostileHost = await context.request.get(`${url}/api/status`, { headers: { Host: "evil.invalid" } });
    assert.equal(hostileHost.status(), 403);
    results.push("Missing token, foreign Origin, and spoofed Host refused with 403");

    // Exercise the actual UI change handler and on-disk persistence.
    const input = page.locator("#setting-comment-batch-sec");
    await input.fill("6");
    const saved = page.waitForResponse(r => r.url().endsWith("/api/settings") && r.request().method() === "PUT");
    await input.press("Tab");
    assert.equal((await saved).status(), 200);
    assert.equal(JSON.parse(fs.readFileSync(path.join(dir, "data", "studio.json"))).commentBatchSec, 6);
    results.push("UI setting change supplies token and persists in isolated studio.json");

    // A stale token takes the real 403 -> refresh -> retry path exactly once.
    await page.evaluate(() => { sessionToken = "stale-test-token"; });
    const responses = [];
    const listener = r => {
      if (r.url().endsWith("/api/settings") && r.request().method() === "PUT") responses.push(r.status());
    };
    page.on("response", listener);
    await input.fill("7");
    await input.press("Tab");
    await waitFor(() => responses.length === 2);
    page.off("response", listener);
    assert.deepEqual(responses, [403, 200]);
    assert.equal(JSON.parse(fs.readFileSync(path.join(dir, "data", "studio.json"))).commentBatchSec, 7);
    results.push("Stale UI token refreshes once and successfully retries the setting change");

    // Invalid packages must fail validation and the UI must restore the accepted value.
    const personaInput = page.locator("#setting-persona-dir");
    await personaInput.fill(path.join(dir, "missing-persona"));
    const rejected = page.waitForResponse(r => r.url().endsWith("/api/settings") && r.request().method() === "PUT");
    await personaInput.press("Tab");
    assert.equal((await rejected).status(), 400);
    await waitFor(async () => (await personaInput.inputValue()) === personaDir);
    results.push("Invalid persona change is rejected and the UI restores its previous value");

    const start = page.waitForResponse(r => r.url().endsWith("/api/live/start"));
    await page.locator("#live-start-btn").click();
    assert.equal((await start).status(), 400);
    await waitFor(async () => (await page.locator("#log-timeline").innerText()).includes("ANTHROPIC_API_KEY"));
    await page.locator("#windows-refresh-btn").click();
    assert.equal((await context.request.get(`${url}/api/status`)).status(), 200);
    results.push("Start validation reports missing credentials through the real UI; window refresh works");
    await page.screenshot({ path: path.join(dir, "studio.png"), fullPage: true });

    const overlay = await context.newPage();
    overlay.on("pageerror", error => errors.push(error.message));
    // Synthetic SSE verifies rendering only. It does not represent actual audio playback or OBS.
    await overlay.route("**/api/events?replay=0", route => route.fulfill({
      status: 200, contentType: "text/event-stream", body:
        'event: comments\ndata: {"comments":[{"author":"viewer","text":"<script>example</script>"}]}\n\n' +
        'event: reply\ndata: {"text":"[joy]Browser subtitle check"}\n\n',
    }));
    await overlay.goto(`${url}/overlay?avatar=0`);
    await overlay.locator("#subtitle.visible").waitFor();
    assert.equal(await overlay.locator("#subtitle-text").innerText(), "Browser subtitle check");
    assert.match(await overlay.locator("#comments").innerText(), /<script>example<\/script>/);
    assert.equal(await overlay.locator("#comments script").count(), 0);
    await overlay.screenshot({ path: path.join(dir, "overlay.png") });
    results.push("Overlay renders synthetic SSE subtitles/comments, strips emotion tag, and escapes HTML");

    // Unified session: subtitles follow playback-start events; synced reply/commentary records are not re-shown.
    const synced = await context.newPage();
    synced.on("pageerror", error => errors.push(error.message));
    await synced.route("**/api/events?replay=0", route => route.fulfill({
      status: 200, contentType: "text/event-stream", body:
        'event: subtitle\ndata: {"utteranceId":"t1-u","segment":0,"text":"Synced line","emotion":"joy"}\n\n' +
        'event: reply\ndata: {"text":"SHOULD NOT SHOW","synced":true}\n\n' +
        'event: commentary\ndata: {"text":"SHOULD NOT SHOW EITHER","synced":true}\n\n',
    }));
    await synced.goto(`${url}/overlay?avatar=0`);
    await synced.locator("#subtitle.visible").waitFor();
    await synced.waitForTimeout(300);
    assert.equal(await synced.locator("#subtitle-text").innerText(), "Synced line");
    const interrupted = await context.newPage();
    interrupted.on("pageerror", error => errors.push(error.message));
    await interrupted.route("**/api/events?replay=0", route => route.fulfill({
      status: 200, contentType: "text/event-stream", body:
        'retry: 600000\n' +
        'event: subtitle\ndata: {"utteranceId":"t2-u","segment":0,"text":"Cut off","emotion":"neutral"}\n\n' +
        'event: subtitle-end\ndata: {"utteranceId":"t2-u","segment":0,"outcome":"cancelled"}\n\n',
    }));
    await interrupted.goto(`${url}/overlay?avatar=0`);
    // The text proves the subtitle was shown; hiding well before the minimum display time proves subtitle-end was applied.
    await interrupted.waitForFunction(() => document.querySelector("#subtitle-text").textContent === "Cut off");
    await interrupted.locator("#subtitle").waitFor({ state: "hidden", timeout: 1500 });
    results.push("Overlay shows unified subtitles on playback start, ignores synced records, hides on interruption");

    const unifiedStart = page.waitForResponse(r => r.url().endsWith("/api/unified/start"));
    await page.locator("#unified-start-btn").click();
    assert.equal((await unifiedStart).status(), 400);
    const status = await (await context.request.get(`${url}/api/status`)).json();
    assert.equal(status.unified.state, "Stopped");
    results.push("Unified panel start reports missing credentials and leaves the session stopped");
    // 運用状態 (第5段階): セッションが無い間は「観測なし」。観測 API は秘密を含まず、未開始なら null
    await waitFor(async () => /観測なし/.test(await page.locator("#observability-live").innerText()));
    assert.match(await page.locator("#observability-unified").innerText(), /観測なし/);
    const observability = await (await context.request.get(`${url}/api/observability`)).json();
    assert.equal(observability.live, null);
    assert.equal(observability.unified, null);
    assert.ok("observability" in status);
    results.push("Operations panel shows no observation before any session; observability API returns nulls");
    assert.deepEqual(errors, []);
    results.push("No JavaScript page errors");
    fs.writeFileSync(path.join(dir, "report.json"), JSON.stringify({ results, physicalChecks: false }, null, 2));
    console.log(JSON.stringify({ passed: results.length, results, artifacts: dir }, null, 2));
  } catch (error) {
    console.error("Browser smoke failed:", error);
    throw error;
  } finally {
    if (browser) await browser.close();
    child.kill();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
