// EventStudio guest page (FR-WEB-01…07). No external requests; strict CSP (no inline script/style).
(function () {
  'use strict';
  var slug = decodeURIComponent(location.pathname.split('/')[2] || '');
  var base = '/e/' + encodeURIComponent(slug);
  var $ = function (id) { return document.getElementById(id); };
  var views = ['view-pin', 'view-before', 'view-player', 'view-ended', 'view-gone'];
  var info = null;
  var hls = null;
  var countdownTimer = null;
  var connection = null;

  function show(id) { views.forEach(function (v) { $(v).hidden = v !== id; }); }

  function applyBranding(i) {
    if (/^#[0-9a-fA-F]{6}$/.test(i.accent || '')) document.documentElement.style.setProperty('--accent', i.accent);
    document.title = i.title;
    $('title').textContent = i.title;
    if (i.businessName) $('business').textContent = 'Streamed by ' + i.businessName;
    if (i.hasCover && $('cover').hidden) { $('cover').src = base + '/cover'; $('cover').hidden = false; }
    var msg = $('host-message');
    msg.textContent = i.hostMessage || '';
    msg.hidden = !i.hostMessage;
  }

  function loadInfo() {
    return fetch(base + '/info', { cache: 'no-store', credentials: 'same-origin' }).then(function (r) {
      if (r.status === 404) return { state: 'gone', title: 'Event not found' };
      return r.json();
    });
  }

  function render(i) {
    info = i;
    applyBranding(i);
    clearInterval(countdownTimer);
    switch (i.state) {
      case 'pin': show('view-pin'); $('pin-input').focus(); break;
      case 'before': show('view-before'); startCountdown(i); stopPlayer(); break;
      case 'live': case 'paused': case 'replay': show('view-player'); startPlayer(i); break;
      case 'ended': show('view-ended'); stopPlayer(); break;
      default: show('view-gone'); stopPlayer(); $('host-message').hidden = true;
    }
    $('paused-overlay').hidden = i.state !== 'paused';
    $('live-badge').hidden = !(i.state === 'live' || i.state === 'paused');
    $('replay-badge').hidden = i.state !== 'replay';
    $('go-live').hidden = i.state !== 'live';
  }

  // ---- countdown (guests see their own local time, NFR-11) ----
  function startCountdown(i) {
    var start = new Date(i.startsAtUtc.endsWith('Z') ? i.startsAtUtc : i.startsAtUtc + 'Z');
    $('starts-local').textContent = start.toLocaleString(undefined, {
      weekday: 'long', day: 'numeric', month: 'long', hour: 'numeric', minute: '2-digit'
    });
    function tick() {
      var ms = Math.max(0, start - Date.now());
      var s = Math.floor(ms / 1000);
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
  var useHlsJs = window.Hls && window.Hls.isSupported() && !(isApple && nativeHls);
  var currentSrc = null;

  function stopPlayer() {
    if (hls) { hls.destroy(); hls = null; window.esHls = null; }
    if (currentSrc) { video.removeAttribute('src'); video.load(); currentSrc = null; }
  }

  function startPlayer(i) {
    if (!i.mediaUrl) return;
    var isReplay = i.state === 'replay';
    // Live → replay: keep playing what the guest is watching; the playlist simply gains #EXT-X-ENDLIST.
    if (currentSrc === i.mediaUrl) return;
    stopPlayer();
    currentSrc = i.mediaUrl;
    if (useHlsJs) {
      hls = new window.Hls({ liveSyncDurationCount: 3, enableWorker: true, startPosition: isReplay ? 0 : -1 });
      window.esHls = hls; // diagnostics for the E2E test
      hls.loadSource(i.mediaUrl);
      hls.attachMedia(video);
      hls.on(window.Hls.Events.MANIFEST_PARSED, function () { play(); });
      hls.on(window.Hls.Events.FRAG_LOADED, function () { $('reconnecting').hidden = true; });
      hls.on(window.Hls.Events.ERROR, function (_e, data) {
        if (!data.fatal) return;
        if (data.type === window.Hls.ErrorTypes.NETWORK_ERROR) {
          $('reconnecting').hidden = false;
          setTimeout(function () { if (hls) hls.startLoad(); }, 2000);
        } else if (data.type === window.Hls.ErrorTypes.MEDIA_ERROR) {
          hls.recoverMediaError();
        } else {
          currentSrc = null;
          setTimeout(function () { startPlayer(info); }, 3000);
        }
      });
    } else if (nativeHls) {
      video.src = i.mediaUrl;
      play();
    }
  }

  function play() {
    var p = video.play();
    if (p && p.catch) p.catch(function () { /* autoplay blocked: controls still work */ });
    $('unmute').hidden = !video.muted;
  }

  $('unmute').addEventListener('click', function () {
    video.muted = false;
    video.play();
    $('unmute').hidden = true;
  });
  video.addEventListener('volumechange', function () { $('unmute').hidden = !video.muted; });
  $('go-live').addEventListener('click', function () {
    if (hls && hls.liveSyncPosition) video.currentTime = hls.liveSyncPosition;
    else if (video.seekable.length) video.currentTime = video.seekable.end(video.seekable.length - 1) - 6;
    video.play();
  });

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

  // ---- real-time state (SignalR) ----
  function refresh() { return loadInfo().then(render); }

  function connect() {
    if (connection || !window.signalR || !info || info.state === 'pin' || info.state === 'gone') return;
    connection = new window.signalR.HubConnectionBuilder()
      .withUrl('/hubs/guest')
      .withAutomaticReconnect([0, 2000, 5000, 10000, 20000, 30000])
      .build();
    connection.on('State', function () { refresh(); });
    connection.onreconnected(function () { join().then(refresh); });
    connection.onclose(function () { connection = null; setTimeout(connect, 5000); });
    connection.start().then(join).catch(function () { connection = null; setTimeout(connect, 5000); });
  }

  function join() { return connection.invoke('Join', slug); }

  // Safety net if websockets are blocked: re-check state every 30 s.
  setInterval(function () { if (!connection || connection.state !== 'Connected') refresh(); }, 30000);

  refresh().then(connect).catch(function () { show('view-gone'); });
})();
