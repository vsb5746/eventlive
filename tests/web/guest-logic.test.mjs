// Fast tests of the guest player's decisions (D-116): node --test tests/web/*.test.mjs (also run by `dotnet test`, WebScriptTests).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';

const L = createRequire(import.meta.url)('../../web/assets/guest-logic.js');

test('on the cloud a missing playlist gets 3 restarts, then the guest moves to the PC (D-089)', () => {
  let tries = 0;
  const steps = [];
  for (let k = 0; k < 4; k++) {
    const d = L.recoverStep('missing', true, tries);
    tries = d.cloudTries;
    steps.push(d.step);
  }
  assert.deepEqual(steps, ['retry-cloud', 'retry-cloud', 'retry-cloud', 'fallback']);
  assert.equal(L.recoverStep('unreachable', true, 0).step, 'fallback');
});

test('a decoding error or a stall never moves a guest off the cloud; on the PC nothing counts tries', () => {
  assert.equal(L.recoverStep('error', true, 0).step, 'restart');
  assert.equal(L.recoverStep('stuck', true, 0).step, 'restart');
  assert.equal(L.recoverStep('network', true, 0).step, 'reload');
  assert.deepEqual(L.recoverStep('missing', false, 0), { step: 'restart', cloudTries: 0 });
  assert.equal(L.recoverStep('unreachable', false, 0).step, 'restart');
});

test('fatal hls.js errors map to the recover kinds', () => {
  const D = { MANIFEST_LOAD_ERROR: 'mle', MANIFEST_LOAD_TIMEOUT: 'mlt', MANIFEST_PARSING_ERROR: 'mpe', FRAG_LOAD_ERROR: 'fle' };
  const T = { NETWORK_ERROR: 'net', MEDIA_ERROR: 'media', OTHER_ERROR: 'other' };
  const e = (type, details, response, onCloud = false) => L.hlsErrorKind({ type, details, response }, onCloud, D, T);
  assert.deepEqual(e('net', 'mle', { code: 404 }, true), { kind: 'missing', delay: 2000, why: 'net:mle:404' });
  assert.deepEqual(e('net', 'fle', null, true), { kind: 'unreachable', delay: 0, why: 'net:fle' });
  assert.deepEqual(e('net', 'mlt'), { kind: 'missing', delay: 2000, why: 'net:mlt' });
  assert.deepEqual(e('net', 'fle'), { kind: 'network' });
  assert.equal(e('media', 'x').kind, 'media');
  assert.deepEqual(e('other', 'x'), { kind: 'error', delay: 3000, why: 'other:x' });
});

test('decoder trouble: recover, then swap audio codec, then start afresh; old errors are forgotten after 10 s', () => {
  let times = [];
  const step = (now) => { const m = L.mediaErrorStep(times, now); times = m.times; return m.step; };
  assert.deepEqual([step(0), step(1000), step(2000)], ['recover', 'swap', 'restart']);
  times = [];
  assert.deepEqual([step(0), step(11000)], ['recover', 'recover']);
});

test('the cushion grows 2 s from the second stall within 3 minutes, at most 4 s (D-097)', () => {
  let c = L.growCushion([], 0, 0);
  assert.deepEqual([c.extra, c.grew], [0, false]);
  c = L.growCushion(c.stalls, c.extra, 60000);
  assert.deepEqual([c.extra, c.grew, c.stalls], [2, true, [60000]]);
  c = L.growCushion(c.stalls, c.extra, 60000 + 181000); // the earlier stall is too old
  assert.equal(c.extra, 2);
  c = L.growCushion(c.stalls, c.extra, 60000 + 182000);
  assert.equal(c.extra, 4);
  c = L.growCushion(c.stalls, c.extra, 60000 + 183000);
  c = L.growCushion(c.stalls, c.extra, 60000 + 184000);
  assert.equal(c.extra, 4, 'never more than +4 s');
});

