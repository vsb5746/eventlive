// EventStudio guest page (FR-WEB-01…11). No external requests; strict CSP (no inline script/style).
// All user-provided text is inserted with textContent (SEC-07).
(function () {
  'use strict';
  var slug = decodeURIComponent(location.pathname.split('/')[2] || '');
  var base = '/e/' + encodeURIComponent(slug);
  var $ = function (id) { return document.getElementById(id); };
  var views = ['view-pin', 'view-before', 'view-full', 'view-player', 'view-ended', 'view-gone'];
  var EMOJI = { heart: '❤️', party: '🎉', clap: '👏' };
  var NAME_KEY = 'es_name';
  var info = null, hls = null, countdownTimer = null, connection = null, fullRetry = null;
  var chatSettings = { enabled: false, slowModeSec: 0 }, showViewerCount = false, isFull = false;

  function show(id) { views.forEach(function (v) { $(v).hidden = v !== id; }); }
  function storedName() { try { return localStorage.getItem(NAME_KEY) || ''; } catch (e) { return ''; } }
  function storeName(n) { try { localStorage.setItem(NAME_KEY, n); } catch (e) { /* private mode */ } }

  function applyBranding(i) {
    if (/^#[0-9a-fA-F]{6}$/.test(i.accent || '')) document.documentElement.style.setProperty('--accent', i.accent);
    document.title = i.title;
    $('title').textContent = i.title;
    if (i.businessName) $('business').textContent = 'Streamed by ' + i.businessName;
    if (i.hasLogo && $('logo').hidden) { $('logo').src = '/brand/logo'; $('logo').hidden = false; }
    if (i.hasCover && $('cover').hidden) { $('cover').src = base + '/cover'; $('cover').hidden = false; }
    var msg = $('host-message');
    msg.textContent = i.hostMessage || '';
    msg.hidden = !i.hostMessage;
    $('ics').href = base + '/event.ics';
  }

  function loadInfo() {
    return fetch(base + '/info', { cache: 'no-store', credentials: 'same-origin' }).then(function (r) {
      if (r.status === 404) return { state: 'gone', title: 'Event not found' };
      return r.json();
    });
  }

  function render(i) {
    var was = info && info.state;
    info = i;
    applyBranding(i);
    clearInterval(countdownTimer);
    showViewerCount = !!i.showViewerCount;
    if (isFull && i.state !== 'pin' && i.state !== 'gone') { show('view-full'); stopPlayer(); updateChatVisibility(); return; }
    switch (i.state) {
      case 'pin': show('view-pin'); $('pin-input').focus(); break;
      case 'before': show('view-before'); startCountdown(i); stopPlayer(); break;
      case 'live': case 'paused': case 'replay':
        show('view-player');
        startPlayer(i);
        if (was === 'paused' && i.state === 'live') backFromPause();
        break;
      case 'ended': show('view-ended'); stopPlayer(); break;
      default: show('view-gone'); stopPlayer(); $('host-message').hidden = true;
    }
    if ((was === 'live' || was === 'paused') && !onAir()) sendStats(); // the event's final numbers (D-088)
    $('paused-overlay').hidden = i.state !== 'paused';
    $('live-badge').hidden = !(i.state === 'live' || i.state === 'paused');
    $('replay-badge').hidden = i.state !== 'replay';
    $('go-live').hidden = i.state !== 'live';
    document.querySelectorAll('.react').forEach(function (b) { b.hidden = !(i.state === 'live' || i.state === 'paused'); });
    setViewers(lastCount);
    updateChatVisibility();
  }

  // ---- countdown (guests see their own local time, NFR-11) ----
  function startCountdown(i) {
    var start = new Date(i.startsAtUtc.endsWith('Z') ? i.startsAtUtc : i.startsAtUtc + 'Z');
    $('starts-local').textContent = start.toLocaleString(undefined, {
      weekday: 'long', day: 'numeric', month: 'long', hour: 'numeric', minute: '2-digit'
    });
    function tick() {
      var ms = Math.max(0, start - Date.now()), s = Math.floor(ms / 1000);
      $('cd-d').textContent = Math.floor(s / 86400);
      $('cd-h').textContent = Math.floor(s / 3600) % 24;
      $('cd-m').textContent = Math.floor(s / 60) % 60;
      $('cd-s').textContent = s % 60;
      $('starting-soon').hidden = ms > 0;
    }
    tick();
    countdownTimer = setInterval(tick, 1000);
  }

  // ---- player: native HLS on Safari/iOS, hls.js elsewhere (FR-WEB-03) ----
  var video = $('video');
  var isApple = /Apple/.test(navigator.vendor || '');
  var nativeHls = video.canPlayType('application/vnd.apple.mpegurl') !== '';
  // D-099: the quality the guest picked in the menu (0 = Auto), kept on this device.
  var QUALITY_KEY = 'es_quality';
  var picked = (function () { try { return parseInt(localStorage.getItem(QUALITY_KEY), 10) || 0; } catch (e) { return 0; } })();
  // D-072: hls.js (389 KB) is fetched only by browsers that use it — not by iPhones/iPads, which play HLS themselves,
  // unless the guest picked a quality (D-099: Safari's own player can't be told one).
  var wantHlsJs = !(isApple && nativeHls) || picked > 0, useHlsJs = false, hlsTried = false, hlsLoad = null;
  function loadHls() {
    if (!hlsLoad) hlsLoad = new Promise(function (resolve) {
      if (window.Hls) { resolve(); return; }
      var tag = document.createElement('script');
      tag.src = '/vendor/hls.js/hls.light.min.js';
      tag.onload = tag.onerror = function () { resolve(); };
      document.head.appendChild(tag);
    }).then(function () { useHlsJs = !!(window.Hls && window.Hls.isSupported()); });
    return hlsLoad;
  }

  // D-085: ONE state machine decides how the player recovers. The event handlers further down only report what they
  // saw (an error, a stall, the page coming back); recover() alone chooses: retry, restart, or move to the PC.
  //
  //   idle ──start──▶ loading ──'playing'──▶ playing ──ran dry while live (hls.js)──▶ holding ──cushion/10 s──▶ loading
  //                      ▲                      │ error · stuck 12 s · back to a frozen page
  //                      │                      ▼
  //                      └──── retry ──── recovering            cloud unreachable ──▶ fallback ──▶ loading (on the PC)
  //
  // Source: D-065 the video may come from the cloud copy. The PC decides who uses it (/info gives the PC's address
  // while uploads fail, and pushes a state refresh when that changes). A player that can't reach the cloud at all
  // uses the PC (fallback) and tries the cloud again after 5 minutes. "Not there yet" from the cloud (just after Go
  // Live, or just after the PC moved guests to the cloud) gets 3 tries 2 s apart first (D-072, D-083). A plain stall
  // (weak mobile signal) never switches source: the PC wouldn't be faster for that guest.
  var CLOUD_TRIES = 3, CLOUD_RETRY_MS = 5 * 60 * 1000;
  var P = {
    state: 'idle', gen: 0, src: null, retrying: false,
    started: false,          // has played since this player was (re)started
    cloudFailed: false, cloudTries: 0, cloudRetry: null, mediaErrors: [],
  };
  window.esPlayer = P; // read by the test harness

  function wanted() { return !!info && (info.state === 'live' || info.state === 'paused' || info.state === 'replay'); }
  function onAir() { return !!info && (info.state === 'live' || info.state === 'paused'); }
  function mediaSrc(i) { return P.cloudFailed && i.fallbackMediaUrl ? i.fallbackMediaUrl : i.mediaUrl; }
  function onCloud() { return !!(info && info.fallbackMediaUrl && P.src === info.mediaUrl && !P.cloudFailed); }

  function setState(s) {
    if (P.state !== s) { P.state = s; reportState(); }
    if (s === 'holding' || s === 'recovering' || s === 'fallback') stallBegin();
    $('reconnecting').hidden = !(s === 'recovering' || s === 'fallback' || (s === 'loading' && P.retrying));
  }

  // Timers belong to one player: once another player has replaced it they do nothing (D-074, review F-12).
  function later(fn, ms) { var g = P.gen; setTimeout(function () { if (g === P.gen) fn(); }, ms); }

  function teardown() {
    endHold(false);
    P.gen++; P.started = false; P.mediaErrors = [];
    if (hls) { hls.destroy(); hls = null; window.esHls = null; }
    if (P.src) { video.removeAttribute('src'); video.load(); P.src = null; }
  }
  function stopPlayer() { teardown(); P.retrying = false; setState('idle'); stallEnd(); setQualities([]); }

  function startPlayer(i) {
    measureStart();
    if (wantHlsJs && !useHlsJs && !hlsTried) {
      loadHls().then(function () {
        hlsTried = true;
        if (!useHlsJs && picked) pickQuality(0); // an older iPhone/iPad: its own player only, so Auto
        if (wanted()) startPlayer(info);
      });
      return;
    }
    var src = mediaSrc(i);
    if (!src || P.src === src) return; // live → replay keeps playing; the playlist gains ENDLIST
    teardown();
    P.src = src;
    progress.reset();
    setState('loading');
    if (useHlsJs) startHlsJs(src, i.state === 'replay');
    else if (nativeHls) { video.src = src; play(); listQualities(src); }
  }

  // The one place that decides how to recover. kind:
  //   'missing'      the playlist isn't there (yet): hls.js got a 404, or Safari's player couldn't load it
  //   'unreachable'  hls.js couldn't load from the cloud at all (a network error it already retried)
  //   'error'        any other fatal error (decoding, after the media-error steps): start afresh on the SAME source
  //   'network'      hls.js lost the network mid-stream: load again, keep what is buffered
  //   'stuck'        the picture stood still while live (12 s; 5 s after a pause or coming back to the page)
  // D-089: only 'missing' (after 3 tries) and 'unreachable' move a guest from the cloud to the PC. A decoding error
  // isn't the cloud's fault (the PC serves the same video), so it no longer sends the guest to the PC for 5 minutes —
  // in the 0.15.0 test a guest left the cloud that way after the camera was stopped and started again.
  // why: what hls.js/Safari reported, sent with the guest's measurements (D-088) when the guest moves to the PC.
  function recover(kind, delay, why) {
    if (!wanted() || !P.src) return;
    if (onCloud()) {
      if (kind === 'missing' && ++P.cloudTries <= CLOUD_TRIES) { restartIn(2000); return; }
      if (kind === 'missing' || kind === 'unreachable') { fallback(why || kind); return; }
    }
    if (kind === 'network') {
      setState('recovering');
      later(function () { if (hls) hls.startLoad(); }, 2000);
      return;
    }
    restartIn(delay || 0);
  }

  // Start this source afresh after ms. A state refresh meanwhile may start it sooner (its source is now "none").
  function restartIn(ms) {
    P.retrying = true;
    setState('recovering');
    P.src = null;
    if (ms <= 0) { if (wanted()) startPlayer(info); return; }
    later(function () { if (wanted()) startPlayer(info); }, ms);
  }

  function fallback(why) {
    M.fallbacks++;
    M.fallbackWhy = String(why).replace(/[^A-Za-z0-9:_-]/g, '').slice(0, 60) || 'unknown';
    P.cloudFailed = true;
    P.retrying = true;
    setState('fallback');
    P.src = null;
    clearTimeout(P.cloudRetry);
    P.cloudRetry = setTimeout(function () {
      P.cloudFailed = false;
      P.cloudTries = 0;
      if (wanted()) startPlayer(info);
    }, CLOUD_RETRY_MS);
    startPlayer(info);
  }

  function startHlsJs(src, isReplay) {
    // Live: stay 6 s behind the edge; after a stall, play up to 10% faster to catch up, and jump forward if more
    // than 12 s behind — the delay never drifts upwards during a long event (NFR-01, D-054). D-072: in seconds, not
    // chunks, so one long chunk can't push every guest further behind. Keep 30 s already watched, not the whole
    // event, in the phone's memory.
    // D-097: with several qualities, hls.js picks the best one this connection carries, and never one bigger than the
    // player on screen (a phone held upright doesn't download 1080p). D-099: unless the guest picked one (applyQuality).
    hls = new window.Hls({ liveSyncDuration: 6 + extraDelay, liveMaxLatencyDuration: 12 + extraDelay, maxLiveSyncPlaybackRate: 1.1,
      backBufferLength: 30, enableWorker: true, startPosition: isReplay ? 0 : -1, capLevelToPlayerSize: !picked,
      // D-099: trust a connection that got better sooner (hls.js: 9 s), so a guest gets the better quality back in about
      // half the time; going down still reacts within a chunk or two (the fast estimate, unchanged).
      abrEwmaSlowLive: 5 });
    window.esHls = hls;
    var mine = P.gen;
    hls.loadSource(src);
    hls.attachMedia(video);
    hls.on(window.Hls.Events.MANIFEST_PARSED, function () {
      P.cloudTries = 0;
      if (mine !== P.gen) return;
      setQualities(hls.levels.map(function (l) { return shortSide(l.width, l.height); }));
      applyQuality();
      play();
    });
    hls.on(window.Hls.Events.FRAG_LOADED, function () {
      // Video arrives again after a network hiccup. D-097: if the network went while the player was holding (paused by
      // us to gather a cushion), nothing would ever press play again — the guest saw a frozen picture until a refresh
      // (found in the browser harness). Play on, unless the guest paused it themselves.
      if (P.state === 'recovering' && mine === P.gen) {
        if (video.paused && !userPaused) { setState('loading'); play(); } else setState(video.paused ? 'loading' : 'playing');
      }
      P.retrying = false;
      setState(P.state);
    });
    hls.on(window.Hls.Events.ERROR, function (_e, data) {
      if (!data.fatal || mine !== P.gen) return;
      var D = window.Hls.ErrorDetails;
      var why = data.type + ':' + data.details;
      var notThere = data.details === D.MANIFEST_LOAD_ERROR && data.response && data.response.code === 404;
      if (notThere) { recover('missing', 2000, why + ':404'); return; }
      if (onCloud() && data.type === window.Hls.ErrorTypes.NETWORK_ERROR) { recover('unreachable', 0, why); return; }
      if (data.details === D.MANIFEST_LOAD_ERROR || data.details === D.MANIFEST_LOAD_TIMEOUT || data.details === D.MANIFEST_PARSING_ERROR) {
        recover('missing', 2000, why); // just after Go Live the first chunk may not exist yet (startLoad can't recover without a playlist)
      } else if (data.type === window.Hls.ErrorTypes.NETWORK_ERROR) {
        recover('network');
      } else if (data.type === window.Hls.ErrorTypes.MEDIA_ERROR) {
        // Decoder trouble: recover, then also swap the audio codec, then start afresh — not recover forever.
        var now = Date.now();
        P.mediaErrors = P.mediaErrors.filter(function (t) { return now - t < 10000; });
        P.mediaErrors.push(now);
        if (P.mediaErrors.length === 1) hls.recoverMediaError();
        else if (P.mediaErrors.length === 2) { hls.swapAudioCodec(); hls.recoverMediaError(); }
        else recover('error', 1000, why);
      } else {
        recover('error', 3000, why);
      }
    });
  }

  // Safari's own HLS player (iPhone/iPad): its error doesn't say "404", so a loading error counts as "missing"; a
  // decoding error (code 3) is started afresh on the same source (D-089).
  video.addEventListener('error', function () {
    if (useHlsJs || !nativeHls || !P.src) return;
    var code = video.error ? video.error.code : 0;
    recover(code === 3 ? 'error' : 'missing', 3000, 'native:' + code);
  });
  video.addEventListener('playing', function () {
    measurePlaying();
    P.started = true;
    P.retrying = false;
    if (!useHlsJs) P.cloudTries = 0;
    setState('playing');
  });

  // D-069 holding: after a stall, wait for a few seconds of video before playing again. When the phone camera stops
  // and starts again the stream continues where it stopped, so the player sits at the newest chunk with nothing in
  // hand and froze at every chunk (cloud uploads arrive in bursts) until a refresh. Safari's own player already does
  // this. D-071: never pause a hidden page's video: a paused page in the background is one the browser may put to sleep.
  var CUSHION_S = 4, HOLD_MAX_MS = 10000, holdTimer = null;
  // D-097: a guest whose video keeps running dry (a jittery mobile connection) gets a bigger cushion: from the second
  // stall within 3 minutes, 2 s more behind live and 1 s more to gather before playing on, at most +4 s (10 s behind the
  // newest chunk, still within NFR-01's 15 s). For this page load only; a guest who never stalls keeps today's delay.
  var extraDelay = 0, MAX_EXTRA_S = 4, recentStalls = [];
  window.esCushion = function () { return extraDelay; }; // read by the test harness
  function growCushion() {
    var now = Date.now();
    recentStalls = recentStalls.filter(function (t) { return now - t < 180000; });
    recentStalls.push(now);
    if (recentStalls.length < 2 || extraDelay >= MAX_EXTRA_S) return;
    extraDelay += 2;
    recentStalls = [now];
    if (hls) { hls.config.liveSyncDuration = 6 + extraDelay; hls.config.liveMaxLatencyDuration = 12 + extraDelay; }
  }
  function bufferedAhead() {
    var b = video.buffered, t = video.currentTime;
    for (var k = 0; k < b.length; k++) if (b.start(k) <= t + 0.3 && b.end(k) > t) return b.end(k) - t;
    return 0;
  }
  function endHold(resume) {
    clearInterval(holdTimer);
    holdTimer = null;
    if (P.state !== 'holding') return;
    setState('loading');
    if (resume) play();
  }
  video.addEventListener('waiting', function () {
    if (!useHlsJs || !hls || !P.started || P.state !== 'playing' || video.seeking || !onAir() || document.hidden) return;
    setState('holding');
    growCushion();
    var since = Date.now();
    video.pause();
    holdTimer = setInterval(function () {
      if (!hls) { endHold(false); return; }
      if (bufferedAhead() >= CUSHION_S + extraDelay / 2 || Date.now() - since > HOLD_MAX_MS) endHold(true);
    }, 250);
  });
  video.addEventListener('play', function () { if (P.state === 'holding') endHold(false); }); // the guest pressed play

  // D-069/D-070 stuck: a player that stays stuck while the event is live (a refresh fixed it) is started again, which
  // also puts it back a few seconds behind the newest chunk. "Stuck" = it has played since it was (re)started, and
  // neither the playback position nor the downloaded video moved for 12 s. A player still loading its first seconds,
  // or still receiving video on a slow link, is never restarted (0.11.3 restarted a slow first start every 12 s).
  // D-071: when the event comes back from "We'll be right back", or the guest comes back to a page the browser had
  // put in the background, and the picture stood still for 5 s: start afresh at once, as a refresh would. These look
  // at the picture only, so a player downloading but not showing anything doesn't wait out the full 12 s.
  var STUCK_MS = 12000, RESUMED_STUCK_MS = 5000, userPaused = false;
  var progress = {
    seen: '', at: Date.now(), time: -1, playedAt: Date.now(), liveSince: 0,
    reset: function () { this.at = this.playedAt = Date.now(); },
    // Called every second; true when the player is stuck.
    tick: function () {
      if (video.currentTime !== this.time) { this.time = video.currentTime; this.playedAt = Date.now(); }
      var b = video.buffered;
      var seen = video.currentTime.toFixed(2) + '/' + (b.length ? b.end(b.length - 1) : 0).toFixed(2);
      // Not judged: before it has played, while holding on purpose, while a restart is due (no source), or paused.
      if (seen !== this.seen || !P.started || !P.src || P.state === 'holding' || (video.paused && !video.ended)) {
        this.seen = seen;
        this.at = Date.now();
        return false;
      }
      return !!info && info.state === 'live' && Date.now() - Math.max(this.at, this.liveSince) >= STUCK_MS;
    },
    standingStill: function () {
      if (video.currentTime !== this.time) { this.time = video.currentTime; this.playedAt = Date.now(); }
      return !!P.src && P.started && !userPaused && Date.now() - this.playedAt >= RESUMED_STUCK_MS;
    },
  };
  setInterval(function () { if (progress.tick()) recover('stuck'); }, 1000);
  function backFromPause() {
    progress.liveSince = Date.now();
    if (progress.standingStill()) recover('stuck');
  }
  // A pause the guest chose (not ours, not the browser emptying the player) is left alone.
  video.addEventListener('pause', function () { if (P.state !== 'holding' && !document.hidden && video.readyState >= 2) userPaused = true; });
  video.addEventListener('play', function () { userPaused = false; });
  function backToPage() {
    reportState();
    if (document.hidden) return;
    refresh().then(function () { if (info && info.state === 'live' && progress.standingStill()) recover('stuck'); }).catch(function () { /* offline */ });
  }
  document.addEventListener('visibilitychange', backToPage);
  document.addEventListener('resume', backToPage);
  window.addEventListener('online', backToPage);
  window.addEventListener('pageshow', function (e) { if (e.persisted) backToPage(); });

  // D-086: the player's state goes to the PC for the phone's health light ("away" while the page is in the background).
  // Only changes are sent, at most every 2 s.
  var sentState = null, stateTimer = null, stateSentAt = 0;
  function reportState() {
    if (stateTimer) return;
    var wait = Math.max(0, 2000 - (Date.now() - stateSentAt));
    stateTimer = setTimeout(function () {
      stateTimer = null;
      var s = document.hidden ? 'away' : P.state === 'idle' ? null : P.state;
      if (!s || s === sentState || !connection || connection.state !== 'Connected') return;
      sentState = s;
      stateSentAt = Date.now();
      connection.invoke('PlayerState', s).catch(function () { sentState = null; });
    }, wait);
  }

  // D-088: what this guest actually sees, sent to the PC every 30 s (and when the page closes or the event goes off
  // air): time to the first picture, how often and how long the picture stood still, cloud or PC, which player. Totals
  // for this page load only, under a random number made for it — no name, cookie or address. Counted only while the
  // event is on air and the page is in front of the guest.
  var M = {
    session: randomHex(8), firstAt: 0, firstFrameMs: null, played: false, stalls: 0, stalledS: 0, watchedS: 0,
    stalledSince: 0, lastTick: Date.now(), source: 'pc', fallbacks: 0, fallbackWhy: null,
  };
  window.esMeasure = M; // read by the test harness
  function randomHex(n) {
    var a = new Uint8Array(n), out = '';
    (window.crypto || window.msCrypto).getRandomValues(a);
    for (var k = 0; k < n; k++) out += (a[k] < 16 ? '0' : '') + a[k].toString(16);
    return out;
  }
  function measureStart() { if (!M.firstAt && onAir()) M.firstAt = Date.now(); }
  function measurePlaying() {
    if (M.firstAt && M.firstFrameMs === null) M.firstFrameMs = Date.now() - M.firstAt;
    M.played = true;
    M.source = onCloud() ? 'cloud' : 'pc';
    stallEnd();
  }
  function stallBegin() {
    if (!M.played || M.stalledSince || !onAir() || document.hidden) return;
    M.stalledSince = Date.now();
    M.stalls++;
  }
  function stallEnd() { M.stalledSince = 0; }
  video.addEventListener('waiting', function () { if (!video.seeking) stallBegin(); });
  setInterval(function () {
    var now = Date.now(), dt = Math.min(2000, now - M.lastTick) / 1000; // a sleeping page's gap isn't counted
    M.lastTick = now;
    if (document.hidden || !onAir() || !M.played) return;
    if (M.stalledSince) M.stalledS += dt;
    else if (!video.paused) M.watchedS += dt;
  }, 1000);
  function sendStats() {
    if (!M.firstAt || !connection || connection.state !== 'Connected') return;
    connection.invoke('PlayerStats', {
      session: M.session, firstFrameMs: M.firstFrameMs, stalls: M.stalls,
      stalledS: Math.round(M.stalledS * 10) / 10, watchedS: Math.round(M.watchedS * 10) / 10,
      source: M.source, player: useHlsJs ? 'hlsjs' : 'native', fallbacks: M.fallbacks, fallbackWhy: M.fallbackWhy,
      // D-097: the quality the player shows (short side of the picture: 1080, 720, 480), Safari's own player too.
      quality: Math.min(video.videoWidth, video.videoHeight) || null,
      picked: picked, // D-099: 0 = Auto
    }).catch(function () { /* the next one carries the totals */ });
  }
  setInterval(function () { if (onAir()) sendStats(); }, 30000);
  window.addEventListener('pagehide', sendStats);

  function play() {
    var p = video.play();
    if (p && p.catch) p.catch(function () { /* autoplay blocked: controls still work */ });
    $('unmute').hidden = !video.muted;
  }

  $('unmute').addEventListener('click', function () { video.muted = false; video.play(); $('unmute').hidden = true; });
  video.addEventListener('volumechange', function () { $('unmute').hidden = !video.muted; });
  $('go-live').addEventListener('click', function () {
    if (hls && hls.liveSyncPosition) video.currentTime = hls.liveSyncPosition;
    else if (video.seekable.length) video.currentTime = video.seekable.end(video.seekable.length - 1) - 6;
    video.play();
  });

  // ---- D-099 quality menu ----
  // Auto (the default) or a quality the guest picks. A picked quality is the most the player loads, not a fixed one: on a
  // connection that can't carry it the player still drops lower by itself, and climbs back up to it when the connection
  // is good again (hls.js's own switching, capped with autoLevelCapping; no reload when picking). Safari's own player
  // (iPhone/iPad) can't be capped, so picking a quality there moves this page to hls.js (iOS 17.1+, Managed Media
  // Source) with one quick reload; older ones keep Auto and see no menu. Shown only when there's more than one quality.
  var qualities = [], pickedAt = 0;   // short sides (1080, 720, 480), best first
  function shortSide(w, h) { return Math.min(w || 0, h || 0) || Math.max(w || 0, h || 0); }
  function setQualities(list) {
    qualities = list.filter(function (q, k) { return q > 0 && list.indexOf(q) === k; }).sort(function (a, b) { return b - a; });
    renderQuality();
  }
  // Safari's own player doesn't list the qualities: read them from the master playlist (RESOLUTION=WxH).
  function listQualities(src) {
    var g = P.gen;
    fetch(src, { cache: 'no-store' }).then(function (r) { return r.ok ? r.text() : ''; }).then(function (text) {
      if (g !== P.gen) return;
      var found = [], re = /RESOLUTION=(\d+)x(\d+)/g, m;
      while ((m = re.exec(text))) found.push(shortSide(+m[1], +m[2]));
      setQualities(found);
    }).catch(function () { /* no menu */ });
  }
  function canPick() {
    if (useHlsJs) return true;
    return isApple && nativeHls && !hlsTried && !!(window.ManagedMediaSource || window.MediaSource);
  }
  // The best quality the stream has that is no higher than the guest's pick (a 1080p pick on a 720p stream: 720p).
  function target() {
    for (var k = 0; k < qualities.length; k++) if (qualities[k] <= picked) return qualities[k];
    return qualities[qualities.length - 1] || 0;
  }
  function applyQuality() {
    if (!hls || !hls.levels || hls.levels.length < 2) return;
    if (!picked) { hls.autoLevelCapping = -1; hls.capLevelToPlayerSize = true; return; }
    var want = target(), best = -1, bestSide = 0;
    hls.levels.forEach(function (l, k) {
      var side = shortSide(l.width, l.height);
      if (side <= want && side > bestSide) { best = k; bestSide = side; }
    });
    if (best < 0) return;
    hls.capLevelToPlayerSize = false;  // the guest's pick, not the player's size
    hls.autoLevelCapping = best;
    if (hls.currentLevel >= 0 && hls.currentLevel < best) hls.nextAutoLevel = best; // try the higher one now
  }
  function pickQuality(q) {
    picked = q;
    pickedAt = Date.now();
    try { localStorage.setItem(QUALITY_KEY, String(q)); } catch (e) { /* private mode */ }
    if (q && !useHlsJs && !hlsTried && nativeHls && wanted()) {
      wantHlsJs = true;           // Safari's own player: start again with hls.js (startPlayer loads it)
      teardown();
      startPlayer(info);
    }
    applyQuality();
    renderQuality();
  }
  function renderQuality() {
    var show = qualities.length > 1 && canPick() && !!P.src;
    $('quality').hidden = !show;
    if (!show) { closeQualityMenu(); $('quality-note').hidden = true; return; }
    var now = shortSide(video.videoWidth, video.videoHeight), want = target();
    var lower = !!picked && now > 0 && now < want;
    $('quality-label').textContent = picked
      ? want + 'p' + (lower ? ' · now ' + now + 'p' : '')
      : 'Auto' + (now ? ' · ' + now + 'p' : '');
    // A moment after picking a higher one the old one is still playing: only say "can't carry" once it has had time.
    var note = $('quality-note');
    note.hidden = !(lower && Date.now() - pickedAt > 12000);
    note.textContent = note.hidden ? '' : 'Your internet can\'t carry ' + want + 'p right now, so you see ' + now +
      'p. It goes back to ' + want + 'p by itself when your connection improves.';
    var menu = $('quality-menu');
    if (menu.hidden) return;
    while (menu.firstChild) menu.removeChild(menu.firstChild);
    [0].concat(qualities).forEach(function (q) {
      var b = document.createElement('button');
      b.type = 'button';
      b.setAttribute('role', 'menuitemradio');
      b.setAttribute('aria-checked', String(picked ? q === want : q === 0));
      b.dataset.q = String(q);
      b.textContent = q ? q + 'p' : 'Auto';
      menu.appendChild(b);
    });
    var hint = document.createElement('span');
    hint.className = 'hint';
    hint.textContent = 'Drops lower by itself on a slow connection';
    menu.appendChild(hint);
  }
  function closeQualityMenu() {
    $('quality-menu').hidden = true;
    $('quality-btn').setAttribute('aria-expanded', 'false');
  }
  $('quality-btn').addEventListener('click', function (ev) {
    ev.stopPropagation();
    var open = $('quality-menu').hidden;
    $('quality-menu').hidden = !open;
    $('quality-btn').setAttribute('aria-expanded', String(open));
    renderQuality();
    if (open) { var on = $('quality-menu').querySelector('[aria-checked="true"]'); if (on) on.focus(); }
  });
  $('quality-menu').addEventListener('click', function (ev) {
    ev.stopPropagation();
    var b = ev.target.closest('button[data-q]');
    if (!b) return;
    closeQualityMenu();
    pickQuality(parseInt(b.dataset.q, 10) || 0);
    $('quality-btn').focus();
  });
  document.addEventListener('click', closeQualityMenu);
  document.addEventListener('keydown', function (ev) { if (ev.key === 'Escape' && !$('quality-menu').hidden) { closeQualityMenu(); $('quality-btn').focus(); } });
  video.addEventListener('resize', renderQuality);  // the picture's size changes when the player switches quality
  setInterval(renderQuality, 2000);
  window.esQuality = { pick: pickQuality, list: function () { return qualities.slice(); }, picked: function () { return picked; } }; // test harness

  // ---- PIN (FR-WEB-04) ----
  $('pin-form').addEventListener('submit', function (ev) {
    ev.preventDefault();
    var err = $('pin-error');
    err.hidden = true;
    fetch(base + '/pin', {
      method: 'POST', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ pin: $('pin-input').value })
    }).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (b) { return { status: r.status, body: b }; });
    }).then(function (res) {
      if (res.body.ok) { refresh().then(connect); return; }
      err.textContent = res.status === 429
        ? 'Too many attempts. Please wait ' + Math.ceil((res.body.retryAfterSec || 600) / 60) + ' minutes and try again.'
        : 'That PIN is not correct. Please check your invitation.';
      err.hidden = false;
      $('pin-input').select();
    });
  });

  // ---- chat (FR-WEB-05) ----
  var list = $('messages');

  function chatOpen() { return info && (info.state === 'before' || info.state === 'live' || info.state === 'paused'); }

  function updateChatVisibility() {
    var visible = !!info && !isFull && connection && ['before', 'live', 'paused', 'replay', 'ended'].indexOf(info.state) >= 0
      && (chatSettings.enabled || list.children.length > 0);
    $('chat').hidden = !visible;
    $('stage').classList.toggle('with-chat', !!visible && !$('view-player').hidden);
    var canPost = visible && chatOpen() && chatSettings.enabled && !muted;
    var hasName = !!storedName();
    $('name-form').hidden = !canPost || hasName;
    $('chat-form').hidden = !canPost || !hasName;
    $('chat-as').hidden = !canPost || !hasName;
    $('chat-name').textContent = storedName();
    var note = $('chat-note');
    note.hidden = true;
    if (visible && !chatSettings.enabled && chatOpen()) { note.textContent = 'Chat is turned off by the host.'; note.hidden = false; }
    else if (visible && !chatOpen()) { note.textContent = 'Chat is closed.'; note.hidden = false; }
    else if (visible && muted) { note.textContent = 'You can watch, but can’t post messages.'; note.hidden = false; }
    else if (canPost && chatSettings.slowModeSec > 2) { note.textContent = 'Slow mode: one message every ' + chatSettings.slowModeSec + ' s.'; note.hidden = false; }
  }
  var muted = false;

  function addMessage(m) {
    if (list.querySelector('[data-id="' + m.id + '"]')) return;
    var nearBottom = list.scrollHeight - list.scrollTop - list.clientHeight < 60;
    var li = document.createElement('li');
    li.dataset.id = m.id;
    if (m.isHost) li.className = 'host';
    var who = document.createElement('span');
    who.className = 'who';
    who.textContent = m.author;
    li.appendChild(who);
    li.appendChild(document.createTextNode(m.text));
    list.appendChild(li);
    while (list.children.length > 200) list.removeChild(list.firstChild);
    if (nearBottom) list.scrollTop = list.scrollHeight;
  }

  function setPinned(m) {
    var p = $('pinned');
    p.hidden = !m;
    p.textContent = m ? m.author + ': ' + m.text : '';
  }

  function showChatError(text) {
    var e = $('chat-error');
    e.textContent = text || '';
    e.hidden = !text;
  }

  $('name-form').addEventListener('submit', function (ev) {
    ev.preventDefault();
    var name = $('name-input').value.trim();
    if (!name || !connection) return;
    connection.invoke('SetName', name).then(function (r) {
      if (!r.ok) { showChatError(r.error); return; }
      storeName(name);
      showChatError('');
      updateChatVisibility();
      $('chat-input').focus();
    });
  });

  $('chat-form').addEventListener('submit', function (ev) {
    ev.preventDefault();
    var input = $('chat-input'), text = input.value.trim();
    if (!text || !connection) return;
    connection.invoke('SendChat', text).then(function (r) {
      if (r.ok) { input.value = ''; showChatError(''); } else { showChatError(r.error); }
    }).catch(function () { showChatError('Could not send — check your connection.'); });
  });

  $('rename').addEventListener('click', function () {
    $('name-input').value = storedName();
    storeName('');
    updateChatVisibility();
    $('name-input').focus();
  });

  // ---- reactions (FR-WEB-05) ----
  function floatEmoji(kind) {
    var e = EMOJI[kind];
    if (!e) return;
    var f = document.createElement('span');
    f.className = 'floater';
    f.textContent = e;
    f.style.left = (10 + Math.random() * 80) + '%';
    $('floaters').appendChild(f);
    setTimeout(function () { f.remove(); }, 2700);
  }
  document.querySelectorAll('.react').forEach(function (b) {
    b.addEventListener('click', function () {
      if (connection) connection.invoke('SendReaction', b.dataset.kind).catch(function () {});
    });
  });

  // ---- viewer count (FR-WEB-06) ----
  var lastCount = 0;
  function setViewers(n) {
    lastCount = n || 0;
    var el = $('viewers');
    el.hidden = !showViewerCount || !(info && (info.state === 'live' || info.state === 'paused'));
    el.textContent = '👀 ' + lastCount + ' watching';
  }

  // ---- real-time (SignalR, §12.2) ----
  function refresh() { return loadInfo().then(render); }

  function applyJoin(j) {
    isFull = !!j.full;
    clearTimeout(fullRetry);
    if (isFull) {
      fullRetry = setTimeout(function () { join().then(refresh); }, 30000); // FR-WEB-08
      return;
    }
    chatSettings = j.chat || chatSettings;
    showViewerCount = !!j.showViewerCount;
    muted = !!j.muted;
    list.textContent = '';
    (j.messages || []).forEach(addMessage);
    list.scrollTop = list.scrollHeight;
    setPinned(j.pinned);
    setViewers(j.viewerCount);
  }

  function connect() {
    if (connection || !window.signalR || !info || info.state === 'pin' || info.state === 'gone') return;
    var c = new window.signalR.HubConnectionBuilder()
      .withUrl('/hubs/guest')
      .withAutomaticReconnect([0, 2000, 5000, 10000, 20000, 30000])
      .build();
    c.on('State', function () { refresh(); });
    c.on('Chat', addMessage);
    c.on('ChatDeleted', function (id) {
      var li = list.querySelector('[data-id="' + id + '"]');
      if (li) li.remove();
    });
    c.on('Pinned', setPinned);
    c.on('Reaction', floatEmoji);
    c.on('ViewerCount', setViewers);
    c.on('ChatSettings', function (s) { chatSettings = s; updateChatVisibility(); });
    c.onreconnected(function () { join().then(refresh); });
    c.onclose(function () { connection = null; updateChatVisibility(); setTimeout(connect, 5000); });
    connection = c;
    c.start().then(join).then(refresh).catch(function () { connection = null; setTimeout(connect, 5000); });
  }

  function join() {
    return connection.invoke('Join', slug, storedName() || null).then(applyJoin).then(function () { sentState = null; reportState(); });
  }

  // Safety net if websockets are blocked: re-check state every 30 s.
  setInterval(function () { if (!connection || connection.state !== 'Connected') refresh(); }, 30000);

  refresh().then(connect).catch(function () { show('view-gone'); });
})();
