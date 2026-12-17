"use strict";

/* ==========================================================================
 * AITuber Studio - フロントエンド
 * 素の HTML/CSS/JS。ビルド不要・外部ライブラリ不使用。
 * API 契約は docs/studio-architecture.md を参照。
 * ========================================================================== */

const MAX_LOG_ENTRIES = 500;

/* ---------- 小さなユーティリティ ---------- */

function qs(id) {
  return document.getElementById(id);
}

function formatTime(iso) {
  if (!iso) return "--:--";
  const d = new Date(iso);
  if (isNaN(d.getTime())) return "--:--";
  const hh = String(d.getHours()).padStart(2, "0");
  const mm = String(d.getMinutes()).padStart(2, "0");
  return `${hh}:${mm}`;
}

/* 操作トークン。状態を変える要求 (POST/PUT) には必須 (別サイトからの操作を防ぐ)。
 * 同一オリジンの GET /api/session でだけ取得できる。Studio を再起動すると変わるので、403 なら取り直して1回だけ再試行する */
let sessionToken = null;
let sessionTokenHeader = "X-Studio-Token";

async function loadSessionToken() {
  try {
    const res = await fetch("/api/session", { cache: "no-store" });
    if (!res.ok) return false;
    const data = await res.json();
    sessionToken = data.token;
    if (data.header) sessionTokenHeader = data.header;
    return true;
  } catch (_) {
    return false;
  }
}

async function sendRequest(method, path, body) {
  const headers = {};
  if (body !== undefined) headers["Content-Type"] = "application/json";
  if (method !== "GET" && sessionToken) headers[sessionTokenHeader] = sessionToken;
  return fetch(path, {
    method,
    headers,
    body: body !== undefined ? JSON.stringify(body) : undefined,
  });
}

/* fetch ラッパー。失敗はログ欄に出しつつ null を返す(UI を止めない) */
async function apiRequest(method, path, body) {
  try {
    let res = await sendRequest(method, path, body);
    if (res.status === 403 && method !== "GET" && await loadSessionToken()) {
      res = await sendRequest(method, path, body);
    }
    let data = null;
    try {
      data = await res.json();
    } catch (_) {
      data = null;
    }
    if (!res.ok) {
      const msg = (data && data.error) ? data.error : `HTTP ${res.status}`;
      appendLog({ at: new Date().toISOString(), level: "error", message: `${method} ${path} 失敗: ${msg}` }, "log-error");
      return { ok: false, data, error: msg };
    }
    return { ok: true, data };
  } catch (err) {
    appendLog({ at: new Date().toISOString(), level: "error", message: `${method} ${path} 通信エラー: ${err.message}` }, "log-error");
    return { ok: false, data: null, error: err.message };
  }
}

const api = {
  get: (path) => apiRequest("GET", path),
  post: (path, body) => apiRequest("POST", path, body === undefined ? {} : body),
  put: (path, body) => apiRequest("PUT", path, body),
};

/* ==========================================================================
 * 会話ログタイムライン
 * ========================================================================== */

const logTimeline = qs("log-timeline");
const jumpLatestBtn = qs("jump-latest-btn");
let followLatest = true;

logTimeline.addEventListener("scroll", () => {
  const distanceFromBottom =
    logTimeline.scrollHeight - logTimeline.scrollTop - logTimeline.clientHeight;
  followLatest = distanceFromBottom < 24;
  jumpLatestBtn.classList.toggle("hidden", followLatest);
});

jumpLatestBtn.addEventListener("click", () => {
  followLatest = true;
  scrollLogToBottom();
  jumpLatestBtn.classList.add("hidden");
});

function scrollLogToBottom() {
  logTimeline.scrollTop = logTimeline.scrollHeight;
}

const LOG_LABELS = {
  comments: "コメント",
  reply: "発話",
  skip: "skip",
  freetalk: "フリートーク",
  note: "配信メモ候補 (承認待ち)",
  commentary: "実況",
  topic: "話題",
  turn: "ターン",
  avatar: "表情",
  "log-info": "info",
  "log-error": "error",
};

