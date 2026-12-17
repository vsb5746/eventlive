// Fast tests of the phone camera page's decisions (D-116): node --test tests/web/*.test.mjs (also run by `dotnet test`, WebScriptTests).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';

const C = createRequire(import.meta.url)('../../web/assets/camera-logic.js');
const M = 1e6;

test('H.264 with packetization-mode=1 first, plus the repair codecs; null without H.264', () => {
  const vp8 = { mimeType: 'video/VP8' }, rtx = { mimeType: 'video/rtx' }, red = { mimeType: 'video/red' };
  const h0 = { mimeType: 'video/H264', sdpFmtpLine: 'packetization-mode=0' }, h1 = { mimeType: 'video/H264', sdpFmtpLine: 'packetization-mode=1' };
  assert.deepEqual(C.h264First([vp8, h0, h1, rtx, red]), [h1, rtx, red]);
  assert.deepEqual(C.h264First([vp8, h0, rtx]), [h0, rtx]);
  assert.equal(C.h264First([vp8, rtx]), null);
});

test('weak signal: down to a fifth below the upload estimate after 2 held-back samples, never below 35% (D-098)', () => {
  const held = (avail) => ({ avail, loss: 0, limited: true });
  assert.equal(C.nextCap(6 * M, 6 * M, [held(4 * M)]), 6 * M, 'one sample is not enough');
  assert.equal(C.nextCap(6 * M, 6 * M, [held(4 * M), held(5 * M)]), 3.2 * M);
  assert.equal(C.nextCap(6 * M, 6 * M, [held(1 * M), held(1 * M)]), 2.1 * M, 'the floor');
  assert.equal(C.nextCap(6 * M, 3.2 * M, [held(3.9 * M), held(3.9 * M)]), 3.2 * M, 'under 10% change: kept');
});

test('weak signal: 15% down while packets are lost; a quarter up after 8 calm samples', () => {
  const lossy = { avail: null, loss: 0.08, limited: false };
  assert.equal(C.nextCap(6 * M, 4 * M, [lossy, lossy]), 3.4 * M);
  const calm = Array.from({ length: 8 }, () => ({ avail: 5 * M, loss: 0, limited: false }));
  assert.equal(C.nextCap(6 * M, 4 * M, calm), 5 * M);
  assert.equal(C.nextCap(6 * M, 5 * M, calm), 6 * M, 'never above the chosen quality');
  assert.equal(C.nextCap(6 * M, 4 * M, calm.slice(1)), 4 * M, '7 calm samples: not yet');
  assert.equal(C.nextCap(6 * M, 4 * M, calm, 16), 4 * M, 'a longer wait after a step up was taken back');
  assert.equal(C.nextCap(6 * M, 4 * M, [...calm.slice(1), { avail: 3 * M, loss: 0, limited: false }]), 4 * M, 'estimate below the cap');
});

test('a step up taken back within 30 s doubles the wait (up to 2 minutes); one that held resets it', () => {
  assert.equal(C.upAfterTakenBack(8, 20000, 0), 16);
  assert.equal(C.upAfterTakenBack(40, 20000, 0), 60);
  assert.equal(C.upAfterTakenBack(32, 40000, 0), 8);
  assert.equal(C.isWeak(true, null, 6 * M), true);
  assert.equal(C.isWeak(false, 5.5 * M, 6 * M), false);
  assert.equal(C.isWeak(false, 5.3 * M, 6 * M), true);
});

test('the minute line for the PC log', () => {
  const xs = [{ sent: 4 * M, avail: 6 * M, loss: 0.002, rtt: 0.04, fps: 30, limited: false },
    { sent: 4.4 * M, avail: 7.2 * M, loss: 0.004, rtt: 0.05, fps: 29, limited: true }];
  assert.equal(C.linkLine(xs, 4.5 * M),
    ' sent 4.2 Mbps (max 4.5 Mbps), upload about 6.6 Mbps, lost 0.3%, 45 ms, 30 fps, held back 50% of the time');
  assert.equal(C.linkLine([{ sent: null, avail: null, loss: 0, limited: false }], 12 * M), ' (max 12 Mbps), lost 0.0%, held back 0% of the time');
});

test('preview watchdog: fix after 2.5 s without a frame; idle when the camera is not running or after 3 tries (D-100)', () => {
  assert.deepEqual(C.previewStep(true, true, 0, 2499), { step: 'wait', resetClock: false });
  assert.deepEqual(C.previewStep(true, true, 0, 2500), { step: 'fix', resetClock: false });
  assert.deepEqual(C.previewStep(true, false, 0, 9000), { step: 'idle', resetClock: true });
  assert.deepEqual(C.previewStep(true, true, 3, 9000), { step: 'idle', resetClock: false });
  assert.deepEqual(C.previewStep(false, true, 0, 9000), { step: 'idle', resetClock: false });
});

