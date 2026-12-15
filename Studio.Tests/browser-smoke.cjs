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
  const dll = path.join(root, "Studio", "bin", "Release", "net10.0-windows10.0.19041.0", "Medoz.Studio.dll");
  const child = spawn("dotnet", [dll], {
    cwd: dir, windowsHide: true, stdio: "ignore",
    env: { ...process.env, AITUBER_DATA_DIR: path.join(dir, "data"), MEMORY_DB_KEY:"", MEMORY_DB_KEY_FILE:"", MEMORY_DB_ENCRYPTION:"0", PURUPURU_URL:"http://127.0.0.1:1", STUDIO_PORT: String(port), PERSONA_DIR: personaDir,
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

    // Record the end-to-end cost of reading settings with no active session. No timing assertion on CI.
    const sampleStart = performance.now();
    for (let n = 0; n < 25; n++) {
      const response = await context.request.get(url + "/api/settings");
      assert.equal(response.status(), 200);
      await response.dispose();
    }
    console.log("Idle settings GET mean (25 reads, ms):", ((performance.now() - sampleStart) / 25).toFixed(2));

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

    const resetUrl = url + "/api/settings/commentBatchSec";
    assert.equal((await context.request.delete(resetUrl)).status(), 403);
    await page.locator("details:has(#setting-origins) summary").click();
    await page.locator('[data-reset="commentBatchSec"]').click();
    await waitFor(async () => (await input.inputValue()) !== "7");
    assert.equal(JSON.parse(fs.readFileSync(path.join(dir, "data", "studio.json"))).commentBatchSec, undefined);
    results.push("Studio exposes setting origins and removes individual overrides with authentication");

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

    const avatar = await context.newPage();
    for (const target of ["javascript:void(0)", "https://example.invalid/", "//example.invalid/", "/api/session"]) {
      await avatar.goto(url + "/overlay?avatarUrl=" + encodeURIComponent(target));
      await avatar.waitForLoadState("load");
      assert.equal(await avatar.locator("#avatar").getAttribute("src"), null);
    }
    await avatar.goto(url + "/overlay?avatarUrl=" + encodeURIComponent("/potofu.html?obs=1"));
    await avatar.frameLocator("#avatar").locator("html.obs").waitFor({state:"attached"});
    await avatar.close();
    results.push("Avatar URL boundaries and local PNG OBS mode");
    const alternate = path.join(dir, "second-persona");
    fs.cpSync(personaDir, alternate, {recursive: true});
    const manifestPath = path.join(alternate, "persona.json");
    const manifest = JSON.parse(fs.readFileSync(manifestPath, "utf8").replace(/^\uFEFF/, ""));
    manifest.slug = "alternate";
    manifest.avatar = { type: "png", pngAssets: { base: "assets/test.png" } };
    fs.mkdirSync(path.join(alternate, "assets"), {recursive: true});
    const pixel = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=", "base64");
    fs.writeFileSync(path.join(alternate, "assets", "test.png"), pixel);
    fs.writeFileSync(manifestPath, JSON.stringify(manifest));
    async function choose(directory) {
      const response = page.waitForResponse(r => r.url().endsWith("/api/settings") && r.request().method() === "PUT");
      await personaInput.fill(directory);
      await personaInput.press("Tab");
      assert.equal((await response).status(), 200);
    }
    await choose(alternate);
    const config = await (await context.request.get(url + "/api/overlay/config")).json();
    assert.equal(config.selected, "/avatar/png?obs=1");
    assert.deepEqual(await (await context.request.get(url + "/avatar/png/base.png")).body(), pixel);
    await choose(personaDir);
    assert.notEqual((await (await context.request.get(url + "/api/overlay/config")).json()).mode, "png");
    results.push("Persona-specific PNG routing switches with the selected package");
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

    // Clock changes affect every page in a context. Keep the 45s comment timeout isolated.
    const talk = await browser.newPage({ viewport: { width: 1920, height: 1080 } });
    talk.on("pageerror", error => errors.push(error.message));
    const talkUrl = await page.locator("#game-talk-link").evaluate(link => link.href);
    assert.equal(talkUrl, url + "/game-talk/");
    await talk.clock.install();
    await talk.clock.pauseAt(new Date(Date.now() + 1000));
    await talk.route("**/api/events?replay=0", route => route.fulfill({
      contentType: "text/event-stream", body: "retry: 600000\n\n",
    }));
    await talk.addInitScript(() => {
      window.EventSource = class extends EventSource {
        constructor(...args) { super(...args); window.talkEvents = this; }
      };
    });
    await talk.goto(talkUrl + "?avatar=0&topic=Farm&question=%3Cb%3Etest%3C%2Fb%3E");
    assert.equal(await talk.locator("#topic").innerText(), "Farm");
    assert.equal(await talk.locator("#question").innerText(), "<b>test</b>");
    assert.equal(await talk.locator("#avatar").isVisible(), false);
    assert.deepEqual(await talk.locator(".gameframe").boundingBox(), { x:32, y:96, width:1456, height:819 });
    assert.equal(await talk.locator(".idle").isVisible(), true);
    await talk.evaluate(() => {
      const emit = (type, value) => window.talkEvents.dispatchEvent(new MessageEvent(type, { data:JSON.stringify(value) }));
      emit("comments", { comments: Array.from({ length: 7 }, (_, i) => ({ author: "viewer" + i, text: "収穫！".repeat(60) })) });
      emit("subtitle", { utteranceId: "talk", segment: 0, text: "[joy]" + "大収穫だね！".repeat(40) });
    });
    assert.deepEqual(await talk.locator(".comment:visible .comment-author").allTextContents(), ["viewer4", "viewer5", "viewer6"]);
    assert.equal(await talk.locator(".hello").isVisible(), false);
    assert.equal(await talk.locator(".idle").isVisible(), false);
    const line = await talk.locator("#subtitle-text").boundingBox();
    assert.ok(line.height > 0 && line.height <= 104 && line.y >= 946 && line.y + line.height <= 1062);
    await talk.clock.fastForward(46000);
    await talk.clock.fastForward(500);
    assert.equal(await talk.locator(".hello").isVisible(), true);
    assert.equal(await talk.locator(".idle").isVisible(), true);
    await talk.close();
    results.push("Game talk preserves the game area, limits long messages and restores idle prompts");

    // The local game shares its state with OBS. Leave narration off for this isolated test.
    const farm = await browser.newPage();
    const preview = await browser.newPage({ viewport: { width: 1920, height: 1080 } });
    const voiceRequests = [];
    for (const client of [farm, preview]) {
      client.on("pageerror", error => errors.push(error.message));
      client.on("request", req => { if (req.url().endsWith("/api/farm/voice")) voiceRequests.push(req.url()); });
    }
    await preview.goto(url + "/game-talk/?farm=1&avatar=0");
    const display = preview.frameLocator(".gameframe iframe");
    await display.locator("#tiles button").first().waitFor();
    assert.equal(await display.locator("#voice").isVisible(), false);
    await farm.goto(url + "/farm/");
    await farm.waitForFunction(() => state?.revision === 0);
    await farm.keyboard.press("ArrowRight");
    await farm.keyboard.press("Space");
    await display.getByText("1 / 12", { exact: true }).waitFor();
    await preview.reload();
    await display.getByText("1 / 12", { exact: true }).waitFor();
    assert.equal(await display.locator("#tiles button").nth(1).isDisabled(), true);
    for (let i = 2; i <= 12; ++i) {
      await farm.locator("#tiles button:enabled").first().click();
      await farm.waitForFunction(count => state.count === count && !playing, i);
    }
    await farm.locator("#soup").click();
    await display.getByText(/かぼちゃスープ 完成/).waitFor();
    await farm.locator("#reset").click();
    await display.getByText("0 / 12", { exact: true }).waitFor();
    assert.deepEqual(voiceRequests, []);
    await farm.close();
    await preview.close();
    results.push("Farm harvest, cooking, reset and OBS reconnect work with no voice requests while muted");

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
