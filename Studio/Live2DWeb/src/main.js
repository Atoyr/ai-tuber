import { createLive2D } from 'live2d-web';
import { connectPotofuMouth } from '../../wwwroot/potofu-live2d-mouth.mjs';

const status = document.getElementById('status');
const host = document.getElementById('avatar');
const panel = document.getElementById('panel');
const panelToggle = document.getElementById('panel-toggle');
const isObs = new URLSearchParams(location.search).get('obs') === '1';

const PARAM_DEFS = [
  { group: '目・視線', id: 'ParamEyeLOpen', label: '左目 開閉', min: 0, max: 1, def: 1, step: 0.01 },
  { group: '目・視線', id: 'ParamEyeROpen', label: '右目 開閉', min: 0, max: 1, def: 1, step: 0.01 },
  { group: '目・視線', id: 'ParamEyeBallX', label: '視線 左右', min: -1, max: 1, def: 0, step: 0.02 },
  { group: '目・視線', id: 'ParamEyeBallY', label: '視線 上下', min: -1, max: 1, def: 0, step: 0.02 },
  { group: '目・視線', id: 'ParamEyeLSmile', label: '左目 笑顔', min: 0, max: 1, def: 0, step: 0.02 },
  { group: '目・視線', id: 'ParamEyeRSmile', label: '右目 笑顔', min: 0, max: 1, def: 0, step: 0.02 },
  { group: '目・視線', id: 'ParamEyeJitome', label: 'ジト目', min: 0, max: 1, def: 0, step: 0.02 },

  { group: '眉・照れ・口', id: 'ParamBrowLY', label: '左眉 上下', min: -1, max: 1, def: 0, step: 0.02 },
  { group: '眉・照れ・口', id: 'ParamBrowRY', label: '右眉 上下', min: -1, max: 1, def: 0, step: 0.02 },
  { group: '眉・照れ・口', id: 'ParamBrowLAngle', label: '左眉 角度', min: -1, max: 1, def: 0, step: 0.02 },
  { group: '眉・照れ・口', id: 'ParamBrowRAngle', label: '右眉 角度', min: -1, max: 1, def: 0, step: 0.02 },
  { group: '眉・照れ・口', id: 'ParamCheek', label: '照れ', min: 0, max: 1, def: 0, step: 0.02 },
  { group: '眉・照れ・口', id: 'ParamMouthOpenY', label: '口 開閉', min: 0, max: 1, def: 0, step: 0.01 },
  { group: '眉・照れ・口', id: 'ParamMouthForm', label: '口 変形', min: -1, max: 1, def: 0, step: 0.02 },

  { group: '顔・体・髪', id: 'ParamAngleZ', label: '顔 傾き', min: -30, max: 30, def: 0, step: 0.5 },
  { group: '顔・体・髪', id: 'ParamBodyAngleZ', label: '体 傾き', min: -10, max: 10, def: 0, step: 0.2 },
  { group: '顔・体・髪', id: 'ParamBreath', label: '呼吸', min: 0, max: 1, def: 0, step: 0.02 },
  { group: '顔・体・髪', id: 'ParamHairFront', label: '前髪揺れ', min: -1, max: 1, def: 0, step: 0.02 },
  { group: '顔・体・髪', id: 'ParamHairSide', label: '横髪揺れ', min: -1, max: 1, def: 0, step: 0.02 },
  { group: '顔・体・髪', id: 'ParamHairBack', label: '後髪揺れ', min: -1, max: 1, def: 0, step: 0.02 },
];

const EXPR_LABELS = {
  neutral: '通常',
  happy: '笑顔',
  shy: '照れ',
  surprised: '驚き',
  jitome: 'ジト目',
  troubled: '困り',
  angry: '怒り',
  wink: 'ウインク',
  laugh: '大笑い',
};

let model;
let disconnect = () => {};
let frameId;
let destroyed = false;

const availableParams = new Map(); // id -> { min, max, default }
const baseValues = new Map();      // current interpolated base values
const targetValues = new Map();    // target values (expressions / sliders)
const sliderInputs = new Map();    // id -> { input, output }
const exprButtons = new Map();     // name -> button
let expressions = [];              // [{ name, label, params: [{ Id, Value, Blend }] }]
let activeExprName = 'neutral';

const state = {
  idle: true,
  blink: true,
  mouseTrack: !isObs,
  sseMouth: 0,
  smoothSseMouth: 0,
  testMouthUntil: 0,
  blinkValue: 1,
  nextBlinkAt: performance.now() + 2600,
  blinkEndAt: 0,
  mouseX: 0,
  mouseY: 0,
  smoothMouseX: 0,
  smoothMouseY: 0,
};