function describeLogPayload(kind, payload) {
  switch (kind) {
    case "comments": {
      const list = Array.isArray(payload.comments) ? payload.comments : [];
      return list.map((c) => `${c.author}: ${c.text}`).join(" / ") || "(コメントなし)";
    }
    case "reply":
    case "commentary":
      return payload.text || "";
    case "skip":
      return payload.reason || "";
    case "topic":
      return `${payload.kind}: ${payload.reason || ""}`;
    case "turn":
      return `${payload.turnId} ${payload.kind} → ${payload.status}${payload.detail ? ` (${payload.detail})` : ""}`;
    case "avatar":
      return `${payload.adapter}: ${payload.state} - ${payload.detail || ""}`;
    case "freetalk":
      return "(自動フリートーク)";
    case "note":
      return payload.summary || "";
    case "log-info":
    case "log-error":
      return payload.message || "";
    default:
      return JSON.stringify(payload);
  }
}

function appendLog(payload, kind) {
  const entry = document.createElement("div");
  entry.className = `log-entry type-${kind}`;

  const time = document.createElement("span");
  time.className = "log-time";
  time.textContent = formatTime(payload.at);

  const tag = document.createElement("span");
  tag.className = "log-tag";
  tag.textContent = LOG_LABELS[kind] || kind;

  const body = document.createElement("span");
  body.className = "log-body";
  body.textContent = describeLogPayload(kind, payload);

  entry.appendChild(time);
  entry.appendChild(tag);
  entry.appendChild(body);
  logTimeline.appendChild(entry);

  while (logTimeline.children.length > MAX_LOG_ENTRIES) {
    logTimeline.removeChild(logTimeline.firstChild);
  }

  if (followLatest) {
    scrollLogToBottom();
  }
}

/* ==========================================================================
 * 状態バッジ
 * ========================================================================== */

const STATE_LABELS = {
  NotConfigured: "未設定",
  Stopped: "停止",
  Starting: "起動中",
  Running: "稼働中",
  RunningExternal: "稼働中(外部)",
  Stopping: "停止中",
  Faulted: "異常",
};

function setBadge(el, prefix, state, tooltip) {
  el.className = `badge state-${(state || "unknown").toLowerCase()}`;
  const label = STATE_LABELS[state] || state || "-";
  el.textContent = `${prefix}: ${label}`;
  el.title = tooltip || (state === "NotConfigured" ? "パス未設定" : "");
}

/* ==========================================================================
 * ステータス取得・起動パネルの反映
 * ========================================================================== */

const badgeVoicevox = qs("badge-voicevox");
const badgePurupuru = qs("badge-purupuru");
const badgeLive = qs("badge-live");
const badgeCommentary = qs("badge-commentary");
const personaNameEl = qs("persona-name");
const liveInfoEl = qs("live-info");
const commentaryInfoEl = qs("commentary-info");
const badgeUnified = qs("badge-unified");
const unifiedInfoEl = qs("unified-info");
const unifiedAvatarInfoEl = qs("unified-avatar-info");
const unifiedSourceSelect = qs("unified-source");
const unifiedTargetRow = qs("unified-target-row");
const unifiedTargetInput = qs("unified-target");
const unifiedWindowSelect = qs("unified-window");
const unifiedGameInput = qs("unified-game");
const unifiedAvatarCheckbox = qs("unified-avatar");
const unifiedStartBtn = qs("unified-start-btn");
const unifiedStopBtn = qs("unified-stop-btn");

const voicevoxStartBtn = qs("voicevox-start-btn");
const voicevoxStopBtn = qs("voicevox-stop-btn");
const purupuruStartBtn = qs("purupuru-start-btn");
const purupuruStopBtn = qs("purupuru-stop-btn");
const purupuruOpenLink = qs("purupuru-open-link");
const startAllBtn = qs("start-all-btn");
const liveStartBtn = qs("live-start-btn");
const liveStopBtn = qs("live-stop-btn");
const commentaryWindowSelect = qs("commentary-window");
const commentaryGameInput = qs("commentary-game");
const windowsRefreshBtn = qs("windows-refresh-btn");
const commentaryStartBtn = qs("commentary-start-btn");
const commentaryStopBtn = qs("commentary-stop-btn");

function appStartDisabled(state) {
  return state === "Starting" || state === "Running" || state === "RunningExternal" || state === "NotConfigured";
}
function appStopDisabled(state) {
  return state === "NotConfigured" || state === "Stopped" || state === "RunningExternal" || !state;
}

