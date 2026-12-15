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

test('expressions follow the active segment and reset on timeout, disconnect and disposal', () => {
  const handlers = {};
  const source = {addEventListener: (name, fn) => { handlers[name] = fn; }, close() {}};
  let value, timeout;
  const dispose = connectPotofuMouth(() => {}, {
    makeSource: () => source, expression: name => { value = name; },
    setTimeout(fn) { timeout = fn; return 1; }, clearTimeout() { timeout = null; },
  });
  const send = (name, segment) => handlers[name]({data: JSON.stringify({utteranceId:'u', segment, emotion:'joy'})});
  send('subtitle', 2);
  send('subtitle-end', 1);
  assert.equal(value, 'joy');
  send('subtitle-end', 2);
  assert.equal(value, 'neutral');
  send('subtitle', 3);
  timeout();
  assert.equal(value, 'neutral');
  send('subtitle', 4);
  source.onerror();
  assert.equal(value, 'neutral');
  send('subtitle', 5);
  dispose();
  assert.equal(value, 'neutral');
});

test('late, duplicated and mismatched playback levels do not reopen the mouth', () => {
  const handlers = {};
  const source = {addEventListener(name, fn) { handlers[name] = fn; }, close() {}};
  let mouth;
  const dispose = connectPotofuMouth(v => { mouth = v; }, {makeSource: () => source, expression() {}});
  const speech = {utteranceId: 'u', segment: 2};
  const send = (event, data) => handlers[event]({data: JSON.stringify({...speech, ...data})});
  const frame = {level: 0.1, at: new Date().toISOString(), sequence: 5};
  send('subtitle', {});
  send('audio-level', {...frame, segment: 1});
  send('audio-level', {...frame, at: 'invalid'});
  send('audio-level', {...frame, at: new Date(Date.now() - 5000).toISOString()});
  assert.equal(mouth, 0);
  send('audio-level', frame);
  assert.equal(mouth, 1);
  send('audio-level', {...frame, level: 0});
  assert.equal(mouth, 1);
  send('subtitle-end', {});
  send('audio-level', {...frame, sequence: 6});
  assert.equal(mouth, 0);
  dispose();
});
