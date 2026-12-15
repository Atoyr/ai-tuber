(() => {
  'use strict';
  const eyes = document.getElementById('eyes');
  const mouth = document.getElementById('mouth');
  const status = document.getElementById('status');
  const stopButton = document.getElementById('stop');
  const micButton = document.getElementById('mic');
  let mode = 'idle', generation = 0, stream = null, audio = null, raf = 0, demoTimer = 0, blinkTimer = 0, source = null, levelTimer = 0;

  function scheduleBlink() {
    blinkTimer = setTimeout(() => {
      eyes.style.opacity = '1';
      setTimeout(() => { eyes.style.opacity = '0'; scheduleBlink(); }, 135);
    }, 2500 + Math.random() * 3000);
  }

  async function stopMouth() {
    generation++;
    mode = 'idle';
    clearTimeout(demoTimer);
    clearTimeout(levelTimer);
    if (source) { source.close(); source = null; }
    cancelAnimationFrame(raf);
    const oldStream = stream, oldAudio = audio;
    stream = null; audio = null;
    if (oldStream) oldStream.getTracks().forEach(track => track.stop());
    if (oldAudio && oldAudio.state !== 'closed') await oldAudio.close();
    mouth.style.opacity = '0';
    stopButton.disabled = true;
    micButton.disabled = false;
    status.textContent = '待機中';
  }

  async function startStudio() {
    await stopMouth();
    if (!/^https?:$/.test(location.protocol)) {
      status.textContent = 'Studioを起動し、/avatar/png を開いてください。';
      return;
    }
    mode = 'studio'; stopButton.disabled = false;
    status.textContent = 'Studioに接続中…';
    source = new EventSource('/api/events?replay=0');
    source.onopen = () => { if (mode === 'studio') status.textContent = 'Studioの音声を待機中'; };
    source.onerror = () => { mouth.style.opacity = '0'; if (mode === 'studio') status.textContent = 'Studioに再接続中…'; };
    source.addEventListener('audio-level', event => {
      try {
        const level = JSON.parse(event.data).level;
        if (!Number.isFinite(level)) return;
        mouth.style.opacity = String(Math.max(0, Math.min(1, (level - 0.012) * 45)));
        clearTimeout(levelTimer);
        levelTimer = setTimeout(() => { mouth.style.opacity = '0'; }, 500);
      } catch { mouth.style.opacity = '0'; }
    });
  }
  document.getElementById('studio').addEventListener('click', startStudio);

  document.getElementById('demo').addEventListener('click', async () => {
    await stopMouth();
    mode = 'demo'; stopButton.disabled = false; status.textContent = '口パクのデモ中';
    let open = false;
    function tick() {
      if (mode !== 'demo') return;
      open = !open; mouth.style.opacity = open ? '1' : '0';
      demoTimer = setTimeout(tick, open ? 180 : 120);
    }
    tick();
  });

  micButton.addEventListener('click', async () => {
    await stopMouth();
    const requestId = ++generation;
    micButton.disabled = true;
    status.textContent = 'マイクへのアクセスを確認中…';
    try {
      if (!navigator.mediaDevices?.getUserMedia) throw new Error('このブラウザではマイク入力を利用できません。');
      const acquired = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: false }, video: false });
      if (generation !== requestId) { acquired.getTracks().forEach(track => track.stop()); return; }
      stream = acquired;
      audio = new AudioContext();
      await audio.resume();
      if (generation !== requestId) return;
      const analyser = audio.createAnalyser(); analyser.fftSize = 1024;
      audio.createMediaStreamSource(stream).connect(analyser);
      const data = new Float32Array(analyser.fftSize);
      mode = 'mic'; stopButton.disabled = false;
      status.textContent = 'マイク入力中（停止ボタンで終了）';
      function sample() {
        if (mode !== 'mic') return;
        analyser.getFloatTimeDomainData(data);
        let sum = 0; for (const value of data) sum += value * value;
        const rms = Math.sqrt(sum / data.length);
        mouth.style.opacity = String(Math.max(0, Math.min(1, (rms - 0.012) * 45)));
        raf = requestAnimationFrame(sample);
      }
      sample();
    } catch (error) {
      await stopMouth();
      status.textContent = 'マイクを使えません: ' + (error?.message || '不明なエラー');
    }
  });
  stopButton.addEventListener('click', stopMouth);
  window.addEventListener('pagehide', () => { clearTimeout(blinkTimer); stopMouth(); });
  scheduleBlink();
  if (/^https?:$/.test(location.protocol)) startStudio();
})();
