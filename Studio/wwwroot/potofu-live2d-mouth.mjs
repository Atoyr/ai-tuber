// Adapts Studio's transient playback RMS events to a 0..1 mouth parameter.
// The renderer supplies setMouth once a real Live2D model has loaded.
export function connectPotofuMouth(setMouth, options = {}) {
  const makeSource = options.makeSource ?? (url => new EventSource(url));
  const after = options.setTimeout ?? globalThis.setTimeout.bind(globalThis);
  const cancel = options.clearTimeout ?? globalThis.clearTimeout.bind(globalThis);
  const source = makeSource('/api/events?replay=0');
  let timer = null;
  let disposed = false;

  function closeMouth() {
    if (timer !== null) cancel(timer);
    timer = null;
    setMouth(0);
  }
  function onLevel(event) {
    if (disposed) return;
    try {
      const level = JSON.parse(event.data).level;
      if (typeof level !== 'number' || !Number.isFinite(level) || level < 0) {
        closeMouth();
        return;
      }
      setMouth(Math.max(0, Math.min(1, (level - 0.012) * 45)));
      if (timer !== null) cancel(timer);
      timer = after(closeMouth, 500);
    } catch {
      closeMouth();
    }
  }
  source.addEventListener('audio-level', onLevel);
  source.onerror = () => { if (!disposed) closeMouth(); };
  closeMouth();
  return () => {
    if (disposed) return;
    disposed = true;
    source.close();
    closeMouth();
  };
}
