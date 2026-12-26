import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';

test('frame stepping reaches the intended PTS when the player truncates to microseconds', () => {
  const nodes = [];
  let us = 0;
  const document = {
    getElementById: () => null,
    createElement(tag) {
      const node = {
        tag, handlers: {}, readyState: 1, duration: 1.036,
        append() {}, insertBefore() {}, replaceChildren() {}, setAttribute() {},
        pause() {}, scrollIntoView() {},
        addEventListener(event, fn) { this.handlers[event] = fn; },
        get currentTime() { return us / 1e6; },
        set currentTime(seconds) {
          // Reproduce the two conversions observed with Chrome's seek path.
          const requestedUs = Math.trunc(seconds * 1e6);
          us = Math.trunc((requestedUs / 1e6) * 1e6);
          this.handlers.seeked();
        }
      };
      nodes.push(node);
      return node;
    }
  };
  const asset = new URL('../src/Gua.Playtest.Cli/DashboardAssets/review.js', import.meta.url);
  const render = runInNewContext(readFileSync(asset, 'utf8') + '\nrenderReview;', {document});
  const frames = [0, 876, 1035].map(pts => ({pts, mediaUs: pts * 1000, runUs: pts * 1000}));
  render(document.createElement('div'), {
    run: {state: 'Passed', details: []}, checkpoints: [], checkpointState: 'NotDefined',
    video: {
      state: 'Saved', mime: 'video/mp4',
      media: {width: 320, height: 240, timeBaseNumerator: 1, timeBaseDenominator: 1000,
        durationUs: 1036000, video: {}, identity: {}, firstRunUs: 0, lastRunUs: 1035000, stoppedRunUs: 1036000},
      interval: {frames, actions: [], states: []}
    }
  }, 'AA==');
  const input = nodes.find(n => n.tag === 'input');
  const next = nodes.find(n => n.textContent === '次のコマ');
  const back = nodes.find(n => n.textContent === '前のコマ');
  assert.equal(back.disabled, true);
  next.handlers.click();
  next.handlers.click();
  assert.ok(us >= 1035000 && us < 1036000, 'sought to ' + us + ' µs');
  assert.equal(input.value, '2');
  assert.equal(next.disabled, true);
  back.handlers.click();
  assert.ok(us >= 876000 && us < 1035000);
  assert.equal(input.value, '1');
  assert.equal(next.disabled, false);
});
