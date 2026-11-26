// M0 spike player: native HLS on Safari/iOS, hls.js elsewhere (FR-WEB-03).
(function () {
  'use strict';
  var src = '/media/spike/live/index.m3u8';
  var video = document.getElementById('video');
  var status = document.getElementById('status');
  var unmute = document.getElementById('unmute');

  function setStatus(text) { status.textContent = text; }

  unmute.addEventListener('click', function () {
    video.muted = false;
    video.play();
    unmute.hidden = true;
  });
  video.addEventListener('playing', function () {
    setStatus('Live');
    unmute.hidden = !video.muted;
  });

  function waitForStream(start) {
    fetch(src, { cache: 'no-store' }).then(function (r) {
      if (r.ok) { start(); } else { setStatus('Waiting for the stream to start…'); setTimeout(function () { waitForStream(start); }, 3000); }
    }).catch(function () { setTimeout(function () { waitForStream(start); }, 3000); });
  }

  if (video.canPlayType('application/vnd.apple.mpegurl')) {
    waitForStream(function () { video.src = src; video.play().catch(function () {}); });
  } else if (window.Hls && window.Hls.isSupported()) {
    waitForStream(function () {
      var hls = new window.Hls({ liveSyncDurationCount: 3, enableWorker: true });
      hls.loadSource(src);
      hls.attachMedia(video);
      hls.on(window.Hls.Events.MANIFEST_PARSED, function () { video.play().catch(function () {}); });
      hls.on(window.Hls.Events.ERROR, function (_e, data) {
        if (!data.fatal) return;
        if (data.type === window.Hls.ErrorTypes.NETWORK_ERROR) { setStatus('Reconnecting…'); hls.startLoad(); }
        else if (data.type === window.Hls.ErrorTypes.MEDIA_ERROR) { hls.recoverMediaError(); }
        else { setStatus('Playback error — reload the page.'); }
      });
    });
  } else {
    setStatus('This browser cannot play the stream.');
  }
})();