function applyStatus(status) {
  if (!status) return;

  const vv = status.voicevox || {};
  const pp = status.purupuru || {};
  const live = status.live || {};
  const commentary = status.commentary || {};

  setBadge(badgeVoicevox, "VOICEVOX", vv.state, vv.version ? `version ${vv.version}` : undefined);
  setBadge(badgePurupuru, "PuruPuru", pp.state);
  setBadge(badgeLive, "Live", live.state);
  setBadge(badgeCommentary, "実況", commentary.state);

  voicevoxStartBtn.disabled = appStartDisabled(vv.state);
  voicevoxStopBtn.disabled = appStopDisabled(vv.state);
  purupuruStartBtn.disabled = appStartDisabled(pp.state);
  purupuruStopBtn.disabled = appStopDisabled(pp.state);
  // PuruPuru はブラウザで表示する Web アプリ。サーバ稼働中のみ「画面を開く」リンクを出す
  if (pp.url) {
    purupuruOpenLink.href = pp.url;
  }
  if (pp.state === "Running" || pp.state === "RunningExternal") {
    purupuruOpenLink.hidden = !purupuruOpenLink.href || purupuruOpenLink.getAttribute("href") === "#";
  } else if (pp.state) {
    purupuruOpenLink.hidden = true;
  }

  const liveBusy = live.state === "Starting" || live.state === "Stopping";
  liveStartBtn.disabled = liveBusy || live.state === "Running";
  // Faulted でも停止 (資源の解放) はできるようにする。停止後に再開始できる
  liveStopBtn.disabled = liveBusy || !live.state || live.state === "Stopped";

  if (live.persona) {
    personaNameEl.textContent = live.persona;
  }

  const infoParts = [];
  if (live.source) infoParts.push(`ソース: ${live.source}`);
  if (live.startedAt) infoParts.push(`開始: ${formatTime(live.startedAt)}`);
  if (live.speechMode === "lowLatency") {
    infoParts.push("発話: 低遅延 (⚠ 文ごとに即発話。流れた音声は撤回できません)");
  } else if (live.speechMode) {
    infoParts.push("発話: 安全優先 (全文審査後)");
  }
  if (live.droppedComments > 0) infoParts.push(`破棄コメント: ${live.droppedComments}件`);
  const liveUsage = formatUsage(live.llmUsage);
  if (liveUsage) infoParts.push(liveUsage);
  if (status.events && status.events.dropped > 0) infoParts.push(`ログ破棄: ${status.events.dropped}件`);
  liveInfoEl.textContent = infoParts.join(" / ");

  const commentaryBusy = commentary.state === "Starting" || commentary.state === "Stopping";
  commentaryStartBtn.disabled = commentaryBusy || commentary.state === "Running";
  if (typeof commentary.localVision === "boolean") {
    commentaryStartBtn.dataset.localVision = String(commentary.localVision);
    commentaryStartBtn.textContent = commentary.localVision ? "ローカル画像AIで実況開始" : "実況開始";
  }
  commentaryStopBtn.disabled = commentaryBusy || (commentary.state !== "Running" && commentary.state !== "Faulted");

  const commentaryParts = [];
  if (commentaryStartBtn.dataset.localVision === "true") commentaryParts.push("ローカル画像AI・変化検出中は毎秒2回取得、3枚を比較（外部送信なし）");
  if (commentary.window) commentaryParts.push(`対象: ${commentary.window}`);
  if (commentary.startedAt) commentaryParts.push(`開始: ${formatTime(commentary.startedAt)}`);
  const commentaryUsage = formatUsage(commentary.llmUsage);
  if (commentaryUsage) commentaryParts.push(commentaryUsage);
  commentaryInfoEl.textContent = commentaryParts.join(" / ");

  if (status.unified) {
    applyUnifiedStatus(status.unified);
  }
  if (status.observability) {
    applyObservability(qs("observability-live"), "配信", status.observability.live);
    applyObservability(qs("observability-unified"), "統合", status.observability.unified);
    applyObservability(qs("observability-commentary"), "実況", status.observability.commentary);
  }
}

// 運用状態 (TODO.md 第5段階)。値はサーバ側で伏せ字・集計済み。表示は textContent のみ
function formatSec(value) {
  return value === null || value === undefined ? "-" : `${Number(value).toFixed(1)}秒`;
}

