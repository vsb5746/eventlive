// Pure Heart Event Live Management Studio — control page (D-090).
//
// A phone page on Cloudflare that turns the Azure PC on and off, shows when EventStudio is ready, and opens the
// host page (D-062) signed in. Sign-in with a PIN set from EventStudio (Settings → Control page). The page, its
// script and its style are served by this Worker (strict CSP: no inline script or style, nothing from elsewhere).
//
// Bindings (Workers → Settings → Variables and Secrets / Bindings):
//   CONTROL               KV namespace: the PIN's hash and failed sign-in counters. Nothing else.
//   CONTROL_KEY           secret: the control key from EventStudio Settings → Control page → Copy control key.
//   AZURE_CLIENT_SECRET   secret: the app registration's client secret.
//   AZURE_TENANT_ID, AZURE_CLIENT_ID, AZURE_SUBSCRIPTION_ID, AZURE_RESOURCE_GROUP, AZURE_VM_NAME: text variables.
//   STUDIO_URL            text variable: the PC's public address, e.g. https://live.mayilabel.com
//
// The Azure app registration may only read, start and deallocate that one VM (a custom role scoped to the VM).

const BRAND = 'Pure Heart Event Live Management Studio';
const SESSION_COOKIE = 'cp_session';
const SESSION_HOURS = 12;
const PBKDF2_ITERATIONS = 100000; // the most Workers allow
const FAILS_PER_IP = 5, FAILS_PER_IP_TTL = 15 * 60; // 5 wrong PINs from one address → 15 min wait
const FAILS_ALL = 30, FAILS_ALL_TTL = 60 * 60; // 30 wrong PINs in total → 1 hour wait for everyone
const AZURE_API = '2024-07-01';

export default {
  async fetch(request, env) {
    try {
      return withHeaders(await route(request, env));
    } catch (err) {
      console.log('control page error', err && err.stack || String(err));
      if (err instanceof SetupError) return withHeaders(json({ error: err.message }, 500));
      return withHeaders(json({ error: 'Something went wrong. Try again in a moment.' }, 500));
    }
  },
};

async function route(request, env) {
  const url = new URL(request.url);
  const path = url.pathname;
  const method = request.method;

  if (method === 'GET') {
    if (path === '/') return asset(PAGE, 'text/html; charset=utf-8');
    if (path === '/app.js') return asset(SCRIPT, 'text/javascript; charset=utf-8');
    if (path === '/app.css') return asset(STYLE, 'text/css; charset=utf-8');
    if (path === '/icon.svg') return asset(ICON, 'image/svg+xml');
    if (path === '/manifest.webmanifest') return asset(MANIFEST, 'application/manifest+json');
  }

  // ---- from EventStudio on the PC (Bearer control key) ----
  if (path === '/api/check' && method === 'GET') {
    if (!(await hasControlKey(request, env))) return json({ error: 'Wrong control key.' }, 401);
    return json({ ok: true, pinSet: !!(await env.CONTROL.get('pin', 'json')) });
  }
  if (path === '/api/pin' && method === 'POST') {
    if (!(await hasControlKey(request, env))) return json({ error: 'Wrong control key.' }, 401);
    const body = await readJson(request);
    const pin = body && typeof body.pin === 'string' ? body.pin.trim() : '';
    if (!/^[0-9]{6,8}$/.test(pin)) return json({ error: 'The PIN must be 6–8 digits.' }, 400);
    const salt = crypto.getRandomValues(new Uint8Array(16));
    await env.CONTROL.put('pin', JSON.stringify({
      salt: b64url(salt), hash: b64url(await pinHash(pin, salt)), gen: b64url(crypto.getRandomValues(new Uint8Array(12))),
    }));
    return json({ ok: true });
  }

  // ---- from the page ----
  if (!path.startsWith('/api/')) return text('Not found', 404);
  if (method === 'POST' && !sameOrigin(request, url)) return json({ error: 'Not allowed.' }, 403);

  if (path === '/api/login' && method === 'POST') return login(request, env, url);
  if (path === '/api/logout' && method === 'POST') return json({ ok: true }, 200, { 'Set-Cookie': cookie('', 0) });

  const pinRecord = await env.CONTROL.get('pin', 'json');
  if (!(await validSession(request, env, pinRecord))) return json({ error: 'Sign in again.' }, 401);

  if (path === '/api/session' && method === 'GET') return json({ ok: true, brand: BRAND });
  if (path === '/api/status' && method === 'GET') return json(await status(env));
  if (path === '/api/vm/start' && method === 'POST') {
    await azure(env, 'POST', '/start');
    return json({ ok: true });
  }
  if (path === '/api/vm/stop' && method === 'POST') {
    const body = await readJson(request) || {};
    const studio = await studioStatus(env);
    if (studio && studio.onAir && body.force !== true)
      return json({ error: `"${studio.onAir.title}" is live. Turning off ends it for guests.`, onAir: studio.onAir }, 409);
    await azure(env, 'POST', '/deallocate');
    return json({ ok: true });
  }
  if (path === '/api/host' && method === 'POST') {
    const r = await studioFetch(env, 'POST', '/control/host-link');
    if (!r || !r.ok) return json({ error: 'EventStudio is not answering yet. Wait until it shows Ready.' }, 503);
    const d = await r.json();
    const studio = new URL(env.STUDIO_URL);
    const link = new URL(d.url);
    if (link.origin !== studio.origin || !link.pathname.startsWith('/host/login/')) return json({ error: 'Unexpected answer from EventStudio.' }, 502);
    return json({ url: link.href });
  }
  return json({ error: 'Not found.' }, 404);
}

