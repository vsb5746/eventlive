// EventStudio phone camera page (FR-PHONE-02/04/05, docs/proposals/phone-camera.md).
// Captures camera + mic, records 1-second MediaRecorder chunks and streams them to the PC over a WebSocket;
// live controls and chat go over the /hubs/camera SignalR hub. No external requests; strict CSP (no inline script).
// All text from the server is inserted with textContent (SEC-07).
(function () {
  'use strict';
  var $ = function (id) { return document.getElementById(id); };

  // Problems on the phone are shown on the page and reported to the PC's log (support can't see the phone).
  function report(what) {
    try {
      var body = String(what).slice(0, 500);
      if (navigator.sendBeacon) navigator.sendBeacon('/camera/api/log', body);
      else fetch('/camera/api/log', { method: 'POST', body: body, keepalive: true, credentials: 'same-origin' });
    } catch (e) { /* nothing more we can do */ }
  }
  window.addEventListener('error', function (e) {
    report('error: ' + (e.message || e) + ' @' + (e.filename || '').split('/').pop() + ':' + (e.lineno || 0) +
      (e.error && e.error.stack ? ' ' + String(e.error.stack).slice(0, 300) : ''));
  });
  window.addEventListener('unhandledrejection', function (e) { report('promise: ' + (e.reason && e.reason.message || e.reason)); });
  var CHUNK_MS = 1000;
  var BACKLOG_WARN = 4 * 1024 * 1024;   // ~4 s of 1080p waiting to be sent
  var BACKLOG_DROP = 10 * 1024 * 1024;  // give up on 1080p and fall back to 720p
  // Apple WebKit (every iPhone browser, Mac Safari) runs only one MediaRecorder at a time in practice: a second one
  // started while the first still records delivers nothing (seen on iOS 18.7, D-049). It also encodes MP4/H.264 in
  // hardware, while its WebM/VP8 is software (hot phone, flat battery).
  var APPLE = navigator.vendor === 'Apple Computer, Inc.' || /iP(hone|ad|od)/.test(navigator.userAgent);
  // Chromium: WebM first — it delivers WebM every timeslice but holds MP4 back until the recording stops (measured,
  // Chromium 2026). Apple: MP4 first (hardware H.264, delivered per timeslice); the stall check falls back to WebM.
  var WEBM = ['video/webm;codecs=h264,opus', 'video/webm;codecs=vp8,opus', 'video/webm'];
  var MP4 = ['video/mp4;codecs=avc1.42E01E,mp4a.40.2', 'video/mp4'];
  var MIME_PREFERENCE = APPLE ? MP4.concat(WEBM) : WEBM.concat(MP4);
  var STALL_MS = 3500;          // no chunk this long after starting → this format doesn't stream here
  var STALL_STRIKES = 2;        // a format is given up only after stalling twice (one stall can be a hiccup)
  var badMimes = {}, stalls = {};
  var QUALITY = {
    '720': { width: 1280, height: 720, bps: 3000000 },
    '1080': { width: 1920, height: 1080, bps: 6000000 }
  };

  var state = 'scheduled', facing = 'environment', micMuted = false;
  var stream = null, recorder = null, socket = null, hub = null, wakeLock = null, active = [], chunksTold = 0;
  var wantCamera = false, retryTimer = null, retryDelay = 2000, backlogTimer = null, silentCtx = null;

  // ---------------------------------------------------------------- start-up
  function showMessage(title, html) {
    $('view-camera').hidden = true;
    $('view-message').hidden = false;
    $('msg-title').textContent = title;
    if (html) { $('msg-text').textContent = ''; html.forEach(function (n) { $('msg-text').appendChild(n); }); }
  }
  function text(t) { return document.createTextNode(t); }
  function bold(t) { var b = document.createElement('b'); b.textContent = t; return b; }

  function start() {
    var failed = new URLSearchParams(location.search).get('pair') === 'failed';
    if (failed) history.replaceState(null, '', '/camera');
    fetch('/camera/api/session', { cache: 'no-store', credentials: 'same-origin' }).then(function (r) {
      return r.json().then(function (j) { return { ok: r.ok, body: j }; });
    }).then(function (res) {
      if (!res.ok) {
        showMessage(failed ? 'That QR code has expired' : 'Use this phone as a camera', failed
          ? [text('QR codes work once and for 10 minutes. On the PC, click '), bold('Use a phone as camera'), text(' again and scan the new code.')]
          : null);
        return;
      }
      if (!window.isSecureContext || !navigator.mediaDevices || !window.MediaRecorder) {
        report('unsupported: secure=' + window.isSecureContext + ' media=' + !!navigator.mediaDevices + ' recorder=' + !!window.MediaRecorder);
        showMessage('This page needs a secure address', [
          text('Phones only allow the camera on '), bold('https://'), text(' pages. In EventStudio on the PC, set up '),
          bold('Settings → Internet access'), text(' (your domain), then scan the QR code again.')]);
        return;
      }
      $('view-message').hidden = true;
      $('view-camera').hidden = false;
      $('event-title').textContent = res.body.title;
      setState(res.body.state);
      connectHub();
      watchBattery();
      watchOrientation();
    }).catch(function (err) {
      report('session check failed: ' + (err && err.message || err));
      showMessage('Can\'t reach EventStudio', [text('Check that the PC is on and EventStudio is open, then reload this page.')]);
    });
  }

  // ---------------------------------------------------------------- camera + mic
  function constraints(withAudio) {
    var q = QUALITY[$('quality').value];
    return {
      video: { facingMode: { ideal: facing }, width: { ideal: q.width }, height: { ideal: q.height }, frameRate: { ideal: 30, max: 30 } },
      audio: withAudio ? { echoCancellation: false, noiseSuppression: false, autoGainControl: true } : false
    };
  }

  function openCamera() {
    return navigator.mediaDevices.getUserMedia(constraints(true)).catch(function (err) {
      if (err && (err.name === 'NotAllowedError' || err.name === 'NotFoundError')) {
        // Mic refused or missing: carry on with video and a silent track (the PC's pipeline expects audio).
        return navigator.mediaDevices.getUserMedia(constraints(false)).then(function (s) {
          warn('No microphone access — guests will hear silence. Allow the microphone in the browser settings to fix this.');
          return s;
        });
      }
      throw err;
    }).then(function (s) {
      if (s.getAudioTracks().length === 0) s.addTrack(silentTrack());
      s.getAudioTracks().forEach(function (t) { t.enabled = !micMuted; });
      return s;
    });
  }

  function silentTrack() {
    var Ctx = window.AudioContext || window.webkitAudioContext;
    silentCtx = silentCtx || new Ctx();
    var dest = silentCtx.createMediaStreamDestination();
    var osc = silentCtx.createOscillator();
    var gain = silentCtx.createGain();
    gain.gain.value = 0;
    osc.connect(gain).connect(dest);
    osc.start();
    return dest.stream.getAudioTracks()[0];
  }

  function stopTracks() {
    if (stream) stream.getTracks().forEach(function (t) { t.stop(); });
    stream = null;
    $('preview').srcObject = null;
  }

  function pickMime() {
    for (var i = 0; i < MIME_PREFERENCE.length; i++) {
      var m = MIME_PREFERENCE[i];
      if (!badMimes[m] && MediaRecorder.isTypeSupported(m)) return m;
    }
    return '';
  }

  // ---------------------------------------------------------------- streaming (FR-PHONE-02/05)
  function startCamera() {
    wantCamera = true;
    clearTimeout(retryTimer);
    setStatus('Starting camera…');
    var p = stream ? Promise.resolve(stream) : openCamera();
    p.then(function (s) {
      stream = s;
      $('preview').srcObject = s;
      var v = s.getVideoTracks()[0];
      v.onended = function () { if (wantCamera) { warn('The camera stopped (another app may be using it).'); reconnectSoon(); } };
      openSocket();
      requestWakeLock();
      updateButtons();
    }).catch(function (err) {
      wantCamera = false;
      updateButtons();
      setStatus('Camera is off.');
      warn(err && err.name === 'NotAllowedError'
        ? 'Camera access was refused. Allow the camera for this site in the browser settings, then try again.'
        : 'Could not start the camera: ' + (err && err.message ? err.message : err));
    });
  }

  // onReady (optional): called once the new connection is sending — used to retire the previous one (D-048).
  // onFail (optional): the new connection closed before it was ready — used to keep the previous one instead.
  function openSocket(onReady, onFail) {
    var mime = pickMime();
    if (!mime) { warn('This browser can\'t record video. Use Safari on iPhone or Chrome on Android.'); return; }
    var url = (location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/camera/ingest?mime=' + encodeURIComponent(mime);
    var ws = new WebSocket(url);
    ws.binaryType = 'arraybuffer';
    socket = ws;
    if (!onReady) setStatus('Connecting to EventStudio…');
    ws.onopen = function () {
      if (socket !== ws) return;
      retryDelay = 2000;
      startRecorder(mime, ws);
      ready = true;
      if (onReady) onReady();
    };
    var ready = false;
    ws.onclose = function () {
      if (socket !== ws) return;
      socket = null;
      stopRecorder();
      if (!ready && onFail && onFail()) return; // the previous recording carries on
      if (onReady) onReady();                   // don't leave the previous recording running
      if (wantCamera) reconnectSoon();
    };
    ws.onerror = function () { /* onclose follows */ };
  }
  function startRecorder(mime, ws) {
    var q = QUALITY[$('quality').value];
    try {
      recorder = new MediaRecorder(stream, { mimeType: mime, videoBitsPerSecond: q.bps, audioBitsPerSecond: 128000 });
    } catch (e) {
      recorder = new MediaRecorder(stream);
    }
    var r = recorder;
    var chunks = 0;
    setSwitching(false);
    if (APPLE) {
      // Safety net: never leave another recorder running next to this one (see APPLE above).
      active.forEach(function (o) { if (o !== r && o.state !== 'inactive') { try { o.stop(); } catch (e) { /* stopped */ } } });
      active = [];
    }
    active.push(r);
    r.addEventListener('stop', function () { active = active.filter(function (o) { return o !== r; }); });
    r.ondataavailable = function (e) {
      if (e.data && e.data.size > 0) chunks++;
      // Each recorder sends only to its own connection: during a switch the old one still flushes its last chunk.
      if (e.data && e.data.size > 0 && ws.readyState === WebSocket.OPEN) ws.send(e.data);
    };
    // Safety net: a format that doesn't deliver chunks while recording can't stream live — try the next one.
    setTimeout(function () {
      if (recorder !== r || chunks >= 2) return;
      stalls[mime] = (stalls[mime] || 0) + 1;
      report('stall: ' + mime + ' sent ' + chunks + ' chunk(s) in ' + (STALL_MS + CHUNK_MS) + ' ms (strike ' + stalls[mime] + ')');
      if (stalls[mime] < STALL_STRIKES) { newRecording(); return; } // try the same format once more
      badMimes[mime] = true;
      if (pickMime()) { warn('Switching video format for live streaming…'); newRecording(); }
      else warn('This browser holds the video back while recording, so live streaming may lag. Try Chrome or Safari.');
    }, STALL_MS + CHUNK_MS);
    r.onerror = function () { warn('Recording stopped unexpectedly — restarting.'); reconnectSoon(); };
    r.start(CHUNK_MS);
    if (chunksTold < 3) { chunksTold++; report('recording ' + (r.mimeType || mime) + ' (' + (APPLE ? 'apple' : 'other') + ')'); }
    recordingStartedAt = Date.now();
    var t = stream.getVideoTracks()[0].getSettings();
    setStatus('Sending ' + (t.width && t.height ? t.width + '×' + t.height : '') + (t.frameRate ? ' @ ' + Math.round(t.frameRate) + ' fps' : '') + ' to EventStudio.');
    clearWarn();
    $('send-badge').hidden = false;
    watchBacklog();
  }

  function stopRecorder() {
    clearInterval(backlogTimer);
    if (recorder && recorder.state !== 'inactive') { try { recorder.stop(); } catch (e) { /* already stopped */ } }
    recorder = null;
    $('send-badge').hidden = true;
  }

  function stopCamera() {
    wantCamera = false;
    setSwitching(false);
    clearTimeout(retryTimer);
    var ws = socket;
    socket = null;
    if (recorder && recorder.state !== 'inactive') {
      // Send the last chunk, then close cleanly.
      var r = recorder;
      r.onstop = function () { setTimeout(function () { if (ws) ws.close(1000); }, 300); };
      r.ondataavailable = function (e) { if (e.data && e.data.size > 0 && ws && ws.readyState === WebSocket.OPEN) ws.send(e.data); };
      try { r.stop(); } catch (e) { if (ws) ws.close(1000); }
    } else if (ws) {
      ws.close(1000);
    }
    recorder = null;
    clearInterval(backlogTimer);
    $('send-badge').hidden = true;
    stopTracks();
    releaseWakeLock();
    setStatus('Camera is off.');
    updateButtons();
  }

  function reconnectSoon() {
    setSwitching(false);
    stopRecorder();
    if (socket) { var ws = socket; socket = null; try { ws.close(); } catch (e) { /* ignore */ } }
    if (!wantCamera) return;
    setStatus('Connection lost — reconnecting in ' + Math.round(retryDelay / 1000) + ' s…');
    clearTimeout(retryTimer);
    retryTimer = setTimeout(function () {
      if (!wantCamera) return;
      if (stream && stream.getVideoTracks()[0].readyState === 'ended') stopTracks();
      startCamera();
    }, retryDelay);
    retryDelay = Math.min(retryDelay * 2, 10000);
  }

  var recordingStartedAt = 0, switching = false, switchTimer = null;
  function newRecording() {
    // The PC started its encoder mid-stream and needs the start of a recording (a keyframe): same camera, new recording.
    if (!wantCamera || !stream) return;
    // One switch at a time: the encoder and the recording may both ask at Go Live (two at once broke iPhone, D-049).
    if (switching || Date.now() - recordingStartedAt < 3000) return;
    recordingStartedAt = Date.now();
    switchRecording(stream);
  }
  function setSwitching(on) {
    switching = on;
    clearTimeout(switchTimer);
    if (on) switchTimer = setTimeout(function () { switching = false; }, 10000); // never stuck
  }

  // Start a new recording on a new connection, and retire the old recording only once the new one is sending: the PC
  // sees a planned switch and changes over at once (D-048).
  function switchRecording(fresh) {
    if (APPLE) { switchRecordingInTurn(fresh); return; }
    setSwitching(true);
    var oldWs = socket, oldRec = recorder, oldStream = stream;
    var oldOnClose = oldWs && oldWs.onclose, oldOnError = oldRec && oldRec.onerror;
    if (oldWs) oldWs.onclose = null;
    if (oldRec) oldRec.onerror = null;
    recorder = null;
    stream = fresh;
    if ($('preview').srcObject !== fresh) $('preview').srcObject = fresh;
    var retired = false;
    openSocket(function () {
      if (retired) return;
      retired = true;
      if (oldRec && oldRec.state !== 'inactive') { try { oldRec.stop(); } catch (e) { /* already stopped */ } }
      setTimeout(function () { if (oldWs) oldWs.close(1000); }, 300); // let the last chunk go first
      if (oldStream && oldStream !== fresh) oldStream.getTracks().forEach(function (t) { t.stop(); });
    }, function () {
      // New connection failed: keep the recording that was working, if it still is.
      setSwitching(false);
      if (retired || !oldWs || oldWs.readyState !== WebSocket.OPEN || !oldRec || oldRec.state !== 'recording') return false;
      retired = true;
      socket = oldWs; recorder = oldRec; stream = oldStream;
      oldWs.onclose = oldOnClose; oldRec.onerror = oldOnError;
      $('preview').srcObject = oldStream;
      if (fresh !== oldStream) fresh.getTracks().forEach(function (t) { t.stop(); });
      $('send-badge').hidden = false;
      watchBacklog();
      return true;
    });
  }

  // Apple: stop the old recording first (its last chunk still goes out), then start the new one. The PC waits up to
  // 2 s for the next recording (SwitchGrace), so this is still a planned switch, just with a short pause (D-049).
  function switchRecordingInTurn(fresh) {
    setSwitching(true);
    var oldWs = socket, oldRec = recorder, oldStream = stream;
    if (oldWs) oldWs.onclose = null;
    if (oldRec) oldRec.onerror = null;
    recorder = null;
    socket = null;
    clearInterval(backlogTimer);
    var done = false;
    function next() {
      if (done) return;
      done = true;
      if (oldStream && oldStream !== fresh) oldStream.getTracks().forEach(function (t) { t.stop(); });
      stream = fresh;
      if ($('preview').srcObject !== fresh) $('preview').srcObject = fresh;
      if (!wantCamera) { setSwitching(false); if (oldWs) oldWs.close(1000); return; }
      // The new connection opens before the old one closes, so the PC sees a switch, not a lost phone.
      openSocket(function () { setTimeout(function () { if (oldWs) oldWs.close(1000); }, 300); });
    }
    if (oldRec && oldRec.state !== 'inactive') {
      oldRec.onstop = function () { setTimeout(next, 100); }; // after the final chunk was handed to the socket
      try { oldRec.stop(); } catch (e) { next(); }
      setTimeout(next, 1500); // in case onstop never comes
    } else {
      next();
    }
  }

  function restartRecording() {
    // New quality or camera: a new recording (new container) is sent; the PC switches over by itself (D-048).
    // Open the new camera first and swap only when it's ready, so the gap is just the switch itself.
    if (!wantCamera || switching) return;
    // iPhone can't open a second camera next to the first (opening it ends the first one): go the slow way at once.
    if (APPLE) { restartSlowly(); return; }
    openCamera().then(function (fresh) {
      if (!wantCamera) { fresh.getTracks().forEach(function (t) { t.stop(); }); return; }
      fresh.getVideoTracks()[0].onended = function () { if (wantCamera) { warn('The camera stopped (another app may be using it).'); reconnectSoon(); } };
      switchRecording(fresh);
    }).catch(restartSlowly); // some phones can't open a second camera while one is in use
  }
  function restartSlowly() {
    stopRecorder();
    if (socket) { var ws = socket; socket = null; ws.onclose = null; ws.close(1000); }
    if (stream) stream.getVideoTracks().forEach(function (t) { t.onended = null; });
    stopTracks();
    startCamera();
  }

  function watchBacklog() {
    clearInterval(backlogTimer);
    backlogTimer = setInterval(function () {
      if (!socket) return;
      var b = socket.bufferedAmount;
      var badge = $('send-badge');
      badge.classList.toggle('weak', b > BACKLOG_WARN);
      $('send-text').textContent = b > BACKLOG_WARN ? 'Weak connection' : (state === 'live' ? 'LIVE' : 'Sending');
      if (b > BACKLOG_DROP && $('quality').value === '1080') {
        $('quality').value = '720';
        warn('Connection too slow for 1080p — switched to 720p.');
        restartRecording();
      } else if (b > BACKLOG_WARN) {
        warn('Weak connection: video is arriving late. Move closer to the Wi-Fi or use 720p.');
      }
    }, 1000);
  }

  // ---------------------------------------------------------------- screen + battery + orientation
  function requestWakeLock() {
    if (!('wakeLock' in navigator) || wakeLock) return;
    navigator.wakeLock.request('screen').then(function (l) {
      wakeLock = l;
      l.addEventListener('release', function () { wakeLock = null; });
    }).catch(function () { /* not allowed now; asked again when visible */ });
  }
  function releaseWakeLock() { if (wakeLock) { wakeLock.release(); wakeLock = null; } }

  document.addEventListener('visibilitychange', function () {
    if (document.visibilityState === 'visible' && wantCamera) {
      requestWakeLock();
      if (!socket || !stream || stream.getVideoTracks()[0].readyState === 'ended') {
        warn('The page was in the background, so the camera paused. Reconnecting…');
        reconnectSoon();
      }
    }
  });

  function watchBattery() {
    if (!navigator.getBattery) return;
    navigator.getBattery().then(function (b) {
      function show() {
        var pct = Math.round(b.level * 100);
        var chip = $('battery');
        chip.hidden = false;
        chip.textContent = (b.charging ? '⚡ ' : '🔋 ') + pct + '%';
        chip.classList.toggle('low', pct <= 20 && !b.charging);
        if (pct <= 20 && !b.charging && wantCamera) warn('Battery low (' + pct + '%) — plug in a charger or power bank.');
      }
      show();
      b.addEventListener('levelchange', show);
      b.addEventListener('chargingchange', show);
    });
  }

  function watchOrientation() {
    // Judge by the video itself, not the screen: with rotation lock on, the screen stays portrait however the
    // phone is held, but the video's shape is what guests get (a tall video is fitted with black bars).
    var v = $('preview');
    // Anything narrower than ~4:3 (upright, or square) gets noticeable black bars in the 16:9 stream.
    function show() { $('rotate-hint').hidden = !wantCamera || !v.videoWidth || v.videoWidth / v.videoHeight >= 1.25; }
    v.addEventListener('resize', show);
    setInterval(show, 1000);
    show();
  }

  // ---------------------------------------------------------------- controls (FR-PHONE-04)
  function setState(s) {
    state = s;
    var pill = $('state-pill');
    pill.className = 'pill' + (s === 'live' ? ' live' : s === 'paused' ? ' paused' : s === 'ended' ? ' ended' : '');
    pill.textContent = s === 'live' ? 'Live' : s === 'paused' ? 'Be right back' : s === 'ended' ? 'Ended' : 'Not live yet';
    $('send-badge').classList.toggle('live', s === 'live');
    if (s === 'ended') {
      stopCamera();
      setStatus('The event has ended. Thank you!');
    }
    updateButtons();
  }

  function updateButtons() {
    var onAir = state === 'live' || state === 'paused';
    $('camera-toggle').textContent = wantCamera ? 'Stop camera' : 'Start camera';
    $('camera-toggle').className = 'btn big ' + (wantCamera ? 'ghost' : 'primary');
    $('camera-toggle').hidden = state === 'ended';
    $('go-live').hidden = onAir || state === 'ended';
    $('go-live').disabled = !wantCamera;
    $('pause').hidden = !onAir;
    $('pause').textContent = state === 'paused' ? 'Back live' : 'Be right back';
    $('end').hidden = !onAir;
    $('quality').disabled = false;
  }

  function call(method, arg) {
    if (!hub) return;
    var p = arg === undefined ? hub.invoke(method) : hub.invoke(method, arg);
    p.then(function (msg) { if (msg) warn(msg); }).catch(function (e) { warn(e && e.message ? e.message.replace(/^.*HubException: /, '') : 'Not connected to EventStudio.'); });
  }

  $('camera-toggle').addEventListener('click', function () { if (wantCamera) stopCamera(); else { clearWarn(); startCamera(); } });
  $('go-live').addEventListener('click', function () {
    if (!wantCamera) { warn('Start the camera first.'); return; }
    // PRIV-04: the same consent confirmation the PC's pre-flight checklist asks for, every time.
    if (!window.confirm('Go live now?\n\nI confirm the hosts know this event is being streamed and recorded, ' +
        'and guests have been told (consent).')) return;
    call('GoLive');
  });
  $('pause').addEventListener('click', function () { call('SetPaused', state !== 'paused'); });
  $('end').addEventListener('click', function () {
    if (window.confirm('End the event for everyone? Guests will see the replay (if enabled). This can\'t be undone.')) call('End');
  });
  $('flip').addEventListener('click', function () {
    facing = facing === 'environment' ? 'user' : 'environment';
    if (wantCamera) restartRecording();
  });
  $('mute').addEventListener('click', function () {
    micMuted = !micMuted;
    $('mute').classList.toggle('off', micMuted);
    $('mute').setAttribute('aria-label', micMuted ? 'Unmute microphone' : 'Mute microphone');
    if (stream) stream.getAudioTracks().forEach(function (t) { t.enabled = !micMuted; });
  });
  $('quality').addEventListener('change', function () { if (wantCamera) restartRecording(); });

  // ---------------------------------------------------------------- hub: state, viewers, chat, PC status
  function connectHub() {
    hub = new signalR.HubConnectionBuilder().withUrl('/hubs/camera').withAutomaticReconnect([0, 2000, 5000, 10000, 10000]).build();
    hub.on('State', setState);
    hub.on('Viewers', function (n) { $('viewers').textContent = '👀 ' + n; });
    hub.on('Chat', addMessage);
    hub.on('ChatDeleted', function (id) { var li = document.querySelector('[data-id="' + Number(id) + '"]'); if (li) li.remove(); updateCount(); });
    hub.on('Pinned', setPinned);
    hub.on('Feed', showFeed);
    hub.on('NewRecording', newRecording);
    hub.on('Unpaired', function () {
      stopCamera();
      showMessage('This phone was disconnected', [text('The camera was disconnected from EventStudio on the PC. To use it again, click '),
        bold('Use a phone as camera'), text(' on the PC and scan the new QR code.')]);
    });
    hub.onreconnected(loadSnapshot);
    hub.start().then(loadSnapshot).catch(function () { warn('Live controls are not connected — reload the page.'); });
  }

  function loadSnapshot() {
    hub.invoke('Snapshot').then(function (s) {
      if (!s) return;
      $('event-title').textContent = s.title;
      setState(s.state);
      $('viewers').textContent = '👀 ' + s.viewers;
      $('messages').textContent = '';
      s.chat.forEach(addMessage);
      setPinned(s.pinned);
      showFeed(s.feed);
    }).catch(function () { /* the next reconnect tries again */ });
  }

  function showFeed(f) {
    $('pc-status').textContent = !f ? ''
      : f.feedingPipeline ? 'EventStudio is receiving your video ✓'
      : f.connected ? 'EventStudio sees this camera — ready to go live.' : '';
  }

  function addMessage(m) {
    var li = document.createElement('li');
    li.dataset.id = String(m.id);
    if (m.isHost) li.className = 'host';
    var body = document.createElement('span');
    body.className = 'text';
    var who = document.createElement('span');
    who.className = 'who';
    who.textContent = m.author;
    body.appendChild(who);
    body.appendChild(document.createTextNode(m.text));
    var pin = document.createElement('button');
    pin.type = 'button'; pin.className = 'act'; pin.textContent = '📌'; pin.setAttribute('aria-label', 'Pin message');
    pin.addEventListener('click', function () { call('PinChat', m.id); });
    var del = document.createElement('button');
    del.type = 'button'; del.className = 'act'; del.textContent = '🗑'; del.setAttribute('aria-label', 'Delete for everyone');
    del.addEventListener('click', function () { if (window.confirm('Delete this message for everyone?')) call('DeleteChat', m.id); });
    li.appendChild(body); li.appendChild(pin); li.appendChild(del);
    var list = $('messages');
    var atBottom = list.scrollTop + list.clientHeight >= list.scrollHeight - 30;
    list.appendChild(li);
    while (list.children.length > 200) list.removeChild(list.firstChild);
    if (atBottom) list.scrollTop = list.scrollHeight;
    updateCount();
  }

  function setPinned(m) {
    var p = $('pinned');
    p.hidden = !m;
    p.textContent = m ? m.author + ': ' + m.text : '';
  }

  function updateCount() { $('chat-count').textContent = String($('messages').children.length); }

  $('host-form').addEventListener('submit', function (ev) {
    ev.preventDefault();
    var t = $('host-input').value.trim();
    if (!t) return;
    call('SendAsHost', t);
    $('host-input').value = '';
  });

  // ---------------------------------------------------------------- messages
  var warnTimer = null;
  function setStatus(t) { $('status').textContent = t; }
  function warn(t) {
    var w = $('warning');
    w.textContent = t;
    w.hidden = false;
    clearTimeout(warnTimer);
    warnTimer = setTimeout(clearWarn, 12000);
  }
  function clearWarn() { $('warning').hidden = true; }

  window.addEventListener('pagehide', function () { if (wantCamera) stopCamera(); });

  start();
})();