function applyObservability(el, label, obs) {
  if (!el) return;
  if (!obs) {
    el.textContent = `${label}: 観測なし`;
    return;
  }
  const basis = obs.latencyBasis === "firstAudio" ? "選択→再生開始" : "選択→発話終了";
  const parts = [
    `${label}: 経過 ${formatSec(obs.durationSec)}`,
    `初回発話 ${formatSec(obs.firstSpeechSec)}`,
    `遅延(${basis}) 中央 ${formatSec(obs.latencyP50Sec)} / 95% ${formatSec(obs.latencyP95Sec)} (${obs.latencyCount}件)`,
    `最長沈黙 ${formatSec(obs.longestSilenceSec)} (長い沈黙 ${obs.silences}回)`,
    `ターン ${obs.turns} / 繰り返し候補 ${obs.repetitions}`,
    `審査不許可 ${obs.moderationRejects} / 期限切れ ${obs.timeouts} / 失敗 ${obs.failures} / 警告 ${obs.warnings} / エラー ${obs.errors}`,
  ];
    if (obs.droppedEvents > 0) parts.unshift(`直近の観測値のみ (古い${obs.droppedEvents}イベントを省略)。全配信の合計ではありません`);
  const discarded = obs.commentsDiscarded ? Object.entries(obs.commentsDiscarded).map(([k, v]) => `${k}:${v}`).join(" ") : "";
  parts.push(`拾ったコメント ${obs.commentsPicked}件${discarded ? ` / 破棄 ${discarded}` : ""}`);
  if (obs.lastIncident) parts.push(`直近の事象: ${formatTime(obs.lastIncident.at)} ${obs.lastIncident.category} ${obs.lastIncident.detail || ""}`);
  parts.push(obs.recording ? `記録中: ${obs.recordFile}` : obs.recordError ? `記録エラー: ${obs.recordError}` : "記録: なし (メモリ上のみ)");
  el.textContent = parts.join(" / ");
}

const AVATAR_LABELS = {
  Disabled: "無効",
  Connecting: "接続確認中",
  Active: "連携中",
  Unsupported: "非対応 (neutral 固定)",
  Error: "エラー (音声は継続)",
};

// トークン使用量 (プロバイダ報告値の累計)。非対応クライアントは「0」ではなく「不明」と出す
function formatUsage(usage) {
  if (!usage) return "";
  if (!usage.supported) return "トークン: 不明 (使用量を通知しないクライアント)";
  let text = `トークン 入力 ${usage.inputTokens} / 出力 ${usage.outputTokens}`;
  if (usage.cachedInputTokens > 0) text += ` (キャッシュ ${usage.cachedInputTokens})`;
  if (usage.responsesWithoutUsage > 0) text += ` / 使用量なし応答 ${usage.responsesWithoutUsage}件`;
  if (usage.incompleteStreams > 0) text += ` / 途中終了 ${usage.incompleteStreams}件 (途中までの値)`;
  const budget = usage.budget;
  if (budget) {
    if (budget.estimatedCost !== null && budget.estimatedCost !== undefined) {
      text += ` / 推定料金 ${budget.estimatedCost} ${budget.currency}${budget.lowerBound ? " 以上" : ""} (運用者設定の単価)`;
      if (budget.costLimit) text += ` / 上限 ${budget.costLimit}`;
    }
    if (budget.tokenLimit) text += ` / トークン上限 ${budget.tokenLimit}`;
    const level = budget.costLevel === "Exceeded" || budget.tokenLevel === "Exceeded" ? "⚠ 上限超過"
      : budget.costLevel === "Warning" || budget.tokenLevel === "Warning" ? "⚠ 上限に接近" : "";
    if (level) text += ` / ${level} (自動停止しません)`;
  }
  return text;
}