test('health light: red only when it lasts 3 s; green and amber at once (D-089)', () => {
  assert.deepEqual(C.healthStep('green', 'red', 500, 1000), { show: true, redSince: 0, recheckIn: 0 });
  let d = C.healthStep('red', 'green', 0, 1000);
  assert.deepEqual(d, { show: false, redSince: 1000, recheckIn: 1500 });
  d = C.healthStep('red', 'green', d.redSince, 3000);
  assert.deepEqual(d, { show: false, redSince: 1000, recheckIn: 1000 });
  assert.equal(C.healthStep('red', 'green', 1000, 4000).show, true);
  assert.deepEqual(C.healthStep('red', 'red', 1000, 1200), { show: true, redSince: 1000, recheckIn: 0 });
});

test('pre-flight upload: measuring, ok when settled after 5 s, warn/bad against what the quality needs (D-087)', () => {
  const s = (avails, limited = []) => avails.map((a, k) => ({ t: k * 1000, bytes: k * 500000, avail: a, limited: !!limited[k] }));
  assert.equal(C.uploadGrade([], 6 * M), null);
  assert.equal(C.uploadGrade(s([9 * M, 9 * M]), 6 * M), null, 'under 2 s');
  assert.deepEqual(C.uploadGrade(s([9 * M, 9 * M, 9 * M]), 6 * M), { level: 'ok', text: '9.0 Mbps available, needs 6.0 Mbps', settled: false });
  assert.equal(C.uploadGrade(s(Array(6).fill(9 * M)), 6 * M).settled, true);
  assert.equal(C.uploadGrade(s(Array(6).fill(5 * M)), 6 * M).level, 'warn');
  assert.equal(C.uploadGrade(s(Array(6).fill(3 * M)), 6 * M).text, '3.0 Mbps available, needs 6.0 Mbps. Move closer to the Wi-Fi or choose 720p.');
  assert.equal(C.uploadGrade(s([0, 0, 0]), 3 * M).text, '4.0 Mbps sending, needs 3.0 Mbps', 'no estimate: what is being sent');
  assert.equal(C.uploadGrade(s(Array(4).fill(9 * M), [1, 1, 0, 0]), 6 * M).level, 'bad', 'held back half the time');
});

test('pre-flight network: type, the TCP fallback and slow signal warn, data per hour on mobile', () => {
  assert.deepEqual(C.networkGrade({ type: 'wifi' }, null, 6 * M), { level: 'ok', text: 'Wi-Fi · direct video connection' });
  assert.deepEqual(C.networkGrade({}, { networkType: 'cellular', protocol: 'tcp' }, 6 * M), { level: 'warn',
    text: 'Mobile data · video over the HTTPS port (the venue blocks the video port) — may lag on a weak signal · about 2.7 GB per hour' });
  assert.equal(C.networkGrade({ effectiveType: '3g' }, null, 3 * M).text, 'Type unknown (this phone doesn\'t say) · direct video connection · slow signal (3g)');
});

test('main and backup phone: what each page says about who is on air (D-121)', () => {
  const on = { connected: true, feedingPipeline: true }, ready = { connected: true, feedingPipeline: false }, gone = { connected: false };
  assert.deepEqual(C.feedView(null, 'main'), { text: '', chip: '' });
  // One phone, as before: no chip.
  assert.deepEqual(C.feedView({ main: on, backup: gone, active: 'Main' }, 'main'), { text: 'EventStudio is receiving your video ✓', chip: '' });
  assert.deepEqual(C.feedView({ main: ready, backup: gone, active: 'Main' }, 'main').text, 'EventStudio sees this camera — ready to go live.');
  // Both connected, main on air.
  assert.deepEqual(C.feedView({ main: on, backup: ready, active: 'Main' }, 'main').chip, 'Main · on air');
  const standby = C.feedView({ main: on, backup: ready, active: 'Main' }, 'backup');
  assert.equal(standby.chip, 'Backup · standby');
  assert.match(standby.text, /^Backup camera ready/);
  // The backup took over.
  assert.deepEqual(C.feedView({ main: ready, backup: on, active: 'Backup' }, 'backup'), { text: 'EventStudio is receiving your video ✓', chip: 'Backup · on air' });
  const waiting = C.feedView({ main: ready, backup: on, active: 'Backup' }, 'main');
  assert.equal(waiting.chip, 'Main · standby');
  assert.match(waiting.text, /takes over again once it has sent steadily/);
  // A phone set as backup but not connected yet: standby chip, no line.
  assert.deepEqual(C.feedView({ main: on, backup: gone, active: 'Main' }, 'backup'), { text: '', chip: 'Backup · standby' });
});