function setStatus(message, s) {
  status.textContent = message;
  status.dataset.state = s;
}

function clamp(v, min, max) {
  return Math.max(min, Math.min(max, v));
}

function defaultFor(id) {
  const def = PARAM_DEFS.find(p => p.id === id);
  if (def) return def.def;
  const info = availableParams.get(id);
  return info ? info.default : 0;
}

function rangeFor(id) {
  const def = PARAM_DEFS.find(p => p.id === id);
  if (def) return [def.min, def.max];
  const info = availableParams.get(id);
  return info ? [info.min, info.max] : [-1, 1];
}

function syncSlider(id, val) {
  const ui = sliderInputs.get(id);
  if (!ui) return;
  if (document.activeElement !== ui.input) {
    ui.input.value = String(Number(val.toFixed(2)));
  }
  ui.output.textContent = val.toFixed(2);
}

function setActiveExprButton(name) {
  activeExprName = name;
  for (const [k, btn] of exprButtons.entries()) {
    btn.classList.toggle('active', k === name);
  }
}

function applyExpression(name) {
  const expr = expressions.find(e => e.name === name);
  // Reset expression-relevant parameters to their defaults first
  for (const def of PARAM_DEFS) {
    if (!availableParams.has(def.id)) continue;
    targetValues.set(def.id, def.def);
  }
  if (expr) {
    for (const p of expr.params) {
      if (!availableParams.has(p.Id)) continue;
      const [min, max] = rangeFor(p.Id);
      const base = defaultFor(p.Id);
      const v = p.Blend === 'Add' ? base + p.Value : p.Value;
      targetValues.set(p.Id, clamp(v, min, max));
    }
  }
  for (const [id, v] of targetValues.entries()) syncSlider(id, v);
  setActiveExprButton(name);
}

function resetAll() {
  for (const def of PARAM_DEFS) {
    if (!availableParams.has(def.id)) continue;
    targetValues.set(def.id, def.def);
    syncSlider(def.id, def.def);
  }
  state.testMouthUntil = 0;
  setActiveExprButton('neutral');
}

function triggerWink() {
  if (availableParams.has('ParamEyeRSmile')) {
    const prevSmile = targetValues.get('ParamEyeRSmile') ?? 0;
    const prevCheek = targetValues.get('ParamCheek') ?? 0;
    targetValues.set('ParamEyeRSmile', 1);
    syncSlider('ParamEyeRSmile', 1);
    if (availableParams.has('ParamCheek') && prevCheek < 0.35) {
      targetValues.set('ParamCheek', 0.35);
      syncSlider('ParamCheek', 0.35);
    }
    setTimeout(() => {
      if (destroyed) return;
      if (activeExprName !== 'wink') {
        targetValues.set('ParamEyeRSmile', prevSmile);
        syncSlider('ParamEyeRSmile', prevSmile);
        if (availableParams.has('ParamCheek') && prevCheek < 0.35) {
          targetValues.set('ParamCheek', prevCheek);
          syncSlider('ParamCheek', prevCheek);
        }
      }
    }, 600);
    return;
  }
  if (!availableParams.has('ParamEyeROpen')) return;
  const prev = targetValues.get('ParamEyeROpen') ?? 1;
  targetValues.set('ParamEyeROpen', 0);
  syncSlider('ParamEyeROpen', 0);
  setTimeout(() => {
    if (destroyed) return;
    if (activeExprName !== 'wink') {
      targetValues.set('ParamEyeROpen', prev);
      syncSlider('ParamEyeROpen', prev);
    }
  }, 550);
}

function triggerLipSyncTest() {
  state.testMouthUntil = performance.now() + 2600;
}

async function loadExpressionsFromManifest(modelUrl) {
  try {
    const res = await fetch(modelUrl, { cache: 'no-store' });
    if (!res.ok) return;
    const manifest = await res.json();
    const list = manifest?.FileReferences?.Expressions;
    if (!Array.isArray(list) || list.length === 0) return;

    const baseDir = modelUrl.slice(0, modelUrl.lastIndexOf('/') + 1);
    const loaded = [];
    for (const item of list) {
      if (!item?.Name || !item?.File) continue;
      const fileUrl = baseDir + item.File.split('/').map(encodeURIComponent).join('/');
      const er = await fetch(fileUrl, { cache: 'no-store' });
      if (!er.ok) continue;
      const data = await er.json();
      loaded.push({
        name: item.Name,
        label: EXPR_LABELS[item.Name] ?? item.Name,
        params: Array.isArray(data?.Parameters) ? data.Parameters : [],
      });
    }
    if (loaded.length > 0) {
      expressions = loaded;
    }
  } catch {
    // Fallback presets below will be used if manifest has no Expressions yet.
  }
}