function applyUnifiedStatus(unified) {
  setBadge(badgeUnified, "統合", unified.state);
  const busy = unified.state === "Starting" || unified.state === "Stopping";
  unifiedStartBtn.disabled = busy || unified.state === "Running";
  unifiedStopBtn.disabled = busy || !unified.state || unified.state === "Stopped";

  // state イベント (状態だけ) では詳細を消さない
  if (!("turns" in unified)) return;
  const parts = [];
  if (unified.source) parts.push(`ソース: ${unified.source}`);
  parts.push(unified.farm ? "牧場・ローカル AI" : unified.window ? `画面: ${unified.window}` : "画面: なし");
  if (unified.startedAt) parts.push(`開始: ${formatTime(unified.startedAt)}`);
  if (unified.screenStatus) parts.push(unified.screenStatus);
  if (unified.state === "Running") {
    parts.push(`待ち ${unified.pendingComments}件 / 期限切れ ${unified.expiredComments}件 / 重複 ${unified.duplicateComments}件 / 破棄 ${unified.droppedComments}件`);
    parts.push(`ターン ${unified.turns} / LLM ${unified.llmCalls}回`);
    const errors = unified.llmErrors ? Object.entries(unified.llmErrors).map(([k, v]) => `${k}:${v}`).join(" ") : "";
    if (errors) parts.push(`LLM 失敗 ${errors}`);
  }
  const unifiedUsage = formatUsage(unified.llmUsage);
  if (unifiedUsage) parts.push(unifiedUsage);
  unifiedInfoEl.textContent = parts.join(" / ");
  applyAvatarStatus(unified.avatar);
}

function applyAvatarStatus(avatar) {
  if (!avatar) {
    unifiedAvatarInfoEl.textContent = "";
    return;
  }
  unifiedAvatarInfoEl.textContent =
    `表情連携 (${avatar.adapter}): ${AVATAR_LABELS[avatar.state] || avatar.state} - ${avatar.detail || ""}`;
}

async function refreshStatus() {
  const res = await api.get("/api/status");
  if (res.ok) {
    applyStatus(res.data);
  }
}

/* ---------- 起動パネルのボタン ---------- */

startAllBtn.addEventListener("click", async () => {
  startAllBtn.disabled = true;
  await api.post("/api/apps/start-all");
  startAllBtn.disabled = false;
  refreshStatus();
});

voicevoxStartBtn.addEventListener("click", async () => {
  await api.post("/api/apps/voicevox/start");
  refreshStatus();
});
voicevoxStopBtn.addEventListener("click", async () => {
  await api.post("/api/apps/voicevox/stop");
  refreshStatus();
});
purupuruStartBtn.addEventListener("click", async () => {
  await api.post("/api/apps/purupuru/start");
  refreshStatus();
});
purupuruStopBtn.addEventListener("click", async () => {
  await api.post("/api/apps/purupuru/stop");
  refreshStatus();
});

/* 配信画面 (OBS ブラウザソース用) の URL をクリップボードへ */
function bindOverlayCopy(buttonId, linkId) {
  const button = qs(buttonId);
  button.addEventListener("click", async () => {
    const url = qs(linkId).href;
    try {
      await navigator.clipboard.writeText(url);
      button.textContent = "コピーしました";
    } catch {
      button.textContent = url;
    }
    setTimeout(() => { button.textContent = "URLをコピー"; }, 2000);
  });
}
bindOverlayCopy("overlay-copy-btn", "overlay-link");
bindOverlayCopy("game-talk-copy-btn", "game-talk-link");
bindOverlayCopy("farm-copy-btn", "farm-link");
const potofuLive2dCopyBtn = qs("potofu-live2d-copy-btn");
potofuLive2dCopyBtn.addEventListener("click", async () => {
  const url = new URL("/avatar/live2d?obs=1", location.origin).toString();
  try {
    await navigator.clipboard.writeText(url);
    potofuLive2dCopyBtn.textContent = "コピーしました";
  } catch {
    potofuLive2dCopyBtn.textContent = url;
  }
});

/* ==========================================================================
 * 配信パネル
 * ========================================================================== */

const liveSourceSelect = qs("live-source");
const liveTargetRow = qs("live-target-row");
const liveTargetInput = qs("live-target");

function updateLiveTargetVisibility() {
  liveTargetRow.classList.toggle("hidden", liveSourceSelect.value === "manual");
}
liveSourceSelect.addEventListener("change", updateLiveTargetVisibility);
updateLiveTargetVisibility();

liveStartBtn.addEventListener("click", async () => {
  const source = liveSourceSelect.value;
  const body = { source };
  if (source !== "manual" && liveTargetInput.value.trim()) {
    body.target = liveTargetInput.value.trim();
  }
  await api.post("/api/live/start", body);
  refreshStatus();
});

