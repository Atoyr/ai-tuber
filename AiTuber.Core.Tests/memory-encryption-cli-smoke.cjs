// Build MemoryTool first (dotnet build MemoryTool). Temporary fixtures, generated keys and a temporary key directory only;
// never touches real memories, the real key directory, an LLM, or the OS task scheduler.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const crypto = require("node:crypto");
const { spawnSync } = require("node:child_process");
const root = path.resolve(__dirname, "..");
const dir = fs.mkdtempSync(path.join(os.tmpdir(), "aituber-enc-cli-"));
const source = path.join(dir, "data", "memory.json");
fs.mkdirSync(path.dirname(source));
const json = '{"stream_notes":[{"date":"2026-01-01 10:00","summary":"smoke aurora note"}],"recent_tweets":["nebula launch"]}';
fs.writeFileSync(source, json);
const keyFile = path.join(dir, "keys", "test.memory-key.json");
const tool = path.join(root, "MemoryTool/bin/Debug/net10.0/MemoryTool.dll");
const base = { ...process.env, MEMORY_SNAPSHOT_INTERVAL_HOURS: "0", VIEWER_MEMORY_ENABLED: "0", MEMORY_DB_KEY: "", MEMORY_DB_ENCRYPTION: "", MEMORY_DB_KEY_FILE: "" };
function run(args, expected = 0, env = {}) {
  const result = spawnSync("dotnet", [tool, ...args], { windowsHide: true, encoding: "utf8", cwd: dir, env: { ...base, ...env } });
  assert.equal(result.status, expected, `${args.join(" ")}: ${result.stderr}`);
  return result.stdout.trim();
}
const hash = file => crypto.createHash("sha256").update(fs.readFileSync(file)).digest("hex");
const common = ["--memory", source, "--persona", "test"];
const enc = { MEMORY_DB_ENCRYPTION: "1", MEMORY_DB_KEY_FILE: keyFile };
const results = [];

run(["backup", ...common]); // explicit mutation creates the plaintext DB; status is read-only
const plainDb = path.join(dir, "data", "memory.sqlite3"), encDb = path.join(dir, "data", "memory.enc.sqlite3");
const plainHash = hash(plainDb), jsonHash = hash(source);
run(["status", ...common], 2, enc);
assert.ok(!fs.existsSync(encDb));
results.push("encryption enabled without a key or before migration fails closed (exit 2) and creates nothing");

const init = JSON.parse(run(["key", "init", ...common], 0, { MEMORY_DB_KEY_FILE: keyFile }));
assert.equal(init.KeyId.length, 16);
const keyText = fs.readFileSync(keyFile, "utf8");
run(["key", "init", ...common], 2, { MEMORY_DB_KEY_FILE: keyFile });
assert.equal(fs.readFileSync(keyFile, "utf8"), keyText);
results.push("key init creates a protected key file once and never overwrites it");

const migrated = JSON.parse(run(["encryption", "migrate", ...common], 0, enc));
assert.equal(migrated.Result.KeyId, init.KeyId);
assert.equal(hash(plainDb), plainHash);
assert.equal(hash(source), jsonHash);
assert.ok(!fs.readFileSync(encDb).includes(Buffer.from("aurora")));
assert.ok(!fs.readFileSync(encDb).subarray(0, 15).equals(Buffer.from("SQLite format 3")));
run(["encryption", "migrate", ...common], 2, enc);
const verify = JSON.parse(run(["key", "verify", ...common], 0, enc));
assert.equal(verify.Database.LogicalSha256, migrated.Result.LogicalSha256);
results.push("migrate writes a verified encrypted copy; plaintext DB and legacy JSON are byte-identical; re-run refused");

run(["status", ...common], 2); // plaintext config with an encrypted DB present
run(["retention", ...common], 2);
results.push("plaintext configuration refuses to use stale plaintext once an encrypted DB exists");

const recovery = path.join(dir, "offline", "recovery.json");
JSON.parse(run(["key", "export-recovery", "--out", recovery, ...common], 0, enc));
run(["key", "export-recovery", "--out", recovery, ...common], 2, enc);
const rotated = JSON.parse(run(["key", "rotate", ...common], 0, enc));
assert.notEqual(rotated.KeyId, init.KeyId);
assert.ok(fs.existsSync(rotated.RetiredDatabase) && fs.existsSync(rotated.RetiredKeyFile));
assert.equal(JSON.parse(run(["key", "verify", ...common], 0, enc)).Database.LogicalSha256, migrated.Result.LogicalSha256);
run(["key", "import", "--from", recovery, ...common], 2, { ...enc, MEMORY_DB_KEY_FILE: path.join(dir, "keys", "restored.json") });
results.push("recovery export, rotation (retired DB + key kept), and stale recovery key rejected on import");

