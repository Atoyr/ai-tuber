// Adapts Studio's transient playback RMS events to a 0..1 mouth parameter.
// The renderer supplies setMouth once a real Live2D model has loaded.
export function connectPotofuMouth(setMouth, options = {}) {
  const makeSource = options.makeSource ?? (url => new EventSource(url));
  const after = options.setTimeout ?? globalThis.setTimeout.bind(globalThis);
  const cancel = options.clearTimeout ?? globalThis.clearTimeout.bind(globalThis);
  const source = makeSource('/api/events?replay=0');
  let timer = null;
  let disposed = false;
  let expressionTimer = null;
  let current = null;
  let lastSequence = -1;

  function resetExpression() {
    if (expressionTimer !== null) cancel(expressionTimer);
    expressionTimer = current = null;
    options.expression?.('neutral');
  }
  if (options.expression) {
    source.addEventListener('subtitle', event => {
      if (disposed) return;
      try {
        const { utteranceId, segment, emotion } = JSON.parse(event.data);
        if (!utteranceId || !Number.isInteger(segment)) return;
        current = { utteranceId, segment };
        if (expressionTimer !== null) cancel(expressionTimer);
        expressionTimer = after(resetExpression, 15000);
        options.expression(typeof emotion === 'string' ? emotion : 'neutral');
      } catch { resetExpression(); }
    });
    source.addEventListener('subtitle-end', event => {
      if (!current || disposed) return;
      try {
        const { utteranceId, segment } = JSON.parse(event.data);
        if (utteranceId === current.utteranceId && segment === current.segment) {
          closeMouth();
          resetExpression();
        }
      } catch { resetExpression(); }
    });
  }

  function closeMouth() {
    if (timer !== null) cancel(timer);
    timer = null;
    setMouth(0);
  }
  function onLevel(event) {
    if (disposed) return;
    try {
      const {level, sequence, at, utteranceId, segment} = JSON.parse(event.data);
      if (Number.isSafeInteger(sequence)) {
        const time = Date.parse(at);
        if (sequence <= lastSequence || !Number.isFinite(time) || Math.abs(Date.now() - time) > 1000) return;
        if (options.expression && utteranceId && (current?.utteranceId !== utteranceId || current.segment !== segment)) return;
        lastSequence = sequence;
      }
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
  source.onerror = () => { if (!disposed) { lastSequence = -1; closeMouth(); resetExpression(); } };
  closeMouth();
  return () => {
    if (disposed) return;
    disposed = true;
    source.close();
    resetExpression();
    closeMouth();
  };
}