test('sound meter: height from -60 to 0 dB; distorting, loud and quiet (D-122)', () => {
  assert.deepEqual(C.audioLevel(1, 0.5).level, 'clip');
  assert.equal(C.audioLevel(0.6, 0.3).level, 'loud', '-10 dB');
  assert.equal(C.audioLevel(0.2, 0.05).level, 'ok', '-26 dB');
  assert.equal(C.audioLevel(0.001, 0.0005).level, 'quiet', '-66 dB');
  assert.equal(C.audioLevel(0, 0).pct, 0);
  assert.equal(C.audioLevel(0.5, 1).pct, 100);
  assert.equal(C.audioLevel(0.2, 0.0316).pct, 50, '-30 dB is half way');
  assert.equal(C.soundProblem(0, 0), null);
  assert.match(C.soundProblem(2000, 0), /too loud/);
  assert.match(C.soundProblem(0, 10000), /No sound/);
  assert.equal(C.soundProblem(1900, 9900), null);
});

test('lens and microphone menus only when there is a choice; Android names made readable (D-122)', () => {
  const cam = (deviceId, label) => ({ kind: 'videoinput', deviceId, label });
  assert.deepEqual(C.lensOptions([cam('a', 'Front Camera'), cam('b', 'Back Camera')]), [], 'front and back only: the Flip button does it');
  assert.deepEqual(C.lensOptions([cam('a', 'Front Camera'), cam('b', 'Back Camera'), cam('c', 'Back Ultra Wide Camera')]).map(x => x.label),
    ['Front Camera', 'Back Camera', 'Back Ultra Wide Camera']);
  assert.deepEqual(C.lensOptions([cam('a', 'camera2 1, facing front'), cam('b', 'camera2 0, facing back'), cam('c', 'camera2 2, facing back')]).map(x => x.label),
    ['Front camera 1', 'Back camera 1', 'Back camera 2']);
  assert.deepEqual(C.lensOptions([cam('a', ''), cam('b', ''), cam('c', '')]).map(x => x.label), ['Camera 1', 'Camera 2', 'Camera 3']);
  const mic = (deviceId, label) => ({ kind: 'audioinput', deviceId, label });
  assert.deepEqual(C.micOptions([mic('default', 'Default'), mic('x', 'Phone microphone')]), [], 'one real microphone');
  assert.deepEqual(C.micOptions([mic('default', 'Default'), mic('x', 'Phone microphone'), mic('y', 'USB microphone')]).map(x => x.id), ['x', 'y']);
});

test('zoom, light and focus lock follow what the camera can do (D-122)', () => {
  assert.equal(C.zoomRange(null), null);
  assert.equal(C.zoomRange({}), null, 'iPhone Safari');
  assert.equal(C.zoomRange({ zoom: { min: 1, max: 1 } }), null);
  assert.deepEqual(C.zoomRange({ zoom: { min: 1, max: 8, step: 0.1 } }), { min: 1, max: 8, step: 0.1 });
  assert.deepEqual(C.zoomRange({ zoom: { min: 1, max: 100, step: 0 } }), { min: 1, max: 10, step: 0.1 }, 'digital zoom capped at 10×');
  const android = { focusMode: ['manual', 'single-shot', 'continuous'], exposureMode: ['manual', 'single-shot', 'continuous'], whiteBalanceMode: ['continuous'] };
  assert.equal(C.canLock(android), true);
  assert.equal(C.canLock({ focusMode: ['continuous'] }), false);
  assert.equal(C.canLock(null), false);
  assert.deepEqual(C.lockConstraints(android, true, { x: 0.5, y: 0.25 }),
    { focusMode: 'single-shot', exposureMode: 'single-shot', pointsOfInterest: [{ x: 0.5, y: 0.25 }] });
  assert.deepEqual(C.lockConstraints(android, false), { focusMode: 'continuous', exposureMode: 'continuous', whiteBalanceMode: 'continuous' });
});

test('D-134: a backup phone on standby sends at most 1 Mbps; on air, or as the main phone, the full bitrate', () => {
  assert.equal(C.standbyCap('main', null), null);
  assert.equal(C.standbyCap('main', { active: 'Backup' }), null, 'the main phone is never held back');
  assert.equal(C.standbyCap('backup', null), 1000000, 'not told yet: standby');
  assert.equal(C.standbyCap('backup', { active: 'Main' }), 1000000);
  assert.equal(C.standbyCap('backup', { active: 'Backup' }), null, 'on air: full bitrate at once');
  assert.equal(C.standbyCap('backup', { active: 'backup' }), null);
});