liveStopBtn.addEventListener("click", async () => {
  await api.post("/api/live/stop");
  refreshStatus();
});

/* ==========================================================================
 * ゲーム実況パネル
 * ========================================================================== */

async function loadWindows() {
  const res = await api.get("/api/windows");
  const windows = (res.ok && res.data && Array.isArray(res.data.windows)) ? res.data.windows : [];
  const previous = commentaryWindowSelect.value;
  commentaryWindowSelect.textContent = "";

  for (const title of windows) {
    const opt = document.createElement("option");
    opt.value = title;
    opt.textContent = title;
    commentaryWindowSelect.appendChild(opt);
  }
  // 更新前の選択を維持する (一覧から消えていたら先頭に戻る)
  if (previous && windows.includes(previous)) {
    commentaryWindowSelect.value = previous;
  }
  fillUnifiedWindows(windows);
}

windowsRefreshBtn.addEventListener("click", loadWindows);

/* ==========================================================================
 * 統合セッション (コメント + 画面)
 * ========================================================================== */

function fillUnifiedWindows(windows) {
  const previous = unifiedWindowSelect.value;
  unifiedWindowSelect.textContent = "";
  const none = document.createElement("option");
  none.value = "";
  none.textContent = "(画面なし・コメントのみ)";
  unifiedWindowSelect.appendChild(none);
  for (const title of windows) {
    const opt = document.createElement("option");
    opt.value = title;
    opt.textContent = title;
    unifiedWindowSelect.appendChild(opt);
  }
  unifiedWindowSelect.value = previous && windows.includes(previous) ? previous : "";
}

function updateUnifiedTargetVisibility() {
  unifiedTargetRow.classList.toggle("hidden", unifiedSourceSelect.value === "manual");
}
unifiedSourceSelect.addEventListener("change", updateUnifiedTargetVisibility);
updateUnifiedTargetVisibility();

unifiedStartBtn.addEventListener("click", async () => {
  const body = { source: unifiedSourceSelect.value, avatar: unifiedAvatarCheckbox.checked };
  if (body.source !== "manual" && unifiedTargetInput.value.trim()) body.target = unifiedTargetInput.value.trim();
  if (unifiedWindowSelect.value) body.window = unifiedWindowSelect.value;
  if (unifiedGameInput.value.trim()) body.game = unifiedGameInput.value.trim();
  await api.post("/api/unified/start", body);
  refreshStatus();
});

unifiedStopBtn.addEventListener("click", async () => {
  await api.post("/api/unified/stop");
  refreshStatus();
});

commentaryStartBtn.addEventListener("click", async () => {
  const window = commentaryWindowSelect.value;
  if (!window) {
    appendLog({ at: new Date().toISOString(), level: "error", message: "対象ウィンドウを選択してください (一覧が空なら「一覧更新」)" }, "log-error");
    return;
  }
  const game = commentaryGameInput.value.trim();
  const localVision = commentaryStartBtn.dataset.localVision === "true";
  await api.post("/api/commentary/start", { window, game: game || null, localVision });
  refreshStatus();
});

commentaryStopBtn.addEventListener("click", async () => {
  await api.post("/api/commentary/stop");
  refreshStatus();
});

/* ---------- コメント注入フォーム ---------- */

const commentForm = qs("comment-form");
const commentAuthorInput = qs("comment-author");
const commentTextInput = qs("comment-text");

commentForm.addEventListener("submit", async (ev) => {
  ev.preventDefault();
  const author = commentAuthorInput.value.trim() || "テスト";
  const text = commentTextInput.value.trim();
  if (!text) return;
  const res = await api.post("/api/live/comment", { author, text });
  if (res.ok) {
    commentTextInput.value = "";
  }
});

/* ==========================================================================
 * 設定パネル
 * ========================================================================== */

const settingInputs = {
  freetalkAfterSec: qs("setting-freetalk-after-sec"),
  commentBatchSec: qs("setting-comment-batch-sec"),
  freetalkEnabled: qs("setting-freetalk-enabled"),
  speakerId: qs("setting-speaker-id"),
  paused: qs("setting-paused"),
  commentaryTimingMode: qs("setting-commentary-timing-mode"),
  captureIntervalSec: qs("setting-capture-interval-sec"),
  commentaryAfterSpeechSec: qs("setting-commentary-after-speech-sec"),
};