// ---------------------------------------------------------------- sign-in

async function login(request, env, url) {
  const ip = request.headers.get('CF-Connecting-IP') || 'unknown';
  const [ipFails, allFails] = await Promise.all([count(env, 'fail:ip:' + ip), count(env, 'fail:all')]);
  if (ipFails >= FAILS_PER_IP || allFails >= FAILS_ALL)
    return json({ error: 'Too many wrong PINs. Wait 15 minutes, or set a new PIN in EventStudio.' }, 429);

  const record = await env.CONTROL.get('pin', 'json');
  if (!record) return json({ error: 'No PIN set yet. In EventStudio: Settings → Control page → Set PIN.' }, 409);
  const body = await readJson(request);
  const pin = body && typeof body.pin === 'string' ? body.pin.trim() : '';
  const ok = /^[0-9]{6,8}$/.test(pin) && equal(await pinHash(pin, unb64url(record.salt)), unb64url(record.hash));
  if (!ok) {
    await Promise.all([
      env.CONTROL.put('fail:ip:' + ip, String(ipFails + 1), { expirationTtl: FAILS_PER_IP_TTL }),
      env.CONTROL.put('fail:all', String(allFails + 1), { expirationTtl: FAILS_ALL_TTL }),
    ]);
    const left = FAILS_PER_IP - ipFails - 1;
    return json({ error: left > 0 ? `Wrong PIN. ${left} ${left === 1 ? 'try' : 'tries'} left.` : 'Wrong PIN. Wait 15 minutes.' }, 401);
  }
  if (ipFails) await env.CONTROL.delete('fail:ip:' + ip);
  const expires = Math.floor(Date.now() / 1000) + SESSION_HOURS * 3600;
  const payload = b64url(new TextEncoder().encode(JSON.stringify({ exp: expires, gen: record.gen })));
  const token = payload + '.' + b64url(await hmac(env, payload));
  return json({ ok: true }, 200, { 'Set-Cookie': cookie(token, SESSION_HOURS * 3600) });
}

async function validSession(request, env, record) {
  if (!record) return false;
  const raw = (request.headers.get('Cookie') || '').split(/;\s*/).find((c) => c.startsWith(SESSION_COOKIE + '='));
  if (!raw) return false;
  const [payload, mac] = raw.slice(SESSION_COOKIE.length + 1).split('.');
  if (!payload || !mac) return false;
  let given;
  try { given = unb64url(mac); } catch { return false; }
  if (!equal(await hmac(env, payload), given)) return false;
  let data;
  try { data = JSON.parse(new TextDecoder().decode(unb64url(payload))); } catch { return false; }
  // A new PIN (new "gen") signs every phone out.
  return data.gen === record.gen && data.exp > Date.now() / 1000;
}

function cookie(value, maxAge) {
  return `${SESSION_COOKIE}=${value}; Path=/; Max-Age=${maxAge}; HttpOnly; Secure; SameSite=Strict`;
}

async function count(env, key) {
  return parseInt(await env.CONTROL.get(key) || '0', 10) || 0;
}

async function pinHash(pin, salt) {
  const base = await crypto.subtle.importKey('raw', new TextEncoder().encode(pin), 'PBKDF2', false, ['deriveBits']);
  return new Uint8Array(await crypto.subtle.deriveBits({ name: 'PBKDF2', hash: 'SHA-256', salt, iterations: PBKDF2_ITERATIONS }, base, 256));
}

async function hmac(env, data) {
  // The session key comes from the control key, so it never needs its own secret.
  const key = await crypto.subtle.importKey('raw', new TextEncoder().encode('control-page-session:' + env.CONTROL_KEY),
    { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  return new Uint8Array(await crypto.subtle.sign('HMAC', key, new TextEncoder().encode(data)));
}

async function hasControlKey(request, env) {
  const header = request.headers.get('Authorization') || '';
  if (!env.CONTROL_KEY || env.CONTROL_KEY.length < 32 || !header.startsWith('Bearer ')) return false;
  const digest = async (s) => new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(s)));
  return equal(await digest(header.slice(7).trim()), await digest(env.CONTROL_KEY));
}