test('holding plays on with enough video in hand, or after 10 s', () => {
  const ranges = (...r) => ({ length: r.length, start: (k) => r[k][0], end: (k) => r[k][1] });
  assert.equal(L.bufferedAhead(ranges([0, 5], [10, 20]), 12), 8);
  assert.equal(L.bufferedAhead(ranges([10.2, 15]), 10), 5, 'a gap under 0.3 s counts');
  assert.equal(L.bufferedAhead(ranges([0, 5]), 6), 0);
  assert.equal(L.holdDone(4, 0, 0), true);
  assert.equal(L.holdDone(4.5, 2, 0), false, 'a grown cushion asks for more (4 + 2/2 s)');
  assert.equal(L.holdDone(0, 0, 10001), true);
});

test('stuck: 12 s without movement while live, only after it has played; 5 s for a standing picture', () => {
  let now = 0;
  const p = L.progress(() => now);
  const v = { time: 3, bufferedEnd: 9, started: true, hasSrc: true, holding: false, paused: false, ended: false, live: true };
  assert.equal(p.tick(v), false);
  now = 11999; assert.equal(p.tick(v), false);
  now = 12000; assert.equal(p.tick(v), true);
  now = 30000; assert.equal(p.tick({ ...v, live: false }), false, 'a replay is never "stuck"');
  now = 50000; assert.equal(p.tick({ ...v, started: false }), false, 'not judged before it has played');
  now = 55000; assert.equal(p.tick(v), false, 'the clock started again');
  now = 62000; assert.equal(p.tick(v), true);
  now = 70000; assert.equal(p.tick({ ...v, bufferedEnd: 10 }), false, 'video still arriving');
  p.liveSince = 75000;
  now = 85000; assert.equal(p.tick({ ...v, bufferedEnd: 10 }), false, 'counts from back to Live');
  now = 87000; assert.equal(p.tick({ ...v, bufferedEnd: 10 }), true);

  const s = { time: 3, hasSrc: true, started: true, userPaused: false };
  now = 0; const q = L.progress(() => now);
  assert.equal(q.standingStill(s), false);
  now = 5000; assert.equal(q.standingStill(s), true);
  assert.equal(q.standingStill({ ...s, userPaused: true }), false, 'a pause the guest chose is left alone');
  now = 6000; assert.equal(q.standingStill({ ...s, time: 4 }), false);
});

test('qualities: short sides, best first, the pick or the next lower one, and its hls.js level (D-099)', () => {
  assert.equal(L.shortSide(1080, 1920), 1080);
  assert.equal(L.shortSide(0, 720), 720);
  assert.deepEqual(L.qualityList([720, 1080, 0, 480, 720]), [1080, 720, 480]);
  const master = '#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1,RESOLUTION=1280x720\n720p/index.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=2,RESOLUTION=1080x1920\nindex.m3u8\n';
  assert.deepEqual(L.qualitiesIn(master), [720, 1080]);
  assert.equal(L.target([1080, 720, 480], 720), 720);
  assert.equal(L.target([720, 480], 1080), 720, 'a 1080p pick on a 720p stream');
  assert.equal(L.target([720, 480], 360), 480, 'below the lowest: the lowest');
  assert.equal(L.target([], 720), 0);
  const levels = [{ width: 1920, height: 1080 }, { width: 854, height: 480 }, { width: 1280, height: 720 }];
  assert.equal(L.levelFor(levels, 720), 2);
  assert.equal(L.levelFor(levels, 360), -1);
});

test('seconds behind live from the playlist clock and the server clock (D-123)', () => {
  assert.equal(L.clockOffset(1000, 1200, 'Wed, 16 Dec 2026 10:00:00 GMT'), Date.parse('2026-12-16T10:00:00Z') + 500 - 1100);
  assert.equal(L.clockOffset(1000, 5000, 'Wed, 16 Dec 2026 10:00:00 GMT'), null, 'a slow answer says little');
  assert.equal(L.clockOffset(1000, 1200, null), null);
  assert.equal(L.behindLive(20_000, 0, 12_345), 7.7);
  assert.equal(L.behindLive(20_000, 2000, 12_000), 10, 'this device runs 2 s slow');
  assert.equal(L.behindLive(20_000, 0, NaN), null);
  assert.equal(L.behindLive(20_000, 0, 30_000), null, 'ahead of now: a wrong clock');
  assert.equal(L.behindLive(1_000_000, 0, 1), null, 'more than 10 minutes');
  assert.equal(L.median([]), null);
  assert.equal(L.median([9, 7, 8]), 8);
  assert.equal(L.median([7, 8]), 7.5);
});
