// Host page (D-062): create events, share guest links, and use this phone as the camera. No PC needed once signed in.
(function () {
  'use strict';
  var $ = function (id) { return document.getElementById(id); };

  function message(title, text) {
    $('msg-title').textContent = title;
    $('msg-text').textContent = text;
    $('view-message').hidden = false;
    $('view-host').hidden = true;
  }

  function status(text) { $('status').textContent = text || ''; }

  function api(method, path, body) {
    var opts = { method: method, credentials: 'same-origin', headers: {} };
    if (body !== undefined) { opts.headers['Content-Type'] = 'application/json'; opts.body = JSON.stringify(body); }
    return fetch('/host/api' + path, opts).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (data) {
        if (r.status === 401) { signedOut(); throw new Error(data.error || 'Signed out'); }
        if (!r.ok) throw new Error(data.error || ('Request failed (' + r.status + ')'));
        return data;
      });
    });
  }

  function signedOut() {
    message('Open the host link from the PC',
      'In EventStudio on the PC press "Host page on phone", then scan the QR code or open the link on this phone. The link works once, for 10 minutes.');
  }

  function when(iso) {
    var d = new Date(iso);
    return isNaN(d.getTime()) ? '' : d.toLocaleString(undefined, { weekday: 'short', day: 'numeric', month: 'short', hour: 'numeric', minute: '2-digit' });
  }

  function stateLabel(s) {
    return { live: 'LIVE', paused: 'Paused', scheduled: 'Scheduled', draft: 'Draft' }[s] || s;
  }

  function copy(text) {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      return navigator.clipboard.writeText(text).then(function () { status('Guest link copied.'); }, function () { status('Copy failed — press and hold the link to copy it.'); });
    }
    status('Press and hold the link to copy it.');
    return Promise.resolve();
  }

  function render(events) {
    var list = $('events');
    list.textContent = '';
    $('events-empty').hidden = events.length > 0;
    events.forEach(function (e) {
      var li = $('event-tpl').content.firstElementChild.cloneNode(true);
      li.querySelector('.event-title').textContent = e.title;
      var pill = li.querySelector('.event-state');
      pill.textContent = stateLabel(e.state);
      if (e.state === 'live' || e.state === 'paused') pill.classList.add(e.state);
      li.querySelector('.event-when').textContent = when(e.startsAt);
      var link = li.querySelector('.event-link');
      if (e.guestUrl) { link.href = e.guestUrl; link.textContent = e.guestUrl; } else { link.hidden = true; }
      if (e.pin) { var p = li.querySelector('.event-pin'); p.hidden = false; p.textContent = 'PIN: ' + e.pin; }
      li.querySelector('.camera').addEventListener('click', function (ev) { useAsCamera(e, ev.currentTarget); });
      var share = li.querySelector('.share');
      if (!e.guestUrl) share.hidden = true;
      share.addEventListener('click', function () {
        var text = 'Watch "' + e.title + '" live: ' + e.guestUrl + (e.pin ? ' (PIN ' + e.pin + ')' : '');
        if (navigator.share) navigator.share({ title: e.title, text: text }).catch(function () { /* cancelled */ });
        else copy(text);
      });
      var cp = li.querySelector('.copy');
      if (!e.guestUrl) cp.hidden = true;
      cp.addEventListener('click', function () { copy(e.guestUrl); });
      list.appendChild(li);
    });
  }

  function load() {
    return api('GET', '/events').then(function (d) { render(d.events || []); });
  }

  function useAsCamera(e, button) {
    button.disabled = true;
    status('Connecting this phone as the camera for "' + e.title + '"…');
    api('POST', '/events/' + encodeURIComponent(e.id) + '/camera').then(function (d) {
      window.location.assign(d.url || '/camera');
    }, function (err) {
      button.disabled = false;
      status(err.message);
    });
  }

  function defaultStart() {
    var d = new Date(Date.now() + 15 * 60000);
    d.setSeconds(0, 0);
    var pad = function (n) { return (n < 10 ? '0' : '') + n; };
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + 'T' + pad(d.getHours()) + ':' + pad(d.getMinutes());
  }

  $('create-form').addEventListener('submit', function (ev) {
    ev.preventDefault();
    var err = $('create-error');
    err.hidden = true;
    var start = $('f-start').value ? new Date($('f-start').value) : new Date();
    var hours = parseInt($('f-hours').value, 10) || 3;
    $('create').disabled = true;
    api('POST', '/events', {
      title: $('f-title').value.trim(),
      type: $('f-type').value,
      startsAt: isNaN(start.getTime()) ? null : start.toISOString(),
      durationMin: Math.min(24, Math.max(1, hours)) * 60,
      pin: $('f-pin').value.trim() || null
    }).then(function (e) {
      $('create-form').reset();
      $('f-start').value = defaultStart();
      status('Created "' + e.title + '". Tap "Use this phone as the camera" to go live from this phone.');
      return load();
    }, function (e) {
      err.textContent = e.message;
      err.hidden = false;
    }).then(function () { $('create').disabled = false; });
  });

  $('signout').addEventListener('click', function () {
    api('POST', '/signout').then(signedOut, signedOut);
  });

  var params = new URLSearchParams(window.location.search);
  if (params.get('login') === 'failed') {
    message('That host link didn\'t work',
      'It may be used already or older than 10 minutes. In EventStudio on the PC press "Host page on phone" for a new one.');
    return;
  }
  api('GET', '/session').then(function () {
    $('view-message').hidden = true;
    $('view-host').hidden = false;
    $('f-start').value = defaultStart();
    return load();
  }).catch(function () { /* signedOut() already shown */ });

  // Keep states fresh (an event may go live from the PC).
  setInterval(function () { if (!$('view-host').hidden && !document.hidden) load().catch(function () {}); }, 15000);
})();
