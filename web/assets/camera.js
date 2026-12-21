// EventStudio phone camera page (FR-PHONE-02/04/05, docs/proposals/phone-camera.md).
// Captures camera + mic and sends them to the PC over WebRTC (WHIP via /camera/whip, D-050);
// live controls and chat go over the /hubs/camera SignalR hub. No external requests; strict CSP (no inline script).
// All text from the server is inserted with textContent (SEC-07).
(function () {
  'use strict';
  var $ = function (id) { return document.getElementById(id); };
  var C = window.EsCameraLogic; // the decisions (camera-logic.js, D-116)

  // Problems on the phone are shown on the page and reported to the PC's log (support can't see the phone).
  function report(what) {
    try {
      var body = String(what).slice(0, 500);
      if (navigator.sendBeacon) navigator.sendBeacon('/camera/api/log', body);
      else fetch('/camera/api/log', { method: 'POST', body: body, keepalive: true, credentials: 'same-origin' });
    } catch (e) { /* nothing more we can do */ }
  }
  window.addEventListener('error', function (e) {
    // Safari hides errors from code it didn't load from this page (its own features, extensions) as "Script error."
    // with no file: not ours, so logged as information (D-059).
    if (e.message === 'Script error.' && !e.filename) { report('info: browser-internal script error (details hidden by Safari, not from this page)'); return; }
    report('error: ' + (e.message || e) + ' @' + (e.filename || '').split('/').pop() + ':' + (e.lineno || 0) +
      (e.error && e.error.stack ? ' ' + String(e.error.stack).slice(0, 300) : ''));
  });
  window.addEventListener('unhandledrejection', function (e) { report('promise: ' + (e.reason && e.reason.message || e.reason)); });
  var QUALITY = {
    '720': { width: 1280, height: 720, bps: 3000000 },
    '1080': { width: 1920, height: 1080, bps: 6000000 }
  };

  var state = 'scheduled', facing = 'environment', micMuted = false;
  // D-121: main or backup camera, kept on this phone. The PC puts the backup on air while the main phone sends no video.
  var ROLE_KEY = 'es_cam_role', role = 'main', lastFeeds = null;
  try { role = localStorage.getItem(ROLE_KEY) === 'backup' ? 'backup' : 'main'; } catch (e) { /* private mode: main */ }

  // D-061: when the PC sends the phone's own video to guests (pass-through), the Studio's quality preset decides what
  // the phone sends (resolution + maximum bitrate); the phone's quality menu then shows "set by EventStudio".
  var limits = null;
  function currentQuality() {
    if (limits) return { width: limits.width, height: limits.height, bps: limits.maxKbps * 1000 };
    return QUALITY[$('quality').value] || QUALITY['720'];
  }
  // D-097: what the phone may send now: the chosen quality's maximum, lowered while the connection can't carry it.
  function sendBps() {
    var bps = currentQuality().bps;
    if (link.cap) bps = Math.min(bps, link.cap);
    var standby = C.standbyCap(role, lastFeeds); // D-134
    return standby ? Math.min(bps, standby) : bps;
  }
  function applyLimits(l) {
    var same = JSON.stringify(l || null) === JSON.stringify(limits);
    limits = l || null;
    if (!same) link.reset();
    var sel = $('quality'), pc = sel.querySelector('option[value="pc"]');
    if (limits) {
      if (!pc) { pc = document.createElement('option'); pc.value = 'pc'; sel.appendChild(pc); }
      pc.textContent = limits.height + 'p · set by EventStudio';
      sel.value = 'pc';
    } else if (pc) {
      sel.removeChild(pc);
      sel.value = '720';
    }
    sel.disabled = !!limits;
    if (!same && wantCamera) changeCamera(); // new size/bitrate on the open connection, no reconnect
  }
  var stream = null, pc = null, videoSender = null, audioSender = null, sessionUrl = null, hub = null, wakeLock = null, changing = false;
  var wantCamera = false, retryTimer = null, retryDelay = 1000, connectTimer = null, lostTimer = null, qualityTimer = null, silentCtx = null;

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
      if (!window.isSecureContext || !navigator.mediaDevices || !window.RTCPeerConnection) {
        report('unsupported: secure=' + window.isSecureContext + ' media=' + !!navigator.mediaDevices + ' webrtc=' + !!window.RTCPeerConnection);
        showMessage('This page needs a secure address', [
          text('Phones only allow the camera on '), bold('https://'), text(' pages. In EventStudio on the PC, set up '),
          bold('Settings → Internet access'), text(' (your domain), then scan the QR code again.')]);
        return;
      }
      $('view-message').hidden = true;
      $('view-camera').hidden = false;
      $('event-title').textContent = res.body.title;
      // D-092: back to the control page (its address, as its Worker last told the PC).
      if (res.body.home) $('host-link').href = res.body.home;
      $('host-link').hidden = !res.body.home;
      // Leaving this page ends the phone's video: while on air, guests would see "We'll be right back" (0.10.1).
      $('host-link').addEventListener('click', function (e) {
        if (!wantCamera || !(state === 'live' || state === 'paused')) return;
        if (!ask('Leave the camera?\n\nThis stops the camera — guests see "We\'ll be right back" until you start it again.')) e.preventDefault();
      });
      setState(res.body.state);
      connectHub();
      watchBattery();
      watchOrientation();
      guideOffer();
    }).catch(function (err) {
      report('session check failed: ' + (err && err.message || err));
      showMessage('Can\'t reach EventStudio', [text('Check that the PC is on and EventStudio is open, then reload this page.')]);
    });
  }

  // ---------------------------------------------------------------- camera + mic
  function musicMode() { return $('music').checked; }
  // D-122: a chosen lens or microphone (empty: the phone's own choice, front/back by the Flip button).
  var lensId = '', micId = '';
  function audioConstraints() {
    // D-075: "Music" turns off automatic volume, which pumps on music and speeches through a PA.
    var a = { echoCancellation: false, noiseSuppression: false, autoGainControl: !musicMode() };
    if (micId) a.deviceId = { exact: micId };
    return a;
  }
  function constraints(withAudio) {
    var q = currentQuality();
    var v = { width: { ideal: q.width }, height: { ideal: q.height }, frameRate: { ideal: 30, max: 30 } };
    if (lensId) v.deviceId = { exact: lensId }; else v.facingMode = { ideal: facing };
    return { video: v, audio: withAudio ? audioConstraints() : false };
  }

  function openCamera() {
    return navigator.mediaDevices.getUserMedia(constraints(true)).catch(function (err) {
      // D-122: the chosen lens or microphone is gone (unplugged): back to the phone's own choice.
      if (err && err.name === 'OverconstrainedError' && (lensId || micId)) {
        lensId = micId = '';
        $('lens').value = $('mic-select').value = '';
        return navigator.mediaDevices.getUserMedia(constraints(true));
      }
      throw err;
    }).catch(function (err) {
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
      s.getAudioTracks().forEach(function (t) { t.enabled = !micMuted && !pausedAudio; });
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
    var t = dest.stream.getAudioTracks()[0];
    t.esSilent = true; // no meter for it (D-122)
    return t;
  }

  function stopTracks() {
    stopMeter();
    if (stream) stream.getTracks().forEach(function (t) { t.stop(); });
    stream = null;
    $('preview').srcObject = null;
  }

  // ---------------------------------------------------------------- streaming over WebRTC (FR-PHONE-02/05, D-050)
  // The phone sends H.264 + Opus over WebRTC to the PC's relay (MediaMTX). The offer/answer goes through this web
  // server (/camera/whip, checks pairing); the video itself goes to the PC's media port. WebRTC adapts the quality to
  // the connection by itself, and the relay asks for a keyframe every 2 s, so the PC can start its encoder any time.
  function startCamera() {
    wantCamera = true;
    clearTimeout(retryTimer);
    setStatus('Starting camera…');
    var p = stream ? Promise.resolve(stream) : openCamera();
    p.then(function (s) {
      stream = s;
      $('preview').srcObject = s;
      watchTrack(s.getVideoTracks()[0]);
      setupControls(s.getVideoTracks()[0]);
      setupMeter(s.getAudioTracks()[0]);
      refreshDevices();
      connect();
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

  function watchTrack(t) {
    t.onended = function () { if (wantCamera && t === currentVideo()) { warn('The camera stopped (another app may be using it).'); reconnectSoon(true, 'the camera ended (another app may be using it)'); } };
    // iOS pauses the camera (muted) e.g. while Control Center is open; the diagnosis goes to the PC's log (D-056).
    var mutedAt = 0;
    t.onmute = function () { if (t === currentVideo()) { mutedAt = Date.now(); report('info: camera paused by the phone (track muted)'); } };
    t.onunmute = function () {
      if (t !== currentVideo()) return;
      var paused = mutedAt ? Date.now() - mutedAt : 0;
      mutedAt = 0;
      report('info: camera resumed after ' + Math.round(paused / 1000) + ' s');
      // After a pause of more than a moment the video often doesn't pick up again on the PC until the camera starts
      // afresh (0.8.2 log: ~25 s until the PC asked; D-059). D-084 (review 0.13.0 item 1): only the camera starts
      // afresh, on the open connection — the PC's FFmpeg keeps running (the 6 Dec log: it ran through the pause and
      // only died when the phone tore the connection down). If no frames go out within 4 s, reconnect after all.
      if (paused > 2000 && wantCamera) {
        var why = 'restarting the camera after a pause of ' + Math.round(paused / 1000) + ' s';
        if (pc && videoSender && pc.connectionState === 'connected' && !changing) changeCamera(why);
        else { retryDelay = 500; reconnectSoon(true, why); }
      }
    };
  }
  function currentVideo() { return stream && stream.getVideoTracks()[0]; }

  // H.264 only: the PC copies the phone's video into the recording as is (MP4), and every phone browser has it.
  function preferH264(transceiver) {
    if (!transceiver.setCodecPreferences || !window.RTCRtpSender || !RTCRtpSender.getCapabilities) return true;
    var order = C.h264First(RTCRtpSender.getCapabilities('video').codecs);
    if (!order) return false;
    try { transceiver.setCodecPreferences(order); } catch (e) { return true; } // let the PC choose
    return true;
  }

  function connect() {
    closePeer();
    var q = currentQuality();
    var peer = new RTCPeerConnection({ bundlePolicy: 'max-bundle' }); // no outside STUN/TURN servers (NFR-08)
    pc = peer;
    setStatus('Connecting to EventStudio…');
    var video = peer.addTransceiver(currentVideo(), { direction: 'sendonly', streams: [stream],
      sendEncodings: [{ maxBitrate: sendBps(), maxFramerate: 30 }] });
    audioSender = peer.addTransceiver(stream.getAudioTracks()[0], { direction: 'sendonly', streams: [stream] }).sender;
    videoSender = video.sender;
    keepResolution(videoSender);
    if (!preferH264(video)) { warn('This browser can\'t send H.264 video. Use Safari on iPhone or Chrome on Android.'); return; }

    peer.onconnectionstatechange = function () {
      if (pc !== peer) return;
      var s = peer.connectionState;
      if (s === 'connected') onConnected(peer);
      else if (s === 'failed') { reconnectSoon(false, 'WebRTC connection failed (network)'); }
      else if (s === 'disconnected') {
        // Often recovers by itself (Wi-Fi hiccup); give it a few seconds before starting over.
        clearTimeout(lostTimer);
        lostTimer = setTimeout(function () { if (pc === peer && peer.connectionState !== 'connected') reconnectSoon(false, 'network connection lost for 5 s'); }, 5000);
      }
    };

    peer.createOffer().then(function (offer) {
      return peer.setLocalDescription(offer);
    }).then(function () {
      return gathered(peer);
    }).then(function () {
      return fetch('/camera/whip' + (role === 'backup' ? '?role=backup' : ''), { method: 'POST', credentials: 'same-origin', cache: 'no-store',
        headers: { 'Content-Type': 'application/sdp' }, body: peer.localDescription.sdp });
    }).then(function (r) {
      return r.text().then(function (body) {
        if (r.status !== 201) throw new Error(r.status === 401 ? 'unpaired' : body || ('HTTP ' + r.status));
        if (pc !== peer) return null;
        sessionUrl = r.headers.get('Location');
        return peer.setRemoteDescription({ type: 'answer', sdp: body });
      });
    }).then(function () {
      if (pc !== peer) return;
      // The PC answered but no video path opened: on mobile data the router must forward the media port.
      clearTimeout(connectTimer);
      connectTimer = setTimeout(function () {
        if (pc !== peer || peer.connectionState === 'connected') return;
        report('webrtc: no connection after the answer (' + peer.iceConnectionState + ')');
        warn('The PC answered, but the video can\'t get through. On mobile data the PC\'s router must forward port 8189 ' +
          '(UDP and TCP) — see EventStudio Settings → Internet access. On the same Wi-Fi as the PC it works without.');
        reconnectSoon(false, 'no connection 15 s after the answer');
      }, 15000);
    }).catch(function (err) {
      if (pc !== peer) return;
      var msg = err && err.message ? err.message : String(err);
      if (msg === 'unpaired') { warn('This phone is no longer connected to the event. Scan the QR code in EventStudio again.'); stopCamera('no longer paired'); return; }
      report('webrtc offer: ' + msg);
      // D-133: another phone sends in this role; the PC's text says what to do. Keep trying (every 10 s at most): this
      // phone takes over if the other one stops.
      if (/^Another phone is already/.test(msg)) warn(msg + ' This phone takes over if the other one stops.');
      else warn('Could not connect to EventStudio: ' + msg);
      reconnectSoon(false, 'offer refused: ' + msg);
    });
  }

  // Send the complete offer (no trickle ICE); with no outside servers gathering is quick.
  function gathered(peer) {
    return new Promise(function (resolve) {
      if (peer.iceGatheringState === 'complete') { resolve(); return; }
      var t = setTimeout(resolve, 2000);
      peer.addEventListener('icegatheringstatechange', function () {
        if (peer.iceGatheringState === 'complete') { clearTimeout(t); resolve(); }
      });
    });
  }

  function onConnected(peer) {
    clearTimeout(connectTimer);
    clearTimeout(lostTimer);
    retryDelay = 1000; // D-072: first retry after 1 s, then 2, 4, 8, 10 s
    clearWarn();
    var t = currentVideo().getSettings();
    setStatus('Sending ' + (t.width && t.height ? t.width + '×' + t.height : '') + (t.frameRate ? ' @ ' + Math.round(t.frameRate) + ' fps' : '') + ' to EventStudio.');
    $('send-badge').hidden = false;
    watchQuality();
    // Diagnosis for the PC's log: Wi-Fi or internet, UDP or TCP.
    peer.getStats().then(function (stats) {
      var pair = null, local = {}, remote = {};
      stats.forEach(function (s) {
        if (s.type === 'candidate-pair' && (s.selected || s.nominated) && s.state === 'succeeded') pair = s;
        if (s.type === 'local-candidate') local[s.id] = s;
        if (s.type === 'remote-candidate') remote[s.id] = s;
      });
      var l = pair && local[pair.localCandidateId], r = pair && remote[pair.remoteCandidateId];
            // Safari hides candidate addresses (privacy): show only what the browser gives.
      report('info: connected over WebRTC' + (r ? ' to ' + ((r.address || r.ip) ? (r.address || r.ip) + ':' : 'port ') + r.port + ' ' + (r.protocol || '') : '') +
        (l ? ' from a ' + l.candidateType + ' address' : ''));
    }).catch(function () { report('info: connected over WebRTC'); });
  }

  // reason: why this phone ends its video connection; goes to the PC's log, so every drop there has a cause (0.10.1).
  function closePeer(reason) {
    if (pc && reason) report('info: video connection closed by the phone: ' + reason);
    clearTimeout(connectTimer);
    clearTimeout(lostTimer);
    clearInterval(qualityTimer);
    var peer = pc, url = sessionUrl;
    pc = null; videoSender = null; sessionUrl = null;
    $('send-badge').hidden = true;
    if (url) fetch(url, { method: 'DELETE', credentials: 'same-origin', keepalive: true }).catch(function () { /* gone */ });
    if (peer) { try { peer.close(); } catch (e) { /* closed */ } }
  }

  function stopCamera(reason) {
    wantCamera = false;
    clearTimeout(retryTimer);
    closePeer(reason || 'camera stopped');
    stopTracks();
    releaseWakeLock();
    setStatus('Camera is off.');
    updateButtons();
  }

  // withNewCamera: the camera itself stopped, open it again too.
  function reconnectSoon(withNewCamera, reason) {
    closePeer(reason || 'reconnecting');
    if (!wantCamera) return;
    if (withNewCamera) stopTracks();
    setStatus('Connection lost — reconnecting in ' + Math.round(retryDelay / 1000) + ' s…');
    clearTimeout(retryTimer);
    retryTimer = setTimeout(function () {
      if (!wantCamera) return;
      if (stream && currentVideo().readyState === 'ended') stopTracks();
      startCamera();
    }, retryDelay);
    retryDelay = Math.min(retryDelay * 2, 10000);
  }

  // Front/Back or quality: swap the camera picture on the open connection — no reconnect, the PC keeps going.
  // The old camera stops first (iPhone can't run two), so the picture pauses for a moment.
  // reason (D-084): the camera is restarted after an iPhone pause; check that video frames go out again.
  function changeCamera(reason) {
    if (!wantCamera || !stream || changing) return;
    changing = true;
    if (reason) report('info: ' + reason + ' (same connection)');
    var old = currentVideo();
    if (old) { old.onended = null; old.stop(); }
    navigator.mediaDevices.getUserMedia({ video: constraints(false).video }).then(function (s) {
      var t = s.getVideoTracks()[0];
      if (old) stream.removeTrack(old);
      stream.addTrack(t);
      $('preview').srcObject = stream;
      watchTrack(t);
      setupControls(t);
      if (!videoSender) return null;
      var q = currentQuality();
      return videoSender.replaceTrack(t).then(function () {
        keepResolution(videoSender);
        var prm = videoSender.getParameters();
        if (prm.encodings && prm.encodings[0]) { prm.encodings[0].maxBitrate = sendBps(); return videoSender.setParameters(prm); }
        return null;
      });
    }).then(function () {
      if (pc && pc.connectionState === 'connected') onConnected(pc);
      if (reason) checkFramesResume(reason);
    }).catch(function (err) {
      report('camera change: ' + (err && err.message || err));
      warn('Could not switch the camera — restarting it.');
      reconnectSoon(true, 'camera switch failed');
    }).then(function () { changing = false; });
  }

  // Video frames sent so far on the open connection (null: unknown).
  function framesSent(sender) {
    return sender.getStats().then(function (stats) {
      var frames = null;
      stats.forEach(function (s) {
        if (s.type !== 'outbound-rtp' || s.kind !== 'video') return;
        var f = s.framesEncoded != null ? s.framesEncoded : s.framesSent;
        if (f != null) frames = (frames || 0) + f;
      });
      return frames;
    });
  }

  // D-084: after the camera restarts on the open connection, frames must go out again within 4 s, else reconnect.
  var RESUME_CHECK_MS = 4000;
  function checkFramesResume(reason) {
    var peer = pc, sender = videoSender;
    if (!peer || !sender) return;
    framesSent(sender).then(function (before) {
      setTimeout(function () {
        if (peer !== pc || sender !== videoSender || !wantCamera) return; // reconnected or stopped meanwhile
        framesSent(sender).then(function (after) {
          if (before == null || after == null || after > before) { report('info: video frames resumed after ' + reason); return; }
          report('stall: no video frames 4 s after ' + reason + ' — reconnecting');
          retryDelay = 500;
          reconnectSoon(true, 'no video after the camera restarted');
        }).catch(function () { /* closed */ });
      }, RESUME_CHECK_MS);
    }).catch(function () { /* closed */ });
  }

  // ---------------------------------------------------------------- weak signal (D-097)
  // WebRTC already lowers the bitrate when the connection can't carry it, but it aims at the very edge: on mobile data the
  // signal changes from second to second, the phone overshoots, packets are lost, and guests see the picture smear or
  // stop. So once the browser says it is held back by the connection, the phone's maximum goes a fifth below the
  // browser's own estimate of the upload (availableOutgoingBitrate), and 15% lower while packets are being lost. It
  // goes back up a quarter at a time after 16 s without trouble — waiting longer each time a step up had to be taken
  // back, so a connection at its limit isn't pushed over it every few seconds. Never below 35% of the chosen quality.
  // The picture size never changes (D-075: a copied recording handles that worst), only the bitrate. The operator is
  // told when the signal is weak, and the PC's log gets a line a minute about the connection while live, so a
  // buffering complaint can be traced to the phone's upload or not.
  var LINK = C.LINK, nextCap = C.nextCap; // the rules: camera-logic.js
  window.esNextCap = nextCap;
  var link = {
    cap: null, samples: [], minute: [], lastBytes: null, lastAt: 0, weak: false, hintAt: 0, minuteAt: 0,
    upAfter: LINK.UP_AFTER, upAt: 0,
    reset: function () { this.cap = null; this.samples = []; this.upAfter = LINK.UP_AFTER; },
    connected: function () { this.samples = []; this.lastBytes = null; this.minute = []; this.minuteAt = Date.now(); },
  };
  var mbps = C.mbps;
  function setCap(cap, why) {
    if (!videoSender || cap === link.cap) return;
    link.cap = cap;
    link.samples = [];
    var prm = videoSender.getParameters();
    if (!prm.encodings || !prm.encodings[0]) return;
    prm.encodings[0].maxBitrate = sendBps();
    videoSender.setParameters(prm).catch(function () { /* not supported here */ });
    report('info: video bitrate ' + (cap < currentQuality().bps ? 'lowered to ' : 'back up to ') + mbps(sendBps()) + ' (' + why + ')');
  }
  // D-134: the maximum bitrate changed for another reason than the connection (backup on air / on standby, role).
  function applySendBps(why) {
    if (!videoSender) return;
    var prm = videoSender.getParameters();
    if (!prm.encodings || !prm.encodings[0]) return;
    prm.encodings[0].maxBitrate = sendBps();
    videoSender.setParameters(prm).catch(function () { /* not supported here */ });
    report('info: video bitrate ' + mbps(sendBps()) + ' (' + why + ')');
  }
  // One 2-s look at the connection: stats of the whole peer connection.
  function linkSample(stats, limited) {
    var out = null, pair = null, rin = null, now = Date.now();
    stats.forEach(function (s) {
      if (s.type === 'outbound-rtp' && s.kind === 'video') out = s;
      if (s.type === 'candidate-pair' && (s.selected || s.nominated) && s.state === 'succeeded') pair = s;
      if (s.type === 'remote-inbound-rtp' && s.kind === 'video') rin = s;
    });
    if (!out) return;
    var sent = link.lastBytes != null && now > link.lastAt ? (out.bytesSent - link.lastBytes) * 8000 / (now - link.lastAt) : null;
    link.lastBytes = out.bytesSent; link.lastAt = now;
    var x = { avail: pair && pair.availableOutgoingBitrate || null, loss: rin && rin.fractionLost > 0 ? rin.fractionLost : 0,
      rtt: pair && pair.currentRoundTripTime, fps: out.framesPerSecond, sent: sent, limited: limited };
    link.samples.push(x);
    if (link.samples.length > LINK.UP_AFTER_MAX) link.samples.shift();
    link.minute.push(x);

    var full = currentQuality().bps, cap = link.cap || full;
    var next = nextCap(full, cap, link.samples, link.upAfter);
    if (next > cap) link.upAt = now;
    if (next < cap) {
      // A step up taken back within 30 s: wait twice as long before the next one; one that held: back to the start.
      link.upAfter = C.upAfterTakenBack(link.upAfter, now, link.upAt);
    }
    if (next !== cap) {
      setCap(next, next > cap ? 'no trouble for ' + Math.round(link.upAfter * 2) + ' s'
        : x.loss > LINK.LOSS ? Math.round(x.loss * 100) + '% of packets lost' : 'the connection carries about ' + mbps(x.avail));
    }
    var weak = C.isWeak(limited, link.cap, full);
    if (weak !== link.weak) {
      link.weak = weak;
      report('info: signal ' + (weak ? 'weak' : 'good again') + linkLine([x]));
    }
    if (weak && state === 'live' && now - link.hintAt > LINK.HINT_EVERY_MS) {
      link.hintAt = now;
      warn('Weak signal: guests get a softer picture. Move closer to the Wi-Fi router, or to a spot with better mobile signal.');
    }
    if (now - link.minuteAt >= 60000) {
      if (state === 'live') report('info: connection last minute:' + linkLine(link.minute));
      link.minute = [];
      link.minuteAt = now;
    }
  }
  function linkLine(xs) { return C.linkLine(xs, sendBps()); }

  // WebRTC lowers quality on a weak connection by itself; tell the operator when it does.
  // Every 2 s: connection quality for the badge, the picture size the phone actually sends (logged on the PC when it
  // changes — rotation shows up here), and a camera watchdog: if no new video frames are encoded for 6 s while the
  // page is visible and connected, the camera has stopped (an iPhone can stop it while sound and connection carry on)
  // — restart it (D-056).
  var lastFrames = -1, stuckChecks = 0, lastSize = '';
  function watchQuality() {
    clearInterval(qualityTimer);
    lastFrames = -1; stuckChecks = 0;
    link.connected();
    qualityTimer = setInterval(function () {
      if (!pc || !videoSender) return;
      var peer = pc;
      peer.getStats().then(function (stats) {
        var weak = false, frames = null, size = '', limit = '';
        stats.forEach(function (s) {
          if (s.type !== 'outbound-rtp' || s.kind !== 'video') return;
          if (s.qualityLimitationReason === 'bandwidth') weak = true;
          if (s.qualityLimitationReason && s.qualityLimitationReason !== 'none') limit = s.qualityLimitationReason;
          var f = s.framesEncoded != null ? s.framesEncoded : s.framesSent;
          if (f != null) frames = (frames || 0) + f;
          if (s.frameWidth && s.frameHeight) size = s.frameWidth + '×' + s.frameHeight;
        });
        if (peer === pc) linkSample(stats, weak);
        $('send-badge').classList.toggle('weak', weak || link.weak);
        $('send-text').textContent = weak || link.weak ? 'Weak signal' : (state === 'live' ? 'LIVE' : 'Sending');
        if (size && size !== lastSize) {
          lastSize = size;
          var t = currentVideo() && currentVideo().getSettings();
          report('info: sending ' + size + (t && t.width ? ' (camera ' + t.width + '×' + t.height + ')' : '') +
            (screen.orientation ? ', screen ' + screen.orientation.type : '') + (limit ? ', limited by ' + limit : ''));
        }
        if (frames == null || peer !== pc || peer.connectionState !== 'connected' || document.visibilityState !== 'visible') return;
        stuckChecks = frames === lastFrames ? stuckChecks + 1 : 0;
        lastFrames = frames;
        if (stuckChecks >= 3) {
          var v = currentVideo();
          report('stall: no new video frames for 6 s (camera ' + (v ? v.readyState + (v.muted ? ', muted' : '') : 'missing') + ') — restarting the camera');
          warn('The camera stopped sending — restarting it…');
          stuckChecks = 0;
          retryDelay = 1000;
          reconnectSoon(true, 'no new video frames for 6 s');
        }
      }).catch(function () { /* closed */ });
    }, 2000);
  }

  // ---------------------------------------------------------------- screen + battery + orientation
  // D-078: keep the screen on while the camera runs, so the phone doesn't lock itself and stop the camera. Safari may
  // only grant this during a tap, and the phone can drop it at any time; so it is asked for in the taps that start the
  // camera, again on any tap and every 10 s while it is missing, and the outcome goes to the PC's log.
  var wakePending = false, wakeNote = '', wakeGen = 0;
  function wakeReport(note, ok) {
    $('wake-hint').hidden = ok || !wantCamera;
    if (note === wakeNote) return;
    wakeNote = note;
    report('info: ' + note);
  }
  function requestWakeLock() {
    if (!('wakeLock' in navigator)) { wakeReport('this browser can\'t keep the screen on (no wake lock)', false); return; }
    if ((wakeLock && !wakeLock.released) || wakePending || document.visibilityState !== 'visible') return;
    wakePending = true;
    var gen = wakeGen;
    navigator.wakeLock.request('screen').then(function (l) {
      wakePending = false;
      if (gen !== wakeGen) { l.release().catch(function () { /* gone */ }); return; } // the camera stopped meanwhile
      wakeLock = l;
      wakeReport('screen kept on (wake lock)', true);
      l.addEventListener('release', function () {
        if (wakeLock === l) wakeLock = null;
        if (wantCamera && document.visibilityState === 'visible') wakeReport('the phone dropped the screen wake lock', false);
      });
    }).catch(function (e) {
      wakePending = false;
      wakeReport('could not keep the screen on: ' + (e && (e.name || e.message) || e), false);
    });
  }
  function releaseWakeLock() {
    wakeGen++;
    $('wake-hint').hidden = true;
    if (wakeLock) { var l = wakeLock; wakeLock = null; l.release().catch(function () { /* gone */ }); }
  }
  // Any tap counts as a fresh permission for Safari; the Start camera / Go live taps come through here first.
  document.addEventListener('pointerdown', function (e) {
    var starting = e.target && e.target.closest && e.target.closest('#camera-toggle, #go-live');
    if (wantCamera || starting) requestWakeLock();
  }, true);
  setInterval(function () { if (wantCamera && !wakeLock) requestWakeLock(); }, 10000);

  document.addEventListener('visibilitychange', function () {
    if (document.visibilityState === 'visible' && wantCamera) {
      requestWakeLock();
      if (!pc || !stream || currentVideo().readyState === 'ended') {
        warn('The page was in the background, so the camera paused. Reconnecting…');
        reconnectSoon(true, 'back from the background');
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

  // ---------------------------------------------------------------- immersive view (D-059, D-093)
  // With the camera on, a phone-sized screen shows only the picture. A tap shows a slim top bar with one "Controls"
  // button; it opens a drop-down holding every control (camera, Go live, Be right back, End, Front/Back, mic, quality,
  // music, chat). The bar and menu fade after a few seconds without a touch. Hidden controls ignore taps, so the
  // first tap can't press a button; a tap on the bare picture closes the menu, or hides the bar. Not while the chat
  // is open, the pre-flight check runs or something is being typed.
  var IDLE_MS = 4000, MENU_IDLE_MS = 8000, idleTimer = null, uiWasHidden = false;
  var phoneSized = window.matchMedia('(max-width: 900px), (max-height: 520px)');
  function immersive() { return document.body.classList.contains('immersive'); }
  function menuOpen() { return document.body.classList.contains('menu-open'); }
  function updateImmersive() {
    var on = wantCamera && phoneSized.matches;
    var was = immersive();
    document.body.classList.toggle('immersive', on);
    if (on && !was) { setMenu(false); $('chat-panel').open = false; showUi(); }
    if (!on) { clearTimeout(idleTimer); document.body.classList.remove('ui-hidden'); setMenu(false); }
  }
  function setMenu(open) {
    document.body.classList.toggle('menu-open', open);
    $('menu-btn').setAttribute('aria-expanded', open ? 'true' : 'false');
    if (open) { $('chat-panel').open = false; showUi(); }
  }
  function showUi() {
    document.body.classList.remove('ui-hidden');
    clearTimeout(idleTimer);
    idleTimer = setTimeout(hideUi, menuOpen() ? MENU_IDLE_MS : IDLE_MS);
  }
  function hideUi() {
    if (!immersive()) return;
    var a = document.activeElement;
    var busy = guideOn() || $('chat-panel').open || !$('preflight').hidden || (a && (a.tagName === 'INPUT' || a.tagName === 'SELECT' || a.tagName === 'TEXTAREA'));
    if (busy) { idleTimer = setTimeout(hideUi, IDLE_MS); return; }
    setMenu(false);
    document.body.classList.add('ui-hidden');
  }
  document.addEventListener('pointerdown', function () {
    uiWasHidden = document.body.classList.contains('ui-hidden');
    showUi();
  }, true);
  document.addEventListener('keydown', function (e) {
    if (e.key === 'Escape' && menuOpen()) setMenu(false);
    showUi();
  }, true);
  // A tap on the bare picture (nothing pressable under it): close the menu, else hide the bar.
  document.addEventListener('click', function (e) {
    if (!immersive() || uiWasHidden) return;
    var t = e.target;
    if (t && t.closest && t.closest('button, a, input, select, label, summary, form, .menu, .chat, .topbar, .preflight, .warning, .guide-card')) return;
    if (menuOpen()) { setMenu(false); return; }
    clearTimeout(idleTimer);
    document.body.classList.add('ui-hidden');
  });
  $('menu-btn').addEventListener('click', function () { setMenu(!menuOpen()); });
  // Actions that change what guests see close the menu (the tools stay open for a few changes in a row).
  ['camera-toggle', 'go-live', 'pause', 'end'].forEach(function (id) {
    $(id).addEventListener('click', function () { if (immersive()) setMenu(false); });
  });
  $('chat-open').addEventListener('click', function () {
    setMenu(false);
    $('chat-panel').open = true;
    showUi();
  });
  $('chat-panel').addEventListener('toggle', function () { if ($('chat-panel').open && menuOpen()) setMenu(false); });
  if (phoneSized.addEventListener) phoneSized.addEventListener('change', updateImmersive);

  // ---------------------------------------------------------------- full screen (D-095)
  // Android Chrome, iPads and computers can hide the browser's bars. It needs a tap, so it starts with "Start camera"
  // on a phone-sized screen, and the Controls menu has Full screen / Exit full screen. iPhone Safari only lets videos
  // go full screen, not pages: there the button stays hidden and the immersive view (D-059) is as far as it goes.
  var root = document.documentElement;
  var fsRequest = root.requestFullscreen || root.webkitRequestFullscreen;
  var fsAvailable = !!fsRequest && !!(document.fullscreenEnabled || document.webkitFullscreenEnabled);
  function fsElement() { return document.fullscreenElement || document.webkitFullscreenElement || null; }
  function enterFullscreen() {
    if (!fsAvailable || fsElement()) return;
    try {
      var r = fsRequest.call(root, { navigationUI: 'hide' });
      if (r && r.catch) r.catch(function () { /* refused (no tap, or the browser said no): the page works as before */ });
    } catch (e) { /* old browsers without the promise form */ }
  }
  function exitFullscreen() {
    var exit = document.exitFullscreen || document.webkitExitFullscreen;
    if (!fsElement() || !exit) return;
    var r = exit.call(document);
    if (r && r.catch) r.catch(function () { /* already out */ });
  }
  function updateFullscreenButton() {
    $('fullscreen').hidden = !fsAvailable;
    $('fullscreen-text').textContent = fsElement() ? 'Exit full screen' : 'Full screen';
  }
  $('fullscreen').addEventListener('click', function () {
    if (fsElement()) exitFullscreen(); else enterFullscreen();
    setMenu(false);
  });
  document.addEventListener('fullscreenchange', updateFullscreenButton);
  document.addEventListener('webkitfullscreenchange', updateFullscreenButton);
  updateFullscreenButton();

  // iPhone Safari can stop drawing the live preview after the page re-lays out (turning the phone): the camera and the
  // stream carry on, only the preview freezes. Hand it its stream again after each turn (no effect on what is sent).
  var kickTimer = null, lastWide = window.innerWidth > window.innerHeight;
  var previewShown = 0;
  window.esPreviewShown = function () { return previewShown; }; // read by the E2E test
  function showPreviewAgain() {
    var v = $('preview'), src = v.srcObject;
    if (!src) return;
    previewShown++;
    v.srcObject = null;
    v.srcObject = src;
    var p = v.play();
    if (p && p.catch) p.catch(function () { /* autoplay: muted + playsinline, retried by the watchdog below */ });
  }
  // The phone's own pop-up (confirm) can leave the preview standing still too: in the 15 and 16 Dec tests it froze right
  // after "Go live now?" every time while the video went on to the PC, and the frame watch below didn't notice. After
  // each pop-up the preview gets its stream again (what is sent doesn't change).
  function ask(message) {
    var ok = window.confirm(message);
    setTimeout(showPreviewAgain, 300);
    return ok;
  }
  function kickPreview() {
    var wide = window.innerWidth > window.innerHeight;
    if (wide === lastWide) return; // Safari also fires resize when its address bar shows/hides: only real turns count
    lastWide = wide;
    clearTimeout(kickTimer);
    kickTimer = setTimeout(showPreviewAgain, 300);
    if (document.body.classList.contains('immersive')) showUi();
  }

  // D-100: the preview can also stop drawing without a turn: in the 15 Dec test it stood still right after the camera
  // started while the video went on to the PC and guests (a camera restart fixed it). Watch the frames the preview
  // actually draws (requestVideoFrameCallback, Safari 15.4+); when none came for 2.5 s while the camera is running,
  // hand the preview its stream again, as after a turn. Only the preview: what is sent doesn't change. After 3 tries in
  // a row with still no frame (a browser that doesn't report them), it waits for a frame before trying again.
  var preview = $('preview'), lastFrameAt = Date.now(), frameWatch = 0, stillTries = 0, previewFixes = 0;
  function watchFrames() {
    if (!preview.requestVideoFrameCallback) return;
    var mine = ++frameWatch;
    preview.requestVideoFrameCallback(function drawn() {
      if (mine !== frameWatch) return;
      lastFrameAt = Date.now();
      stillTries = 0;
      preview.requestVideoFrameCallback(drawn);
    });
  }
  function previewShouldMove() {
    var t = currentVideo();
    return !!preview.srcObject && !!t && t.readyState === 'live' && !t.muted && !document.hidden && !changing;
  }
  setInterval(function () {
    var d = C.previewStep(!!preview.requestVideoFrameCallback, previewShouldMove(), stillTries, Date.now() - lastFrameAt);
    if (d.resetClock) lastFrameAt = Date.now();
    if (d.step !== 'fix') return;
    stillTries++;
    previewFixes++;
    if (previewFixes <= 5) report('info: the phone\'s own preview stood still for ' + Math.round((Date.now() - lastFrameAt) / 1000) + ' s; shown again (the video to the PC was not affected)');
    lastFrameAt = Date.now();
    showPreviewAgain();
    watchFrames();
  }, 1000);
  watchFrames();
  window.esPreviewFixes = function () { return previewFixes; }; // read by the E2E test
  window.addEventListener('orientationchange', kickPreview);
  if (screen.orientation && screen.orientation.addEventListener) screen.orientation.addEventListener('change', kickPreview);
  window.addEventListener('resize', kickPreview);

  // ---------------------------------------------------------------- "Be right back" (D-075, D-077)
  // While the event is paused the phone keeps sending its camera (guests see the "We'll be right back" screen on
  // their page) with the mic off. 0.12.0 sent a drawn card instead of the camera: on an iPhone the card produced no
  // video at all, and after an automatic pause (the PC reconnecting) the PC waited for video the phone would only
  // send once Live again — the stream never came back (D-077). The camera now always goes out.
  var pausedAudio = false;
  function applyAudio() {
    if (stream) stream.getAudioTracks().forEach(function (t) { t.enabled = !micMuted && !pausedAudio; });
  }
  function pauseAudio(on) {
    if (on === pausedAudio) return;
    pausedAudio = on;
    applyAudio();
  }
  // D-075 (review F-8): with pass-through the phone's picture goes to guests and the recording as is; on a weak
  // connection keep the picture size and drop frames instead (a size change mid-stream is what a copied recording
  // handles worst). Browsers that don't support this keep their own choice.
  function keepResolution(sender) {
    try {
      var prm = sender.getParameters();
      if (prm.degradationPreference === 'maintain-resolution') return;
      prm.degradationPreference = 'maintain-resolution';
      sender.setParameters(prm).catch(function () { /* not supported here */ });
    } catch (e) { /* not supported here */ }
  }

  // ---------------------------------------------------------------- controls (FR-PHONE-04)
  function setState(s) {
    var changed = s !== state;
    state = s;
    var pill = $('state-pill');
    pill.className = 'pill' + (s === 'live' ? ' live' : s === 'paused' ? ' paused' : s === 'ended' ? ' ended' : '');
    pill.textContent = s === 'live' ? 'Live' : s === 'paused' ? 'Be right back' : s === 'ended' ? 'Ended' : 'Not live yet';
    $('send-badge').classList.toggle('live', s === 'live');
    pauseAudio(s === 'paused');
    if (s === 'ended') {
      stopCamera('the event ended');
      setStatus('The event has ended. Thank you!');
    }
    updateButtons();
    // The light follows Go live / pause / end at once, not at the next 3-s ask; after the end it is no longer asked.
    if (changed && healthTimer) { if (s === 'ended') stopHealth(); else askHealth(); }
  }

  function updateButtons() {
    updateImmersive();
    var onAir = state === 'live' || state === 'paused';
    if (onAir || state === 'ended') stopPreflight();
    $('camera-toggle').textContent = wantCamera ? 'Stop camera' : 'Start camera';
    $('camera-toggle').className = 'btn big ' + (wantCamera ? 'ghost' : 'primary');
    $('camera-toggle').hidden = state === 'ended';
    $('go-live').hidden = onAir || state === 'ended';
    $('go-live').disabled = !wantCamera;
    $('pause').hidden = !onAir;
    $('pause').textContent = state === 'paused' ? 'Back live' : 'Be right back';
    $('end').hidden = !onAir;
    $('quality').disabled = !!limits;
  }

  function call(method, arg) {
    if (!hub) return;
    var p = arg === undefined ? hub.invoke(method) : hub.invoke(method, arg);
    p.then(function (msg) { if (msg) warn(msg); }).catch(function (e) { warn(e && e.message ? e.message.replace(/^.*HubException: /, '') : 'Not connected to EventStudio.'); });
  }

  $('camera-toggle').addEventListener('click', function () {
    // D-075: stopping the camera on air drops the connection, and everything restarts when it comes back; "Be right
    // back" keeps it open and is back in about a second.
    if (wantCamera && state === 'live' && !ask('Stop the camera? Guests will see "We\'ll be right back" until you start it again.\n\nTip: "Be right back" pauses without stopping the camera, and comes back faster.')) return;
    if (wantCamera) stopCamera('Stop camera pressed');
    else { clearWarn(); if (phoneSized.matches) enterFullscreen(); startCamera(); }
  });
  $('go-live').addEventListener('click', function () {
    if (!wantCamera) { warn('Start the camera first.'); return; }
    startPreflight(); // D-087, then the consent confirmation (PRIV-04)
  });
  $('pause').addEventListener('click', function () { call('SetPaused', state !== 'paused'); });
  $('end').addEventListener('click', function () {
    if (ask('End the event for everyone? Guests will see the replay (if enabled). This can\'t be undone.')) call('End');
  });
  $('flip').addEventListener('click', function () {
    facing = facing === 'environment' ? 'user' : 'environment';
    lensId = ''; // D-122: Front / Back goes back to the phone's own lens choice
    $('lens').value = '';
    if (wantCamera) changeCamera();
  });
  $('mute').addEventListener('click', function () {
    micMuted = !micMuted;
    $('mute').classList.toggle('off', micMuted);
    $('mute').setAttribute('aria-label', micMuted ? 'Unmute microphone' : 'Mute microphone');
    $('mute-text').textContent = micMuted ? 'Mic off' : 'Mic on';
    applyAudio();
  });
  $('music').addEventListener('change', function () {
    if (!stream) return;
    stream.getAudioTracks().forEach(function (t) {
      if (t.applyConstraints) t.applyConstraints({ autoGainControl: !musicMode() }).catch(function () { /* kept as it was */ });
    });
  });
  $('quality').addEventListener('change', function () { if (wantCamera) changeCamera(); });

  // ---------------------------------------------------------------- camera and sound controls (D-122)
  // Lens, zoom, light, focus lock and microphone appear only where the phone supports them (most on Android Chrome;
  // iPhone shows its lenses). A long press on the picture focuses there and locks focus and light. The sound meter
  // shows how loud the microphone hears the room and warns when the sound distorts or nothing arrives.
  var caps = null, torchOn = false, focusLocked = false;
  function advanced(c, what) {
    var t = currentVideo();
    if (!t || !t.applyConstraints) return Promise.resolve();
    return t.applyConstraints({ advanced: [c] }).catch(function (e) { report('info: ' + what + ' not applied: ' + (e && e.message || e)); });
  }
  function setupControls(t) {
    caps = t && t.getCapabilities ? t.getCapabilities() : null;
    var z = C.zoomRange(caps);
    $('zoom-wrap').hidden = !z;
    if (z) {
      var zoom = $('zoom');
      zoom.min = z.min; zoom.max = z.max; zoom.step = z.step;
      zoom.value = (t.getSettings && t.getSettings().zoom) || z.min;
    }
    torchOn = false;
    $('torch').hidden = !(caps && caps.torch);
    showTorch();
    focusLocked = false;
    $('focus-lock').hidden = !C.canLock(caps);
    showFocus();
  }
  function showTorch() { $('torch-text').textContent = torchOn ? 'Light on' : 'Light off'; $('torch').classList.toggle('on', torchOn); }
  function showFocus() { $('focus-text').textContent = focusLocked ? 'Focus locked' : 'Lock focus'; $('focus-lock').classList.toggle('on', focusLocked); }
  $('zoom').addEventListener('input', function () { advanced({ zoom: Number($('zoom').value) }, 'zoom'); });
  $('torch').addEventListener('click', function () {
    torchOn = !torchOn;
    showTorch();
    advanced({ torch: torchOn }, 'light');
  });
  function lockFocus(lock, point) {
    focusLocked = lock;
    showFocus();
    advanced(C.lockConstraints(caps, lock, point), 'focus lock');
    report('info: focus and light ' + (lock ? 'locked' + (point ? ' at a point' : '') : 'released'));
  }
  $('focus-lock').addEventListener('click', function () { lockFocus(!focusLocked); });
  // Long press (0.6 s, finger still) on the picture: focus there and lock.
  var pressTimer = null, pressAt = null;
  $('preview').addEventListener('pointerdown', function (e) {
    if ($('focus-lock').hidden) return;
    pressAt = { x: e.clientX, y: e.clientY };
    clearTimeout(pressTimer);
    pressTimer = setTimeout(function () {
      var r = $('preview').getBoundingClientRect();
      lockFocus(true, { x: Math.min(1, Math.max(0, (pressAt.x - r.left) / r.width)), y: Math.min(1, Math.max(0, (pressAt.y - r.top) / r.height)) });
      setStatus('Focus and light locked there. Tap 🎯 Focus locked to release.');
    }, 600);
  });
  ['pointerup', 'pointercancel', 'pointerleave'].forEach(function (ev) { $('preview').addEventListener(ev, function () { clearTimeout(pressTimer); }); });
  $('preview').addEventListener('pointermove', function (e) {
    if (pressAt && Math.abs(e.clientX - pressAt.x) + Math.abs(e.clientY - pressAt.y) > 12) clearTimeout(pressTimer);
  });

  function fillSelect(sel, options, first, chosen) {
    sel.textContent = '';
    var o = document.createElement('option');
    o.value = ''; o.textContent = first;
    sel.appendChild(o);
    options.forEach(function (x) {
      var opt = document.createElement('option');
      opt.value = x.id; opt.textContent = x.label;
      sel.appendChild(opt);
    });
    sel.value = options.some(function (x) { return x.id === chosen; }) ? chosen : '';
    sel.hidden = options.length === 0;
  }
  function refreshDevices() {
    if (!navigator.mediaDevices || !navigator.mediaDevices.enumerateDevices) return;
    navigator.mediaDevices.enumerateDevices().then(function (list) {
      fillSelect($('lens'), C.lensOptions(list), 'Lens: auto', lensId);
      fillSelect($('mic-select'), C.micOptions(list), 'Mic: auto', micId);
    }).catch(function () { /* the menus stay as they were */ });
  }
  if (navigator.mediaDevices && navigator.mediaDevices.addEventListener) navigator.mediaDevices.addEventListener('devicechange', refreshDevices);
  $('lens').addEventListener('change', function () {
    lensId = $('lens').value;
    if (wantCamera) changeCamera('lens changed');
  });
  $('mic-select').addEventListener('change', function () {
    micId = $('mic-select').value;
    if (!stream) return;
    navigator.mediaDevices.getUserMedia({ audio: audioConstraints() }).then(function (s) {
      var t = s.getAudioTracks()[0], old = stream.getAudioTracks()[0];
      if (old) { stream.removeTrack(old); old.stop(); }
      stream.addTrack(t);
      applyAudio();
      setupMeter(t);
      report('info: microphone changed to ' + (t.label || 'another one'));
      return audioSender ? audioSender.replaceTrack(t) : null;
    }).catch(function (err) {
      warn('Could not switch the microphone: ' + (err && err.message ? err.message : err));
    });
  });

  var meter = null;
  function stopMeter() {
    if (!meter) return;
    clearInterval(meter.timer);
    try { meter.src.disconnect(); } catch (e) { /* gone */ }
    meter = null;
    $('meter').hidden = true;
  }
  function setupMeter(t) {
    stopMeter();
    var Ctx = window.AudioContext || window.webkitAudioContext;
    if (!t || t.esSilent || !Ctx) return;
    try {
      silentCtx = silentCtx || new Ctx();
      if (silentCtx.state === 'suspended' && silentCtx.resume) silentCtx.resume().catch(function () { /* next tap */ });
      var an = silentCtx.createAnalyser();
      if (!an.getFloatTimeDomainData) return;
      an.fftSize = 2048;
      var src = silentCtx.createMediaStreamSource(new MediaStream([t]));
      src.connect(an);
      var buf = new Float32Array(an.fftSize);
      var m = meter = { src: src, clipMs: 0, quietMs: 0, warnedAt: 0, timer: null };
      m.timer = setInterval(function () {
        an.getFloatTimeDomainData(buf);
        var peak = 0, sum = 0;
        for (var i = 0; i < buf.length; i++) { var v = Math.abs(buf[i]); if (v > peak) peak = v; sum += buf[i] * buf[i]; }
        var L = C.audioLevel(peak, Math.sqrt(sum / buf.length));
        $('meter-bar').style.height = L.pct + '%';
        var el = $('meter');
        el.classList.toggle('loud', L.level === 'loud');
        el.classList.toggle('clip', L.level === 'clip');
        m.clipMs = L.level === 'clip' ? m.clipMs + 100 : Math.max(0, m.clipMs - 50);
        m.quietMs = L.level === 'quiet' && !micMuted && !pausedAudio ? m.quietMs + 100 : 0;
        var problem = C.soundProblem(m.clipMs, m.quietMs);
        if (problem && Date.now() - m.warnedAt > C.SOUND.EVERY_MS) {
          m.warnedAt = Date.now();
          warn(problem);
          report('info: sound: ' + problem);
        }
      }, 100);
      $('meter').hidden = false;
    } catch (e) {
      report('info: no sound meter: ' + (e && e.message || e));
    }
  }

  // ---------------------------------------------------------------- health light (D-086)
  // The PC works out one light for this event: video reaching it, the live stream and cloud uploads, and how guests'
  // players are doing. Asked every 3 s while the page is visible; changes go to the PC's log while on air.
  var healthLevel = '', healthTimer = null;
  function pollHealth() {
    stopHealth();
    if (state === 'ended') return;
    healthTimer = setInterval(askHealth, 3000);
    askHealth();
  }
  function stopHealth() {
    clearInterval(healthTimer);
    healthTimer = null;
    clearTimeout(redRecheck);
    redRecheck = null;
    redSince = 0;
    $('health').hidden = true;
  }
  function askHealth() {
    if (!hub || hub.state !== 'Connected' || document.visibilityState !== 'visible') return;
    hub.invoke('Health').then(showHealth).catch(function () { $('health').hidden = true; }); // an older PC: no light
  }
  // D-089: red only when it lasts. One ask can land in a second-long gap in the phone's upload (the 0.15.0 test showed
  // red for under a second after "Back live" while guests watched smoothly from their buffer); red is shown when the
  // PC still says red 3 s later. Green and amber show at once.
  var redSince = 0, redRecheck = null;
  function showHealth(h) {
    var el = $('health');
    if (!h || !/^(green|amber|red)$/.test(h.level)) { el.hidden = true; return; }
    var d = C.healthStep(h.level, healthLevel, redSince, Date.now());
    redSince = d.redSince;
    if (h.level !== 'red') { clearTimeout(redRecheck); redRecheck = null; }
    if (!d.show) {
      if (!redRecheck) redRecheck = setTimeout(function () { redRecheck = null; askHealth(); }, d.recheckIn);
      return; // keep showing the last light meanwhile
    }
    el.hidden = false;
    el.classList.remove('green', 'amber', 'red');
    el.classList.add(h.level);
    $('health-text').textContent = h.text;
    el.setAttribute('aria-label', 'Stream health ' + h.level + ': ' + h.text);
    if (h.level !== healthLevel) {
      if (state === 'live' || state === 'paused') report('info: health light ' + h.level + ': ' + h.text);
      healthLevel = h.level;
    }
  }
  $('health').addEventListener('click', function () { $('health').classList.toggle('open'); });
  window.esShowHealth = showHealth; // used by the test harness

  // ---------------------------------------------------------------- pre-flight check (D-087)
  // Up to 20 s before going live: upload speed (on the open video connection, so the real path to the PC), battery,
  // whether the screen stays on, and the network. It never blocks: "Go live now" works at any time. The result goes
  // to the PC's log.
  var PREFLIGHT_MS = 20000, preflight = null;
  var MARKS = { ok: '✓', warn: '!', bad: '✗', info: '–', wait: '…' };
  function pfMark(run, id, level, text) {
    run.results[id] = { level: level, text: text };
    var li = $(id);
    li.className = level;
    li.querySelector('.mark').textContent = MARKS[level];
    li.querySelector('.val').textContent = text;
  }
  function startPreflight() {
    stopPreflight();
    var run = preflight = { at: Date.now(), results: {}, samples: [], timer: null, finished: false };
    ['pf-upload', 'pf-battery', 'pf-screen', 'pf-network'].forEach(function (id) { pfMark(run, id, 'wait', 'checking…'); });
    run.results = {};
    $('preflight-go').textContent = 'Go live now';
    $('preflight').hidden = false;
    pfBattery(run);
    setTimeout(function () { if (run === preflight) pfScreen(run); }, 1500); // the tap on Go live asked for it
    run.timer = setInterval(function () { pfTick(run); }, 1000);
    pfTick(run);
  }
  function stopPreflight() {
    if (preflight) clearInterval(preflight.timer);
    preflight = null;
    $('preflight').hidden = true;
  }
  function pfBattery(run) {
    if (!navigator.getBattery) { pfMark(run, 'pf-battery', 'info', 'This phone doesn\'t share it — plug in a charger to be safe.'); return; }
    navigator.getBattery().then(function (b) {
      if (run !== preflight) return;
      var pct = Math.round(b.level * 100);
      var level = b.charging || pct >= 50 ? 'ok' : pct >= 20 ? 'warn' : 'bad';
      pfMark(run, 'pf-battery', level, pct + '%' + (b.charging ? ', charging' : level === 'ok' ? '' : ' — plug in a charger'));
    }).catch(function () { pfMark(run, 'pf-battery', 'info', 'Unknown'); });
  }
  function pfScreen(run) {
    if (wakeLock) pfMark(run, 'pf-screen', 'ok', 'Yes — the phone won\'t lock while streaming');
    else pfMark(run, 'pf-screen', 'warn', 'Not guaranteed — set Auto-Lock to Never (Settings → Display & Brightness)');
  }
  function pfTick(run) {
    if (run !== preflight || run.finished) return;
    var left = Math.max(0, Math.ceil((PREFLIGHT_MS - (Date.now() - run.at)) / 1000));
    $('preflight-progress').textContent = 'Checking… ' + left + ' s';
    var peer = pc;
    if (!peer || peer.connectionState !== 'connected') {
      pfMark(run, 'pf-upload', 'bad', 'Not connected to EventStudio yet');
      pfMark(run, 'pf-network', 'bad', 'Not connected to EventStudio yet');
      if (left <= 0) pfFinish(run);
      return;
    }
    peer.getStats().then(function (stats) {
      if (run !== preflight || run.finished) return;
      var pair = null, locals = {}, bytes = 0, limited = false, transportPair = null;
      stats.forEach(function (s) {
        if (s.type === 'transport' && s.selectedCandidatePairId) transportPair = s.selectedCandidatePairId;
        if (s.type === 'candidate-pair' && (s.selected || s.nominated) && s.state === 'succeeded') pair = s;
        if (s.type === 'local-candidate') locals[s.id] = s;
        if (s.type === 'outbound-rtp') {
          bytes += s.bytesSent || 0;
          if (s.kind === 'video' && s.qualityLimitationReason === 'bandwidth') limited = true;
        }
      });
      if (transportPair && stats.get) pair = stats.get(transportPair) || pair;
      run.samples.push({ t: Date.now(), bytes: bytes, avail: pair && pair.availableOutgoingBitrate, limited: limited });
      pfNetwork(run, pair && locals[pair.localCandidateId]);
      var done = pfUpload(run);
      if (left <= 0 || (done && Object.keys(run.results).length >= 4 && pfAllSettled(run))) pfFinish(run);
    }).catch(function () { /* closed: the next tick says so */ });
  }
  function pfAllSettled(run) {
    return ['pf-upload', 'pf-battery', 'pf-screen', 'pf-network'].every(function (id) { return run.results[id] && run.results[id].level !== 'wait'; });
  }
  // Upload: what the connection to the PC can carry (the browser's own estimate) against what this quality needs;
  // "quality lowered for bandwidth" from the encoder counts against it. True when the answer is settled.
  function pfUpload(run) {
    var g = C.uploadGrade(run.samples, currentQuality().bps);
    if (!g) { pfMark(run, 'pf-upload', 'wait', 'measuring…'); return false; }
    pfMark(run, 'pf-upload', g.level, g.text);
    return g.settled;
  }
  function pfNetwork(run, local) {
    var g = C.networkGrade(navigator.connection || {}, local, currentQuality().bps);
    pfMark(run, 'pf-network', g.level, g.text);
  }
  function pfSummary(run) {
    return ['pf-upload', 'pf-battery', 'pf-screen', 'pf-network'].map(function (id) {
      var r = run.results[id];
      return id.slice(3) + ' ' + (r ? r.level + ' (' + r.text + ')' : 'not checked');
    }).join('; ');
  }
  function pfFinish(run) {
    if (run.finished) return;
    run.finished = true;
    clearInterval(run.timer);
    var levels = Object.keys(run.results).map(function (k) { return run.results[k].level; });
    $('preflight-progress').textContent = levels.indexOf('bad') >= 0 ? 'Problems found — fix them, or go live anyway.'
      : levels.indexOf('warn') >= 0 ? 'Ready, with warnings.' : 'All good — ready to go live.';
    $('preflight-go').textContent = 'Go live';
    report('info: pre-flight check (' + Math.round((Date.now() - run.at) / 1000) + ' s): ' + pfSummary(run));
  }
  $('preflight-cancel').addEventListener('click', stopPreflight);
  $('preflight-go').addEventListener('click', function () {
    var run = preflight;
    if (run && !run.finished) report('info: pre-flight check skipped after ' + Math.round((Date.now() - run.at) / 1000) + ' s: ' + pfSummary(run));
    stopPreflight();
    // PRIV-04: the same consent confirmation the PC's pre-flight checklist asks for, every time.
    if (!ask('Go live now?\n\nI confirm the hosts know this event is being streamed and recorded, ' +
        'and guests have been told (consent).')) return;
    call('GoLive');
  });

  // ---------------------------------------------------------------- hub: state, viewers, chat, PC status
  function connectHub() {
    hub = new signalR.HubConnectionBuilder().withUrl('/hubs/camera').withAutomaticReconnect([0, 2000, 5000, 10000, 10000]).build();
    hub.on('State', setState);
    hub.on('Viewers', function (n) { $('viewers').textContent = '👀 ' + n; });
    hub.on('Chat', addMessage);
    hub.on('ChatDeleted', function (id) { var li = document.querySelector('[data-id="' + Number(id) + '"]'); if (li) li.remove(); updateCount(); });
    hub.on('Pinned', setPinned);
    hub.on('Feeds', showFeeds);
    hub.on('Limits', applyLimits);
    // The PC got no video for 10 s although this phone is connected (D-056): start the camera afresh.
    hub.on('RestartCamera', function (who) {
      if (!wantCamera || (who && String(who).toLowerCase() !== role)) return; // D-121: the other phone's camera
      report('info: the PC asked for a camera restart (no video arriving)');
      warn('EventStudio is not receiving video — restarting the camera…');
      retryDelay = 1000;
      reconnectSoon(true, 'the PC asked for a camera restart');
    });
    hub.on('Unpaired', function () {
      stopCamera('disconnected on the PC');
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
      showFeeds(s.feeds);
      applyLimits(s.limits || null);
      pollHealth();
    }).catch(function () { /* the next reconnect tries again */ });
  }

  function showFeeds(f) {
    var before = sendBps();
    lastFeeds = f || null;
    if (sendBps() !== before) applySendBps(C.standbyCap(role, lastFeeds) ? 'backup on standby' : 'on air');
    var v = C.feedView(lastFeeds, role);
    $('pc-status').textContent = v.text;
    $('role-chip').textContent = v.chip;
    $('role-chip').hidden = !v.chip;
    $('role-chip').classList.toggle('on-air', / on air$/.test(v.chip));
  }
  window.esShowFeeds = showFeeds; // used by the test harness
  window.esSetState = function (s) { setState(s); }; // used by the test harness (tests/E2E/camera-guide.mjs)
  $('role').value = role;
  $('role').addEventListener('change', function () {
    role = $('role').value === 'backup' ? 'backup' : 'main';
    try { localStorage.setItem(ROLE_KEY, role); } catch (e) { /* kept for this page only */ }
    report('info: this phone is now the ' + role + ' camera');
    showFeeds(lastFeeds);
    if (wantCamera) {
      retryDelay = 500;
      reconnectSoon(false, 'changed to the ' + role + ' camera');
      setStatus('Changing to the ' + role + ' camera…');
    }
  });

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
    del.addEventListener('click', function () { if (ask('Delete this message for everyone?')) call('DeleteChat', m.id); });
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

  function updateCount() { $('chat-count').textContent = $('chat-open-count').textContent = String($('messages').children.length); }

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

  // D-075 (review F-15g): leaving the page stops the camera; coming back to it (back button, app switch with the page
  // kept) starts it again if it was on, instead of leaving guests on "We'll be right back" until someone taps Start.
  var resumeCamera = false;
  window.addEventListener('pagehide', function () {
    resumeCamera = wantCamera && state !== 'ended';
    if (wantCamera) stopCamera('page closed or left (or the phone locked)');
  });
  window.addEventListener('pageshow', function (e) {
    if (e.persisted && resumeCamera && !wantCamera && state !== 'ended') { resumeCamera = false; report('info: page shown again, restarting the camera'); startCamera(); }
  });

  // ---------------------------------------------------------------- guided tour (D-138)
  // The steps and their rules are camera-guide.js. Every 400 ms the tour reads the page, moves on by itself when the
  // step's action happened, and keeps the ring on its button (each frame, as bars fade and menus open).
  var G = window.EsCameraGuide, GUIDE_KEY = 'es_cam_guide_seen';
  var guideAt = -1, guideTick = 0, guideWasDone = false, guideMoved = false, guideEl = null;
  function guideOn() { return guideAt >= 0; }
  function guideSnap() {
    var v = $('preview');
    // Sideways: by the video's shape once the camera is on (rotation lock keeps the screen upright), else the screen's.
    var wide = wantCamera && v.videoWidth ? v.videoWidth / v.videoHeight >= 1.25 : window.innerWidth > window.innerHeight;
    return {
      cam: wantCamera, state: state, immersive: immersive(), menu: menuOpen(), wide: wide,
      preflight: !$('preflight').hidden, home: !$('host-link').hidden, health: !$('health').hidden
    };
  }
  function guideGo(i) {
    if (i < 0) { guideEnd(); return; }
    guideAt = i;
    guideWasDone = G.view(i, guideSnap()).done;
    guideMoved = true;
    guideRender();
  }
  function guideStart() {
    try { localStorage.setItem(GUIDE_KEY, '1'); } catch (e) { /* private mode */ }
    $('guide-card').hidden = false;
    $('guide-spot').hidden = false;
    document.body.classList.add('guiding');
    clearInterval(guideTick);
    guideTick = setInterval(guideRender, 400);
    guideGo(0);
    requestAnimationFrame(guideFollow);
  }
  function guideEnd() {
    clearInterval(guideTick);
    guideAt = -1;
    guideEl = null;
    $('guide-card').hidden = true;
    $('guide-spot').hidden = true;
    document.body.classList.remove('guiding');
    showUi();
  }
  function guideRender() {
    if (guideAt < 0) return;
    var s = guideSnap(), v = G.view(guideAt, s), st = G.STEPS[guideAt];
    if ((v.done && !guideWasDone) || (st.skip && st.skip(s))) { guideGo(G.next(guideAt, s, 1)); return; }
    guideWasDone = v.done;
    if (immersive()) showUi(); // keep the bar (and the menu) from fading while the guide points at them
    $('guide-count').textContent = 'Step ' + (v.index + 1) + ' of ' + v.count;
    $('guide-title').textContent = v.title;
    if ($('guide-text').textContent !== v.text) $('guide-text').textContent = v.text;
    $('guide-back').disabled = G.next(guideAt, s, -1) < 0;
    $('guide-next').disabled = v.wait;
    $('guide-next').textContent = v.wait ? 'Waiting…' : v.last ? 'Done' : 'Next';
    var el = v.target ? document.querySelector(v.target) : null;
    if (el && !el.getClientRects().length) el = null; // hidden right now
    // Sideways the card is a panel at the side, so the button can sit in the middle of the screen's height.
    if (el && guideMoved && !immersive() && el.scrollIntoView) el.scrollIntoView({ block: 'center' });
    guideMoved = false;
    guideEl = el;
    // The check before Go live (D-087) explains itself and needs the whole screen: the guide steps aside meanwhile.
    $('guide-card').hidden = $('guide-spot').hidden = s.preflight;
    guidePlace(el);
  }
  function guideFollow() {
    if (guideAt < 0) return;
    guidePlace(guideEl && guideEl.isConnected ? guideEl : null);
    requestAnimationFrame(guideFollow);
  }
  function guidePlace(el) {
    var spot = $('guide-spot'), card = $('guide-card');
    var r = el ? el.getBoundingClientRect() : null;
    var w = window.innerWidth, h = window.innerHeight;
    if (r) {
      // A target bigger than the screen (the full-screen picture) gets a ring just inside the edges.
      var pad = 6, l = Math.max(4, r.left - pad), t = Math.max(4, r.top - pad);
      spot.className = 'guide-spot';
      spot.style.left = l + 'px'; spot.style.top = t + 'px';
      spot.style.width = (Math.min(w - 4, r.right + pad) - l) + 'px'; spot.style.height = (Math.min(h - 4, r.bottom + pad) - t) + 'px';
    } else spot.className = 'guide-spot none';
    // The card goes where the highlighted button isn't: the other half, top or bottom; on a sideways phone (short and
    // wide) a full-height panel on the other side, so the text and the buttons fit.
    var side = guideSideways(w, h);
    var pos = !r ? (side ? 'mid' : 'bottom') : side ? (r.left + r.width / 2 > w / 2 ? 'left' : 'right') : (r.top + r.height / 2 > h / 2 ? 'top' : 'bottom');
    card.className = 'guide-card ' + pos + (side ? ' side' : '');
  }
  function guideSideways(w, h) { return h < 520 && w > h; }
  $('guide-btn').addEventListener('click', function () { if (guideOn()) guideEnd(); else guideStart(); });
  $('guide-close').addEventListener('click', guideEnd);
  $('guide-back').addEventListener('click', function () { guideGo(G.next(guideAt, guideSnap(), -1)); });
  $('guide-next').addEventListener('click', function () {
    if (G.view(guideAt, guideSnap()).wait) return;
    guideGo(G.next(guideAt, guideSnap(), 1));
  });
  // Offered by itself the first time this phone opens the camera page.
  function guideOffer() {
    var seen = false;
    try { seen = !!localStorage.getItem(GUIDE_KEY); } catch (e) { seen = true; }
    if (!seen && state !== 'ended' && !guideOn()) guideStart();
  }

  start();
})();
