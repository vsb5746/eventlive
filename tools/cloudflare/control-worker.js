// Pure Heart Event Live Management Studio — control page (D-090).
//
// A phone page on Cloudflare that turns the Azure PC on and off, shows when EventStudio is ready, and opens the
// event tools (D-092: create events, guest PINs, camera links) through EventStudio on the PC. Sign-in with a PIN set from EventStudio (Settings → Control page). The page, its
// script and its style are served by this Worker (strict CSP: no inline script or style, nothing from elsewhere).
//
// Bindings (Workers → Settings → Variables and Secrets / Bindings):
//   CONTROL               KV namespace: the PIN's hash, since when the PC is idle (D-103) and when the page was last open
//                         (D-105); also the failed sign-in counters while SIGN_IN isn't bound.
//   SIGN_IN               optional Durable Object namespace, class SignInGuard (D-125): exact wrong-PIN counting. Needs
//                         a migration that adds the class (new_sqlite_classes), see wrangler.jsonc.
//   CONTROL_KEY           secret: the control key from EventStudio Settings → Control page → Copy control key.
//   AZURE_CLIENT_SECRET   secret: the app registration's client secret.
//   AZURE_TENANT_ID, AZURE_CLIENT_ID, AZURE_SUBSCRIPTION_ID, AZURE_RESOURCE_GROUP, AZURE_VM_NAME: text variables.
//   STUDIO_URL            text variable: the PC's public address, e.g. https://live.mayilabel.com
//   AUTO_OFF_MINUTES      optional text variable (D-103): turn the PC off after it has been idle this long (default 60;
//                         "0" turns this off). Runs only with a Cron Trigger on this Worker, e.g. every 15 minutes.
//
// The Azure app registration may only read, start and deallocate that one VM (a custom role scoped to the VM).

const BRAND = 'Pure Heart Event Live Management Studio';
const SESSION_COOKIE = 'cp_session';
const SESSION_HOURS = 12;
const PBKDF2_ITERATIONS = 100000; // the most Workers allow
const FAILS_PER_IP = 5, FAILS_PER_IP_TTL = 15 * 60; // 5 wrong PINs from one address → 15 min wait
const FAILS_ALL = 30, FAILS_ALL_TTL = 60 * 60; // 30 wrong PINs in total → 1 hour wait for everyone
const AZURE_API = '2024-07-01';
const AUTO_OFF_MINUTES = 60; // D-103: idle this long → the PC is turned off
const STARTS_SOON_MINUTES = 120; // an event starting within 2 hours keeps the PC on
const PAGE_SEEN_MINUTES = 30; // D-105: the control page open in the last 30 minutes keeps the PC on
const PAGE_SEEN_EVERY = 5 * 60000; // ... remembered at most every 5 minutes (KV writes are limited)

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
  // D-103 (review): replaces Azure's fixed daily auto-shutdown, which could end an event running late.
  async scheduled(controller, env, ctx) {
    ctx.waitUntil(autoOff(env, controller.scheduledTime).catch((err) => console.log('auto-off error', err && err.stack || String(err))));
  },
};

// ---------------------------------------------------------------- auto-off (D-103)

/**
 * Turns the PC off once it has been idle for AUTO_OFF_MINUTES: running, nothing live or paused, no event starting
 * within 2 hours (or planned to be running now), no phone camera connected and the control page not open in the last
 * 30 minutes (D-105: a rehearsal or camera test for a later event). Each check that finds it busy starts the wait over,
 * so a late event, a test before an event or a busy evening is never cut. EventStudio not answering counts as idle (closed, or
 * the PC still starting): it can't be serving guests then, and that is when the PC most often gets forgotten.
 * Returns what it did, for the log and the tests.
 */
async function autoOff(env, now = Date.now()) {
  const minutes = env.AUTO_OFF_MINUTES === undefined || env.AUTO_OFF_MINUTES === '' ? AUTO_OFF_MINUTES : Number(env.AUTO_OFF_MINUTES);
  if (!(minutes > 0)) return 'disabled';
  const view = await azure(env, 'GET', '/instanceView');
  const power = ((view.statuses || []).map((s) => s.code || '').find((c) => c.startsWith('PowerState/')) || '').slice('PowerState/'.length);
  if (power !== 'running') {
    await env.CONTROL.delete('idle-since');
    return 'not running';
  }
  const studio = await studioStatus(env, null); // no page address: the PC keeps the one the page last sent
  // An EventStudio older than 0.18.4 doesn't say when the next event starts: while it answers, never turn off (someone
  // may be setting up for an event that isn't live yet).
  const pageSeen = Number(await env.CONTROL.get('page-seen')) || 0;
  const busy = now - pageSeen < PAGE_SEEN_MINUTES * 60000 ||
    (studio && (studio.onAir || studio.cameraConnected || !('nextStartsAt' in studio) || startsSoon(studio.nextStartsAt, now) ||
      updating(studio)));
  if (busy) {
    await env.CONTROL.delete('idle-since');
    return 'busy';
  }
  const since = Number(await env.CONTROL.get('idle-since')) || 0;
  if (!since) {
    await env.CONTROL.put('idle-since', String(now));
    return 'idle';
  }
  if (now - since < minutes * 60000) return 'idle';
  console.log(`auto-off: the PC was idle for ${Math.round((now - since) / 60000)} min; turning it off`);
  await azure(env, 'POST', '/deallocate');
  await env.CONTROL.delete('idle-since');
  return 'turned off';
}

/** D-105: the signed-in page asks for the status every 4–20 s while it is in front; remember that, at most every 5 min. */
async function notePageSeen(env, now = Date.now()) {
  const seen = Number(await env.CONTROL.get('page-seen')) || 0;
  if (now - seen >= PAGE_SEEN_EVERY) await env.CONTROL.put('page-seen', String(now), { expirationTtl: PAGE_SEEN_MINUTES * 60 + 600 });
}

/** D-139: EventStudio is downloading or installing an update (it closes for about a minute while installing). */
function updating(studio) {
  return !!(studio.update && (studio.update.state === 'downloading' || studio.update.state === 'installing'));
}

function startsSoon(nextStartsAt, now) {
  const at = Date.parse(nextStartsAt || '');
  return Number.isFinite(at) && at - now < STARTS_SOON_MINUTES * 60000;
}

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
  if (path === '/api/status' && method === 'GET') {
    await notePageSeen(env);
    return json(await status(env, url));
  }
  if (path === '/api/vm/start' && method === 'POST') {
    await azure(env, 'POST', '/start');
    return json({ ok: true });
  }
  if (path === '/api/vm/stop' && method === 'POST') {
    const body = await readJson(request) || {};
    const studio = await studioStatus(env, url);
    if (studio && studio.onAir && body.force !== true)
      return json({ error: `"${studio.onAir.title}" is live. Turning off ends it for guests.`, onAir: studio.onAir }, 409);
    await azure(env, 'POST', '/deallocate');
    return json({ ok: true });
  }

  // D-139: Update now. EventStudio refuses (409, with why) while live or with a phone camera connected.
  if (path === '/api/update' && method === 'POST') return relay(env, url, 'POST', '/control/update', {});

  // ---- events: passed to EventStudio on the PC (D-092) ----
  if (path === '/api/events' && method === 'GET') return relay(env, url, 'GET', '/control/events');
  if (path === '/api/events' && method === 'POST') {
    const b = await readJson(request);
    if (!b || typeof b.title !== 'string') return json({ error: 'Give the event a title.' }, 400);
    return relay(env, url, 'POST', '/control/events', {
      title: b.title.slice(0, 200), type: typeof b.type === 'string' ? b.type.slice(0, 20) : 'Other',
      startsAt: typeof b.startsAt === 'string' ? b.startsAt.slice(0, 40) : null,
      durationMin: Number.isFinite(b.durationMin) ? b.durationMin : 180,
      pin: typeof b.pin === 'string' && b.pin ? b.pin.slice(0, 8) : null,
    });
  }
  const m = /^\/api\/events\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\/(pin|camera-link)$/.exec(path);
  if (m && method === 'POST') {
    if (m[2] === 'pin') {
      const b = await readJson(request) || {};
      return relay(env, url, 'POST', `/control/events/${m[1]}/pin`, { pin: typeof b.pin === 'string' && b.pin ? b.pin.slice(0, 8) : null });
    }
    return relay(env, url, 'POST', `/control/events/${m[1]}/camera-link`, {});
  }
  return json({ error: 'Not found.' }, 404);
}

// ---------------------------------------------------------------- sign-in

async function login(request, env, url) {
  const ip = request.headers.get('CF-Connecting-IP') || 'unknown';
  const record = await env.CONTROL.get('pin', 'json');
  if (!record) return json({ error: 'No PIN set yet. In EventStudio: Settings → Control page → Set PIN.' }, 409);
  // D-125: the try is counted BEFORE the PIN is checked, in one step, so guesses sent at the same moment all count;
  // the counters belong to this PIN (its gen), so a new PIN set in EventStudio starts with none (D-124).
  const guard = signInGuard(env);
  const begun = await guard.begin(ip, record.gen);
  if (begun.locked) return json({ error: `Too many wrong PINs. ${waitText(begun.waitS)}, or set a new PIN in EventStudio.` }, 429);

  const body = await readJson(request);
  const pin = body && typeof body.pin === 'string' ? body.pin.trim() : '';
  const ok = /^[0-9]{6,8}$/.test(pin) && equal(await pinHash(pin, unb64url(record.salt)), unb64url(record.hash));
  if (!ok) {
    const left = FAILS_PER_IP - begun.ipFails;
    return json({ error: !begun.waitS && left > 0 ? `Wrong PIN. ${left} ${left === 1 ? 'try' : 'tries'} left.` : `Wrong PIN. ${waitText(begun.waitS)}.` }, 401);
  }
  await guard.succeeded(ip, record.gen);
  const expires = Math.floor(Date.now() / 1000) + SESSION_HOURS * 3600;
  const payload = b64url(new TextEncoder().encode(JSON.stringify({ exp: expires, gen: record.gen })));
  const token = payload + '.' + b64url(await hmac(env, payload));
  return json({ ok: true }, 200, { 'Set-Cookie': cookie(token, SESSION_HOURS * 3600) });
}