function ensureFallbackExpressions() {
  if (expressions.length > 0) return;
  const fallback = [
    { name: 'neutral', label: '通常', params: [] },
    { name: 'wink', label: 'ウインク', params: [{ Id: 'ParamEyeROpen', Value: 0, Blend: 'Overwrite' }, { Id: 'ParamAngleZ', Value: 8, Blend: 'Overwrite' }] },
    { name: 'happy', label: 'にっこり', params: [{ Id: 'ParamEyeLOpen', Value: 0, Blend: 'Overwrite' }, { Id: 'ParamEyeROpen', Value: 0, Blend: 'Overwrite' }, { Id: 'ParamMouthOpenY', Value: 0.7, Blend: 'Overwrite' }] },
  ];
  expressions = fallback;
}

function buildPanel() {
  if (isObs || !panel) return;
  panel.textContent = '';

  if (panelToggle) {
    panelToggle.addEventListener('click', () => {
      const collapsed = panel.classList.toggle('collapsed');
      panelToggle.textContent = collapsed ? '操作パネルを表示' : '操作パネルを隠す';
      panelToggle.setAttribute('aria-expanded', String(!collapsed));
    });
  }

  // 1. Expression presets
  const exprSec = document.createElement('section');
  exprSec.className = 'p-sec';
  const exprTitle = document.createElement('h2');
  exprTitle.className = 'p-title';
  exprTitle.textContent = '表情プリセット';
  exprSec.appendChild(exprTitle);

  const exprGrid = document.createElement('div');
  exprGrid.className = 'expr-grid';
  for (const ex of expressions) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'expr-btn' + (ex.name === activeExprName ? ' active' : '');
    btn.textContent = ex.label;
    btn.dataset.expr = ex.name;
    btn.addEventListener('click', () => applyExpression(ex.name));
    exprButtons.set(ex.name, btn);
    exprGrid.appendChild(btn);
  }
  exprSec.appendChild(exprGrid);
  panel.appendChild(exprSec);

  // 2. Quick actions & auto toggles
  const actSec = document.createElement('section');
  actSec.className = 'p-sec';
  const actTitle = document.createElement('h2');
  actTitle.className = 'p-title';
  actTitle.textContent = 'アクション・自動動作';
  actSec.appendChild(actTitle);

  const actRow = document.createElement('div');
  actRow.className = 'act-row';
  const makeAct = (label, fn) => {
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'act-btn';
    b.textContent = label;
    b.addEventListener('click', fn);
    actRow.appendChild(b);
  };
  makeAct('ウインク', triggerWink);
  makeAct('口パクテスト', triggerLipSyncTest);
  makeAct('リセット', resetAll);
  actSec.appendChild(actRow);

  const makeToggle = (label, key) => {
    const row = document.createElement('div');
    row.className = 'toggle-row';
    const lab = document.createElement('label');
    const cb = document.createElement('input');
    cb.type = 'checkbox';
    cb.checked = state[key];
    cb.addEventListener('change', () => { state[key] = cb.checked; });
    lab.appendChild(cb);
    lab.appendChild(document.createTextNode(label));
    row.appendChild(lab);
    actSec.appendChild(row);
  };
  makeToggle('アイドル動作（呼吸・揺れ）', 'idle');
  makeToggle('自動まばたき', 'blink');
  if (availableParams.has('ParamEyeBallX') || availableParams.has('ParamAngleZ')) {
    makeToggle('マウス視線追従', 'mouseTrack');
  }
  panel.appendChild(actSec);

  // 3. Parameter sliders grouped
  const groups = new Map();
  for (const def of PARAM_DEFS) {
    if (!availableParams.has(def.id)) continue;
    if (!groups.has(def.group)) groups.set(def.group, []);
    groups.get(def.group).push(def);
  }

  for (const [groupName, defs] of groups.entries()) {
    const sec = document.createElement('section');
    sec.className = 'p-sec';
    const h = document.createElement('h2');
    h.className = 'p-title';
    h.textContent = groupName;
    sec.appendChild(h);

    const list = document.createElement('div');
    list.className = 'slider-group';
    for (const def of defs) {
      const row = document.createElement('div');
      row.className = 'slider-row';
      const label = document.createElement('label');
      label.textContent = def.label;
      label.htmlFor = `sl-${def.id}`;

      const input = document.createElement('input');
      input.id = `sl-${def.id}`;
      input.type = 'range';
      input.min = String(def.min);
      input.max = String(def.max);
      input.step = String(def.step);
      input.value = String(def.def);

      const output = document.createElement('output');
      output.textContent = def.def.toFixed(2);

      input.addEventListener('input', () => {
        const v = parseFloat(input.value);
        targetValues.set(def.id, v);
        baseValues.set(def.id, v);
        output.textContent = v.toFixed(2);
        setActiveExprButton('');
      });

      sliderInputs.set(def.id, { input, output });
      row.appendChild(label);
      row.appendChild(input);
      row.appendChild(output);
      list.appendChild(row);
    }
    sec.appendChild(list);
    panel.appendChild(sec);
  }
}