/* 実況の間隔方式に応じて、使われない方の秒数入力を無効化して分かりやすくする */
function updateCommentaryTimingInputs() {
  const afterSpeech = settingInputs.commentaryTimingMode.value === "afterSpeech";
  settingInputs.captureIntervalSec.disabled = afterSpeech;
  settingInputs.commentaryAfterSpeechSec.disabled = !afterSpeech;
}
settingInputs.commentaryTimingMode.addEventListener("change", updateCommentaryTimingInputs);
updateCommentaryTimingInputs();

const nextSessionInputs = {
  outputDevice: qs("setting-output-device"),
  llmProvider: qs("setting-llm-provider"),
  llmModel: qs("setting-llm-model"),
  personaDir: qs("setting-persona-dir"),
};

const secretsListEl = qs("secrets-list");
let pendingOutputDevice = null;

function readInputValue(input) {
  if (input.type === "checkbox") return input.checked;
  if (input.type === "number") return input.value === "" ? null : Number(input.value);
  return input.value;
}

function writeInputValue(input, value) {
  if (input.type === "checkbox") {
    input.checked = Boolean(value);
  } else {
    input.value = value === null || value === undefined ? "" : value;
  }
}

/* 変更 change 時に PUT /api/settings(変更項目のみ)。失敗したら元の値に戻す */
function wireSettingInput(input, group, key) {
  let lastKnownValue = readInputValue(input);
  input.addEventListener("change", async () => {
    const newValue = readInputValue(input);
    const body = { [group]: { [key]: newValue } };
    const res = await api.put("/api/settings", body);
    if (res.ok) {
      lastKnownValue = newValue;
      const current = await api.get("/api/settings");
      if (current.ok) renderOrigins(current.data.origins);
      if (key === "personaDir") await refreshAvatar();
    } else {
      writeInputValue(input, lastKnownValue);
    }
  });
  return {
    setKnownValue(value) {
      lastKnownValue = value;
      writeInputValue(input, value);
    },
  };
}

const wiredImmediate = {};
for (const [key, input] of Object.entries(settingInputs)) {
  wiredImmediate[key] = wireSettingInput(input, "immediate", key);
}
const wiredNextSession = {};
for (const [key, input] of Object.entries(nextSessionInputs)) {
  wiredNextSession[key] = wireSettingInput(input, "nextSession", key);
}

function renderSecrets(secrets) {
  secretsListEl.textContent = "";
  if (!secrets) return;
  for (const [key, value] of Object.entries(secrets)) {
    const badge = document.createElement("span");
    const isSet = value === "set";
    badge.className = `secret-badge ${isSet ? "set" : "unset"}`;
    badge.textContent = `${key}: ${isSet ? "設定済み" : "未設定"}`;
    secretsListEl.appendChild(badge);
  }
}

function renderOrigins(origins) {
  const list = qs("setting-origins");
  list.replaceChildren();
  for (const [name, source] of Object.entries(origins || {})) {
    const input = settingInputs[name] || nextSessionInputs[name];
    const label = input?.labels?.[0]?.textContent || ({source:"コメント取得元", target:"取得対象"})[name] || name;
    const row = document.createElement("div");
    row.className = "app-row";
    row.textContent = label + "　" + source;
    if (source === "studio.json") {
      const reset = document.createElement("button");
      reset.type = "button";
      reset.className = "btn";
      reset.textContent = "上書きを解除";
      reset.dataset.reset = name;
      reset.onclick = async () => {
        const result = await apiRequest("DELETE", "/api/settings/" + encodeURIComponent(name));
        if (result.ok) {
          await loadSettings();
          await loadDevices();
          await refreshAvatar();
        }
      };
      row.append(reset);
    }
    list.append(row);
  }
}

