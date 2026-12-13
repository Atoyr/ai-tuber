"use strict";
let offset = 0;
let persona;
const el = id => document.getElementById(id);
const statuses = ["保留", "承認済み", "削除済み"];
const certainties = ["不明", "報告された内容", "推測", "確認済み"];
async function request(method, path, body) {
  const headers = { "Content-Type": "application/json" };
  {
    if (method !== "GET") headers["X-Studio-Persona"] = persona;
    const response = await fetch("/api/session", { cache: "no-store" });
    if (!response.ok) throw new Error("操作トークンを取得できませんでした。");
    const session = await response.json();
    headers[session.header || "X-Studio-Token"] = session.token;
  }
  const response = await fetch(path, { method, headers, cache: "no-store", body: body === undefined ? undefined : JSON.stringify(body) });
  const result = await response.json();
  if (!response.ok) throw new Error(result.error || `HTTP ${response.status}`);
  return result;
}
async function run(action) {
  try { el("message").textContent = ""; await action(); }
  catch (error) { el("message").textContent = error.message; }
}
function text(parent, tag, value, className) {
  const node = document.createElement(tag); node.textContent = value;
  if (className) node.className = className;
  parent.append(node); return node;
}
function selection(parent, label, values, selected) {
  const wrapper = text(parent, "label", label); const select = document.createElement("select");
  values.forEach(([value, name]) => { const option = text(select, "option", name); option.value = value; });
  select.value = selected; wrapper.append(select); return select;
}
async function load() {
  const data = await request("GET", `/api/memory?offset=${offset}`);
  persona = data.persona;
  const policy = data.policy;
  el("policy").textContent = `ペルソナ: ${data.persona} / 保持 ${policy.retentionDays}日 / 視聴者別記憶: ${policy.viewerMemoryEnabled ? "有効 — " + policy.viewerNotice + " / 削除: " + policy.viewerDeletionInstructions : "無効"}`;
  if (!data.initialized && data.legacySourcePreserved) {
    el("policy").textContent += " / 旧 JSON は未移行です。原本を退避し、同じ人格と保存先で MemoryTool init を実行してください。";
  }
  if (data.maintenance) {
    el("policy").textContent += ` / Studio実行中は約${data.maintenance.intervalSeconds}秒ごとに期限処理 (配信停止中も継続)。アプリ終了中はタイマー停止、次回の書込みまたは保守で期限処理`;
    if (data.maintenance.error) el("policy").textContent += " / 期限処理に失敗: 次回再試行。保存先・バックアップを確認してください";
  }
  if (data.backups) {
    const b = data.backups;
    el("policy").textContent += ` / DBスナップショット ${b.snapshots}件`;
    if (b.invalidatedCopies) el("policy").textContent += ` / 要確認: 変更済みコピー ${b.invalidatedCopies}件は削除されていません`;
    if (b.migrationCleanupFailed) el("policy").textContent += " / 移行コピーの期限処理に失敗: コピーを保持して要確認。DBの期限処理は継続";
    if (b.automaticSnapshotFailed) el("policy").textContent += " / 自動スナップショット失敗: 保存先と空き容量を確認してください";
    if (b.legacySourcePreserved || b.migrationCopyPreserved) el("policy").textContent += " / 旧JSON・移行コピーは別途削除範囲を確認してください";
  }
  el("previous").disabled = offset === 0; el("next").disabled = data.records.length < 100;
  // 関係は文字列処理による候補 (意味理解ではない)。矛盾候補は相手も保留に戻っているので両方を確認する
  const relationLabels = {
    "possible-conflict": "矛盾の可能性 (同じ事実キー)",
    "possible-contradiction": "矛盾の可能性 (否定・反対語。要確認)",
    "possible-paraphrase": "言い換え・重複の可能性 (要確認)",
    "similarity-unchecked": "類似判定できず (要確認)",
    "operator-reviewed": "運用者が確認済み",
  };
  el("records").replaceChildren();
  if (!data.records.length) text(el("records"), "p", "記憶はありません。");
  for (const record of data.records) {
    const card = document.createElement("article"); el("records").append(card);
    text(card, "h2", `${statuses[record.status]} · ${record.kind}`);
    text(card, "p", `出所: ${record.sourceSession}/${record.sourceEvent} / 作成: ${record.createdAt} / 期限: ${record.expiresAt} / 人物限定: ${record.subjectKey ? "はい" : "いいえ"}`, "meta");
    if (record.relation) text(card, "p", `関係: ${relationLabels[record.relation] || record.relation} / 相手の記憶: ${record.relatedId || "なし"}`);
    const summary = document.createElement("textarea"); summary.value = record.summary; summary.maxLength = 400; summary.setAttribute("aria-label", "記憶の要約"); card.append(summary);
    const audience = selection(card, "公開範囲 ", [[0,"運用者のみ"],[1,"ライブ"],[2,"X"],[4,"ブログ"],[8,"Reflect"],[15,"全用途"]], record.audience);
    const certainty = selection(card, "不確実性 ", certainties.map((name,i) => [i,name]), record.certainty);
    for (const [label, approve] of [["修正して保留",false],["確認して承認",true]]) {
      const button = text(card, "button", label); button.disabled = record.status === 2;
      button.onclick = () => run(async () => {
        button.disabled = true;
        try { await request("PUT", `/api/memory/${encodeURIComponent(record.id)}`, { revision:record.revision, summary:summary.value, audience:Number(audience.value), certainty:Number(certainty.value), approve }); await load(); }
        finally { button.disabled = false; }
      });
    }
    const remove = text(card, "button", "削除"); remove.disabled = record.status === 2;
    remove.onclick = () => run(async () => { if (!confirm("この記憶の本文と人物キーを削除しますか？")) return; await request("DELETE", `/api/memory/${encodeURIComponent(record.id)}?revision=${record.revision}`); await load(); });
  }
}
el("reload").onclick = () => run(load);
el("previous").onclick = () => run(async () => { offset = Math.max(0, offset - 100); await load(); });
el("next").onclick = () => run(async () => { offset += 100; await load(); });
el("retention").onclick = () => run(async () => { await request("POST", "/api/memory/retention"); await load(); });
el("purge").onclick = () => run(async () => { if (!confirm("検証済み移行バックアップを削除しますか？ 原本や外部コピーは残ります。")) return; const result = await request("POST", "/api/memory/purge-backup"); el("message").textContent = result.note; });
el("candidate-form").onsubmit = event => { event.preventDefault(); run(async () => {
  const platform = el("viewer-platform").value;
  await request("POST", "/api/memory/candidates", { summary:el("candidate-summary").value, audience:Number(el("candidate-audience").value), certainty:0, factKey:el("fact-key").value || null, viewer:platform ? { platform, stableId:el("viewer-id").value } : null });
  el("candidate-summary").value = ""; el("viewer-id").value = ""; offset = 0; await load();
}); };
el("viewer-delete-form").onsubmit = event => { event.preventDefault(); run(async () => {
  if (!confirm("この視聴者の記憶をまとめて削除しますか？")) return;
  await request("POST", "/api/memory/delete-viewer", { platform:el("delete-platform").value, stableId:el("delete-viewer-id").value });
  el("delete-viewer-id").value = ""; await load();
}); };
run(load);