function attachMouseTracking() {
  if (isObs) return;
  window.addEventListener('pointermove', e => {
    const nx = (e.clientX / Math.max(1, window.innerWidth)) * 2 - 1;
    const ny = -((e.clientY / Math.max(1, window.innerHeight)) * 2 - 1);
    state.mouseX = clamp(nx, -1, 1);
    state.mouseY = clamp(ny, -1, 1);
  });
  window.addEventListener('pointerleave', () => {
    state.mouseX = 0;
    state.mouseY = 0;
  });
}

function startLoop() {
  const startMs = performance.now();
  let lastMs = startMs;

  function tick(now) {
    if (destroyed) return;
    const dt = Math.min(0.05, Math.max(0.001, (now - lastMs) / 1000));
    lastMs = now;
    const t = (now - startMs) / 1000;

    // 1. Smoothly interpolate base parameter values toward targets (expression easing)
    const lerpRate = 1 - Math.exp(-14 * dt);
    for (const [id, target] of targetValues.entries()) {
      const cur = baseValues.get(id) ?? defaultFor(id);
      const next = Math.abs(target - cur) < 0.001 ? target : cur + (target - cur) * lerpRate;
      baseValues.set(id, next);
    }

    // 2. Smooth mouse tracking
    const mRate = 1 - Math.exp(-8 * dt);
    const mxGoal = state.mouseTrack ? state.mouseX : 0;
    const myGoal = state.mouseTrack ? state.mouseY : 0;
    state.smoothMouseX += (mxGoal - state.smoothMouseX) * mRate;
    state.smoothMouseY += (myGoal - state.smoothMouseY) * mRate;

    // 3. Auto blink state machine
    if (state.blink) {
      if (state.blinkEndAt > 0) {
        if (now >= state.blinkEndAt) {
          state.blinkValue = 1;
          state.blinkEndAt = 0;
          state.nextBlinkAt = now + 2600 + Math.random() * 2800;
        }
      } else if (now >= state.nextBlinkAt) {
        state.blinkValue = 0;
        state.blinkEndAt = now + 130;
      }
    } else {
      state.blinkValue = 1;
      state.blinkEndAt = 0;
    }

    // 4. Compute idle offsets
    const idleOn = state.idle;
    const breathOff = idleOn ? 0.5 + 0.5 * Math.sin(t * ((Math.PI * 2) / 3.8)) : 0;
    const sway = idleOn ? Math.sin(t * 0.95) * 0.7 + Math.sin(t * 0.43 + 1.1) * 0.3 : 0;
    const headZ = idleOn ? Math.sin(t * 0.85 + 0.4) * 0.65 + Math.sin(t * 0.37) * 0.35 : 0;
    const hairLag = idleOn ? Math.sin(t * 0.85 - 0.15) * 0.55 + Math.sin(t * 1.7 + 0.3) * 0.15 : 0;

    // 5. Lip-sync smoothing (fast attack, softer release) & test wave
    const mouthSpeed = state.sseMouth > state.smoothSseMouth ? 26 : 16;
    const mouthRate = 1 - Math.exp(-mouthSpeed * dt);
    state.smoothSseMouth += (state.sseMouth - state.smoothSseMouth) * mouthRate;
    if (state.sseMouth === 0 && state.smoothSseMouth < 0.002) state.smoothSseMouth = 0;

    let testMouth = 0;
    if (now < state.testMouthUntil) {
      const u = (state.testMouthUntil - now) / 1000;
      testMouth = clamp(0.45 + 0.42 * Math.sin(u * 17.5) * Math.cos(u * 6.3), 0, 1);
    }

    // 6. Push final parameters to Live2D model
    const smileL = baseValues.get('ParamEyeLSmile') ?? 0;
    const smileR = baseValues.get('ParamEyeRSmile') ?? 0;

    for (const id of availableParams.keys()) {
      const [min, max] = rangeFor(id);
      let v = baseValues.get(id) ?? defaultFor(id);

      if (id === 'ParamBreath') {
        v = clamp(v + breathOff, min, max);
      } else if (id === 'ParamBodyAngleZ') {
        v = clamp(v + sway * 3.5, min, max);
      } else if (id === 'ParamAngleZ') {
        v = clamp(v + headZ * 10.0 + state.smoothMouseX * 5.0, min, max);
      } else if (id === 'ParamHairFront') {
        v = clamp(v + hairLag * 0.6, min, max);
      } else if (id === 'ParamHairSide') {
        v = clamp(v + hairLag * 0.75, min, max);
      } else if (id === 'ParamHairBack') {
        v = clamp(v + hairLag * 0.85, min, max);
      } else if (id === 'ParamEyeBallX') {
        v = clamp(v + state.smoothMouseX * 0.9, min, max);
      } else if (id === 'ParamEyeBallY') {
        v = clamp(v + state.smoothMouseY * 0.85, min, max);
      } else if (id === 'ParamEyeLOpen') {
        v = smileL > 0.5 ? v : v * state.blinkValue;
      } else if (id === 'ParamEyeROpen') {
        v = smileR > 0.5 ? v : v * state.blinkValue;
      } else if (id === 'ParamMouthOpenY') {
        v = clamp(Math.max(v, state.smoothSseMouth, testMouth), min, max);
      }

      model.setParameter(id, v);
    }

    frameId = requestAnimationFrame(tick);
  }

  frameId = requestAnimationFrame(tick);
}