async function loadSettings() {
  const res = await api.get("/api/settings");
  if (!res.ok || !res.data) return;
  const { immediate, nextSession, secrets } = res.data;

  if (immediate) {
    for (const [key, wired] of Object.entries(wiredImmediate)) {
      if (key in immediate) wired.setKnownValue(immediate[key]);
    }
    updateCommentaryTimingInputs();
  }
  if (nextSession) {
    // outputDevice はデバイス一覧ロード後に反映するため保持しておく
    pendingOutputDevice = nextSession.outputDevice;
    for (const [key, wired] of Object.entries(wiredNextSession)) {
      if (key === "outputDevice") continue;
      if (key in nextSession) wired.setKnownValue(nextSession[key]);
    }
    if (nextSession.source) {
      liveSourceSelect.value = nextSession.source;
      updateLiveTargetVisibility();
    }
    if (nextSession.target) {
      liveTargetInput.value = nextSession.target;
    }
  }
  renderOrigins(res.data.origins);
  renderSecrets(secrets);
}

async function loadDevices() {
  const res = await api.get("/api/devices");
  const select = nextSessionInputs.outputDevice;
  select.textContent = "";
  const devices = (res.ok && res.data && Array.isArray(res.data.devices)) ? res.data.devices : [];

  for (const name of devices) {
    const opt = document.createElement("option");
    opt.value = name;
    opt.textContent = name;
    select.appendChild(opt);
  }

  if (pendingOutputDevice) {
    if (!devices.includes(pendingOutputDevice)) {
      const opt = document.createElement("option");
      opt.value = pendingOutputDevice;
      opt.textContent = pendingOutputDevice;
      select.appendChild(opt);
    }
    wiredNextSession.outputDevice.setKnownValue(pendingOutputDevice);
  } else if (devices.length > 0) {
    wiredNextSession.outputDevice.setKnownValue(devices[0]);
  }
}

/* ==========================================================================
 * SSE (Server-Sent Events)
 * ========================================================================== */

const connDot = qs("conn-dot");
const connText = qs("conn-text");

function setConnectionState(connected) {
  connDot.classList.toggle("connected", connected);
  connDot.classList.toggle("disconnected", !connected);
  connText.textContent = connected ? "接続中" : "切断";
}

function connectEvents() {
  const source = new EventSource("/api/events");

  source.addEventListener("open", () => setConnectionState(true));
  source.addEventListener("error", () => setConnectionState(false));

  const bind = (eventName, kind, handler) => {
    source.addEventListener(eventName, (ev) => {
      let payload;
      try {
        payload = JSON.parse(ev.data);
      } catch (_) {
        return;
      }
      appendLog(payload, kind);
      if (handler) handler(payload);
    });
  };

  bind("comments", "comments");
  bind("reply", "reply");
  bind("skip", "skip");
  bind("freetalk", "freetalk");
  bind("note", "note");
  bind("commentary", "commentary");
  bind("topic", "topic");
  bind("turn", "turn");
  bind("avatar", "avatar", applyAvatarStatus);

  source.addEventListener("log", (ev) => {
    let payload;
    try {
      payload = JSON.parse(ev.data);
    } catch (_) {
      return;
    }
    const kind = payload.level === "error" ? "log-error" : "log-info";
    appendLog(payload, kind);
  });

  source.addEventListener("state", (ev) => {
    try {
      const payload = JSON.parse(ev.data);
      applyStatus({
        voicevox: { state: payload.voicevox },
        purupuru: { state: payload.purupuru },
        live: { state: payload.live },
        commentary: { state: payload.commentary },
        unified: { state: payload.unified },
      });
    } catch (_) {
      /* ignore */
    }
  });

  return source;
}

/* ==========================================================================
 * 初期化
 * ========================================================================== */

async function refreshAvatar() {
  const result = await api.get("/api/overlay/config");
  const ready = value => value ? "準備完了" : "未設定";
  if (result.ok && result.data) {
    const {sdkReady, modelReady, pngReady} = result.data;
    qs("avatar-readiness").textContent = "SDK " + ready(sdkReady) + " ／ Live2D " + ready(modelReady) + " ／ PNG " + ready(pngReady);
  }
}

async function init() {
  setConnectionState(false);
  await loadSessionToken();
  await refreshStatus();
  await loadSettings();
  await refreshAvatar();
  await loadDevices();
  await loadWindows();
  connectEvents();
  // 実行中は運用状態 (観測値) を定期更新する。停止中・非表示のタブでは問い合わせない
  setInterval(() => {
    if (document.hidden) return;
    const running = [badgeLive, badgeUnified, badgeCommentary].some((b) => b && /state-(running|starting|stopping)/.test(b.className));
    if (running) refreshStatus();
  }, 5000);
}

init();
