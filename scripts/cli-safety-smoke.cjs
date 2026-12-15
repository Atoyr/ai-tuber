// Offline Release binaries only. The working directory has no .env or real credentials.
const {spawnSync} = require("node:child_process");
const fs = require("node:fs");
const path = require("node:path");
const os = require("node:os");
const assert = require("node:assert/strict");
const root = path.resolve(__dirname, "..");
const cwd = fs.mkdtempSync(path.join(os.tmpdir(), "aituber-cli-"));
const data = path.join(cwd, "data");
function run(name, args, input = "", env = {}) {
  const dll = path.join(root, name, "bin", "Release", "net10.0", name + ".dll");
  const result = spawnSync("dotnet", [dll, ...args], {
    cwd, input, encoding: "utf8", timeout: 15000,
    env: { PATH: process.env.PATH, SystemRoot: process.env.SystemRoot,
      DOTNET_ROOT: process.env.DOTNET_ROOT, TEMP: cwd, TMP: cwd,
      PERSONA_DIR: path.join(root, "personas", "default"), AITUBER_DATA_DIR: data, ...env }
  });
  assert.ifError(result.error);
  return result;
}
try {
  assert.match(run("TwitterBot", ["--check-sqlite"]).stdout, /SQLite 3\./);
  const preview = run("PostX", [], "test\n");
  assert.equal(preview.status, 0, preview.stderr);
  assert.match(preview.stdout, /DRY RUN/);
  assert.equal(run("PostX", [], "https://example.invalid/\n").status, 1);
  assert.equal(run("PostX", [], "test\n", {TWEET_DRY_RUN:"false"}).status, 1);
  assert.equal(fs.existsSync(data), false);
  const chat = run("Chat", [], "2\n\nn\n", {OPENAI_API_KEY:"fake-private-key"});
  assert.equal(chat.status, 0);
  assert.doesNotMatch(chat.stdout + chat.stderr, /fake-private-key/);
  assert.equal(run("Evaluate", ["--list"]).status, 0);
  for (const args of [["--list","--list"], ["--list","--apply"], ["--purge","--older-than-days","-1"]])
    assert.equal(run("Evaluate", args).status, 2);
  console.log("SQLite, PostX preview, Chat EOF and Evaluate option checks passed.");
} finally {
  assert.equal(path.dirname(fs.realpathSync(cwd)), fs.realpathSync(os.tmpdir()));
  assert.ok(path.basename(cwd).startsWith("aituber-cli-"));
  fs.rmSync(cwd, {recursive:true, force:true});
}