async function start() {
  try {
    const response = await fetch('/api/live2d/manifest', { cache: 'no-store' });
    if (response.status === 404) throw new Error('選択中のLive2Dモデルが見つかりません。');
    if (!response.ok) throw new Error('モデルファイルを読み込めません。');
    const config = await response.json();

    model = await createLive2D({
      container: host,
      coreUrl: '/api/live2d/core.js',
      src: config.model,
      fit: 'full',
      maxFps: 30,
      retries: 0,
      onError: () => setStatus('Live2Dの描画が停止しました。ページを再読み込みしてください。', 'error'),
    });
    if (destroyed) { model.dispose(); return; }

    for (const p of model.getModelInfo().parameters ?? []) {
      availableParams.set(p.id, {
        min: p.min ?? -1,
        max: p.max ?? 1,
        default: p.default ?? 0,
      });
      const def = defaultFor(p.id);
      baseValues.set(p.id, def);
      targetValues.set(p.id, def);
    }

    await loadExpressionsFromManifest(config.model);
    ensureFallbackExpressions();
    buildPanel();
    attachMouseTracking();

    const mouth = availableParams.has('ParamMouthOpenY');
    const eyes = availableParams.has('ParamEyeLOpen') && availableParams.has('ParamEyeROpen');
    disconnect = connectPotofuMouth(value => { if (mouth) state.sseMouth = value; }, {
      expression(tag) {
        const mapped = config.expressionMap?.[tag] ?? tag;
        const fallback = tag === 'joy' || tag === 'fun' ? 'happy' : 'neutral';
        applyExpression(expressions.some(e => e.name === mapped) ? mapped : fallback);
      },
    });

    startLoop();
    window.__potofuControl = {
      applyExpression,
      resetAll,
      setParam(id, v) {
        if (!availableParams.has(id)) return;
        targetValues.set(id, v);
        baseValues.set(id, v);
        syncSlider(id, v);
      },
      setState(k, v) { state[k] = v; },
      listExpressions: () => expressions.map(e => ({ name: e.name, label: e.label })),
      listParams: () => Array.from(availableParams.keys()),
    };

    setStatus(mouth && eyes ? 'ポトフを表示中' : 'モデルに目または口の標準パラメータがありません。', mouth && eyes ? 'ready' : 'partial');
  } catch (error) {
    setStatus(error instanceof Error ? error.message : 'Live2Dの初期化に失敗しました。', 'error');
  }
}

window.addEventListener('pagehide', () => {
  destroyed = true;
  cancelAnimationFrame(frameId);
  disconnect();
  model?.dispose();
}, { once: true });

start();
