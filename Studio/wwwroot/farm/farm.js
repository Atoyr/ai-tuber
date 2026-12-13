"use strict";
const obs = new URLSearchParams(location.search).get("obs") === "1";
const byId = (id) => document.getElementById(id);
const statusText = byId("status");
const voice = byId("voice");
document.body.classList.toggle("obs", obs);
byId("world").inert = obs;

let state;
let selected = 0;
let playing = false;
let enabled = false;
let speaking;
let pending;
let session;
let returnToPath;

const tiles = Array.from({ length: 12 }, (_, tile) => {
  const button = document.createElement("button");
  button.setAttribute("aria-label", "かぼちゃ " + (tile + 1));
  const icon = document.createElement("i");
  icon.className = "pumpkin";
  button.append(icon);
  if (!obs) button.onclick = () => play("pick", tile);
  byId("tiles").append(button);
  return button;
});

function select(tile) {
  tiles[selected].classList.remove("selected");
  selected = tile;
  if (!obs) tiles[selected].classList.add("selected");
}

function render(next) {
  if (state && next.revision <= state.revision) return;
  state = next;
  byId("count").textContent = next.count + " / 12";
  tiles.forEach((button, i) => {
    button.disabled = !!(next.harvested & (1 << i));
  });
  const last = next.last;
  if (last < 0) select(0);
  else if (next.count < 12) {
    let i = (last + 1) % 12;
    while (tiles[i].disabled) i = (i + 1) % 12;
    select(i);
  }
  const hero = byId("farmer");
  hero.style.left = (next.dish ? 20 : last < 0 ? 48 : 58.45 + (last % 4) * 5.44) + "%";
  hero.style.top = (next.dish ? 56 : last < 0 ? 65.6 : 62 + Math.floor(last / 4) * 7.53) + "%";
  // 手前の実を取った後は、奥に残っている実が見えるように畑の脇へ戻る。
  clearTimeout(returnToPath);
  if (last >= 4 && next.count < 12) {
    returnToPath = setTimeout(() => {
      hero.style.left = "51%";
    }, 810);
  }
  byId("kitchen").hidden = next.count !== 12 || !!next.dish;
  const dish = next.dish === "soup" ? "かぼちゃスープ" : "かぼちゃプリン";
  byId("message").textContent = next.dish
    ? "★ " + dish + " 完成！ ★"
    : next.count === 12
      ? "大収穫！ 料理を選ぼう"
      : next.count
        ? "あと " + (12 - next.count) + " 個で収穫完了！"
        : "かぼちゃを 12 個収穫しよう！";
}

async function post(path, data, signal) {
  if (!session) session = await (await fetch("/api/session", { cache: "no-store" })).json();
  const res = await fetch("/api/" + path, {
    method: "POST",
    signal,
    headers: { "Content-Type": "application/json", [session.header]: session.token },
    body: JSON.stringify(data),
  });
  if (res.status === 403) session = null;
  if (!res.ok) {
    const error = await res.json().catch(() => ({}));
    if (res.status === 409 && path === "farm/play") render(error);
    throw new Error(error.error || "状態が変わりました。もう一度お試しください。");
  }
  return res.status === 204 ? null : res.json();
}

// プレイを止めずに一つずつ再生。連続収穫中の古い台詞は読み上げない。
async function announce(revision) {
  if (!enabled) return;
  pending = revision;
  if (speaking) return;
  const controller = new AbortController();
  speaking = controller;
  try {
    while (enabled && pending != null) {
      const current = pending;
      pending = null;
      statusText.textContent = "ぽとふが実況中…";
      await post("farm/voice", { revision: current }, controller.signal);
    }
    if (enabled) statusText.textContent = "実況オン";
  } catch (error) {
    if (!controller.signal.aborted) statusText.textContent = error.message;
  } finally {
    if (speaking === controller) speaking = null;
  }
}

function silence() {
  pending = null;
  speaking?.abort();
  speaking = null;
}

async function play(action, tile) {
  if (playing || !state || obs) return;
  playing = true;
  try {
    const next = await post("farm/play", { revision: state.revision, action, tile });
    render(next);
    announce(next.revision);
  } catch (error) {
    statusText.textContent = error.message;
  } finally {
    playing = false;
  }
}

