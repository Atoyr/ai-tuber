import { test } from 'node:test';
import assert from 'node:assert/strict';
import { connectPotofuMouth } from '../Studio/wwwroot/potofu-live2d-mouth.mjs';

test('playback levels drive mouth and timeout, invalid data, disconnect and disposal close it', () => {
  const values = [];
  let callback;
  let timer;
  const source = {
    addEventListener(name, fn) { assert.equal(name, 'audio-level'); callback = fn; },
    close() { this.closed = true; },
  };
  const dispose = connectPotofuMouth(value => values.push(value), {
    makeSource(url) { assert.equal(url, '/api/events?replay=0'); return source; },
    setTimeout(fn, ms) { assert.equal(ms, 500); timer = fn; return 1; },
    clearTimeout() { timer = null; },
  });
  assert.equal(values.at(-1), 0);
  callback({ data: '{"level":0.05}' });
  assert.equal(values.at(-1), 1);
  timer();
  assert.equal(values.at(-1), 0);
  callback({ data: '{"level":0.02}' });
  assert.ok(values.at(-1) > 0 && values.at(-1) < 1);
  source.onerror();
  assert.equal(values.at(-1), 0);
  callback({ data: '{"level":"0.05"}' });
  assert.equal(values.at(-1), 0);
  callback({ data: 'not json' });
  assert.equal(values.at(-1), 0);
  dispose();
  assert.equal(source.closed, true);
  const count = values.length;
  callback({ data: '{"level":0.05}' });
  assert.equal(values.length, count);
  dispose();
  assert.equal(values.length, count);
});