function sameOrigin(request, url) {
  return request.headers.get('Origin') === url.origin;
}

// ---------------------------------------------------------------- status

async function status(env) {
  const view = await azure(env, 'GET', '/instanceView');
  const codes = (view.statuses || []).map((s) => s.code || '');
  const power = (codes.find((c) => c.startsWith('PowerState/')) || 'PowerState/unknown').slice('PowerState/'.length);
  let studio = null;
  if (power === 'running') studio = await studioStatus(env);
  const phase =
    power === 'running' ? (studio ? 'ready' : 'waiting')
      : power === 'starting' ? 'starting'
        : power === 'stopping' || power === 'deallocating' ? 'stopping'
          : power === 'deallocated' || power === 'stopped' ? 'off' : 'unknown';
  return { phase, power, studio, checkedAt: new Date().toISOString() };
}

async function studioStatus(env) {
  const r = await studioFetch(env, 'GET', '/control/status');
  if (!r || !r.ok) return null;
  try { return await r.json(); } catch { return null; }
}

async function studioFetch(env, method, path) {
  try {
    return await fetch(new URL(path, env.STUDIO_URL), {
      method,
      headers: { Authorization: 'Bearer ' + env.CONTROL_KEY },
      signal: AbortSignal.timeout(5000),
    });
  } catch {
    return null; // PC off, starting, or EventStudio not running yet
  }
}

// ---------------------------------------------------------------- Azure

let azureToken = null; // { value, expires } — kept while this Worker instance lives

async function token(env) {
  if (azureToken && azureToken.expires > Date.now() + 60000) return azureToken.value;
  const r = await fetch(`https://login.microsoftonline.com/${encodeURIComponent(env.AZURE_TENANT_ID)}/oauth2/v2.0/token`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({
      client_id: env.AZURE_CLIENT_ID,
      client_secret: env.AZURE_CLIENT_SECRET,
      grant_type: 'client_credentials',
      scope: 'https://management.azure.com/.default',
    }),
  });
  const d = await r.json().catch(() => ({}));
  if (!r.ok || !d.access_token) throw new Error('Azure sign-in failed: ' + (d.error_description || r.status));
  azureToken = { value: d.access_token, expires: Date.now() + (d.expires_in || 3600) * 1000 };
  return azureToken.value;
}

const AZURE_SETTINGS = ['AZURE_TENANT_ID', 'AZURE_CLIENT_ID', 'AZURE_CLIENT_SECRET', 'AZURE_SUBSCRIPTION_ID', 'AZURE_RESOURCE_GROUP', 'AZURE_VM_NAME'];

async function azure(env, method, action) {
  const missing = AZURE_SETTINGS.filter((n) => !env[n]);
  if (missing.length) throw new SetupError('The control Worker is missing these settings: ' + missing.join(', ') + '.');
  const vm = `https://management.azure.com/subscriptions/${encodeURIComponent(env.AZURE_SUBSCRIPTION_ID)}` +
    `/resourceGroups/${encodeURIComponent(env.AZURE_RESOURCE_GROUP)}/providers/Microsoft.Compute/virtualMachines/` +
    `${encodeURIComponent(env.AZURE_VM_NAME)}${action}?api-version=${AZURE_API}`;
  const r = await fetch(vm, { method, headers: { Authorization: 'Bearer ' + (await token(env)) } });
  if (!r.ok) {
    const d = await r.json().catch(() => ({}));
    throw new Error(`Azure ${action} answered ${r.status}: ${(d.error && d.error.code) || ''}`);
  }
  return method === 'GET' ? r.json() : {};
}

// ---------------------------------------------------------------- helpers

/** A Worker setting is missing: safe to show (names only, never values). */
class SetupError extends Error {}

function json(data, status = 200, headers = {}) {
  return new Response(JSON.stringify(data), { status, headers: { 'Content-Type': 'application/json', 'Cache-Control': 'no-store', ...headers } });
}

