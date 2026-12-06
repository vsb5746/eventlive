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
  // D-072: hls.js (389 KB) is fetched only by browsers that use it — not by iPhones/iPads, which play HLS themselves.
  var wantHlsJs = !(isApple && nativeHls), useHlsJs = false, hlsTried = false, hlsLoad = null;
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
  var currentSrc = null;
  // D-065: the video may come from the cloud copy. The PC decides who uses it (/info gives the PC's address while
  // uploads fail, and pushes a state refresh when that changes, so guests move both ways). A player that can't reach the
  // cloud at all (fatal error after hls.js's own retries) uses the PC and tries the cloud again after 5 minutes.
  // A plain stall (weak mobile signal) never switches: the PC wouldn't be faster for that guest.
  var cloudFailed = false, cloudRetry = null, cloudMissing = 0, playerGen = 0;
  function mediaSrc(i) { return cloudFailed && i.fallbackMediaUrl ? i.fallbackMediaUrl : i.mediaUrl; }
  function onCloud() { return !!(info && info.fallbackMediaUrl && currentSrc === info.mediaUrl && !cloudFailed); }
  function useFallback() {
    if (!onCloud()) return false;
    cloudFailed = true;
    currentSrc = null;
    startPlayer(info);
    clearTimeout(cloudRetry);
    cloudRetry = setTimeout(function () {
      cloudFailed = false;
      if (info && (info.state === 'live' || info.state === 'paused' || info.state === 'replay')) startPlayer(info);
    }, 5 * 60 * 1000);
    return true;
  }

  function stopPlayer() {
    holding = false; started = false; clearInterval(holdTimer); holdTimer = null; playerGen++;
    if (hls) { hls.destroy(); hls = null; window.esHls = null; }
    if (currentSrc) { video.removeAttribute('src'); video.load(); currentSrc = null; }
  }

  function startPlayer(i) {
    if (wantHlsJs && !useHlsJs && !hlsTried) {
      loadHls().then(function () {
        hlsTried = true;
        if (info && (info.state === 'live' || info.state === 'paused' || info.state === 'replay')) startPlayer(info);
      });
      return;
    }
    var src = mediaSrc(i);
    if (!src || currentSrc === src) return; // live → replay keeps playing; the playlist gains ENDLIST
    stopPlayer();
    currentSrc = src;
    var isReplay = i.state === 'replay';
    if (useHlsJs) {
      // Live: stay 6 s behind the edge; after a stall, play up to 10% faster to catch up, and jump forward if more
      // than 12 s behind — the delay never drifts upwards during a long event (NFR-01, D-054). D-072: in seconds, not
      // chunks, so one long chunk (a late phone keyframe raises the playlist's target duration for good) can't push
      // every guest further behind. Keep 30 s already watched, not the whole event, in the phone's memory.
      hls = new window.Hls({ liveSyncDuration: 6, liveMaxLatencyDuration: 12, maxLiveSyncPlaybackRate: 1.1,
        backBufferLength: 30, enableWorker: true, startPosition: isReplay ? 0 : -1 });
      window.esHls = hls;
      hls.loadSource(src);
      hls.attachMedia(video);
      hls.on(window.Hls.Events.MANIFEST_PARSED, play);
      hls.on(window.Hls.Events.FRAG_LOADED, function () { $('reconnecting').hidden = true; });
      hls.on(window.Hls.Events.MANIFEST_PARSED, function () { cloudMissing = 0; });
      // D-074 (review F-12): timers set by this player do nothing once another player has replaced it.
      var mine = ++playerGen, mediaErrors = [];
      function later(fn, ms) { setTimeout(function () { if (mine === playerGen) fn(); }, ms); }
      function again() { if (info && (info.state === 'live' || info.state === 'paused' || info.state === 'replay')) startPlayer(info); }
      hls.on(window.Hls.Events.ERROR, function (_e, data) {
        if (!data.fatal || mine !== playerGen) return;
        // D-072: "not there yet" from the cloud (just after Go Live, or just after the PC moved guests to the cloud)
        // is retried on the cloud a few times; only a cloud that can't be reached at all sends this guest to the PC.
        var notYet = data.details === window.Hls.ErrorDetails.MANIFEST_LOAD_ERROR && data.response && data.response.code === 404;
        if (notYet && onCloud() && ++cloudMissing <= 3) {
          $('reconnecting').hidden = false;
          currentSrc = null;
          later(again, 2000);
          return;
        }
        if (useFallback()) return; // hls.js already retried the cloud several times
        var D = window.Hls.ErrorDetails;
        var noPlaylistYet = data.details === D.MANIFEST_LOAD_ERROR || data.details === D.MANIFEST_LOAD_TIMEOUT ||
          data.details === D.MANIFEST_PARSING_ERROR;
        if (noPlaylistYet) {
          // Just after Go Live the first segment may not exist yet: start the player again (startLoad can't
          // recover without a playlist).
          $('reconnecting').hidden = false;
          currentSrc = null;
          later(again, 2000);
        } else if (data.type === window.Hls.ErrorTypes.NETWORK_ERROR) {
          $('reconnecting').hidden = false;
          later(function () { if (hls) hls.startLoad(); }, 2000);
        } else if (data.type === window.Hls.ErrorTypes.MEDIA_ERROR) {
          // Decoder trouble: recover, then also swap the audio codec, then start afresh — not recover forever.
          var now = Date.now();
          mediaErrors = mediaErrors.filter(function (t) { return now - t < 10000; });
          mediaErrors.push(now);
          if (mediaErrors.length === 1) hls.recoverMediaError();
          else if (mediaErrors.length === 2) { hls.swapAudioCodec(); hls.recoverMediaError(); }
          else { currentSrc = null; later(again, 1000); }
        } else {
          currentSrc = null;
          later(again, 3000);
        }
      });
    } else if (nativeHls) {
      video.src = src;
      play();
    }
  }

  // Safari's own HLS player (iPhone/iPad): retry when the playlist isn't there yet or the stream hiccups.
  // D-083 (review 0.13.0 item 5): like hls.js, the cloud gets 3 tries 2 s apart before this guest moves to the PC — just
  // after Go Live (or just after the PC moved guests to the cloud) the cloud playlist may not be there yet. Safari's
  // error doesn't say "404", so any error counts as one try.
  video.addEventListener('error', function () {
    if (useHlsJs || !nativeHls || !currentSrc) return;
    var cloudTry = onCloud() && ++cloudMissing <= 3;
    if (!cloudTry && useFallback()) return;
    $('reconnecting').hidden = false;
    var src = currentSrc;
    setTimeout(function () {
      if (currentSrc !== src) return;
      video.src = src;
      play();
    }, cloudTry ? 2000 : 3000);
  });
  video.addEventListener('playing', function () {
    if (useHlsJs) return;
    $('reconnecting').hidden = true;
    cloudMissing = 0;
  });

  // D-069: after a stall, wait for a few seconds of video before playing again. When the phone camera stops and starts
  // again the stream continues where it stopped, so the player sits at the newest chunk with nothing in hand and froze
  // at every chunk (cloud uploads arrive in bursts) until a refresh. Safari's own player already does this.
  var CUSHION_S = 4, HOLD_MAX_MS = 10000, holding = false, holdTimer = null, started = false;
  function bufferedAhead() {
    var b = video.buffered, t = video.currentTime;
    for (var k = 0; k < b.length; k++) if (b.start(k) <= t + 0.3 && b.end(k) > t) return b.end(k) - t;
    return 0;
  }
  function onAir() { return !!info && (info.state === 'live' || info.state === 'paused'); }
  function endHold() {
    clearInterval(holdTimer);
    holdTimer = null;
    if (!holding) return;
    holding = false;
    play();
  }
  video.addEventListener('playing', function () { started = true; });
  video.addEventListener('waiting', function () {
    // D-071: never pause a hidden page's video: a paused page in the background is one the browser may put to sleep.
    if (!useHlsJs || !hls || !started || holding || video.seeking || !onAir() || document.hidden) return;
    holding = true;
    var since = Date.now();
    video.pause();
    holdTimer = setInterval(function () {
      if (!hls) { holding = false; clearInterval(holdTimer); holdTimer = null; return; }
      if (bufferedAhead() >= CUSHION_S || Date.now() - since > HOLD_MAX_MS) endHold();
    }, 250);
  });
  video.addEventListener('play', function () { if (holding) { holding = false; clearInterval(holdTimer); holdTimer = null; } });

  // D-069/D-070: a player that stays stuck while the event is live (a refresh fixed it) is started again, which also
  // puts it back a few seconds behind the newest chunk. "Stuck" = it has played since it was (re)started, and neither
  // the playback position nor the downloaded video moved for 12 s. A player still loading its first seconds, or still
  // receiving video on a slow link, is never restarted: 0.11.3 counted from page load, so a slow first start (Safari
  // buffers several seconds of 4.5 Mbps video) was restarted every 12 s and never played, even after a refresh.
  // D-071: when the event comes back from "We'll be right back", or the guest comes back to a page the browser had put
  // in the background (no requests at all for 37 s in the 0.11.4 test), and the picture stood still for 5 s: start
  // afresh at once, as a refresh would. These look at the picture only — 0.11.4 also counted video arriving, so a
  // player that was downloading but not showing anything waited out the full 12 s.
  var STUCK_MS = 12000, RESUMED_STUCK_MS = 5000, lastSeen = '', lastProgress = Date.now(), liveSince = 0;
  var lastTime = -1, lastPlayed = Date.now(), userPaused = false;
  function bufferedEnd() { var b = video.buffered; return b.length ? b.end(b.length - 1) : 0; }
  function restartPlayer() {
    lastProgress = lastPlayed = Date.now();
    $('reconnecting').hidden = false;
    currentSrc = null;
    startPlayer(info);
  }
  setInterval(function () {
    if (video.currentTime !== lastTime) { lastTime = video.currentTime; lastPlayed = Date.now(); }
    var seen = video.currentTime.toFixed(2) + '/' + bufferedEnd().toFixed(2);
    if (seen !== lastSeen || !started || (video.paused && !video.ended && !holding)) {
      lastSeen = seen;
      lastProgress = Date.now();
      return;
    }
    if (holding || !currentSrc || !info || info.state !== 'live') return;
    if (Date.now() - Math.max(lastProgress, liveSince) >= STUCK_MS) restartPlayer();
  }, 1000);
  function standingStill() {
    if (video.currentTime !== lastTime) { lastTime = video.currentTime; lastPlayed = Date.now(); }
    return !!currentSrc && started && !userPaused && Date.now() - lastPlayed >= RESUMED_STUCK_MS;
  }
  function backFromPause() {
    liveSince = Date.now();
    if (standingStill()) restartPlayer();
  }
  // A pause the guest chose (not ours, not the browser emptying the player) is left alone.
  video.addEventListener('pause', function () { if (!holding && !document.hidden && video.readyState >= 2) userPaused = true; });
  video.addEventListener('play', function () { userPaused = false; });
  function backToPage() {
    if (document.hidden) return;
    refresh().then(function () { if (info && info.state === 'live' && standingStill()) restartPlayer(); }).catch(function () { /* offline */ });
  }
  document.addEventListener('visibilitychange', backToPage);
  document.addEventListener('resume', backToPage);
  window.addEventListener('online', backToPage);
  window.addEventListener('pageshow', function (e) { if (e.persisted) backToPage(); });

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
    return connection.invoke('Join', slug, storedName() || null).then(applyJoin);
  }

  // Safety net if websockets are blocked: re-check state every 30 s.
  setInterval(function () { if (!connection || connection.state !== 'Connected') refresh(); }, 30000);

  refresh().then(connect).catch(function () { show('view-gone'); });
})();
