// Requires Node 22.13+ (node:sqlite), Playwright on NODE_PATH and installed Chrome. Isolated Studio, no credentials/broadcasts.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const net = require("node:net");
const { spawn, spawnSync } = require("node:child_process");
const { chromium } = require("playwright");
const { DatabaseSync } = require("node:sqlite");
async function waitFor(check, timeout = 20000) {
  const until = Date.now() + timeout;
  while (Date.now() < until) { try { if (await check()) return; } catch {} await new Promise(r => setTimeout(r, 100)); }
  throw new Error("Timed out");
}
(async () => {
  const root = path.resolve(__dirname, "..");
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "aituber-memory-browser-"));
  const persona = path.join(dir, "persona");
  fs.cpSync(path.join(root, "personas/default"), persona, { recursive: true });
  const soul = fs.readFileSync(path.join(persona, "soul.md"));
  const memoryDir = path.join(dir, "data/default");
  fs.mkdirSync(memoryDir, { recursive: true });
  const source = '{"stream_notes":[{"date":"unknown","summary":"legacy nebula milestone"}],"recent_tweets":["legacy tweet"]}';
  fs.writeFileSync(path.join(memoryDir, "memory.json"), source);
  const server = net.createServer(); await new Promise(r => server.listen(0, "127.0.0.1", r));
  const port = server.address().port; await new Promise(r => server.close(r));
  const url = `http://127.0.0.1:${port}`;
  const dll = path.join(root, "Studio/bin/Release/net10.0-windows10.0.19041.0/Medoz.Studio.dll");
  const child = spawn("dotnet", [dll], { cwd:dir, windowsHide:true, stdio:"ignore", env: { ...process.env, AITUBER_DATA_DIR: path.join(dir, "data"), MEMORY_DB_KEY:"", MEMORY_DB_KEY_FILE:"", MEMORY_DB_ENCRYPTION:"0", PURUPURU_URL:"http://127.0.0.1:1",
    PERSONA_DIR:persona, STUDIO_PORT:String(port), LLM_PROVIDER:"claude", ANTHROPIC_API_KEY:"", GEMINI_API_KEY:"", OPENAI_API_KEY:"", YOUTUBE_API_KEY:"",
    VIEWER_MEMORY_ENABLED:"0", MEMORY_RETENTION_DAYS:"90", MEMORY_BACKUP_RETENTION_DAYS:"7", MEMORY_SNAPSHOT_INTERVAL_HOURS:"0", VOICEVOX_URL:"http://127.0.0.1:1" } });
  let browser; const results = [];
  try {
    await waitFor(async () => {
      const response = await fetch(url + "/api/session");
      await response.arrayBuffer(); // Drain readiness response before closing the isolated server.
      return response.ok;
    });
    browser = await chromium.launch({ channel:"chrome", headless:true });
    const context = await browser.newContext({ viewport:{width:1300,height:1000} });
    const page = await context.newPage(); const errors = [];
    page.on("pageerror", e => errors.push(e.message));
    page.on("dialog", d => { if (d.type() !== "confirm") errors.push("Unexpected dialog " + d.message()); d.accept(); });
    const session = await (await context.request.get(url + "/api/session")).json();
    const headers = { [session.header]:session.token, "X-Studio-Persona":"default" };
    assert.equal((await context.request.get(url + "/api/memory")).status(), 403);
    assert.equal((await context.request.post(url + "/api/memory/retention", {headers:{...headers,"X-Studio-Persona":"other"}})).status(), 409);
    const tool = path.join(root, "MemoryTool/bin/Debug/net10.0/MemoryTool.dll");
    assert.equal((await context.request.get(url + "/api/memory", {headers})).status(), 200);
    await page.goto(url + "/memory.html");
    await page.locator("#policy").filter({hasText:"MemoryTool init"}).waitFor();
    assert.equal(fs.existsSync(path.join(memoryDir,"memory.sqlite3")), false);
    const init = spawnSync("dotnet", [tool, "init", "--memory", path.join(memoryDir,"memory.json"), "--persona", "default"], {
      cwd:dir, windowsHide:true, env:{...process.env, PERSONA_DIR:persona, MEMORY_DB_KEY:"", MEMORY_DB_KEY_FILE:"", MEMORY_DB_ENCRYPTION:"0"} });
    assert.equal(init.status, 0);
    await page.goto(url + "/memory.html");
    await page.locator("article").first().waitFor();
    assert.match(await page.locator("#policy").innerText(), /default.*90.*無効/);
    assert.match(await page.locator("#policy").innerText(), /60秒ごとに期限処理.*配信停止中も継続.*アプリ終了中はタイマー停止/);
    assert.equal(await page.locator("article").count(), 2);
    assert.equal(fs.readFileSync(path.join(memoryDir,"memory.json"),"utf8"),source);
    const backup = fs.readdirSync(memoryDir).find(n => n.includes(".migration-"));
    assert.equal(fs.readFileSync(path.join(memoryDir, backup),"utf8"),source);
    results.push("Legacy migration is visible with byte-identical source and verified backup");

    const snapshot = spawnSync("dotnet", [tool, "backup", "--memory", path.join(memoryDir,"memory.json"), "--persona", "default"], {
      windowsHide:true, encoding:"utf8", env:{...process.env, PERSONA_DIR:persona, MEMORY_DB_KEY:"", MEMORY_DB_KEY_FILE:"", MEMORY_DB_ENCRYPTION:"0", MEMORY_SNAPSHOT_INTERVAL_HOURS:"0", MEMORY_BACKUP_RETENTION_DAYS:"7"}
    });
    assert.equal(snapshot.status, 0, snapshot.stderr);
    await page.locator("#reload").click();
    await waitFor(async () => /DBスナップショット 1件/.test(await page.locator("#policy").innerText()));
    assert.equal((await (await context.request.get(url + "/api/memory", {headers})).json()).backups.snapshots,1);
    results.push("Real local MemoryTool snapshot is shown in Studio backup status");
    const list = await (await context.request.get(url + "/api/memory", {headers})).json();
    const original = list.records[0];
    assert.equal((await context.request.delete(`${url}/api/memory/${original.id}?revision=${original.revision}`)).status(),403);
    assert.equal((await context.request.put(`${url}/api/memory/${original.id}`, { headers:{...headers,Origin:"https://example.invalid"},data:{} })).status(),403);
    assert.equal((await context.request.get(url + "/api/memory",{headers:{Host:"evil.invalid"}})).status(),403);
    results.push("Memory reads and mutations inherit Host, Origin and token protection");
    const candidate = { summary:"nebula <img src=x onerror=alert(1)> milestone", audience:1, certainty:2 };
    const createdResponse = await context.request.post(url + "/api/memory/candidates", { headers,data:candidate });
    assert.equal(createdResponse.status(),200); const created = await createdResponse.json();
    await page.locator("#reload").click();
    await waitFor(async () => (await page.locator("article").count()) === 3);
    const card = page.locator("article").first();
    assert.match(await card.locator("h2").innerText(),/保留/);
    assert.equal(await card.locator("img").count(),0);
    await card.locator("textarea").fill("nebula reviewed milestone");
    await card.getByRole("button",{name:"確認して承認"}).click();
    await waitFor(async () => /承認済み/.test(await page.locator("article").first().locator("h2").innerText()));
    const reviewed = (await (await context.request.get(url + "/api/memory", {headers})).json()).records.find(r => r.id === created.id);
    assert.equal(reviewed.summary,"nebula reviewed milestone"); assert.equal(reviewed.status,1);
    assert.equal((await (await context.request.get(url + "/api/memory", {headers})).json()).backups.snapshots,0);
    assert.equal((await context.request.put(`${url}/api/memory/${created.id}`,{headers,data:{revision:created.revision,summary:"stale",audience:1,certainty:2,approve:true}})).status(),409);
    results.push("Operator can edit and approve a pending candidate; markup stays text and stale revisions return 409");
    await page.locator("article").first().getByRole("button",{name:"削除",exact:true}).click();
    await waitFor(async () => /削除済み/.test(await page.locator("article").first().locator("h2").innerText()));
    const deleted = (await (await context.request.get(url + "/api/memory", {headers})).json()).records.find(r => r.id === created.id);
    assert.equal(deleted.summary,""); assert.equal(deleted.subjectKey,null); assert.equal(deleted.status,2);
    results.push("UI deletion scrubs the stored payload and marks it deleted");
    assert.equal((await context.request.post(url + "/api/memory/candidates",{headers,data:{...candidate,viewer:{platform:"twitch",stableId:"12345"}}})).status(),400);
    assert.equal((await context.request.post(url + "/api/memory/candidates",{headers,data:{...candidate,summary:"contact person@example.com"}})).status(),400);
    results.push("Viewer opt-out and privacy checks reject storage through the actual API");
    await page.locator("#purge").click();
    await waitFor(() => !fs.existsSync(path.join(memoryDir,backup)));
    assert.equal(fs.readFileSync(path.join(memoryDir,"memory.json"),"utf8"),source);
    assert.deepEqual(fs.readFileSync(path.join(persona,"soul.md")),soul);
    assert.deepEqual(errors,[]);
    results.push("Managed backup deletion preserves source JSON and soul.md; no browser errors");
    // No GET /api/memory, MemoryTool or store operation in this window: only the hosted timer may scrub it.
    const expiresAt = new Date(Date.now() + 1500).toISOString();
    const expiryResponse = await context.request.post(url + "/api/memory/candidates", {
      headers, data:{summary:"ephemeral timer fixture", audience:0, certainty:0, expiresAt}
    });
    assert.equal(expiryResponse.status(),200);
    const ephemeral = await expiryResponse.json();
    const readFixture = () => {
      const db = new DatabaseSync(path.join(memoryDir,"memory.sqlite3"), {readOnly:true});
      try { return db.prepare("SELECT status, summary FROM memories WHERE id=?").get(ephemeral.id); }
      finally { db.close(); }
    };
    await waitFor(() => readFixture().status === 2, 75000);
    assert.equal(readFixture().summary, "");
    const maintenance = (await (await context.request.get(url + "/api/memory", {headers})).json()).maintenance;
    assert.ok(new Date(maintenance.lastSucceededAt) >= new Date(expiresAt));
    assert.equal(maintenance.error, null);
    results.push("Hosted timer scrubs expired payload with speech stopped and no memory API reads; UI explains process-stopped behavior");
    await page.locator("#reload").click();
    await page.screenshot({path:path.join(dir,"memory-review.png"),fullPage:true});
    fs.writeFileSync(path.join(dir,"report.json"),JSON.stringify({results,physicalChecks:false},null,2));
    console.log(JSON.stringify({passed:results.length,results,artifacts:dir},null,2));
  } finally {
    child.kill();
    // Chrome has already closed on some Windows builds while Playwright's close promise
    // remains pending; do not leave the completed smoke runner alive indefinitely.
    if (browser) await Promise.race([browser.close(), new Promise(resolve => setTimeout(resolve, 5000))]);
  }
})().then(() => process.exit(0), e => { console.error(e); process.exit(1); });