/**
 * D-125: wrong-PIN counting. With the SIGN_IN binding (Durable Object SignInGuard) every try is counted exactly; without
 * it (the Worker deployed before the binding was added) KV is used as before, with the counters per PIN (D-124).
 * begin(ip, gen) → { locked, ipFails, waitS } counts the try (ipFails includes it); waitS: seconds until this address
 * may try again (0: it may), the per-address or the overall wait, whichever is longer. succeeded(ip, gen) takes it back.
 */
function signInGuard(env) {
  if (env.SIGN_IN) {
    const stub = env.SIGN_IN.get(env.SIGN_IN.idFromName('sign-in'));
    const ask = async (op, ip, gen) => (await stub.fetch('https://guard/' + op, { method: 'POST', body: JSON.stringify({ ip, gen }) })).json();
    return { begin: (ip, gen) => ask('begin', ip, gen), succeeded: (ip, gen) => ask('succeeded', ip, gen) };
  }
  const ipKey = (ip, gen) => `fail:${gen}:ip:${ip}`, allKey = (gen) => `fail:${gen}:all`;
  return {
    async begin(ip, gen) {
      // KV can't say when a key expires: the full wait is given (each wrong try restarts it).
      const [ipFails, allFails] = await Promise.all([count(env, ipKey(ip, gen)), count(env, allKey(gen))]);
      if (ipFails >= FAILS_PER_IP || allFails >= FAILS_ALL) return { locked: true, ipFails, waitS: lockWait(ipFails, allFails, FAILS_PER_IP_TTL, FAILS_ALL_TTL) };
      await Promise.all([
        env.CONTROL.put(ipKey(ip, gen), String(ipFails + 1), { expirationTtl: FAILS_PER_IP_TTL }),
        env.CONTROL.put(allKey(gen), String(allFails + 1), { expirationTtl: FAILS_ALL_TTL }),
      ]);
      return { locked: false, ipFails: ipFails + 1, waitS: lockWait(ipFails + 1, allFails + 1, FAILS_PER_IP_TTL, FAILS_ALL_TTL) };
    },
    async succeeded(ip, gen) {
      const allFails = await count(env, allKey(gen));
      await env.CONTROL.delete(ipKey(ip, gen));
      if (allFails > 0) await env.CONTROL.put(allKey(gen), String(allFails - 1), { expirationTtl: FAILS_ALL_TTL });
      return { ok: true };
    },
  };
}

/**
 * D-125: one Durable Object for the control page's wrong-PIN counters. A Durable Object handles one request at a time
 * and its storage calls don't let another request in between, so "read, check, add one" can't be split by a guess sent
 * at the same moment (KV can't do this, review 2026-12-16 item 2). Counters: per address (5 → wait 15 min from the
 * last one) and in total (30 → 1 hour), for the current PIN only; a new PIN (new gen) clears them.
 */
export class SignInGuard {
  constructor(ctx, env) { this.ctx = ctx; this.storage = ctx.storage; this.env = env; }
  now() { return Date.now(); }

  async fetch(request) {
    const op = new URL(request.url).pathname.slice(1);
    const body = await request.json().catch(() => ({}));
    const ip = String(body && body.ip || 'unknown').slice(0, 64), gen = String(body && body.gen || '');
    if ((await this.storage.get('gen')) !== gen) {
      await this.storage.deleteAll();
      await this.storage.put('gen', gen);
    }
    const now = this.now();
    const read = async (key) => {
      const c = await this.storage.get(key);
      return c && c.until > now ? c : { n: 0, until: 0 };
    };
    const ipC = await read('ip:' + ip), allC = await read('all');
    if (op === 'begin') {
      const left = (c) => Math.ceil((c.until - now) / 1000);
      if (ipC.n >= FAILS_PER_IP || allC.n >= FAILS_ALL) return Response.json({ locked: true, ipFails: ipC.n, waitS: lockWait(ipC.n, allC.n, left(ipC), left(allC)) });
      await this.storage.put({
        ['ip:' + ip]: { n: ipC.n + 1, until: now + FAILS_PER_IP_TTL * 1000 },
        all: { n: allC.n + 1, until: now + FAILS_ALL_TTL * 1000 },
      });
      await this.tidy(now);
      return Response.json({ locked: false, ipFails: ipC.n + 1, waitS: lockWait(ipC.n + 1, allC.n + 1, FAILS_PER_IP_TTL, FAILS_ALL_TTL) });
    }
    if (op === 'succeeded') {
      await this.storage.delete('ip:' + ip);
      if (allC.n > 0) await this.storage.put('all', { n: allC.n - 1, until: allC.until });
      return Response.json({ ok: true });
    }
    return new Response('Not found', { status: 404 });
  }

  /** Drops expired per-address counters now and then, so storage doesn't grow. */
  async tidy(now) {
    if (now - ((await this.storage.get('tidied')) || 0) < 3600000) return;
    const all = await this.storage.list({ prefix: 'ip:' });
    const gone = [...all].filter(([, c]) => !(c && c.until > now)).map(([k]) => k);
    if (gone.length) await this.storage.delete(gone.slice(0, 128));
    await this.storage.put('tidied', now);
  }
}

/** Seconds until an address with these counts may try again: the longer of the waits that apply (0: none). */
function lockWait(ipFails, allFails, ipLeftS, allLeftS) {
  return Math.max(ipFails >= FAILS_PER_IP ? ipLeftS : 0, allFails >= FAILS_ALL ? allLeftS : 0, 0);
}

/** "Wait 15 minutes", "Wait 1 hour", "Wait 1 minute": the real wait, rounded up to the minute (D-135). */
function waitText(seconds) {
  const m = Math.max(1, Math.ceil((seconds || 0) / 60));
  return m === 60 ? 'Wait 1 hour' : `Wait ${m} ${m === 1 ? 'minute' : 'minutes'}`;
}

// ---------------------------------------------------------------- sessions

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

async function status(env, url) {
  const view = await azure(env, 'GET', '/instanceView');
  const codes = (view.statuses || []).map((s) => s.code || '');
  const power = (codes.find((c) => c.startsWith('PowerState/')) || 'PowerState/unknown').slice('PowerState/'.length);
  let studio = null;
  if (power === 'running') studio = await studioStatus(env, url);
  const phase =
    power === 'running' ? (studio ? 'ready' : 'waiting')
      : power === 'starting' ? 'starting'
        : power === 'stopping' || power === 'deallocating' ? 'stopping'
          : power === 'deallocated' || power === 'stopped' ? 'off' : 'unknown';
  return { phase, power, studio, checkedAt: new Date().toISOString() };
}

async function studioStatus(env, url) {
  const r = await studioFetch(env, url, 'GET', '/control/status');
  if (!r || !r.ok) return null;
  try { return await r.json(); } catch { return null; }
}

async function studioFetch(env, url, method, path, body) {
  try {
    const headers = { Authorization: 'Bearer ' + env.CONTROL_KEY };
    if (url) headers['X-Control-Home'] = url.origin;
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    return await fetch(new URL(path, env.STUDIO_URL), {
      method, headers, body: body === undefined ? undefined : JSON.stringify(body), signal: AbortSignal.timeout(10000),
    });
  } catch {
    return null; // PC off, starting, or EventStudio not running yet
  }
}