function text(body, status = 200) {
  return new Response(body, { status, headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
}

function asset(body, type) {
  return new Response(body, { headers: { 'Content-Type': type, 'Cache-Control': 'no-cache' } });
}

async function readJson(request) {
  if (!(request.headers.get('Content-Type') || '').startsWith('application/json')) return null;
  try { return await request.json(); } catch { return null; }
}

function withHeaders(response) {
  const r = new Response(response.body, response);
  r.headers.set('Content-Security-Policy',
    "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; manifest-src 'self'; " +
    "base-uri 'none'; form-action 'none'; frame-ancestors 'none'");
  r.headers.set('Strict-Transport-Security', 'max-age=31536000');
  r.headers.set('X-Content-Type-Options', 'nosniff');
  r.headers.set('Referrer-Policy', 'no-referrer');
  r.headers.set('X-Robots-Tag', 'noindex, nofollow');
  r.headers.set('Permissions-Policy', 'camera=(), microphone=(), geolocation=()');
  return r;
}

function equal(a, b) {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a[i] ^ b[i];
  return diff === 0;
}

function b64url(bytes) {
  let s = '';
  for (const b of bytes) s += String.fromCharCode(b);
  return btoa(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function unb64url(s) {
  const bin = atob(s.replace(/-/g, '+').replace(/_/g, '/') + '==='.slice((s.length + 3) % 4));
  return Uint8Array.from(bin, (c) => c.charCodeAt(0));
}

// ================================================================ the page

const PAGE = `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
  <meta name="robots" content="noindex, nofollow">
  <meta name="theme-color" content="#0b0c1a">
  <meta name="apple-mobile-web-app-capable" content="yes">
  <meta name="apple-mobile-web-app-title" content="Pure Heart Live">
  <title>${BRAND}</title>
  <link rel="icon" href="/icon.svg" type="image/svg+xml">
  <link rel="apple-touch-icon" href="/icon.svg">
  <link rel="manifest" href="/manifest.webmanifest">
  <link rel="stylesheet" href="/app.css">
</head>
<body>
  <header class="brandbar">
    <img src="/icon.svg" alt="" class="mark">
    <div class="brandtext">
      <h1>Pure Heart Event Live</h1>
      <p>Management Studio</p>
    </div>
    <button id="signout" type="button" class="icon-btn" hidden aria-label="Sign out">⏻</button>
  </header>

  <main>
    <section id="view-loading" class="view center">
      <div class="spinner" aria-hidden="true"></div>
    </section>

    <section id="view-login" class="view" hidden>
      <div class="glass login">
        <h2>Sign in</h2>
        <p class="muted">Enter the control PIN you set in EventStudio.</p>
        <form id="login-form" autocomplete="off">
          <input id="pin" class="pin-input" type="password" inputmode="numeric" pattern="[0-9]*" maxlength="8"
                 autocomplete="one-time-code" placeholder="••••••" aria-label="PIN" required>
          <p id="login-error" class="error" role="alert" hidden></p>
          <button id="login-btn" class="btn primary wide" type="submit">Sign in</button>
        </form>
        <p class="hint">Forgot it? In EventStudio: Settings → Control page → Set PIN.</p>
      </div>
    </section>

    <section id="view-main" class="view" hidden>
      <div class="glass status-card" id="status-card" data-phase="unknown">
        <div class="orb" aria-hidden="true"><span class="orb-core"></span></div>
        <div class="status-text">
          <p class="eyebrow">Studio PC</p>
          <h2 id="phase-title">Checking…</h2>
          <p id="phase-text" class="muted"></p>
        </div>
      </div>

      <ol class="steps" aria-label="Progress">
        <li data-step="off">Off</li>
        <li data-step="starting">Turning on</li>
        <li data-step="waiting">Studio starting</li>
        <li data-step="ready">Ready</li>
      </ol>

      <div id="onair" class="glass onair" hidden>
        <span class="live-dot" aria-hidden="true"></span>
        <div><p class="eyebrow">On air now</p><strong id="onair-title"></strong></div>
      </div>

      <button id="open-host" class="btn primary wide big" type="button" disabled>
        <span class="btn-title">Open Studio</span>
        <span class="btn-sub">Create events · camera · guest links · PINs</span>
      </button>

      <div class="tiles">
        <button type="button" class="tile" disabled><span class="tile-icon" aria-hidden="true">＋</span><span>Create events</span></button>
        <button type="button" class="tile" disabled><span class="tile-icon" aria-hidden="true">◉</span><span>This phone as camera</span></button>
        <button type="button" class="tile" disabled><span class="tile-icon" aria-hidden="true">⇄</span><span>Camera link for another device</span></button>
        <button type="button" class="tile" disabled><span class="tile-icon" aria-hidden="true">✱</span><span>Guest link PINs</span></button>
      </div>

      <button id="power" class="btn power wide" type="button" disabled>Turn on</button>
      <p id="message" class="message" role="status"></p>
      <p id="checked" class="hint"></p>
    </section>
  </main>

  <div id="confirm" class="sheet" hidden role="dialog" aria-modal="true" aria-labelledby="confirm-title">
    <div class="sheet-card">
      <h2 id="confirm-title">Turn off the Studio PC?</h2>
      <p id="confirm-text" class="muted"></p>
      <div class="row">
        <button id="confirm-no" class="btn ghost" type="button">Keep it on</button>
        <button id="confirm-yes" class="btn danger" type="button">Turn off</button>
      </div>
    </div>
  </div>

  <footer class="foot">${BRAND}</footer>
  <script src="/app.js"></script>
</body>
</html>`;

const SCRIPT = `(function () {
  'use strict';
  var $ = function (id) { return document.getElementById(id); };
  var phase = 'unknown', studio = null, busy = false, timer = 0, pending = null;

  var TEXT = {
    off: ['Off', 'The Studio PC is turned off. Nothing is being charged for computing time.'],
    starting: ['Turning on…', 'Windows is starting. Usually 1–2 minutes.'],
    waiting: ['Studio starting…', 'The PC is on. Waiting for EventStudio to open (about a minute).'],
    ready: ['Ready', 'EventStudio is running. Open it to set up events and cameras.'],
    stopping: ['Turning off…', 'Shutting down and releasing the PC. About a minute.'],
    unknown: ['Checking…', '']
  };

  function api(method, path, body) {
    var opts = { method: method, credentials: 'same-origin', headers: {} };
    if (body !== undefined) { opts.headers['Content-Type'] = 'application/json'; opts.body = JSON.stringify(body); }
    return fetch(path, opts).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (d) {
        if (r.status === 401 && path !== '/api/login') { show('login'); throw new Error(d.error || 'Sign in again.'); }
        if (!r.ok) { var e = new Error(d.error || ('Request failed (' + r.status + ')')); e.status = r.status; e.data = d; throw e; }
        return d;
      });
    });
  }

  function show(view) {
    ['loading', 'login', 'main'].forEach(function (v) { $('view-' + v).hidden = v !== view; });
    $('signout').hidden = view !== 'main';
    if (view === 'login') { clearTimeout(timer); setTimeout(function () { $('pin').focus(); }, 50); }
  }

  function say(text, kind) {
    $('message').textContent = text || '';
    $('message').className = 'message' + (kind ? ' ' + kind : '');
  }

  function render(s) {
    // Right after Turn on/off, Azure still reports the old state for a few seconds: show the new one meanwhile.
    if (pending && (s.phase !== pending.from || Date.now() > pending.deadline)) pending = null;
    phase = pending ? pending.shown : s.phase;
    studio = s.studio;
    var t = TEXT[phase] || TEXT.unknown;
    $('status-card').setAttribute('data-phase', phase);
    $('phase-title').textContent = t[0];
    $('phase-text').textContent = phase === 'ready' && studio && studio.version ? t[1] + ' (version ' + studio.version + ')' : t[1];
    var order = ['off', 'starting', 'waiting', 'ready'];
    var at = order.indexOf(phase);
    Array.prototype.forEach.call(document.querySelectorAll('.steps li'), function (li, i) {
      li.className = at < 0 ? '' : i < at ? 'done' : i === at ? 'now' : '';
    });
    var live = studio && studio.onAir;
    $('onair').hidden = !live;
    if (live) $('onair-title').textContent = studio.onAir.title + (studio.onAir.state === 'paused' ? ' (paused)' : '');
    $('open-host').disabled = phase !== 'ready' || busy;
    Array.prototype.forEach.call(document.querySelectorAll('.tile'), function (t) { t.disabled = $('open-host').disabled; });
    if ((phase === 'ready' || phase === 'off') && !pending && $('message').className === 'message good') say('');
    var power = $('power');
    power.disabled = busy || phase === 'starting' || phase === 'stopping' || phase === 'unknown';
    power.textContent = phase === 'off' ? 'Turn on' : phase === 'starting' ? 'Turning on…' : phase === 'stopping' ? 'Turning off…' : 'Turn off';
    power.className = 'btn power wide ' + (phase === 'off' ? 'on' : 'off');
    $('checked').textContent = 'Checked ' + new Date(s.checkedAt || Date.now()).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit', second: '2-digit' });
  }

  function poll() {
    clearTimeout(timer);
    if (document.hidden || $('view-main').hidden) return;
    api('GET', '/api/status').then(function (s) {
      render(s);
      var steady = phase === 'off' || phase === 'ready';
      timer = setTimeout(poll, steady ? 20000 : 4000);
    }, function (err) {
      if (!$('view-main').hidden) { say(err.message, 'bad'); timer = setTimeout(poll, 10000); }
    });
  }

  function start() { show('main'); say(''); poll(); }

  $('login-form').addEventListener('submit', function (ev) {
    ev.preventDefault();
    var pin = $('pin').value.trim();
    $('login-error').hidden = true;
    if (!/^[0-9]{6,8}$/.test(pin)) { $('login-error').textContent = 'The PIN is 6–8 digits.'; $('login-error').hidden = false; return; }
    $('login-btn').disabled = true;
    api('POST', '/api/login', { pin: pin }).then(function () { $('pin').value = ''; start(); }, function (err) {
      $('login-error').textContent = err.message; $('login-error').hidden = false;
      $('pin').value = ''; $('pin').focus();
    }).then(function () { $('login-btn').disabled = false; });
  });

  $('signout').addEventListener('click', function () {
    api('POST', '/api/logout').then(function () { show('login'); }, function () { show('login'); });
  });

  function powerAction(path, body, shown, done) {
    var from = phase;
    busy = true; render({ phase: phase, studio: studio });
    return api('POST', path, body).then(function () {
      say(done, 'good');
      busy = false;
      pending = null;
      render({ phase: shown, studio: shown === 'stopping' ? null : studio });
      pending = { from: from, shown: shown, deadline: Date.now() + 90000 };
      timer = setTimeout(poll, 4000);
    }, function (err) {
      busy = false;
      render({ phase: phase, studio: studio });
      throw err;
    });
  }

  $('power').addEventListener('click', function () {
    if (phase === 'off') {
      powerAction('/api/vm/start', undefined, 'starting', 'Turning on. This page updates by itself.').catch(function (e) { say(e.message, 'bad'); });
      return;
    }
    var live = studio && studio.onAir;
    $('confirm-title').textContent = live ? '"' + studio.onAir.title + '" is live' : 'Turn off the Studio PC?';
    $('confirm-text').textContent = live
      ? 'Turning off now ends the stream for every guest. Only do this if the event is over.'
      : 'EventStudio closes and the PC is released, so it costs nothing while off. Turn it on again here any time.';
    $('confirm-yes').textContent = live ? 'Turn off anyway' : 'Turn off';
    $('confirm').hidden = false;
  });

  $('confirm-no').addEventListener('click', function () { $('confirm').hidden = true; });
  $('confirm-yes').addEventListener('click', function () {
    $('confirm').hidden = true;
    var force = !!(studio && studio.onAir);
    powerAction('/api/vm/stop', { force: force }, 'stopping', 'Turning off.').catch(function (e) {
      if (e.status === 409 && e.data && e.data.onAir) { studio = { onAir: e.data.onAir }; $('power').click(); return; }
      say(e.message, 'bad');
    });
  });

  $('open-host').addEventListener('click', function () {
    var b = $('open-host');
    b.disabled = true;
    say('Opening EventStudio…');
    api('POST', '/api/host').then(function (d) { window.location.assign(d.url); }, function (e) {
      say(e.message, 'bad'); b.disabled = phase !== 'ready';
    });
  });

  Array.prototype.forEach.call(document.querySelectorAll('.tile'), function (t) {
    t.addEventListener('click', function () { $('open-host').click(); });
  });

  document.addEventListener('visibilitychange', function () { if (!document.hidden) poll(); });

  api('GET', '/api/session').then(start, function () { show('login'); });
})();
`;

const STYLE = `:root {
  --pink: #ff4d8d; --violet: #8b5cf6; --cyan: #22d3ee; --green: #10b981; --red: #ff3b5c; --amber: #fbbf24;
  --bg: #07081a; --glass: rgba(26, 29, 62, .72); --stroke: rgba(140, 150, 255, .18);
  --fg: #f4f5ff; --muted: #a9addb; --dim: #7a7fb2;
  --brand: linear-gradient(120deg, var(--pink), var(--violet) 55%, var(--cyan));
  color-scheme: dark;
}
* { box-sizing: border-box; }
html, body { margin: 0; min-height: 100%; }
body {
  font-family: system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; background: var(--bg); color: var(--fg);
  -webkit-font-smoothing: antialiased; line-height: 1.4; display: flex; flex-direction: column; min-height: 100vh;
  padding: env(safe-area-inset-top) env(safe-area-inset-right) env(safe-area-inset-bottom) env(safe-area-inset-left);
}
body::before {
  content: ""; position: fixed; inset: 0; z-index: -1; pointer-events: none;
  background: radial-gradient(60% 40% at 10% 0%, rgba(255, 77, 141, .30), transparent 70%),
              radial-gradient(50% 40% at 100% 10%, rgba(139, 92, 246, .30), transparent 70%),
              radial-gradient(60% 40% at 50% 110%, rgba(34, 211, 238, .16), transparent 70%);
}
[hidden] { display: none !important; }
button, input { font: inherit; color: inherit; }
main { flex: 1; width: 100%; max-width: 520px; margin: 0 auto; padding: 6px 16px 16px; }
.view { animation: fade .25s ease-out; }
.center { display: grid; place-items: center; min-height: 50vh; }

.brandbar { display: flex; align-items: center; gap: 12px; width: 100%; max-width: 520px; margin: 0 auto; padding: 16px 16px 10px; }
.mark { width: 44px; height: 44px; border-radius: 13px; box-shadow: 0 10px 30px -10px rgba(255, 77, 141, .9); }
.brandtext { flex: 1; min-width: 0; }
.brandtext h1 {
  margin: 0; font-size: 1.2rem; font-weight: 800; letter-spacing: -.01em;
  background: var(--brand); -webkit-background-clip: text; background-clip: text; color: transparent;
}
.brandtext p { margin: 0; font-size: .72rem; letter-spacing: .14em; text-transform: uppercase; color: var(--muted); }
.icon-btn { width: 42px; height: 42px; border-radius: 50%; border: 1px solid var(--stroke); background: var(--glass); font-size: 1.1rem; cursor: pointer; }

.glass {
  background: var(--glass); border: 1px solid var(--stroke); border-radius: 22px; padding: 20px;
  backdrop-filter: blur(14px); -webkit-backdrop-filter: blur(14px); box-shadow: 0 20px 50px -30px rgba(0, 0, 0, .9);
}
.muted { color: var(--muted); margin: 4px 0 0; }
.hint { color: var(--dim); font-size: .8rem; text-align: center; margin: 14px 0 0; }
.eyebrow { margin: 0; font-size: .7rem; letter-spacing: .14em; text-transform: uppercase; color: var(--dim); }

.login { margin-top: 8vh; text-align: center; }
.login h2 { margin: 0; font-size: 1.5rem; }
.pin-input {
  display: block; width: 100%; margin: 20px 0 12px; padding: 16px; text-align: center; font-size: 1.8rem; letter-spacing: .5em;
  background: rgba(0, 0, 0, .3); border: 1px solid var(--stroke); border-radius: 16px; outline: none;
}
.pin-input:focus { border-color: var(--pink); box-shadow: 0 0 0 4px rgba(255, 77, 141, .18); }
.error { color: #ff8fa8; font-weight: 600; margin: 0 0 10px; }

.btn {
  border: 0; border-radius: 16px; padding: 14px 18px; min-height: 52px; cursor: pointer; font-weight: 700; color: #fff;
  transition: transform .12s ease, opacity .2s ease, filter .2s ease;
}
.btn:active { transform: scale(.97); }
.btn:disabled { opacity: .38; cursor: default; filter: grayscale(.5); }
.btn.wide { display: block; width: 100%; }
.btn.primary { background: var(--brand); box-shadow: 0 14px 30px -14px rgba(255, 77, 141, .95); }
.btn.ghost { background: rgba(255, 255, 255, .08); border: 1px solid var(--stroke); }
.btn.danger { background: linear-gradient(120deg, var(--red), var(--pink)); }
.btn.big { min-height: 76px; margin-top: 14px; text-align: left; padding: 14px 20px; }
.btn-title { display: block; font-size: 1.15rem; }
.btn-sub { display: block; font-size: .8rem; font-weight: 500; opacity: .85; }
.btn.power { margin-top: 14px; background: rgba(255, 255, 255, .07); border: 1px solid var(--stroke); }
.btn.power.on { background: linear-gradient(120deg, var(--green), var(--cyan)); border: 0; box-shadow: 0 14px 30px -14px rgba(16, 185, 129, .9); }
.btn.power.off { color: #ffb3c4; }

.status-card { display: flex; align-items: center; gap: 18px; }
.status-text h2 { margin: 2px 0 0; font-size: 1.6rem; letter-spacing: -.01em; }
.orb { --c: var(--dim); position: relative; width: 66px; height: 66px; flex: none; border-radius: 50%; display: grid; place-items: center;
  background: radial-gradient(circle, color-mix(in srgb, var(--c) 35%, transparent), transparent 70%); }
.orb::before { content: ""; position: absolute; inset: 0; border-radius: 50%; border: 2px solid var(--c); opacity: .5; }
.orb-core { width: 22px; height: 22px; border-radius: 50%; background: var(--c); box-shadow: 0 0 24px var(--c); }
[data-phase="off"] .orb { --c: #6b7096; }
[data-phase="starting"] .orb, [data-phase="waiting"] .orb { --c: var(--amber); }
[data-phase="stopping"] .orb { --c: var(--pink); }
[data-phase="ready"] .orb { --c: var(--green); }
[data-phase="starting"] .orb::before, [data-phase="waiting"] .orb::before, [data-phase="stopping"] .orb::before,
[data-phase="unknown"] .orb::before { border-style: dashed; animation: spin 2.4s linear infinite; opacity: .9; }
[data-phase="ready"] .orb::before { animation: ping 2.2s ease-out infinite; }

.steps { list-style: none; display: grid; grid-template-columns: repeat(4, 1fr); gap: 6px; padding: 0; margin: 14px 0 0; }
.steps li { position: relative; padding-top: 12px; font-size: .72rem; color: var(--dim); text-align: center; }
.steps li::before { content: ""; position: absolute; top: 0; left: 0; right: 0; height: 4px; border-radius: 4px; background: rgba(255, 255, 255, .1); }
.steps li.done::before { background: var(--violet); }
.steps li.now { color: var(--fg); font-weight: 600; }
.steps li.now::before { background: var(--brand); }

.onair { display: flex; align-items: center; gap: 14px; margin-top: 14px; padding: 14px 18px;
  border-color: rgba(255, 59, 92, .45); background: linear-gradient(120deg, rgba(255, 59, 92, .22), rgba(26, 29, 62, .72)); }
.live-dot { width: 14px; height: 14px; border-radius: 50%; background: var(--red); box-shadow: 0 0 0 0 rgba(255, 59, 92, .7); animation: live 1.6s infinite; }

.tiles { display: grid; grid-template-columns: 1fr 1fr; gap: 10px; margin-top: 12px; }
.tile { display: flex; align-items: center; gap: 10px; padding: 12px; border-radius: 16px; background: rgba(255, 255, 255, .04);
  border: 1px solid var(--stroke); font-size: .82rem; color: var(--muted); text-align: left; cursor: pointer; min-height: 56px; }
.tile:disabled { opacity: .5; cursor: default; }
.tile:not(:disabled):active { transform: scale(.97); }
.tile-icon { width: 30px; height: 30px; flex: none; border-radius: 10px; display: grid; place-items: center; background: rgba(139, 92, 246, .22); color: var(--fg); }

.message { min-height: 1.4em; margin: 12px 0 0; text-align: center; color: var(--muted); }
.message.good { color: #7ff0c6; }
.message.bad { color: #ff8fa8; }
.foot { text-align: center; padding: 14px 16px 20px; font-size: .72rem; color: var(--dim); }

.sheet { position: fixed; inset: 0; z-index: 10; display: flex; align-items: flex-end; justify-content: center;
  background: rgba(3, 4, 14, .6); backdrop-filter: blur(6px); -webkit-backdrop-filter: blur(6px); }
.sheet-card { width: 100%; max-width: 520px; padding: 22px 20px calc(20px + env(safe-area-inset-bottom));
  background: linear-gradient(180deg, #262a58, #14173a); border: 1px solid var(--stroke); border-bottom: 0; border-radius: 26px 26px 0 0;
  animation: up .22s ease-out; }
.sheet-card h2 { margin: 0; font-size: 1.25rem; }
.row { display: flex; gap: 10px; margin-top: 18px; }
.row .btn { flex: 1; }

.spinner { width: 42px; height: 42px; border-radius: 50%; border: 3px solid rgba(255, 255, 255, .12); border-top-color: var(--pink); animation: spin .9s linear infinite; }

@keyframes spin { to { transform: rotate(360deg); } }
@keyframes ping { 0% { transform: scale(1); opacity: .7; } 100% { transform: scale(1.5); opacity: 0; } }
@keyframes live { 0% { box-shadow: 0 0 0 0 rgba(255, 59, 92, .7); } 100% { box-shadow: 0 0 0 14px rgba(255, 59, 92, 0); } }
@keyframes fade { from { opacity: 0; transform: translateY(6px); } to { opacity: 1; transform: none; } }
@keyframes up { from { transform: translateY(40px); opacity: 0; } to { transform: none; opacity: 1; } }
@media (prefers-reduced-motion: reduce) { *, *::before { animation: none !important; transition: none !important; } }
`;

const ICON = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 96 96">
<defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#ff4d8d"/><stop offset=".55" stop-color="#8b5cf6"/><stop offset="1" stop-color="#22d3ee"/></linearGradient></defs>
<rect width="96" height="96" rx="24" fill="url(#g)"/>
<path d="M48 72 25 50a13 13 0 0 1 18-19l5 5 5-5a13 13 0 0 1 18 19Z" fill="#fff"/>
<circle cx="71" cy="25" r="8" fill="#ff3b5c" stroke="#fff" stroke-width="3"/>
</svg>`;

const MANIFEST = JSON.stringify({
  name: BRAND, short_name: 'Pure Heart Live', start_url: '/', display: 'standalone',
  background_color: '#07081a', theme_color: '#0b0c1a', icons: [{ src: '/icon.svg', sizes: 'any', type: 'image/svg+xml' }],
});

// For tests (node --test tools/cloudflare/control-worker.test.mjs).
export const _test = { route, pinHash, b64url, unb64url, resetAzureToken: () => { azureToken = null; } };