if (!obs) {
  voice.onclick = () => {
    enabled = !enabled;
    voice.setAttribute("aria-pressed", String(enabled));
    voice.textContent = enabled ? "定型実況をオフ" : "定型実況をオン";
    statusText.textContent = enabled ? "実況オン" : "実況オフ";
    if (enabled && state) announce(state.revision);
    else silence();
    voice.blur();
  };
  byId("reset").onclick = (event) => {
    event.currentTarget.blur();
    play("reset");
  };
  for (const dish of ["soup", "pudding"]) byId(dish).onclick = () => play(dish);
  addEventListener("pagehide", silence);
  addEventListener("keydown", (e) => {
    if (
      !state ||
      state.count === 12 ||
      e.altKey ||
      e.ctrlKey ||
      e.metaKey ||
      e.target.closest("#conversation")
    )
      return;
    if (e.code === "Space" && !e.target.closest("header")) {
      e.preventDefault();
      if (!e.repeat) play("pick", selected);
      return;
    }
    const delta = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -4, ArrowDown: 4 }[e.key];
    if (!delta) return;
    e.preventDefault();
    let i = selected;
    do {
      i = (i + delta + 12) % 12;
    } while (tiles[i].disabled && i !== selected);
    select(i);
    tiles[i].focus();
  });
}

const events = new EventSource("/api/events?replay=0");
events.addEventListener("farm", (ev) => render(JSON.parse(ev.data)));
events.onopen = async () => {
  // 新しい Studio プロセスでは連番が 0 から始まる。
  state = null;
  session = null;
  const res = await fetch("/api/farm", { cache: "no-store" });
  if (res.ok) {
    render(await res.json());
    statusText.textContent = enabled ? "実況オン" : "実況オフ";
  }
};
events.onerror = () => {
  statusText.textContent = "Studio に再接続中…";
};

if (!obs) {
  const ai = byId("ai"),
    source = byId("source"),
    target = byId("target");
  const info = byId("ai-status"),
    chat = byId("chat"),
    dialogue = byId("dialogue");
  let active = false,
    busy = false,
    polling = false,
    notice = "";

  function showSource() {
    target.hidden = source.value === "manual";
    target.placeholder = source.value === "twitch" ? "チャンネル名" : "動画 ID";
    if (!active && !notice)
      info.textContent = target.hidden
        ? "この PC で生成・読み上げ"
        : "開始時に選択サービスからコメントを受信します";
  }
  source.onchange = () => {
    target.value = "";
    notice = "";
    showSource();
  };
  function setMode(status) {
    const previous = active;
    active = status.farm;
    if (active && enabled) voice.click();
    if (active) {
      source.value = status.source;
      target.hidden = true;
    }
    if (previous !== active) {
      notice = "";
      dialogue.textContent = "";
      dialogue.hidden = true;
    }
    voice.disabled = busy || active;
    source.disabled = target.disabled = busy || active;
    chat.hidden = !active;
    ai.disabled = busy || status.state === "Stopping";
    ai.setAttribute("aria-pressed", String(active));
    ai.textContent = active ? "AI 実況を停止" : "AI 実況を開始";
    if (active) {
      statusText.textContent = "AI 実況と雑談";
      info.textContent =
        status.state === "Faulted"
          ? "接続に失敗しました。停止して設定を確認してください。"
          : status.errors
            ? "生成エラーあり。ローカル AI の起動を確認してください。"
            : "このタブを閉じても「停止」まで続きます";
    } else {
      if (previous) statusText.textContent = "実況オフ";
      showSource();
    }
    if (notice) info.textContent = notice;
  }
  async function refresh() {
    if (busy || polling) return;
    polling = true;
    try {
      const res = await fetch("/api/farm/ai", { cache: "no-store" });
      if (res.ok && !busy) setMode(await res.json());
    } catch {
      info.textContent = "Studio に再接続中…";
    } finally {
      polling = false;
    }
  }
  ai.onclick = async () => {
    if (busy) return;
    if (!active && source.value !== "manual" && !target.value.trim()) {
      target.focus();
      return;
    }
    notice = "";
    busy = ai.disabled = true;
    info.textContent = active ? "停止しています…" : "ローカル AI を確認しています…";
    if (enabled) voice.click();
    voice.disabled = true;
    try {
      if (active) await post("unified/stop?farmOnly=true", {});
      else
        await post("unified/start", {
          farm: true,
          source: source.value,
          target: target.value.trim(),
          avatar: false,
        });
    } catch (error) {
      notice = error.message;
    } finally {
      busy = false;
      ai.blur();
      await refresh();
    }
  };
  chat.onsubmit = async (e) => {
    e.preventDefault();
    const input = byId("text"),
      text = input.value.trim();
    if (!text || !active) return;
    try {
      await post("live/comment?farmOnly=true", { author: byId("author").value.trim() || "視聴者", text });
      if (input.value.trim() === text) input.value = "";
      notice = "";
      input.focus();
      dialogue.hidden = false;
      dialogue.textContent = "コメントを受け付けました";
    } catch (error) {
      info.textContent = notice = error.message;
    }
  };
  events.addEventListener("subtitle", (e) => {
    if (!active) return;
    dialogue.hidden = false;
    dialogue.textContent = "ぽとふ　" + JSON.parse(e.data).text;
  });
  refresh();
  setInterval(refresh, 2500);
}