// Key loss simulation: move the key file away, then restore from a fresh recovery copy.
const recovery2 = path.join(dir, "offline", "recovery2.json");
run(["key", "export-recovery", "--out", recovery2, ...common], 0, enc);
fs.renameSync(keyFile, keyFile + ".lost");
run(["status", ...common], 2, enc);
run(["key", "import", "--from", recovery2, ...common], 0, enc);
JSON.parse(run(["status", ...common], 0, enc));
results.push("lost key file is restored from the offline recovery copy");

const exported = JSON.parse(run(["encryption", "export-plaintext", "--destination", path.join(dir, "plainout", "memory.json"), ...common], 0, enc));
assert.ok(fs.readFileSync(exported.DatabasePath).subarray(0, 15).equals(Buffer.from("SQLite format 3")));
assert.equal(exported.LogicalSha256, migrated.Result.LogicalSha256);
results.push("export-plaintext produces a verified plaintext copy in a new directory");

const beforePlan = hash(encDb);
const plan = JSON.parse(run(["semantic-review", ...common], 0, enc));
assert.equal(plan.Mode, "plan");
assert.equal(hash(encDb), beforePlan);
run(["semantic-review", "--apply", ...common], 2, enc);
results.push("semantic-review without --use-llm only plans (no LLM call); --apply requires --use-llm");

const schedule = run(["schedule", "--platform", "windows", "--exe", "C:\\tools\\MemoryTool.exe", "--workdir", "C:\\tools", ...common]);
assert.match(schedule, /StartWhenAvailable>true/);
assert.match(schedule, /schtasks \/Create/);
const outDir = path.join(dir, "schedule");
const written = JSON.parse(run(["schedule", "--platform", "systemd", "--exe", "/opt/ai-tuber/MemoryTool", "--workdir", "/opt/ai-tuber",
  "--memory", "/opt/ai-tuber/data/test/memory.json", "--persona", "test", "--out", outDir]));
assert.equal(written.Registered, false);
assert.equal(fs.readdirSync(outDir).length, 2);
run(["schedule", "--platform", "systemd", "--exe", "/opt/x", "--workdir", "/opt", "--memory", "/opt/m.json", "--persona", "test", "--out", outDir], 2);
run(["schedule", "--platform", "cron", ...common], 2);
results.push("schedule renders Task Scheduler XML / systemd units, writes only into a new directory, never registers");

const absent = path.join(dir, 'absent', 'memory.json');
for (const command of ['status', 'list', 'semantic-review']) run([command, '--memory', absent, '--persona', 'test']);
assert.ok(!fs.existsSync(path.dirname(absent)));
results.push('status, list and semantic-review plan never create or migrate an absent database');

const sidecar = encDb + '.keyid', savedSidecar = fs.readFileSync(sidecar);
fs.unlinkSync(sidecar);
try {
  const rejectedImport = path.join(dir, 'keys', 'wrong-recovery.json');
  run(['key', 'import', '--from', recovery, ...common], 2, { ...enc, MEMORY_DB_KEY_FILE: rejectedImport });
  assert.ok(!fs.existsSync(rejectedImport));
} finally { fs.writeFileSync(sidecar, savedSidecar); }
results.push('recovery import verifies actual decryption even when the fingerprint sidecar is missing');

const beforeFailure = hash(encDb);
fs.unlinkSync(sidecar); fs.mkdirSync(sidecar);
try {
  run(['key', 'rotate', ...common], 2, enc);
  assert.equal(hash(encDb), beforeFailure);
  assert.ok(fs.existsSync(keyFile + '.next'));
  assert.equal(JSON.parse(run(['key', 'verify', ...common], 0, enc)).KeyId, rotated.KeyId);
} finally { fs.rmdirSync(sidecar); fs.writeFileSync(sidecar, savedSidecar); }
results.push('failed rotation restores the original DB and preserves the next key for crash recovery');

const report = { passed: results.length, results, artifacts: dir, physicalChecks: false, llmCalls: 0, osTasksRegistered: 0 };
fs.writeFileSync(path.join(dir, "report.json"), JSON.stringify(report, null, 2));
console.log(JSON.stringify(report, null, 2));
