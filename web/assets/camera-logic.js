// EventStudio phone camera page: the decisions, without the page (D-116). camera.js asks these; the unit tests
// (tests/web/camera-logic.test.mjs, run by `dotnet test`) check them without a phone. Moved from camera.js unchanged.
(function (root, make) {
  var api = make();
  if (typeof module === 'object' && module.exports) module.exports = api; else root.EsCameraLogic = api;
})(this, function () {
  'use strict';
  var C = {};

  // "4.2 Mbps", "12 Mbps". (camera.js had two of these; the later one was the one in use everywhere.)
  C.mbps = function (bps) { return (bps / 1e6).toFixed(bps < 1e7 ? 1 : 0) + ' Mbps'; };

  // H.264 only: the PC copies the phone's video into the recording as is (MP4), and every phone browser has it.
  // The codec order to ask for (packetization-mode=1 first choice, plus repair codecs), or null without H.264.
  C.h264First = function (codecs) {
    var h264 = codecs.filter(function (c) { return /h264/i.test(c.mimeType) && /packetization-mode=1/.test(c.sdpFmtpLine || ''); });
    if (!h264.length) h264 = codecs.filter(function (c) { return /h264/i.test(c.mimeType); });
    if (!h264.length) return null;
    return h264.concat(codecs.filter(function (c) { return /rtx|red|ulpfec/i.test(c.mimeType); }));
  };

  // ---- camera and sound controls (D-122) ----
  // Sound level from one block of samples (-1…1): the meter's height (0–100, -60…0 dB) and what it means.
  // clip: the loudest sample is at full scale (the sound distorts); quiet: hardly anything reaches the microphone.
  C.audioLevel = function (peak, rms) {
    var db = rms > 0 ? 20 * Math.log10(rms) : -100;
    var pct = Math.max(0, Math.min(100, Math.round((db + 60) / 60 * 100)));
    return { db: db, pct: pct, level: peak >= 0.99 ? 'clip' : db > -12 ? 'loud' : db < -55 ? 'quiet' : 'ok' };
  };
  // A sound problem worth telling the person filming, from the last levels (one per 100 ms) and how long it lasted.
  // Clipping for 2 s in the last 3 s, or quiet for 10 s in a row with the microphone on. Null otherwise.
  C.SOUND = { CLIP_MS: 2000, QUIET_MS: 10000, EVERY_MS: 60000 };
  C.soundProblem = function (clipMs, quietMs) {
    if (clipMs >= C.SOUND.CLIP_MS) return 'The sound is too loud and distorts. Move the phone further from the speakers.';
    if (quietMs >= C.SOUND.QUIET_MS) return 'No sound is reaching the microphone. Check it isn\'t covered, or that the right microphone is chosen.';
    return null;
  };
  // The lens menu: only when the phone has more than a front and a back camera (ultra-wide, telephoto…). Labels as the
  // phone names them ("Back Ultra Wide Camera"); Android's "camera2 2, facing back" becomes "Back camera 2".
  C.lensOptions = function (devices) {
    var cams = devices.filter(function (d) { return d.kind === 'videoinput' && d.deviceId; });
    if (cams.length < 3) return [];
    var n = { back: 0, front: 0 };
    return cams.map(function (d, i) {
      var label = d.label || '';
      var m = /facing (back|front)/i.exec(label);
      if (m) { var side = m[1].toLowerCase(); n[side]++; label = (side === 'back' ? 'Back' : 'Front') + ' camera ' + n[side]; }
      return { id: d.deviceId, label: label || 'Camera ' + (i + 1) };
    });
  };
  // The microphone menu: only when there is more than one (a plugged-in or Bluetooth microphone).
  C.micOptions = function (devices) {
    var mics = devices.filter(function (d) { return d.kind === 'audioinput' && d.deviceId && d.deviceId !== 'default' && d.deviceId !== 'communications'; });
    if (mics.length < 2) return [];
    return mics.map(function (d, i) { return { id: d.deviceId, label: d.label || 'Microphone ' + (i + 1) }; });
  };
  // Zoom slider range from the camera's capabilities, or null when it can't zoom (iPhone Safari, most front cameras).
  C.zoomRange = function (caps) {
    var z = caps && caps.zoom;
    if (!z || typeof z.max !== 'number' || !(z.max > z.min)) return null;
    return { min: z.min, max: Math.min(z.max, z.min * 10), step: z.step > 0 ? z.step : 0.1 };
  };
  // Whether focus and exposure can be locked ("single-shot": adjust once, then hold) and released ("continuous").
  C.canLock = function (caps) {
    function has(m) { return !!caps && Array.isArray(caps[m]) && caps[m].indexOf('single-shot') >= 0 && caps[m].indexOf('continuous') >= 0; }
    return has('focusMode') || has('exposureMode');
  };
  C.lockConstraints = function (caps, lock, point) {
    var c = {};
    ['focusMode', 'exposureMode', 'whiteBalanceMode'].forEach(function (m) {
      if (caps && Array.isArray(caps[m]) && caps[m].indexOf(lock ? 'single-shot' : 'continuous') >= 0) c[m] = lock ? 'single-shot' : 'continuous';
    });
    if (lock && point) c.pointsOfInterest = [{ x: point.x, y: point.y }];
    return c;
  };

  // ---- main and backup phone (D-121). feeds: {main, backup, active: 'Main'|'Backup'} from the PC; role: 'main'|'backup'.
  // The line under the controls and the chip in the top bar: which phone guests see.
  C.feedView = function (feeds, role) {
    if (!feeds) return { text: '', chip: '' };
    var mine = role === 'backup' ? feeds.backup : feeds.main, other = role === 'backup' ? feeds.main : feeds.backup;
    var onAir = String(feeds.active || 'Main').toLowerCase() === role;
    var text = !mine || !mine.connected ? ''
      : mine.feedingPipeline ? 'EventStudio is receiving your video ✓'
      : onAir ? 'EventStudio sees this camera — ready to go live.'
      : role === 'backup' ? 'Backup camera ready — guests see it by itself if the main phone stops sending.'
      : 'The backup phone is on air — this phone takes over again once it has sent steadily for 30 s.';
    var chip = role === 'backup' ? (onAir && mine && mine.connected ? 'Backup · on air' : 'Backup · standby')
      : other && other.connected ? (onAir ? 'Main · on air' : 'Main · standby') : '';
    return { text: text, chip: chip };
  };

  // D-134: a backup phone that isn't on air sends at most this much, so it doesn't share the venue's upload with the main
  // phone at full quality; on air it gets the full bitrate back at once. Unknown feeds (not told yet): on standby.
  C.STANDBY_BPS = 1000000;
  C.standbyCap = function (role, feeds) {
    if (role !== 'backup') return null;
    return feeds && String(feeds.active || '').toLowerCase() === 'backup' ? null : C.STANDBY_BPS;
  };

  // ---- weak signal (D-097/D-098): the phone's maximum bitrate from 2-s samples ({avail: bps or null, loss: 0–1, limited}).
  C.LINK = { HEADROOM: 0.8, FLOOR: 0.35, DOWN_AFTER: 2, UP_AFTER: 8, UP_AFTER_MAX: 60, UP_STEP: 1.25, LOSS: 0.05, HINT_EVERY_MS: 120000 };
  var LINK = C.LINK;
  C.nextCap = function (full, cap, samples, upAfter) {
    upAfter = upAfter || LINK.UP_AFTER;
    var floor = Math.round(full * LINK.FLOOR), recent = samples.slice(-LINK.DOWN_AFTER);
    if (recent.length === LINK.DOWN_AFTER && recent.every(function (x) { return x.loss > LINK.LOSS || (x.limited && x.avail); })) {
      var room = Math.min.apply(null, recent.map(function (x) { return x.limited && x.avail ? x.avail * LINK.HEADROOM : cap; }));
      var lossy = recent.some(function (x) { return x.loss > LINK.LOSS; });
      var down = Math.max(floor, Math.round(Math.min(room, lossy ? cap * 0.85 : room)));
      return down < cap * 0.9 ? down : cap; // small differences aren't worth a change
    }
    var calm = samples.slice(-upAfter);
    if (cap < full && calm.length === upAfter && calm.every(function (x) { return x.loss <= 0.01 && !x.limited && (!x.avail || x.avail >= cap); }))
      return Math.min(full, Math.round(cap * LINK.UP_STEP));
    return cap;
  };
  // After a step down: a step up taken back within 30 s doubles the wait for the next one; one that held: back to the start.
  C.upAfterTakenBack = function (upAfter, now, upAt) {
    return now - upAt < 30000 ? Math.min(LINK.UP_AFTER_MAX, upAfter * 2) : LINK.UP_AFTER;
  };
  // Weak: the browser itself is held back by the connection, or the maximum was lowered by more than a tenth.
  C.isWeak = function (limited, cap, full) { return limited || (cap != null && cap < full * 0.9); };
  // " sent 4.2 Mbps (max 4.5 Mbps), upload about 6.6 Mbps, lost 0.3%, 45 ms, 30 fps, held back 0% of the time"
  C.linkLine = function (xs, maxBps) {
    var avg = function (f) {
      var v = xs.map(f).filter(function (n) { return n != null && isFinite(n); });
      return v.length ? v.reduce(function (a, b) { return a + b; }, 0) / v.length : null;
    };
    var sent = avg(function (x) { return x.sent; }), avail = avg(function (x) { return x.avail; }), loss = avg(function (x) { return x.loss; });
    var rtt = avg(function (x) { return x.rtt; }), fps = avg(function (x) { return x.fps; }), held = avg(function (x) { return x.limited ? 1 : 0; });
    return (sent != null ? ' sent ' + C.mbps(sent) : '') + ' (max ' + C.mbps(maxBps) + ')' +
      (avail != null ? ', upload about ' + C.mbps(avail) : '') + (loss != null ? ', lost ' + (loss * 100).toFixed(1) + '%' : '') +
      (rtt != null ? ', ' + Math.round(rtt * 1000) + ' ms' : '') + (fps != null ? ', ' + Math.round(fps) + ' fps' : '') +
      (held != null ? ', held back ' + Math.round(held * 100) + '% of the time' : '');
  };

  // ---- D-100 preview watchdog, every second: 'idle' (not judged; resetClock: the camera isn't running, so start the
  // 2.5 s afresh), 'wait', or 'fix' (hand the preview its stream again). After 3 fixes without a frame it waits for one.
  C.previewStep = function (canWatch, shouldMove, stillTries, sinceFrameMs) {
    if (!canWatch || !shouldMove || stillTries >= 3) return { step: 'idle', resetClock: !shouldMove };
    return { step: sinceFrameMs < 2500 ? 'wait' : 'fix', resetClock: false };
  };

  // ---- D-089 health light: red only when the PC still says red 3 s later; green and amber at once.
  // → { show, redSince, recheckIn (ms; 0 = none) }. shown: the light on screen now.
  C.RED_AFTER_MS = 3000;
  C.healthStep = function (level, shown, redSince, now) {
    if (level !== 'red') return { show: true, redSince: 0, recheckIn: 0 };
    if (shown === 'red') return { show: true, redSince: redSince, recheckIn: 0 };
    if (!redSince) redSince = now;
    var wait = C.RED_AFTER_MS - (now - redSince);
    return wait > 0 ? { show: false, redSince: redSince, recheckIn: Math.min(wait, 1500) } : { show: true, redSince: redSince, recheckIn: 0 };
  };

  // ---- D-087 pre-flight. Upload: what the connection to the PC can carry (the browser's own estimate) against what
  // this quality needs; "quality lowered for bandwidth" counts against it. samples: { t, bytes, avail, limited }.
  // → null while measuring (under 2 s), else { level, text, settled }.
  C.MIN_UPLOAD_MS = 5000;
  C.uploadGrade = function (s, need) {
    var first = s[0], last = s[s.length - 1];
    if (!first || last.t - first.t < 2000) return null;
    var sent = (last.bytes - first.bytes) * 8 / ((last.t - first.t) / 1000);
    var avails = s.map(function (x) { return x.avail; }).filter(function (x) { return x > 0; }).sort(function (a, b) { return a - b; });
    var avail = avails.length ? avails[Math.floor(avails.length / 2)] : null;
    var limitedShare = s.filter(function (x) { return x.limited; }).length / s.length;
    var level = limitedShare >= 0.5 || (avail && avail < 0.6 * need) ? 'bad'
      : limitedShare > 0 || (avail && avail < need) ? 'warn' : 'ok';
    var text = (avail ? C.mbps(avail) + ' available' : C.mbps(sent) + ' sending') + ', needs ' + C.mbps(need) +
      (limitedShare > 0 ? ' — the phone lowered the quality for a slow connection' : '') +
      (level === 'bad' ? '. Move closer to the Wi-Fi or choose 720p.' : '');
    return { level: level, text: text, settled: last.t - first.t >= C.MIN_UPLOAD_MS && level === 'ok' };
  };
  // Network: c = navigator.connection (or {}), local = the local ICE candidate in use (or null), bps = the quality's maximum.
  C.networkGrade = function (c, local, bps) {
    var type = c.type || (local && local.networkType) || '';
    var name = /wifi|wlan/.test(type) ? 'Wi-Fi' : /cellular/.test(type) ? 'Mobile data' : /ethernet/.test(type) ? 'Cable' : 'Type unknown (this phone doesn\'t say)';
    var tcp = local && local.protocol === 'tcp';
    var slow = /^(slow-2g|2g|3g)$/.test(c.effectiveType || '');
    var level = tcp || slow ? 'warn' : 'ok';
    var text = name + (tcp ? ' · video over the HTTPS port (the venue blocks the video port) — may lag on a weak signal'
      : ' · direct video connection') + (slow ? ' · slow signal (' + c.effectiveType + ')' : '') +
      (name === 'Mobile data' ? ' · about ' + (bps * 3600 / 8 / 1e9).toFixed(1) + ' GB per hour' : '');
    return { level: level, text: text };
  };

  return C;
});