/** Passes a request to EventStudio and its answer (JSON, status) back to the page. */
async function relay(env, url, method, path, body) {
  const r = await studioFetch(env, url, method, path, body);
  if (!r) return json({ error: 'EventStudio is not answering. Check the Studio tab: it must show Ready.' }, 503);
  if (r.status === 401) return json({ error: 'EventStudio refused the control key. Set CONTROL_KEY again from Settings → Control page.' }, 502);
  // An unknown route on an older EventStudio answers 404 with no JSON.
  const data = await r.json().catch(() => ({ error: r.status === 404
    ? 'Update EventStudio on the PC to 0.17.0 or later to manage events here.'
    : 'Unexpected answer from EventStudio (' + r.status + ').' }));
  return json(data, r.status);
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
    "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; manifest-src 'self'; " +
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

// D-138: the guided tour of the control page. Plain data and rules, no page: the page script (SCRIPT) carries this
// function's source as is, and the tests call it directly. Each step reads a snapshot of what the page shows now:
//   s = { view: 'loading'|'login'|'main', tab: 'studio'|'events', phase, onAir, events (count), sheet (open sheet id
//         or ''), added (events made since the step began) }
// A step: id, tab (switched to when the step opens), target (CSS selector, '' = no highlight), title, text, act (what
// Next does besides moving on), and three rules: skip (does not apply now), wait (Next waits for something to happen),
// done (it happened: move on by itself).
function controlTour() {
  'use strict';
  var main = function (s) { return s.view !== 'main'; };
  var ready = function (s) { return s.phase === 'ready'; };
  var on = function (s) { return s.phase === 'starting' || s.phase === 'waiting' || s.phase === 'ready'; };
  var STEPS = [
    { id: 'welcome', target: '', title: 'Welcome! Let\'s get you live',
      text: function () {
        return 'This guide follows what is happening right now and shows the next thing to tap. You can tap the ' +
          'highlighted buttons yourself while it is open. Have these ready: the filming phone charged (or on a power ' +
          'bank), a tripod or stand, and good internet where you film (venue Wi-Fi or strong 4G/5G).';
      } },
    { id: 'signin', target: '#pin', title: 'Sign in', skip: function (s) { return s.view === 'main'; },
      wait: function (s) { return s.view !== 'main'; }, done: function (s) { return s.view === 'main'; },
      text: function () { return 'Type the control PIN (6–8 digits) and tap Sign in. It is set in EventStudio: Settings → Control page.'; } },
    { id: 'status', tab: 'studio', target: '#status-card', title: 'The Studio PC', skip: main,
      text: function () {
        return 'EventStudio runs on a computer in the cloud (Azure). This card says what it is doing, and the bar under it ' +
          'moves along: Off → Turning on → Studio starting → Ready.';
      } },
    { id: 'checks', tab: 'studio', target: '.checks', title: 'The three lights', skip: main,
      text: function () {
        return 'Azure PC: is the computer on. EventStudio: is the app open. On air: which event is live. ' +
          'Green is good, blinking amber means busy, red means live.';
      } },
    { id: 'power-on', tab: 'studio', target: '#power', title: 'Turn on the Studio PC',
      skip: function (s) { return main(s) || on(s); },
      wait: function (s) { return !on(s); }, done: on,
      text: function (s) {
        if (s.phase === 'stopping') return 'It is turning off right now. Wait until it says Off, then tap Turn on.';
        if (s.phase !== 'off') return 'Checking the PC…';
        return 'The PC is off. Tap Turn on. It costs money only while it is on, and it turns itself off after about an ' +
          'hour with nothing to do (nothing live, no event in the next 2 hours, this page closed).';
      } },
    { id: 'starting', tab: 'studio', target: '#status-card', title: 'Wait for Ready',
      skip: function (s) { return main(s) || ready(s); }, wait: function (s) { return !ready(s); }, done: ready,
      text: function (s) {
        if (s.phase === 'starting') return 'Windows is starting. This usually takes 1–2 minutes. Keep this page open: it updates by itself.';
        if (s.phase === 'waiting') return 'The PC is on. EventStudio is opening, about a minute more.';
        return 'Waiting for the PC to be turned on (step back to Turn on).';
      } },
    { id: 'manage', tab: 'studio', target: '#go-events', title: 'Open Manage events', act: 'events', skip: main,
      wait: function (s) { return !ready(s); }, done: function (s) { return s.tab === 'events'; },
      text: function (s) {
        return ready(s) ? 'The Studio is Ready, so Manage events is unlocked. Tap it (or Next) to see your events.'
          : 'Manage events unlocks when the Studio shows Ready.';
      } },
    { id: 'new', tab: 'events', title: 'Create the event', skip: main,
      wait: function (s) { return !ready(s); }, done: function (s) { return s.added > 0; },
      target: function (s) { return s.sheet === 'sheet-new' ? '#sheet-new .sheet-card' : '#new-event'; },
      text: function (s) {
        if (!ready(s)) return 'Events unlock once the Studio is Ready.';
        if (s.sheet === 'sheet-new') {
          return 'Title: guests see it. Type and Hours: what it is and how long it runs. Starts: date and time. ' +
            'Guest PIN (optional, 4–8 digits): guests must type it to watch. Then tap Create.';
        }
        return 'Tap ＋ New event to make one. Is your event already in the list? Tap Next.';
      } },
    { id: 'link', tab: 'events', target: '.event .copy-link', title: 'The guest link', skip: function (s) { return main(s) || !s.events; },
      text: function () {
        return 'This is the link guests open to watch. Tap it to copy, then send it by WhatsApp, SMS or email. ' +
          'No app needed: it opens in any browser.';
      } },
    { id: 'share', tab: 'events', target: '.event .event-actions', title: 'Share and PIN', skip: function (s) { return main(s) || !s.events; },
      text: function () {
        return '↗ Share link sends the link (with the PIN, if set) straight from this phone. ✱ PIN sets, changes or ' +
          'removes the guest PIN; guests already watching must type the new one.';
      } },
    { id: 'camera', tab: 'events', target: '.event .this-phone', title: 'Choose the camera', skip: function (s) { return main(s) || !s.events; },
      text: function () {
        return 'Filming with the phone in your hand? Tap Use this phone as the camera: the camera page opens with its ' +
          'own step-by-step guide. Filming with another phone or tablet? Tap ⇄ Another device and scan the QR code ' +
          'with it (it works once, for 10 minutes).';
      } },
    { id: 'backup', tab: 'events', target: '.event .other-device', title: 'Optional: a backup camera', skip: function (s) { return main(s) || !s.events; },
      text: function () {
        return 'A second phone can stand by. Tap ⇄ Another device again, scan it with the second phone, and choose ' +
          'Backup camera in its Controls. It goes on air by itself if the main phone stops sending.';
      } },
    { id: 'live', tab: 'studio', target: '.checks', title: 'While you are live', skip: main,
      text: function (s) {
        return (s.onAir ? 'You are live now. ' : '') + 'During the event, On air shows the live event and a red LIVE ' +
          'badge appears at the top. You can close this page: the event keeps going.';
      } },
    { id: 'finish', tab: 'studio', target: '#power', title: 'After the event', skip: main,
      text: function () {
        return 'First tap End event on the camera page. Then come back here and tap Turn off, so the PC stops costing ' +
          'money. On a shared phone, tap ⏻ at the top to sign out. Open this guide again any time with ? at the top.';
      } }
  ];

  function val(x, s) { return typeof x === 'function' ? x(s) : x; }
  // The step as the page shows it now.
  function view(i, s) {
    var st = STEPS[i];
    if (!st) return null;
    return {
      id: st.id, index: i, count: STEPS.length, tab: st.tab || '', act: st.act || '', target: val(st.target, s) || '',
      title: st.title, text: st.text(s), wait: !!(st.wait && st.wait(s)), done: !!(st.done && st.done(s)),
      last: next(i, s, 1) < 0
    };
  }
  // The next step that applies, from i in direction dir (1 forward, -1 back); -1 when there is none.
  function next(i, s, dir) {
    for (var j = i + dir; j >= 0 && j < STEPS.length; j += dir) if (!(STEPS[j].skip && STEPS[j].skip(s))) return j;
    return -1;
  }
  return { STEPS: STEPS, view: view, next: next };
}

const PAGE = `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
  <meta name="robots" content="noindex, nofollow">
  <meta name="theme-color" content="#07081a">
  <meta name="apple-mobile-web-app-capable" content="yes">
  <meta name="apple-mobile-web-app-status-bar-style" content="black-translucent">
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
    <span id="live-badge" class="live-badge" hidden><span class="live-dot" aria-hidden="true"></span>LIVE</span>
    <button id="tour-btn" type="button" class="icon-btn tour-btn" hidden aria-label="Guided tour" title="Guided tour">?</button>
    <button id="signout" type="button" class="icon-btn" hidden aria-label="Sign out" title="Sign out">⏻</button>
  </header>

  <main>
    <section id="view-loading" class="view center"><div class="spinner" aria-hidden="true"></div></section>

    <!-- sign in -->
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
        <p class="hint">New here? Tap <b>?</b> at the top for a guided tour.</p>
      </div>
    </section>

    <!-- tab: studio -->
    <section id="view-studio" class="view tabview" hidden>
      <div class="glass status-card" id="status-card" data-phase="unknown">
        <div class="orb" aria-hidden="true"><span class="orb-core"></span></div>
        <div class="status-text">
          <p class="eyebrow">Studio</p>
          <h2 id="phase-title">Checking…</h2>
          <p id="phase-text" class="muted"></p>
        </div>
      </div>

      <ol class="steps" aria-label="Progress">
        <li>Off</li><li>Turning on</li><li>Studio starting</li><li>Ready</li>
      </ol>

      <ul class="glass checks" aria-label="Status">
        <li><span class="dot" id="vm-dot"></span><span class="check-name">Azure PC</span><span class="check-val" id="vm-val">…</span></li>
        <li><span class="dot" id="app-dot"></span><span class="check-name">EventStudio</span><span class="check-val" id="app-val">…</span></li>
        <li><span class="dot" id="air-dot"></span><span class="check-name">On air</span><span class="check-val" id="air-val">…</span></li>
      </ul>

      <div id="update-box" class="glass update-box" hidden>
        <p id="update-text"></p>
        <button id="update-now" class="btn ghost small" type="button">Update now</button>
      </div>

      <button id="go-events" class="btn primary wide big" type="button" disabled>
        <span class="btn-title">Manage events</span>
        <span class="btn-sub">Create · camera · guest links · PINs</span>
      </button>
      <button id="power" class="btn power wide" type="button" disabled>Turn on</button>
      <p id="message" class="message" role="status"></p>
      <p id="checked" class="hint"></p>
      <button id="tour-open" class="btn ghost wide tour-open" type="button">? Guided tour: step by step, from Turn on to live</button>
    </section>

    <!-- tab: events -->
    <section id="view-events" class="view tabview" hidden>
      <div class="events-head">
        <h2>Events</h2>
        <button id="new-event" class="btn primary small" type="button">＋ New event</button>
      </div>
      <div id="events-locked" class="glass empty" hidden>
        <p class="empty-title">EventStudio isn't running</p>
        <p class="muted">Turn on the Studio first. Events appear here once it shows Ready.</p>
        <button id="locked-studio" class="btn ghost" type="button">Go to Studio</button>
      </div>
      <div id="events-empty" class="glass empty" hidden>
        <p class="empty-title">No upcoming events</p>
        <p class="muted">Create one to get a guest link and use a phone as the camera.</p>
      </div>
      <ul id="events" class="events"></ul>
      <p id="events-msg" class="message" role="status"></p>
    </section>
  </main>

  <nav id="tabbar" class="tabbar" hidden>
    <button id="tab-studio" type="button" class="tab active"><span class="tab-icon" aria-hidden="true">◉</span>Studio</button>
    <button id="tab-events" type="button" class="tab"><span class="tab-icon" aria-hidden="true">▦</span>Events</button>
  </nav>

  <template id="event-tpl">
    <li class="glass event">
      <div class="event-head"><strong class="event-title"></strong><span class="pill event-state"></span></div>
      <p class="event-when muted"></p>
      <button type="button" class="linkrow copy-link"><span class="link-text"></span><span class="link-act">Copy</span></button>
      <p class="event-pin"></p>
      <button type="button" class="btn go wide this-phone">◉ Use this phone as the camera</button>
      <div class="event-actions">
        <button type="button" class="btn ghost small other-device">⇄ Another device</button>
        <button type="button" class="btn ghost small share">↗ Share link</button>
        <button type="button" class="btn ghost small pin-edit">✱ PIN</button>
      </div>
    </li>
  </template>

  <!-- sheets -->
  <div id="sheet-update" class="sheet" hidden role="dialog" aria-modal="true" aria-labelledby="update-title">
    <div class="sheet-card">
      <h2 id="update-title">Update EventStudio?</h2>
      <p id="update-sheet-text" class="muted"></p>
      <div class="row">
        <button class="btn ghost" type="button" data-close>Not now</button>
        <button id="update-yes" class="btn primary" type="button">Update now</button>
      </div>
    </div>
  </div>

  <div id="sheet-confirm" class="sheet" hidden role="dialog" aria-modal="true" aria-labelledby="confirm-title">
    <div class="sheet-card">
      <h2 id="confirm-title">Turn off the Studio PC?</h2>
      <p id="confirm-text" class="muted"></p>
      <div class="row">
        <button class="btn ghost" type="button" data-close>Keep it on</button>
        <button id="confirm-yes" class="btn danger" type="button">Turn off</button>
      </div>
    </div>
  </div>

  <div id="sheet-new" class="sheet" hidden role="dialog" aria-modal="true" aria-labelledby="new-title">
    <form id="new-form" class="sheet-card form" autocomplete="off">
      <h2 id="new-title">New event</h2>
      <label>Title <input id="f-title" maxlength="200" required placeholder="e.g. Asha's 1st birthday"></label>
      <div class="two">
        <label>Type
          <select id="f-type">
            <option>Birthday</option><option>Wedding</option><option>Anniversary</option><option>Corporate</option><option selected>Other</option>
          </select>
        </label>
        <label>Hours <input id="f-hours" type="number" min="1" max="24" value="3"></label>
      </div>
      <label>Starts <input id="f-start" type="datetime-local"></label>
      <label>Guest PIN (optional) <input id="f-pin" inputmode="numeric" pattern="[0-9]{4,8}" maxlength="8" placeholder="4–8 digits"></label>
      <p id="new-error" class="error" hidden></p>
      <div class="row">
        <button class="btn ghost" type="button" data-close>Cancel</button>
        <button id="new-save" class="btn primary" type="submit">Create</button>
      </div>
    </form>
  </div>

  <div id="sheet-camera" class="sheet" hidden role="dialog" aria-modal="true" aria-labelledby="cam-title">
    <div class="sheet-card">
      <h2 id="cam-title">Camera on another device</h2>
      <p id="cam-event" class="muted"></p>
      <img id="cam-qr" class="qr" alt="QR code of the camera link">
      <button type="button" class="linkrow" id="cam-copy"><span class="link-text" id="cam-link"></span><span class="link-act">Copy</span></button>
      <p id="cam-note" class="hint"></p>
      <div class="row">
        <button id="cam-share" class="btn primary" type="button">Share link</button>
        <button class="btn ghost" type="button" data-close>Done</button>
      </div>
    </div>
  </div>

  <div id="sheet-pin" class="sheet" hidden role="dialog" aria-modal="true" aria-labelledby="pin-title">
    <form id="pin-form" class="sheet-card form" autocomplete="off">
      <h2 id="pin-title">Guest link PIN</h2>
      <p id="pin-event" class="muted"></p>
      <label>New PIN <input id="pin-value" inputmode="numeric" pattern="[0-9]{4,8}" maxlength="8" placeholder="4–8 digits"></label>
      <p class="hint">Guests who already opened the page must enter the new PIN.</p>
      <p id="pin-error" class="error" hidden></p>
      <div class="row">
        <button id="pin-remove" class="btn ghost" type="button">Remove PIN</button>
        <button id="pin-save" class="btn primary" type="submit">Save PIN</button>
      </div>
    </form>
  </div>

  <!-- D-138: guided tour. The ring highlights what to tap next; taps go through it to the page. -->
  <div id="tour-spot" class="tour-spot" hidden aria-hidden="true"></div>
  <section id="tour-card" class="tour-card" hidden role="dialog" aria-labelledby="tour-title" aria-describedby="tour-text">
    <p id="tour-count" class="eyebrow"></p>
    <h2 id="tour-title"></h2>
    <p id="tour-text" aria-live="polite"></p>
    <div class="tour-actions">
      <button id="tour-close" type="button" class="btn ghost small">Close</button>
      <button id="tour-back" type="button" class="btn ghost small">Back</button>
      <button id="tour-next" type="button" class="btn primary small">Next</button>
    </div>
  </section>

  <div id="toast" class="toast" role="status" hidden></div>
  <script src="/app.js"></script>
</body>
</html>
`;

const SCRIPT = `(function () {
  'use strict';
  var $ = function (id) { return document.getElementById(id); };
  var phase = 'unknown', studio = null, power = '', busy = false, timer = 0, pending = null, tab = 'studio', events = [];
  var update = null, updatingNow = false; // D-139

  var TEXT = {
    off: ['Off', 'The Studio PC is off. Nothing is charged for computing time.'],
    starting: ['Turning on…', 'Windows is starting. Usually 1–2 minutes.'],
    waiting: ['Studio starting…', 'The PC is on. Waiting for EventStudio to open.'],
    ready: ['Ready', 'EventStudio is open and running.'],
    stopping: ['Turning off…', 'Shutting down and releasing the PC.'],
    unknown: ['Checking…', '']
  };

  // ---------------------------------------------------------------- helpers
  function api(method, path, body) {
    var opts = { method: method, credentials: 'same-origin', headers: {} };
    if (body !== undefined) { opts.headers['Content-Type'] = 'application/json'; opts.body = JSON.stringify(body); }
    return fetch(path, opts).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (d) {
        if (r.status === 401 && path !== '/api/login') { show('login'); throw new Error(d.error || 'Sign in again.'); }
        if (!r.ok) { var e = new Error(d.error || ('Request failed (' + r.status + ')')); e.status = r.status; e.data = d; throw e; }
        return d;
      });
    }, function () { throw new Error('No connection. Check your internet and try again.'); });
  }

  var toastTimer = 0;
  function toast(text) {
    var t = $('toast');
    t.textContent = text; t.hidden = false; t.className = 'toast show';
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { t.className = 'toast'; setTimeout(function () { t.hidden = true; }, 250); }, 2600);
  }

  function say(id, text, kind) { $(id).textContent = text || ''; $(id).className = 'message' + (kind ? ' ' + kind : ''); }

  function copy(text, what) {
    if (navigator.clipboard && navigator.clipboard.writeText)
      return navigator.clipboard.writeText(text).then(function () { toast(what + ' copied'); }, function () { toast('Press and hold to copy'); });
    toast('Press and hold to copy');
  }

  function share(title, text, url) {
    if (navigator.share) return navigator.share({ title: title, text: text, url: url }).catch(function () { /* cancelled */ });
    copy(text + ' ' + url, 'Link');
  }

  function openSheet(id) { $(id).hidden = false; document.body.classList.add('sheet-open'); }
  function closeSheets() {
    Array.prototype.forEach.call(document.querySelectorAll('.sheet'), function (s) { s.hidden = true; });
    document.body.classList.remove('sheet-open');
  }
  Array.prototype.forEach.call(document.querySelectorAll('[data-close]'), function (b) { b.addEventListener('click', closeSheets); });
  Array.prototype.forEach.call(document.querySelectorAll('.sheet'), function (s) {
    s.addEventListener('click', function (ev) { if (ev.target === s) closeSheets(); });
  });
  document.addEventListener('keydown', function (ev) { if (ev.key === 'Escape') closeSheets(); });

  // ---------------------------------------------------------------- views and tabs
  function show(view) {
    $('view-loading').hidden = view !== 'loading';
    $('view-login').hidden = view !== 'login';
    var main = view === 'main';
    $('tabbar').hidden = !main;
    $('signout').hidden = !main;
    $('view-studio').hidden = !(main && tab === 'studio');
    $('view-events').hidden = !(main && tab === 'events');
    if (view === 'login') { clearTimeout(timer); setTimeout(function () { $('pin').focus(); }, 50); }
  }

  function setTab(t) {
    tab = t;
    $('tab-studio').className = 'tab' + (t === 'studio' ? ' active' : '');
    $('tab-events').className = 'tab' + (t === 'events' ? ' active' : '');
    show('main');
    window.scrollTo(0, 0);
    if (t === 'events') loadEvents();
  }
  $('tab-studio').addEventListener('click', function () { setTab('studio'); });
  $('tab-events').addEventListener('click', function () { setTab('events'); });
  $('go-events').addEventListener('click', function () { setTab('events'); });
  $('locked-studio').addEventListener('click', function () { setTab('studio'); });

  // ---------------------------------------------------------------- studio tab
  function check(dot, val, kind, text) { $(dot).className = 'dot ' + kind; $(val).textContent = text; }

  function render(s) {
    // Right after Turn on/off, Azure still reports the old state for a few seconds: show the new one meanwhile.
    if (pending && (s.phase !== pending.from || Date.now() > pending.deadline)) pending = null;
    phase = pending ? pending.shown : s.phase;
    studio = s.studio;
    if (s.power) power = s.power;
    var t = TEXT[phase] || TEXT.unknown;
    $('status-card').setAttribute('data-phase', phase);
    $('phase-title').textContent = t[0];
    $('phase-text').textContent = t[1];
    var at = ['off', 'starting', 'waiting', 'ready'].indexOf(phase);
    Array.prototype.forEach.call(document.querySelectorAll('.steps li'), function (li, i) {
      li.className = at < 0 ? '' : i < at ? 'done' : i === at ? 'now' : '';
    });

    var vm = { off: ['off', 'Off'], starting: ['busy', 'Starting'], waiting: ['ok', 'On'], ready: ['ok', 'On'], stopping: ['busy', 'Turning off'] }[phase] || ['', '…'];
    check('vm-dot', 'vm-val', vm[0], vm[1]);
    if (phase === 'ready') check('app-dot', 'app-val', 'ok', 'Open and running' + (studio && studio.version ? ' · v' + studio.version : ''));
    else if (phase === 'waiting') check('app-dot', 'app-val', 'busy', 'Opening…');
    else check('app-dot', 'app-val', 'off', 'Not running');
    var live = studio && studio.onAir;
    if (live) check('air-dot', 'air-val', 'live', studio.onAir.title + (studio.onAir.state === 'paused' ? ' (paused)' : ''));
    else check('air-dot', 'air-val', 'off', phase === 'ready' ? 'Nothing live' : '—');
    $('live-badge').hidden = !live;

    var ready = phase === 'ready';
    renderUpdate(ready && studio && studio.update, live);
    $('go-events').disabled = !ready;
    $('new-event').disabled = !ready;
    $('events-locked').hidden = ready;
    if (!ready) { $('events').textContent = ''; $('events-empty').hidden = true; }

    var p = $('power');
    p.disabled = busy || phase === 'starting' || phase === 'stopping' || phase === 'unknown';
    p.textContent = phase === 'off' ? 'Turn on' : phase === 'starting' ? 'Turning on…' : phase === 'stopping' ? 'Turning off…' : 'Turn off';
    p.className = 'btn power wide ' + (phase === 'off' ? 'on' : 'off');
    if ((phase === 'ready' || phase === 'off') && !pending && $('message').className === 'message good') say('message', '');
    $('checked').textContent = 'Checked ' + new Date(s.checkedAt || Date.now()).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit', second: '2-digit' });
  }

  // D-139: a newer EventStudio, and Update now. Hidden when there is nothing to update (or an older EventStudio).
  function renderUpdate(u, live) {
    var show = !!u && (u.state === 'available' || u.state === 'downloading' || u.state === 'installing' ||
      (u.state === 'failed' && !!u.latest && u.latest !== u.current));
    $('update-box').hidden = !show;
    if (!show) return;
    $('update-text').textContent = u.state === 'available'
      ? 'EventStudio ' + u.latest + ' is available (the PC has ' + u.current + ').' : u.message;
    $('update-now').hidden = u.state === 'downloading' || u.state === 'installing';
    $('update-now').disabled = updatingNow || !!live;
    $('update-now').textContent = u.state === 'failed' ? 'Try again' : 'Update now';
    update = u;
  }

  $('update-now').addEventListener('click', function () {
    if (!update) return;
    $('update-sheet-text').textContent = 'EventStudio closes, installs ' + (update.latest ? 'version ' + update.latest : 'the new version') +
      ' and opens again, in a few minutes. Do it when no one is filming: it does not start while an event is live or a ' +
      'phone camera is connected.';
    openSheet('sheet-update');
  });

  $('update-yes').addEventListener('click', function () {
    closeSheets();
    updatingNow = true;
    $('update-now').disabled = true;
    say('message', 'Getting the update ready. The download can take a few minutes…');
    api('POST', '/api/update', {}).then(function (d) {
      updatingNow = false;
      say('message', (d.message || 'Updating.') + ' This page updates by itself.', 'good');
      clearTimeout(timer);
      timer = setTimeout(poll, 4000);
    }, function (e) {
      updatingNow = false;
      $('update-now').disabled = false;
      say('message', e.message, 'bad');
    });
  });

  function poll() {
    clearTimeout(timer);
    if (document.hidden || !$('view-login').hidden) return;
    api('GET', '/api/status').then(function (s) {
      var was = phase;
      render(s);
      if (phase === 'ready' && was !== 'ready' && tab === 'events') loadEvents();
      timer = setTimeout(poll, phase === 'off' || phase === 'ready' ? 20000 : 4000);
    }, function (err) {
      if ($('view-login').hidden) { say('message', err.message, 'bad'); timer = setTimeout(poll, 10000); }
    });
  }

  function powerAction(path, body, shown, done) {
    var from = phase;
    busy = true; render({ phase: phase, studio: studio });
    return api('POST', path, body).then(function () {
      say('message', done, 'good');
      busy = false; pending = null;
      render({ phase: shown, studio: shown === 'stopping' ? null : studio });
      pending = { from: from, shown: shown, deadline: Date.now() + 90000 };
      timer = setTimeout(poll, 4000);
    }, function (err) { busy = false; render({ phase: phase, studio: studio }); throw err; });
  }

  $('power').addEventListener('click', function () {
    if (phase === 'off') {
      powerAction('/api/vm/start', undefined, 'starting', 'Turning on. This page updates by itself.').catch(function (e) { say('message', e.message, 'bad'); });
      return;
    }
    var live = studio && studio.onAir;
    $('confirm-title').textContent = live ? '"' + studio.onAir.title + '" is live' : 'Turn off the Studio PC?';
    $('confirm-text').textContent = live
      ? 'Turning off now ends the stream for every guest. Only do this if the event is over.'
      : 'EventStudio closes and the PC is released, so it costs nothing while off. Turn it on again here any time.';
    $('confirm-yes').textContent = live ? 'Turn off anyway' : 'Turn off';
    openSheet('sheet-confirm');
  });

  $('confirm-yes').addEventListener('click', function () {
    closeSheets();
    powerAction('/api/vm/stop', { force: !!(studio && studio.onAir) }, 'stopping', 'Turning off.').catch(function (e) {
      if (e.status === 409 && e.data && e.data.onAir) { studio = { onAir: e.data.onAir }; $('power').click(); return; }
      say('message', e.message, 'bad');
    });
  });

  // ---------------------------------------------------------------- events tab
  function when(iso, minutes) {
    var d = new Date(iso);
    if (isNaN(d.getTime())) return '';
    var s = d.toLocaleString([], { weekday: 'short', day: 'numeric', month: 'short', hour: 'numeric', minute: '2-digit' });
    return minutes ? s + ' · ' + Math.round(minutes / 60 * 10) / 10 + ' h' : s;
  }

  function loadEvents() {
    if (phase !== 'ready') return Promise.resolve();
    say('events-msg', events.length ? '' : 'Loading events…');
    return api('GET', '/api/events').then(function (d) {
      events = d.events || [];
      renderEvents();
      say('events-msg', '');
    }, function (e) { say('events-msg', e.message, 'bad'); });
  }

  function renderEvents() {
    var list = $('events');
    list.textContent = '';
    $('events-empty').hidden = events.length > 0 || phase !== 'ready';
    events.forEach(function (e) {
      var li = $('event-tpl').content.firstElementChild.cloneNode(true);
      li.querySelector('.event-title').textContent = e.title;
      var pill = li.querySelector('.event-state');
      pill.textContent = { live: 'LIVE', paused: 'Paused', scheduled: 'Scheduled', draft: 'Draft' }[e.state] || e.state;
      pill.className = 'pill event-state ' + e.state;
      if (e.state === 'live' || e.state === 'paused') li.classList.add('on-air');
      li.querySelector('.event-when').textContent = when(e.startsAt, e.durationMin);
      var link = li.querySelector('.copy-link');
      if (e.guestUrl) {
        link.querySelector('.link-text').textContent = e.guestUrl.replace(/^https:[/][/]/, '');
        link.addEventListener('click', function () { copy(e.guestUrl, 'Guest link'); });
      } else link.hidden = true;
      var pin = li.querySelector('.event-pin');
      pin.textContent = e.pin ? 'Guest PIN ' + e.pin : 'No guest PIN';
      pin.className = 'event-pin' + (e.pin ? ' set' : '');
      li.querySelector('.this-phone').addEventListener('click', function (ev) { thisPhone(e, ev.currentTarget); });
      li.querySelector('.other-device').addEventListener('click', function (ev) { otherDevice(e, ev.currentTarget); });
      var sh = li.querySelector('.share');
      sh.hidden = !e.guestUrl;
      sh.addEventListener('click', function () {
        share(e.title, 'Watch "' + e.title + '" live' + (e.pin ? ' (PIN ' + e.pin + ')' : '') + ':', e.guestUrl);
      });
      var pe = li.querySelector('.pin-edit');
      pe.hidden = !e.guestUrl;
      pe.addEventListener('click', function () { openPin(e); });
      list.appendChild(li);
    });
  }

  function cameraLink(e) { return api('POST', '/api/events/' + encodeURIComponent(e.id) + '/camera-link', {}); }

  function thisPhone(e, button) {
    button.disabled = true;
    toast('Opening the camera…');
    cameraLink(e).then(function (d) { window.location.assign(d.url); }, function (err) {
      button.disabled = false; say('events-msg', err.message, 'bad');
    });
  }

  var camUrl = '', camTitle = '';
  function otherDevice(e, button) {
    button.disabled = true;
    cameraLink(e).then(function (d) {
      camUrl = d.url; camTitle = e.title;
      $('cam-event').textContent = '"' + e.title + '": scan or open this on the phone or tablet that will film.';
      $('cam-qr').src = d.qr;
      $('cam-link').textContent = d.url.replace(/^https:[/][/]/, '');
      $('cam-note').textContent = 'Works once, for ' + (d.minutes || 10) + ' minutes. Make a new one if it expires.';
      openSheet('sheet-camera');
    }, function (err) { say('events-msg', err.message, 'bad'); }).then(function () { button.disabled = false; });
  }
  $('cam-copy').addEventListener('click', function () { copy(camUrl, 'Camera link'); });
  $('cam-share').addEventListener('click', function () { share('Camera for ' + camTitle, 'Use your device as the camera for "' + camTitle + '":', camUrl); });

  // new event
  function defaultStart() {
    var d = new Date(Date.now() + 15 * 60000);
    d.setSeconds(0, 0);
    var pad = function (n) { return (n < 10 ? '0' : '') + n; };
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + 'T' + pad(d.getHours()) + ':' + pad(d.getMinutes());
  }
  $('new-event').addEventListener('click', function () {
    $('new-form').reset();
    $('f-start').value = defaultStart();
    $('new-error').hidden = true;
    openSheet('sheet-new');
    setTimeout(function () { $('f-title').focus(); }, 80);
  });
  $('new-form').addEventListener('submit', function (ev) {
    ev.preventDefault();
    var err = $('new-error');
    err.hidden = true;
    var pin = $('f-pin').value.trim();
    if (pin && !/^[0-9]{4,8}$/.test(pin)) { err.textContent = 'The guest PIN is 4–8 digits.'; err.hidden = false; return; }
    var start = $('f-start').value ? new Date($('f-start').value) : new Date();
    var hours = Math.min(24, Math.max(1, parseFloat($('f-hours').value) || 3));
    $('new-save').disabled = true;
    api('POST', '/api/events', {
      title: $('f-title').value.trim(), type: $('f-type').value,
      startsAt: isNaN(start.getTime()) ? null : start.toISOString(), durationMin: Math.round(hours * 60), pin: pin || null
    }).then(function (e) {
      closeSheets();
      created++; // the guided tour moves on (D-138)
      toast('Created "' + e.title + '"');
      return loadEvents();
    }, function (e) { err.textContent = e.message; err.hidden = false; }).then(function () { $('new-save').disabled = false; });
  });

  // guest PIN
  var pinEvent = null;
  function openPin(e) {
    pinEvent = e;
    $('pin-event').textContent = '"' + e.title + '" · ' + (e.pin ? 'PIN now ' + e.pin : 'no PIN now');
    $('pin-value').value = '';
    $('pin-error').hidden = true;
    $('pin-remove').hidden = !e.pin;
    openSheet('sheet-pin');
    setTimeout(function () { $('pin-value').focus(); }, 80);
  }
  function savePin(pin) {
    $('pin-error').hidden = true;
    $('pin-save').disabled = $('pin-remove').disabled = true;
    api('POST', '/api/events/' + encodeURIComponent(pinEvent.id) + '/pin', { pin: pin }).then(function (e) {
      closeSheets();
      toast(e.pin ? 'Guest PIN is now ' + e.pin : 'Guest PIN removed');
      return loadEvents();
    }, function (err) { $('pin-error').textContent = err.message; $('pin-error').hidden = false; })
      .then(function () { $('pin-save').disabled = $('pin-remove').disabled = false; });
  }
  $('pin-form').addEventListener('submit', function (ev) {
    ev.preventDefault();
    var v = $('pin-value').value.trim();
    if (!/^[0-9]{4,8}$/.test(v)) { $('pin-error').textContent = 'The PIN is 4–8 digits.'; $('pin-error').hidden = false; return; }
    savePin(v);
  });
  $('pin-remove').addEventListener('click', function () { savePin(null); });

  // ---------------------------------------------------------------- guided tour (D-138)
  // The steps and their rules are controlTour() (in the Worker, tested there). Every 400 ms the tour reads what the
  // page shows, moves on by itself when the step's action happened, and keeps the ring on its button.
  var T = (${controlTour})(), TOUR_KEY = 'phl_tour_seen';
  var tourAt = -1, tourTick = 0, tourWasDone = false, tourAdded0 = 0, tourMoved = false, created = 0, tourEl = null;
  function openSheetId() {
    var o = document.querySelector('.sheet:not([hidden])');
    return o ? o.id : '';
  }
  function snap() {
    return {
      view: !$('view-login').hidden ? 'login' : !$('view-loading').hidden ? 'loading' : 'main', tab: tab, phase: phase,
      onAir: !!(studio && studio.onAir), events: events.length, sheet: openSheetId(), added: created - tourAdded0
    };
  }
  function tourGo(i) {
    if (i < 0) { tourEnd(); return; }
    tourAt = i;
    tourAdded0 = created;
    var v = T.view(i, snap());
    tourWasDone = v.done;
    if (v.tab && v.tab !== tab && snap().view === 'main') setTab(v.tab);
    tourMoved = true;
    tourRender();
  }
  function tourStart() {
    try { localStorage.setItem(TOUR_KEY, '1'); } catch (e) { /* private mode */ }
    $('tour-card').hidden = false;
    $('tour-spot').hidden = false;
    document.body.classList.add('touring');
    clearInterval(tourTick);
    tourTick = setInterval(tourRender, 400);
    tourGo(0);
    requestAnimationFrame(tourFollow);
  }
  function tourEnd() {
    clearInterval(tourTick);
    tourAt = -1;
    tourEl = null;
    $('tour-card').hidden = true;
    $('tour-spot').hidden = true;
    document.body.classList.remove('touring');
  }
  function tourRender() {
    if (tourAt < 0) return;
    var s = snap(), v = T.view(tourAt, s);
    // The step's action happened (or the step no longer applies): on to the next one.
    if ((v.done && !tourWasDone) || (T.STEPS[tourAt].skip && T.STEPS[tourAt].skip(s))) { tourGo(T.next(tourAt, s, 1)); return; }
    tourWasDone = v.done;
    $('tour-count').textContent = 'Step ' + (v.index + 1) + ' of ' + v.count;
    $('tour-title').textContent = v.title;
    if ($('tour-text').textContent !== v.text) $('tour-text').textContent = v.text;
    $('tour-back').disabled = T.next(tourAt, s, -1) < 0;
    $('tour-next').disabled = v.wait;
    $('tour-next').textContent = v.wait ? 'Waiting…' : v.last ? 'Done' : 'Next';
    var el = v.target ? document.querySelector(v.target) : null;
    if (el && !el.getClientRects().length) el = null; // hidden right now
    if (el && tourMoved && el.scrollIntoView) el.scrollIntoView({ block: 'center' });
    tourMoved = false;
    tourEl = el;
    tourPlace(el);
  }
  // Every frame while open: the ring stays on its button while the page scrolls or a sheet slides up.
  function tourFollow() {
    if (tourAt < 0) return;
    tourPlace(tourEl && tourEl.isConnected ? tourEl : null);
    requestAnimationFrame(tourFollow);
  }
  function tourPlace(el) {
    var spot = $('tour-spot'), card = $('tour-card');
    var r = el ? el.getBoundingClientRect() : null;
    if (r) {
      var pad = 6;
      spot.className = 'tour-spot';
      spot.style.left = (r.left - pad) + 'px'; spot.style.top = (r.top - pad) + 'px';
      spot.style.width = (r.width + 2 * pad) + 'px'; spot.style.height = (r.height + 2 * pad) + 'px';
    } else spot.className = 'tour-spot none';
    // The card sits on the half of the screen away from the highlighted button; on a sideways phone (short and wide)
    // it is a full-height panel on the other side, so the text and the buttons fit.
    var w = window.innerWidth, h = window.innerHeight;
    if (h < 520 && w > h) card.className = 'tour-card side'; // the page moves left to make room (style)
    else card.className = 'tour-card ' + (r && r.top + r.height / 2 > h / 2 ? 'top' : 'bottom');
  }
  $('tour-btn').addEventListener('click', function () { if (tourAt >= 0) tourEnd(); else tourStart(); });
  $('tour-open').addEventListener('click', tourStart);
  $('tour-close').addEventListener('click', tourEnd);
  $('tour-back').addEventListener('click', function () { tourGo(T.next(tourAt, snap(), -1)); });
  $('tour-next').addEventListener('click', function () {
    var v = T.view(tourAt, snap());
    if (v.wait) return;
    if (v.act === 'events') setTab('events');
    tourGo(T.next(tourAt, snap(), 1));
  });
  function tourOffer() {
    $('tour-btn').hidden = false;
    var seen = false;
    try { seen = !!localStorage.getItem(TOUR_KEY); } catch (e) { seen = true; }
    if (!seen && tourAt < 0) tourStart(); // first visit on this device: offered once
  }

  // ---------------------------------------------------------------- sign-in
  function start() { show('main'); say('message', ''); poll(); }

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

  document.addEventListener('visibilitychange', function () {
    if (document.hidden) return;
    poll();
    if (tab === 'events') loadEvents();
  });
  // Events change on the PC too (going live, new events): refresh while the list is open.
  setInterval(function () { if (!document.hidden && tab === 'events' && $('view-login').hidden) loadEvents(); }, 30000);

  api('GET', '/api/session').then(start, function () { show('login'); }).then(tourOffer);
})();
`;

const STYLE = `:root {
  --pink: #ff4d8d; --violet: #8b5cf6; --cyan: #22d3ee; --green: #10b981; --red: #ff3b5c; --amber: #fbbf24;
  --bg: #07081a; --glass: rgba(26, 29, 62, .72); --glass2: rgba(255, 255, 255, .05); --stroke: rgba(140, 150, 255, .18);
  --fg: #f4f5ff; --muted: #a9addb; --dim: #7a7fb2;
  --brand: linear-gradient(120deg, var(--pink), var(--violet) 55%, var(--cyan));
  --tabh: 64px;
  color-scheme: dark;
}
* { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
html, body { margin: 0; min-height: 100%; }
body {
  font-family: system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; background: var(--bg); color: var(--fg);
  -webkit-font-smoothing: antialiased; line-height: 1.4; min-height: 100vh;
  padding: env(safe-area-inset-top) env(safe-area-inset-right) 0 env(safe-area-inset-left);
}
body::before {
  content: ""; position: fixed; inset: 0; z-index: -1; pointer-events: none;
  background: radial-gradient(60% 40% at 10% 0%, rgba(255, 77, 141, .30), transparent 70%),
              radial-gradient(50% 40% at 100% 10%, rgba(139, 92, 246, .30), transparent 70%),
              radial-gradient(60% 40% at 50% 110%, rgba(34, 211, 238, .16), transparent 70%);
}
[hidden] { display: none !important; }
button, input, select { font: inherit; color: inherit; }
main { width: 100%; max-width: 560px; margin: 0 auto; padding: 4px 16px calc(var(--tabh) + 28px + env(safe-area-inset-bottom)); }
.view { animation: fade .22s ease-out; }
.center { display: grid; place-items: center; min-height: 50vh; }

/* header */
.brandbar { position: sticky; top: 0; z-index: 5; display: flex; align-items: center; gap: 12px; width: 100%; max-width: 560px; margin: 0 auto;
  padding: 14px 16px 10px; background: linear-gradient(180deg, rgba(7, 8, 26, .92), rgba(7, 8, 26, .6) 70%, transparent);
  backdrop-filter: blur(10px); -webkit-backdrop-filter: blur(10px); }
.mark { width: 42px; height: 42px; border-radius: 13px; box-shadow: 0 10px 30px -10px rgba(255, 77, 141, .9); }
.brandtext { flex: 1; min-width: 0; }
.brandtext h1 { margin: 0; font-size: clamp(.92rem, 4.3vw, 1.15rem); font-weight: 800; letter-spacing: -.01em;
  background: var(--brand); -webkit-background-clip: text; background-clip: text; color: transparent; white-space: nowrap; }
.brandtext p { margin: 0; font-size: .68rem; letter-spacing: .16em; text-transform: uppercase; color: var(--muted); }
.icon-btn { width: 40px; height: 40px; border-radius: 50%; border: 1px solid var(--stroke); background: var(--glass); font-size: 1.05rem; cursor: pointer; }
.live-badge { flex: none; display: inline-flex; align-items: center; gap: 5px; padding: 4px 8px; border-radius: 999px; font-size: .7rem; font-weight: 800;
  letter-spacing: .1em; background: linear-gradient(120deg, var(--red), var(--pink)); box-shadow: 0 6px 18px -8px rgba(255, 59, 92, .9); }
.live-badge .live-dot { width: 8px; height: 8px; background: #fff; }

/* surfaces */
.glass { background: var(--glass); border: 1px solid var(--stroke); border-radius: 22px; padding: 18px;
  backdrop-filter: blur(14px); -webkit-backdrop-filter: blur(14px); box-shadow: 0 20px 50px -30px rgba(0, 0, 0, .9); }
.muted { color: var(--muted); margin: 4px 0 0; }
.hint { color: var(--dim); font-size: .8rem; text-align: center; margin: 12px 0 0; }
.eyebrow { margin: 0; font-size: .7rem; letter-spacing: .14em; text-transform: uppercase; color: var(--dim); }
.error { color: #ff8fa8; font-weight: 600; margin: 4px 0 8px; }
.message { min-height: 1.4em; margin: 12px 0 0; text-align: center; color: var(--muted); }
.message.good { color: #7ff0c6; }
.message.bad { color: #ff8fa8; }

/* sign-in */
.login { margin-top: 8vh; text-align: center; padding: 24px 20px; }
.login h2 { margin: 0; font-size: 1.5rem; }
.pin-input { display: block; width: 100%; margin: 20px 0 12px; padding: 16px; text-align: center; font-size: 1.8rem; letter-spacing: .5em;
  background: rgba(0, 0, 0, .3); border: 1px solid var(--stroke); border-radius: 16px; outline: none; }
.pin-input:focus { border-color: var(--pink); box-shadow: 0 0 0 4px rgba(255, 77, 141, .18); }

/* buttons */
.btn { border: 0; border-radius: 16px; padding: 13px 18px; min-height: 50px; cursor: pointer; font-weight: 700; color: #fff;
  transition: transform .12s ease, opacity .2s ease, filter .2s ease; }
.btn:active { transform: scale(.97); }
.btn:disabled { opacity: .38; cursor: default; filter: grayscale(.5); }
.btn.wide { display: block; width: 100%; }
.btn.small { min-height: 42px; padding: 8px 14px; font-size: .88rem; border-radius: 13px; }
.btn.primary { background: var(--brand); box-shadow: 0 14px 30px -14px rgba(255, 77, 141, .95); }
.btn.go { background: linear-gradient(120deg, var(--green), var(--cyan)); box-shadow: 0 14px 30px -14px rgba(16, 185, 129, .9); }
.btn.ghost { background: rgba(255, 255, 255, .08); border: 1px solid var(--stroke); }
.btn.danger { background: linear-gradient(120deg, var(--red), var(--pink)); }
.btn.big { min-height: 72px; margin-top: 14px; text-align: left; padding: 14px 20px; }
.btn-title { display: block; font-size: 1.12rem; }
.btn-sub { display: block; font-size: .8rem; font-weight: 500; opacity: .85; }
.btn.power { margin-top: 12px; background: rgba(255, 255, 255, .07); border: 1px solid var(--stroke); }
.btn.power.on { background: linear-gradient(120deg, var(--green), var(--cyan)); border: 0; box-shadow: 0 14px 30px -14px rgba(16, 185, 129, .9); }
.btn.power.off { color: #ffb3c4; }

/* studio tab */
.status-card { display: flex; align-items: center; gap: 18px; }
.status-text h2 { margin: 2px 0 0; font-size: 1.6rem; letter-spacing: -.01em; }
.orb { --c: var(--dim); position: relative; width: 64px; height: 64px; flex: none; border-radius: 50%; display: grid; place-items: center;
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
.steps li { position: relative; padding-top: 12px; font-size: .7rem; color: var(--dim); text-align: center; }
.steps li::before { content: ""; position: absolute; top: 0; left: 0; right: 0; height: 4px; border-radius: 4px; background: rgba(255, 255, 255, .1); }
.steps li.done::before { background: var(--violet); }
.steps li.now { color: var(--fg); font-weight: 600; }
.steps li.now::before { background: var(--brand); }

.checks { list-style: none; margin: 14px 0 0; padding: 6px 16px; }
.checks li { display: flex; align-items: center; gap: 12px; padding: 12px 0; border-bottom: 1px solid rgba(140, 150, 255, .1); }
.checks li:last-child { border-bottom: 0; }
.update-box { margin: 14px 0 0; padding: 14px 16px; display: flex; align-items: center; gap: 12px; }
.update-box p { flex: 1; margin: 0; font-size: .9rem; color: var(--muted); }
.check-name { color: var(--muted); font-size: .9rem; }
.check-val { margin-left: auto; font-weight: 600; text-align: right; overflow-wrap: anywhere; }
.dot { width: 10px; height: 10px; flex: none; border-radius: 50%; background: #565b85; }
.dot.ok { background: var(--green); box-shadow: 0 0 10px var(--green); }
.dot.busy { background: var(--amber); animation: blink 1.2s ease-in-out infinite; }
.dot.live { background: var(--red); box-shadow: 0 0 0 0 rgba(255, 59, 92, .7); animation: live 1.6s infinite; }

/* events tab */
.events-head { display: flex; align-items: center; justify-content: space-between; margin: 4px 2px 12px; }
.events-head h2 { margin: 0; font-size: 1.5rem; }
.empty { text-align: center; padding: 26px 20px; }
.empty-title { margin: 0; font-weight: 700; font-size: 1.05rem; }
.empty .btn { margin-top: 14px; }
.events { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 12px; }
.event { padding: 16px; }
.event.on-air { border-color: rgba(255, 59, 92, .5); background: linear-gradient(160deg, rgba(255, 59, 92, .18), var(--glass) 55%); }
.event-head { display: flex; justify-content: space-between; align-items: flex-start; gap: 10px; }
.event-title { font-size: 1.08rem; overflow-wrap: anywhere; }
.pill { flex: none; padding: 4px 10px; border-radius: 999px; font-size: .68rem; font-weight: 800; letter-spacing: .08em; text-transform: uppercase;
  background: rgba(255, 255, 255, .08); color: var(--muted); }
.pill.live { background: linear-gradient(120deg, var(--red), var(--pink)); color: #fff; }
.pill.paused { background: var(--amber); color: #1b1300; }
.event-when { font-size: .86rem; margin: 4px 0 10px; }
.linkrow { display: flex; align-items: center; gap: 10px; width: 100%; padding: 10px 12px; border-radius: 12px; background: rgba(0, 0, 0, .25);
  border: 1px solid var(--stroke); cursor: pointer; text-align: left; }
.link-text { flex: 1; min-width: 0; color: var(--cyan); font-size: .82rem; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.link-act { flex: none; font-size: .75rem; font-weight: 700; color: var(--muted); }
.event-pin { margin: 8px 2px 12px; font-size: .85rem; color: var(--dim); }
.event-pin.set { color: var(--amber); font-weight: 700; }
.event-actions { display: grid; grid-template-columns: repeat(3, 1fr); gap: 8px; margin-top: 8px; }
.event-actions .btn { padding: 8px 6px; font-size: .8rem; }

/* tab bar */
.tabbar { position: fixed; left: 0; right: 0; bottom: 0; z-index: 6; display: flex; justify-content: center; gap: 8px;
  padding: 8px 16px calc(8px + env(safe-area-inset-bottom)); background: rgba(10, 11, 32, .86); border-top: 1px solid var(--stroke);
  backdrop-filter: blur(16px); -webkit-backdrop-filter: blur(16px); }
.tab { flex: 1; max-width: 260px; height: 48px; display: flex; align-items: center; justify-content: center; gap: 8px; border: 0; border-radius: 14px;
  background: transparent; color: var(--dim); font-weight: 700; cursor: pointer; transition: background .2s ease, color .2s ease; }
.tab.active { color: var(--fg); background: rgba(139, 92, 246, .22); }
.tab-icon { font-size: 1.05rem; }

/* sheets */
.sheet { position: fixed; inset: 0; z-index: 10; display: flex; align-items: flex-end; justify-content: center;
  background: rgba(3, 4, 14, .6); backdrop-filter: blur(6px); -webkit-backdrop-filter: blur(6px); animation: fade .15s ease-out; }
.sheet-card { width: 100%; max-width: 560px; max-height: 92vh; overflow-y: auto; padding: 22px 20px calc(20px + env(safe-area-inset-bottom));
  background: linear-gradient(180deg, #262a58, #14173a); border: 1px solid var(--stroke); border-bottom: 0; border-radius: 26px 26px 0 0;
  animation: up .22s ease-out; }
.sheet-card h2 { margin: 0 0 6px; font-size: 1.25rem; }
.row { display: flex; gap: 10px; margin-top: 16px; }
.row .btn { flex: 1; }
.form label { display: flex; flex-direction: column; gap: 5px; margin-top: 12px; font-size: .82rem; color: var(--muted); flex: 1; min-width: 0; }
.form input, .form select { width: 100%; min-height: 48px; padding: 11px 12px; border-radius: 13px; border: 1px solid var(--stroke);
  background: rgba(0, 0, 0, .28); font-size: 1rem; outline: none; }
.form input:focus, .form select:focus { border-color: var(--pink); box-shadow: 0 0 0 3px rgba(255, 77, 141, .16); }
.two { display: flex; gap: 10px; }
.qr { display: block; width: 220px; height: 220px; margin: 14px auto; border-radius: 16px; background: #fff; padding: 10px; image-rendering: pixelated; }
body.sheet-open { overflow: hidden; }

.toast { position: fixed; left: 50%; top: calc(env(safe-area-inset-top) + 72px); z-index: 20; transform: translate(-50%, -10px);
  opacity: 0; padding: 10px 16px; border-radius: 999px; background: #f4f5ff; color: #12142e; font-weight: 700; font-size: .88rem;
  box-shadow: 0 10px 30px -10px rgba(0, 0, 0, .8); transition: opacity .2s ease, transform .2s ease; pointer-events: none; }
.toast.show { opacity: 1; transform: translate(-50%, 0); }

.spinner { width: 42px; height: 42px; border-radius: 50%; border: 3px solid rgba(255, 255, 255, .12); border-top-color: var(--pink); animation: spin .9s linear infinite; }
.live-dot { display: inline-block; width: 12px; height: 12px; border-radius: 50%; background: var(--red); }

@keyframes spin { to { transform: rotate(360deg); } }
@keyframes ping { 0% { transform: scale(1); opacity: .7; } 100% { transform: scale(1.5); opacity: 0; } }
@keyframes live { 0% { box-shadow: 0 0 0 0 rgba(255, 59, 92, .7); } 100% { box-shadow: 0 0 0 10px rgba(255, 59, 92, 0); } }
@keyframes blink { 50% { opacity: .35; } }
@keyframes fade { from { opacity: 0; } to { opacity: 1; } }
@keyframes up { from { transform: translateY(40px); opacity: 0; } to { transform: none; opacity: 1; } }
/* guided tour (D-138) */
.tour-btn { flex: none; font-weight: 800; }
body.touring .tour-btn { border-color: var(--pink); background: rgba(255, 77, 141, .25); }
.btn.tour-open { margin-top: 14px; min-height: 46px; font-size: .88rem; color: var(--muted); }
.tour-spot { position: fixed; z-index: 25; pointer-events: none; border-radius: 16px; border: 2px solid var(--pink);
  box-shadow: 0 0 0 200vmax rgba(3, 4, 14, .55), 0 0 24px 4px rgba(255, 77, 141, .7); animation: glow 1.6s ease-in-out infinite; }
.tour-spot.none { left: 50% !important; top: 50% !important; width: 0 !important; height: 0 !important; border: 0; animation: none; }
/* A column: only the text scrolls, so Close / Back / Next are always on screen. */
.tour-card { position: fixed; left: 50%; z-index: 30; width: calc(100% - 24px); max-width: 520px; max-height: 46vh; max-height: 46dvh;
  display: flex; flex-direction: column; overflow: hidden; transform: translateX(-50%); padding: 16px 18px; border-radius: 20px; background: linear-gradient(180deg, #2b2f63, #181b42);
  border: 1px solid rgba(255, 77, 141, .5); box-shadow: 0 20px 50px -18px rgba(0, 0, 0, .95); animation: fade .2s ease-out; }
.tour-card.bottom { bottom: calc(var(--tabh) + 14px + env(safe-area-inset-bottom)); }
.tour-card.top { top: calc(env(safe-area-inset-top) + 70px); }
.tour-card[hidden] { display: none; }
/* Sideways phone: a full-height panel beside the highlighted button, away from it. */
.tour-card.side { top: max(8px, env(safe-area-inset-top)); bottom: auto; left: auto; right: max(8px, env(safe-area-inset-right));
  transform: none; width: var(--tour-side, min(330px, 42vw)); max-height: calc(100vh - var(--tabh) - 24px);
  max-height: calc(100dvh - var(--tabh) - 24px - env(safe-area-inset-bottom)); padding: 12px 14px; animation: none; }
@media (orientation: landscape) and (max-height: 519px) {
  /* While the tour is open sideways, the page moves into the space left of the card, so nothing it points at is hidden. */
  body.touring { --tour-side: min(330px, 42vw); }
  body.touring .brandbar, body.touring main { margin-left: 0; margin-right: calc(var(--tour-side) + 16px); max-width: none; width: auto; }
  body.touring .sheet { right: calc(var(--tour-side) + 16px); }
}
.tour-card.side h2 { font-size: 1rem; margin: 2px 0 4px; }
.tour-card.side #tour-text { font-size: .86rem; }
.tour-card.side .tour-actions { margin-top: 8px; }
.tour-card.side .tour-actions .btn { min-height: 40px; padding: 4px 8px; font-size: .85rem; }
.tour-card h2 { margin: 2px 0 6px; font-size: 1.12rem; }
.tour-card p { margin: 0; }
#tour-text { color: var(--muted); font-size: .92rem; flex: 1 1 auto; min-height: 0; overflow-y: auto; overscroll-behavior: contain; }
.tour-actions { display: flex; gap: 8px; margin-top: 12px; flex: none; }
.tour-actions .btn { flex: 1; }
.tour-actions .btn.primary { flex: 1.6; }
@keyframes glow { 50% { box-shadow: 0 0 0 200vmax rgba(3, 4, 14, .55), 0 0 10px 1px rgba(255, 77, 141, .4); } }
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
  background_color: '#07081a', theme_color: '#07081a', icons: [{ src: '/icon.svg', sizes: 'any', type: 'image/svg+xml' }],
});

// For tests (node --test tools/cloudflare/control-worker.test.mjs).
export const _test = { route, autoOff, pinHash, b64url, unb64url, signInGuard, controlTour, resetAzureToken: () => { azureToken = null; } };
