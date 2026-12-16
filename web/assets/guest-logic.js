// EventStudio guest player: the decisions, without the page (D-116). guest.js asks these; the unit tests
// (tests/web/guest-logic.test.mjs, run by `dotnet test`) check them without a browser. Moved from guest.js unchanged.
(function (root, make) {
  var api = make();
  if (typeof module === 'object' && module.exports) module.exports = api; else root.EsGuestLogic = api;
})(this, function () {
  'use strict';
  var L = {};

  // ---- how far behind live (D-123) ----
  // This device's clock against the server's, from a response's Date header (whole seconds: the true time is within
  // the next second, so +0.5 s) and the request's round trip. Null when it can't tell (no header, or a slow answer).
  L.clockOffset = function (sentAt, receivedAt, dateHeader) {
    var server = Date.parse(dateHeader || '');
    if (!isFinite(server) || receivedAt - sentAt > 3000 || receivedAt < sentAt) return null;
    return server + 500 - (sentAt + receivedAt) / 2;
  };
  // Seconds between now (by the server's clock) and the moment the picture on screen was made (the playlist's
  // PROGRAM-DATE-TIME, written by the PC). Null when unknown or implausible.
  L.behindLive = function (nowMs, offsetMs, playingDateMs) {
    if (!isFinite(playingDateMs) || !playingDateMs) return null;
    var s = (nowMs + (offsetMs || 0) - playingDateMs) / 1000;
    return s >= 0 && s <= 600 ? Math.round(s * 10) / 10 : null;
  };
  L.median = function (xs) {
    if (!xs.length) return null;
    var a = xs.slice().sort(function (x, y) { return x - y; }), m = Math.floor(a.length / 2);
    return a.length % 2 ? a[m] : Math.round((a[m - 1] + a[m]) / 2 * 10) / 10;
  };

  // D-085/D-089 recover(kind): what to do, and the cloud's "not there yet" count after it. On the cloud, 'missing'
  // gets CLOUD_TRIES restarts 2 s apart, then (like 'unreachable') the guest moves to the PC. 'network' lets hls.js
  // load again keeping the buffer; everything else starts afresh on the same source.
  L.CLOUD_TRIES = 3;
  L.recoverStep = function (kind, onCloud, cloudTries) {
    if (onCloud) {
      if (kind === 'missing' && ++cloudTries <= L.CLOUD_TRIES) return { step: 'retry-cloud', cloudTries: cloudTries };
      if (kind === 'missing' || kind === 'unreachable') return { step: 'fallback', cloudTries: cloudTries };
    }
    return { step: kind === 'network' ? 'reload' : 'restart', cloudTries: cloudTries };
  };

  // A fatal hls.js error → the recover() kind, its delay and the reason sent with the measurements (D-088).
  // kind 'media' = decoder trouble, handled by mediaErrorStep. D/T: Hls.ErrorDetails / Hls.ErrorTypes.
  L.hlsErrorKind = function (data, onCloud, D, T) {
    var why = data.type + ':' + data.details;
    if (data.details === D.MANIFEST_LOAD_ERROR && data.response && data.response.code === 404) return { kind: 'missing', delay: 2000, why: why + ':404' };
    if (onCloud && data.type === T.NETWORK_ERROR) return { kind: 'unreachable', delay: 0, why: why };
    // Just after Go Live the first chunk may not exist yet (startLoad can't recover without a playlist).
    if (data.details === D.MANIFEST_LOAD_ERROR || data.details === D.MANIFEST_LOAD_TIMEOUT || data.details === D.MANIFEST_PARSING_ERROR)
      return { kind: 'missing', delay: 2000, why: why };
    if (data.type === T.NETWORK_ERROR) return { kind: 'network' };
    if (data.type === T.MEDIA_ERROR) return { kind: 'media', why: why };
    return { kind: 'error', delay: 3000, why: why };
  };

  // Decoder trouble within 10 s: recover, then also swap the audio codec, then start afresh — not recover forever.
  L.mediaErrorStep = function (times, now) {
    times = times.filter(function (t) { return now - t < 10000; });
    times.push(now);
    return { times: times, step: times.length === 1 ? 'recover' : times.length === 2 ? 'swap' : 'restart' };
  };

  // D-097 cushion: from the second stall within 3 minutes, 2 s more behind live, at most +4 s.
  L.MAX_EXTRA_S = 4;
  L.growCushion = function (stalls, extra, now) {
    stalls = stalls.filter(function (t) { return now - t < 180000; });
    stalls.push(now);
    if (stalls.length < 2 || extra >= L.MAX_EXTRA_S) return { stalls: stalls, extra: extra, grew: false };
    return { stalls: [now], extra: extra + 2, grew: true };
  };

  // D-069 holding: seconds of video in hand from the playback position (TimeRanges-like `buffered`), and when to play on.
  L.CUSHION_S = 4;
  L.HOLD_MAX_MS = 10000;
  L.bufferedAhead = function (b, t) {
    for (var k = 0; k < b.length; k++) if (b.start(k) <= t + 0.3 && b.end(k) > t) return b.end(k) - t;
    return 0;
  };
  L.holdDone = function (ahead, extra, heldMs) { return ahead >= L.CUSHION_S + extra / 2 || heldMs > L.HOLD_MAX_MS; };

  // D-069/D-070/D-071 stuck: the player's watch over its picture. tick(v) every second, true when stuck while live:
  // it has played since (re)start and neither the position nor the downloaded video moved for 12 s. standingStill(v):
  // the picture stood still for 5 s (after a pause or coming back to the page). now: a clock (Date.now).
  L.STUCK_MS = 12000;
  L.RESUMED_STUCK_MS = 5000;
  L.progress = function (now) {
    return {
      seen: '', at: now(), time: -1, playedAt: now(), liveSince: 0,
      reset: function () { this.at = this.playedAt = now(); },
      // v: { time, bufferedEnd, started, hasSrc, holding, paused, ended, live }
      tick: function (v) {
        if (v.time !== this.time) { this.time = v.time; this.playedAt = now(); }
        var seen = v.time.toFixed(2) + '/' + v.bufferedEnd.toFixed(2);
        // Not judged: before it has played, while holding on purpose, while a restart is due (no source), or paused.
        if (seen !== this.seen || !v.started || !v.hasSrc || v.holding || (v.paused && !v.ended)) {
          this.seen = seen;
          this.at = now();
          return false;
        }
        return v.live && now() - Math.max(this.at, this.liveSince) >= L.STUCK_MS;
      },
      // v: { time, hasSrc, started, userPaused }
      standingStill: function (v) {
        if (v.time !== this.time) { this.time = v.time; this.playedAt = now(); }
        return v.hasSrc && v.started && !v.userPaused && now() - this.playedAt >= L.RESUMED_STUCK_MS;
      },
    };
  };

  // D-099 qualities, as short sides (1080, 720, 480).
  L.shortSide = function (w, h) { return Math.min(w || 0, h || 0) || Math.max(w || 0, h || 0); };
  L.qualityList = function (list) {
    return list.filter(function (q, k) { return q > 0 && list.indexOf(q) === k; }).sort(function (a, b) { return b - a; });
  };
  // Safari's own player doesn't list the qualities: read them from the master playlist (RESOLUTION=WxH).
  L.qualitiesIn = function (text) {
    var found = [], re = /RESOLUTION=(\d+)x(\d+)/g, m;
    while ((m = re.exec(text))) found.push(L.shortSide(+m[1], +m[2]));
    return found;
  };
  // The best quality the stream has that is no higher than the guest's pick (a 1080p pick on a 720p stream: 720p).
  L.target = function (qualities, picked) {
    for (var k = 0; k < qualities.length; k++) if (qualities[k] <= picked) return qualities[k];
    return qualities[qualities.length - 1] || 0;
  };
  // The hls.js level to cap at for that quality (-1: none fits).
  L.levelFor = function (levels, want) {
    var best = -1, bestSide = 0;
    levels.forEach(function (l, k) {
      var side = L.shortSide(l.width, l.height);
      if (side <= want && side > bestSide) { best = k; bestSide = side; }
    });
    return best;
  };

  return L;
});
