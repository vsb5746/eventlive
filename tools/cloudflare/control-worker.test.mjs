// Tests for control-worker.js (D-090): node --test tools/cloudflare/control-worker.test.mjs
// Azure, the PC and KV are fakes; nothing leaves this machine.
import { test, beforeEach } from 'node:test';
import assert from 'node:assert/strict';
import worker, { _test, SignInGuard } from './control-worker.js';

const ORIGIN = 'https://control.example.com';
const KEY = 'k'.repeat(64);
let kv, power, studio, calls, pcCalls, guard;
const EID = '0d5c6f9e-1b2a-4c3d-8e9f-a0b1c2d3e4f5';

/** As the runtime: a Durable Object gets one request at a time (requests wait their turn). */
function fakeGuardNamespace() {
  const map = new Map();
  const storage = {
    get: async (k) => map.get(k),
    put: async (k, v) => { if (typeof k === 'object') for (const [a, b] of Object.entries(k)) map.set(a, b); else map.set(k, v); },
    delete: async (k) => { for (const x of [k].flat()) map.delete(x); },
    deleteAll: async () => map.clear(),
    list: async ({ prefix }) => new Map([...map].filter(([k]) => k.startsWith(prefix))),
  };
  const obj = new SignInGuard({ storage }, {});
  let queue = Promise.resolve();
  return {
    map, obj,
    idFromName: (n) => n,
    get: () => ({ fetch: (url, init) => (queue = queue.then(() => obj.fetch(new Request(url, init)))) }),
  };
}

function env() {
  return {
    ...(guard ? { SIGN_IN: guard } : {}),
    CONTROL: {
      get: async (k, type) => (kv.has(k) ? (type === 'json' ? JSON.parse(kv.get(k)) : kv.get(k)) : null),
      put: async (k, v) => { kv.set(k, v); },
      delete: async (k) => { kv.delete(k); },
    },
    CONTROL_KEY: KEY, AZURE_CLIENT_SECRET: 's', AZURE_TENANT_ID: 't', AZURE_CLIENT_ID: 'c',
    AZURE_SUBSCRIPTION_ID: 'sub', AZURE_RESOURCE_GROUP: 'rg', AZURE_VM_NAME: 'vm', STUDIO_URL: 'https://live.example.com',
  };
}

beforeEach(() => {
  kv = new Map(); power = 'deallocated'; studio = null; calls = []; pcCalls = []; guard = null;
  _test.resetAzureToken();
  globalThis.fetch = async (url, opts = {}) => {
    const u = String(url);
    calls.push(`${opts.method || 'GET'} ${u}`);
    if (u.startsWith('https://login.microsoftonline.com/t/')) return Response.json({ access_token: 'tok', expires_in: 3600 });
    if (u.startsWith('https://management.azure.com/')) {
      assert.equal(opts.headers.Authorization, 'Bearer tok');
      if (u.includes('/instanceView')) return Response.json({ statuses: [{ code: 'ProvisioningState/succeeded' }, { code: 'PowerState/' + power }] });
      return new Response(null, { status: 202 });
    }
    if (u.startsWith('https://live.example.com/')) {
      assert.equal(opts.headers.Authorization, 'Bearer ' + KEY);
      assert.ok([ORIGIN, undefined].includes(opts.headers['X-Control-Home']), 'the page address, or none from the Cron Trigger');
      if (!studio) throw new TypeError('fetch failed');
      pcCalls.push({ method: opts.method, path: new URL(u).pathname, body: opts.body ? JSON.parse(opts.body) : undefined });
      if (u.endsWith('/control/events') && opts.method === 'GET') return Response.json({ events: [{ id: EID, title: 'Wedding' }] });
      if (u.endsWith('/control/events')) return Response.json({ id: EID, title: JSON.parse(opts.body).title }, { status: 201 });
      if (u.endsWith('/pin')) return JSON.parse(opts.body).pin === '12' ? Response.json({ error: 'PIN must be 4–8 digits.' }, { status: 400 }) : Response.json({ id: EID, pin: JSON.parse(opts.body).pin });
      if (u.endsWith('/control/update')) return studio.onAir ? Response.json({ error: 'An event is live. Update after it ends.' }, { status: 409 })
        : Response.json({ started: true, message: 'Installing EventStudio 0.23.0.' });
      if (u.endsWith('/camera-link')) return Response.json({ url: 'https://live.example.com/camera/pair/abc', qr: 'data:image/png;base64,AA', minutes: 10 });
      return Response.json(studio);
    }
    throw new Error('unexpected fetch ' + u);
  };
});

const req = (method, path, { body, cookie, key, origin = ORIGIN, ip = '1.1.1.1' } = {}) => {
  const headers = { 'CF-Connecting-IP': ip };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  if (cookie) headers.Cookie = cookie;
  if (key) headers.Authorization = 'Bearer ' + key;
  if (origin && method !== 'GET') headers.Origin = origin;
  return worker.fetch(new Request(ORIGIN + path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) }), env());
};

async function signIn(pin = '246810') {
  assert.equal((await req('POST', '/api/pin', { key: KEY, body: { pin } })).status, 200);
  const r = await req('POST', '/api/login', { body: { pin } });
  assert.equal(r.status, 200);
  return r.headers.get('Set-Cookie').split(';')[0];
}

test('page and assets are served with a strict CSP', async () => {
  const r = await req('GET', '/');
  assert.equal(r.status, 200);
  const html = await r.text();
  assert.match(html, /Pure Heart Event Live/);
  assert.doesNotMatch(html, /<script>|style=/);
  assert.match(r.headers.get('Content-Security-Policy'), /script-src 'self'/);
  assert.equal((await req('GET', '/app.js')).status, 200);
});

test('PIN can only be set with the control key, and must be 6–8 digits', async () => {
  assert.equal((await req('POST', '/api/pin', { key: 'x'.repeat(64), body: { pin: '123456' } })).status, 401);
  assert.equal((await req('POST', '/api/pin', { key: KEY, body: { pin: '1234' } })).status, 400);
  assert.equal((await req('POST', '/api/pin', { key: KEY, body: { pin: '123456' } })).status, 200);
  assert.equal((await (await req('GET', '/api/check', { key: KEY })).json()).pinSet, true);
});

test('wrong PINs are limited per address, and a new PIN signs everyone out', async () => {
  const cookie = await signIn();
  assert.equal((await req('GET', '/api/session', { cookie })).status, 200);
  for (let i = 0; i < 5; i++) assert.equal((await req('POST', '/api/login', { body: { pin: '999999' }, ip: '2.2.2.2' })).status, 401);
  assert.equal((await req('POST', '/api/login', { body: { pin: '246810' }, ip: '2.2.2.2' })).status, 429);
  assert.equal((await req('POST', '/api/login', { body: { pin: '246810' }, ip: '3.3.3.3' })).status, 200);

  await req('POST', '/api/pin', { key: KEY, body: { pin: '13579135' } });
  assert.equal((await req('GET', '/api/session', { cookie })).status, 401);
  assert.equal((await req('GET', '/api/session', { cookie: cookie.slice(0, -2) + 'xx' })).status, 401);
});

test('D-124: without the SIGN_IN binding (KV), a new PIN starts with no wrong-PIN counts', async () => {
  await signIn();
  for (let i = 0; i < 5; i++) await req('POST', '/api/login', { body: { pin: '999999' }, ip: '2.2.2.2' });
  assert.equal((await req('POST', '/api/login', { body: { pin: '246810' }, ip: '2.2.2.2' })).status, 429);
  await req('POST', '/api/pin', { key: KEY, body: { pin: '13579135' } });
  assert.equal((await req('POST', '/api/login', { body: { pin: '13579135' }, ip: '2.2.2.2' })).status, 200, 'the message says so: "or set a new PIN"');
});

test('D-125: with the SignInGuard, 50 guesses at once are all counted: 5 per address, then locked', async () => {
  guard = fakeGuardNamespace();
  await signIn();
  const answers = await Promise.all(Array.from({ length: 50 }, () => req('POST', '/api/login', { body: { pin: '999999' }, ip: '2.2.2.2' })));
  const codes = answers.map((r) => r.status);
  assert.equal(codes.filter((c) => c === 401).length, 5);
  assert.equal(codes.filter((c) => c === 429).length, 45);
  assert.equal((await req('POST', '/api/login', { body: { pin: '246810' }, ip: '2.2.2.2' })).status, 429, 'even the right PIN waits');
  assert.equal((await req('POST', '/api/login', { body: { pin: '246810' }, ip: '3.3.3.3' })).status, 200, 'another address is not locked');
  assert.equal(kv.size, 1, 'nothing but the PIN in KV');
});

test('D-125: the total lock-out (30 wrong in all) holds an hour; a right PIN takes its own try back; a new PIN clears all', async () => {
  guard = fakeGuardNamespace();
  await signIn();
  for (let a = 0; a < 6; a++) for (let i = 0; i < 5; i++) await req('POST', '/api/login', { body: { pin: '999999' }, ip: '10.0.0.' + a });
  assert.equal((await req('POST', '/api/login', { body: { pin: '246810' }, ip: '10.9.9.9' })).status, 429, '30 in total: everyone waits');
  guard.obj.now = () => Date.now() + 60 * 60000 + 1000;
  assert.equal((await req('POST', '/api/login', { body: { pin: '246810' }, ip: '10.9.9.9' })).status, 200, 'after an hour');
  assert.equal(guard.map.get('all').n, 0, 'the right PIN did not count');
  guard.obj.now = () => Date.now();
  for (let i = 0; i < 5; i++) await req('POST', '/api/login', { body: { pin: '999999' }, ip: '2.2.2.2' });
  assert.equal((await req('POST', '/api/login', { body: { pin: '246810' }, ip: '2.2.2.2' })).status, 429);
  await req('POST', '/api/pin', { key: KEY, body: { pin: '13579135' } });
  assert.equal((await req('POST', '/api/login', { body: { pin: '13579135' }, ip: '2.2.2.2' })).status, 200);
});

test('D-125: wrong-PIN messages count down the tries left', async () => {
  guard = fakeGuardNamespace();
  await signIn();
  const msgs = [];
  for (let i = 0; i < 5; i++) msgs.push((await (await req('POST', '/api/login', { body: { pin: '999999' }, ip: '4.4.4.4' })).json()).error);
  assert.deepEqual(msgs, ['Wrong PIN. 4 tries left.', 'Wrong PIN. 3 tries left.', 'Wrong PIN. 2 tries left.', 'Wrong PIN. 1 try left.', 'Wrong PIN. Wait 15 minutes.']);
});

test('actions need the session and the same origin', async () => {
  assert.equal((await req('GET', '/api/status')).status, 401);
  const cookie = await signIn();
  assert.equal((await req('POST', '/api/vm/start', { cookie, origin: 'https://evil.example' })).status, 403);
  assert.equal((await req('POST', '/api/vm/start', { cookie, body: {} })).status, 200);
  assert.ok(calls.some((c) => c.startsWith('POST https://management.azure.com/') && c.includes('/virtualMachines/vm/start?')));
});

test('status walks off → waiting → ready, and Off is refused while live unless forced', async () => {
  const cookie = await signIn();
  const status = async () => (await (await req('GET', '/api/status', { cookie })).json());
  assert.equal((await status()).phase, 'off');
  power = 'starting'; assert.equal((await status()).phase, 'starting');
  power = 'running'; assert.equal((await status()).phase, 'waiting');
  studio = { studio: 'ready', version: '0.16.0', onAir: { title: 'Wedding', state: 'live' }, upcoming: 1 };
  const s = await status();
  assert.equal(s.phase, 'ready');
  assert.equal(s.studio.onAir.title, 'Wedding');

  const refused = await req('POST', '/api/vm/stop', { cookie, body: {} });
  assert.equal(refused.status, 409);
  assert.ok(!calls.some((c) => c.includes('/deallocate')));
  assert.equal((await req('POST', '/api/vm/stop', { cookie, body: { force: true } })).status, 200);
  assert.ok(calls.some((c) => c.includes('/virtualMachines/vm/deallocate?')));
});

test('events are passed to EventStudio, with its answers and errors', async () => {
  const cookie = await signIn();
  assert.equal((await req('GET', '/api/events', { cookie })).status, 503); // PC not answering
  studio = { studio: 'ready' };
  assert.equal((await req('GET', '/api/events')).status, 401); // needs the session
  assert.equal((await (await req('GET', '/api/events', { cookie })).json()).events[0].title, 'Wedding');

  const made = await req('POST', '/api/events', { cookie, body: { title: 'Asha', type: 'Birthday', durationMin: 120, pin: '2468', extra: 'x' } });
  assert.equal(made.status, 201);
  assert.deepEqual(pcCalls.at(-1).body, { title: 'Asha', type: 'Birthday', startsAt: null, durationMin: 120, pin: '2468' });
  assert.equal((await req('POST', '/api/events', { cookie, body: {} })).status, 400);
  assert.equal((await req('POST', '/api/events', { cookie, body: { title: 'x' }, origin: 'https://evil.example' })).status, 403);

  assert.equal((await (await req('POST', `/api/events/${EID}/pin`, { cookie, body: { pin: '9876' } })).json()).pin, '9876');
  const bad = await req('POST', `/api/events/${EID}/pin`, { cookie, body: { pin: '12' } });
  assert.equal(bad.status, 400);
  assert.match((await bad.json()).error, /4–8/);
  assert.equal((await (await req('POST', `/api/events/${EID}/camera-link`, { cookie, body: {} })).json()).url, 'https://live.example.com/camera/pair/abc');
  assert.equal((await req('POST', '/api/events/not-a-guid/pin', { cookie, body: {} })).status, 404);
  assert.equal((await req('POST', '/api/host', { cookie, body: {} })).status, 404); // the old host page sign-in is gone
});

test('D-139: Update now is passed to EventStudio, and the page has its button and sheet', async () => {
  const cookie = await signIn();
  studio = { studio: 'ready', onAir: null };
  assert.equal((await req('POST', '/api/update', { body: {} })).status, 401, 'needs the session');
  assert.equal((await req('POST', '/api/update', { cookie, body: {}, origin: 'https://evil.example' })).status, 403);
  const ok = await req('POST', '/api/update', { cookie, body: {} });
  assert.equal(ok.status, 200);
  assert.equal((await ok.json()).started, true);
  assert.deepEqual(pcCalls.at(-1), { method: 'POST', path: '/control/update', body: {} });
  studio.onAir = { title: 'Wedding', state: 'live' };
  const refused = await req('POST', '/api/update', { cookie, body: {} });
  assert.equal(refused.status, 409);
  assert.match((await refused.json()).error, /live/);
  const html = await (await req('GET', '/')).text();
  for (const id of ['update-box', 'update-text', 'update-now', 'sheet-update', 'update-yes']) assert.match(html, new RegExp(`id="${id}"`));
  const js = await (await req('GET', '/app.js')).text();
  assert.doesNotThrow(() => new Function(js), 'the page script parses');
});

test('a missing Azure setting is named on the page', async () => {
  const cookie = await signIn();
  const e = env(); delete e.AZURE_VM_NAME;
  const r = await worker.fetch(new Request(ORIGIN + '/api/status', { headers: { Cookie: cookie } }), e);
  assert.equal(r.status, 500);
  assert.match((await r.json()).error, /AZURE_VM_NAME/);
});

test('auto-off (D-103): turns the PC off only after an hour idle, never while live or before an event', async () => {
  const { autoOff } = _test;
  const e = env();
  const t0 = Date.parse('2026-12-15T10:00:00Z'), min = 60000;
  const offs = () => calls.filter((c) => c.includes('/deallocate')).length;

  assert.equal(await autoOff(e, t0), 'not running');
  power = 'running';
  studio = { studio: 'ready', onAir: { title: 'Wedding', state: 'live' }, nextStartsAt: null };
  assert.equal(await autoOff(e, t0), 'busy');
  assert.equal(await autoOff(e, t0 + 5 * 60 * min), 'busy', 'an event running hours late is never cut');

  studio = { studio: 'ready', onAir: null, nextStartsAt: new Date(t0 + 90 * min).toISOString() };
  assert.equal(await autoOff(e, t0), 'busy', 'an event starts within 2 hours');

  studio = { studio: 'ready', onAir: null, nextStartsAt: null };
  assert.equal(await autoOff(e, t0), 'idle');
  assert.equal(await autoOff(e, t0 + 45 * min), 'idle');
  studio.onAir = { title: 'Test', state: 'paused' };
  assert.equal(await autoOff(e, t0 + 50 * min), 'busy', 'paused counts as on air and starts the wait over');
  studio.onAir = null;
  assert.equal(await autoOff(e, t0 + 55 * min), 'idle');
  assert.equal(await autoOff(e, t0 + 110 * min), 'idle', 'only 55 minutes idle since the pause');
  assert.equal(offs(), 0);
  assert.equal(await autoOff(e, t0 + 115 * min), 'turned off');
  assert.equal(offs(), 1);
  assert.equal(kv.has('idle-since'), false);

  studio = { studio: 'ready', onAir: null, upcoming: 0 }; // EventStudio before 0.18.4: no nextStartsAt
  assert.equal(await autoOff(e, t0), 'busy', 'an older EventStudio cannot say an event is about to start');

  // D-105: a camera test for a later event, or the control page open in the last 30 minutes, keeps the PC on.
  kv.delete('idle-since');
  studio = { studio: 'ready', onAir: null, nextStartsAt: null, cameraConnected: true };
  assert.equal(await autoOff(e, t0), 'busy', 'a phone camera is connected');
  studio.cameraConnected = false;
  kv.set('page-seen', String(t0 - 20 * min));
  assert.equal(await autoOff(e, t0), 'busy', 'the control page was open 20 minutes ago');
  kv.set('page-seen', String(t0 - 31 * min));
  assert.equal(await autoOff(e, t0), 'idle');
  kv.delete('page-seen');

  // D-139: an update downloading or installing keeps the PC on.
  for (const state of ['downloading', 'installing']) {
    studio = { studio: 'ready', onAir: null, nextStartsAt: null, update: { state } };
    assert.equal(await autoOff(e, t0), 'busy', `an update is ${state}`);
  }
  studio.update.state = 'available';
  assert.equal(await autoOff(e, t0), 'idle', 'an update only available is no reason to stay on');

  studio = null; // EventStudio closed: counts as idle
  assert.equal(await autoOff(e, t0), 'idle');
  assert.equal(await autoOff(e, t0 + 60 * min), 'turned off');

  assert.equal(await autoOff({ ...e, AUTO_OFF_MINUTES: '0' }, t0), 'disabled');
  kv.delete('idle-since');
  assert.equal(await autoOff({ ...e, AUTO_OFF_MINUTES: '15' }, t0), 'idle');
  assert.equal(await autoOff({ ...e, AUTO_OFF_MINUTES: '15' }, t0 + 15 * min), 'turned off');
});

test('the Cron Trigger runs auto-off', async () => {
  power = 'running';
  let job;
  await worker.scheduled({ scheduledTime: Date.now() }, env(), { waitUntil: (p) => { job = p; } });
  await job;
  assert.ok(kv.has('idle-since'), 'the first idle check is remembered');
});

test('the open control page is remembered at most every 5 minutes (D-105)', async () => {
  power = 'running';
  const cookie = await signIn();
  const writes = () => [...kv.keys()].filter((k) => k === 'page-seen').length;
  assert.equal((await req('GET', '/api/status', { cookie })).status, 200);
  const first = kv.get('page-seen');
  assert.ok(first && writes() === 1);
  assert.equal((await req('GET', '/api/status', { cookie })).status, 200);
  assert.equal(kv.get('page-seen'), first, 'not written again within 5 minutes');
  assert.equal((await req('GET', '/api/status')).status, 401);
});

test('D-135: the wait shown is the real one: an hour once 30 wrong in all, counting down; 15 minutes for one address', async () => {
  guard = fakeGuardNamespace();
  await signIn();
  const login = async (pin, ip) => (await (await req('POST', '/api/login', { body: { pin }, ip })).json()).error;
  for (let a = 0; a < 5; a++) for (let i = 0; i < 5; i++) await login('999999', '10.0.0.' + a);
  for (let i = 0; i < 4; i++) await login('999999', '10.0.0.5');
  assert.equal(await login('999999', '10.0.0.5'), 'Wrong PIN. Wait 1 hour.', 'the 30th: the overall wait, not 15 minutes');
  assert.equal(await login('246810', '10.9.9.9'), 'Too many wrong PINs. Wait 1 hour, or set a new PIN in EventStudio.');
  const start = Date.now();
  guard.obj.now = () => start + 20 * 60000;
  assert.equal(await login('246810', '10.9.9.9'), 'Too many wrong PINs. Wait 40 minutes, or set a new PIN in EventStudio.');
  guard.obj.now = () => start + 59 * 60000 + 30000;
  assert.equal(await login('246810', '10.9.9.9'), 'Too many wrong PINs. Wait 1 minute, or set a new PIN in EventStudio.');
});

test('D-135: one address alone waits 15 minutes, counting down; without SIGN_IN (KV) the full 15 minutes', async () => {
  guard = fakeGuardNamespace();
  await signIn();
  const login = async (pin, ip) => (await (await req('POST', '/api/login', { body: { pin }, ip })).json()).error;
  for (let i = 0; i < 5; i++) await login('999999', '4.4.4.4');
  const start = Date.now();
  guard.obj.now = () => start + 5 * 60000;
  assert.equal(await login('246810', '4.4.4.4'), 'Too many wrong PINs. Wait 10 minutes, or set a new PIN in EventStudio.');

  guard = null;
  await signIn();
  for (let i = 0; i < 5; i++) await login('999999', '5.5.5.5');
  assert.equal(await login('246810', '5.5.5.5'), 'Too many wrong PINs. Wait 15 minutes, or set a new PIN in EventStudio.');
});

// ---- D-138: guided tour
const tour = () => _test.controlTour();
const S = (o = {}) => ({ view: 'main', tab: 'studio', phase: 'off', onAir: false, events: 0, sheet: '', added: 0, ...o });
const ids = (t, s) => { const out = []; for (let i = t.next(-1, s, 1); i >= 0; i = t.next(i, s, 1)) out.push(t.STEPS[i].id); return out; };

test('D-138: the tour page script carries the tour, and the page has its button and card', async () => {
  const js = await (await req('GET', '/app.js')).text();
  assert.match(js, /function controlTour\(\)/);
  assert.doesNotThrow(() => new Function(js), 'the page script parses');
  const html = await (await req('GET', '/')).text();
  for (const id of ['tour-btn', 'tour-open', 'tour-spot', 'tour-card', 'tour-next', 'tour-back', 'tour-close']) assert.match(html, new RegExp(`id="${id}"`));
  for (const st of tour().STEPS) {
    const t = typeof st.target === 'function' ? [st.target(S()), st.target(S({ sheet: 'sheet-new' }))] : [st.target];
    for (const sel of t.filter(Boolean)) {
      const m = /^[#.]([\w-]+)/.exec(sel);
      assert.ok(m && html.includes(sel[0] === '#' ? `id="${m[1]}"` : m[1]), `${st.id}: ${sel} is on the page`);
    }
  }
});

test('D-138: the tour follows the PC: Turn on while off, waits while starting, then events', () => {
  const t = tour();
  assert.deepEqual(ids(t, S({ view: 'login' })), ['welcome', 'signin']);
  assert.deepEqual(ids(t, S()), ['welcome', 'status', 'checks', 'power-on', 'starting', 'manage', 'new', 'live', 'finish']);
  assert.deepEqual(ids(t, S({ phase: 'starting' })), ['welcome', 'status', 'checks', 'starting', 'manage', 'new', 'live', 'finish']);
  assert.deepEqual(ids(t, S({ phase: 'ready', events: 1 })),
    ['welcome', 'status', 'checks', 'manage', 'new', 'link', 'share', 'camera', 'backup', 'live', 'finish']);

  const at = (id) => t.STEPS.findIndex((s) => s.id === id);
  let v = t.view(at('power-on'), S());
  assert.equal(v.wait, true, 'Turn on must be pressed first');
  assert.match(v.text, /Tap Turn on/);
  assert.equal(t.view(at('power-on'), S({ phase: 'starting' })).done, true);
  assert.match(t.view(at('power-on'), S({ phase: 'stopping' })).text, /Wait until it says Off/);

  v = t.view(at('starting'), S({ phase: 'starting' }));
  assert.equal(v.wait, true);
  assert.match(v.text, /1–2 minutes/);
  assert.match(t.view(at('starting'), S({ phase: 'waiting' })).text, /EventStudio is opening/);
  assert.equal(t.view(at('starting'), S({ phase: 'ready' })).done, true);

  v = t.view(at('manage'), S({ phase: 'waiting' }));
  assert.equal(v.wait, true, 'Manage events is locked until Ready');
  v = t.view(at('manage'), S({ phase: 'ready' }));
  assert.equal(v.wait, false);
  assert.equal(v.act, 'events');
  assert.equal(t.view(at('manage'), S({ phase: 'ready', tab: 'events' })).done, true);
});

test('D-138: making an event: the ring moves to the form, and Create moves the tour on', () => {
  const t = tour();
  const i = t.STEPS.findIndex((s) => s.id === 'new');
  assert.equal(t.view(i, S({ phase: 'ready', tab: 'events' })).target, '#new-event');
  const v = t.view(i, S({ phase: 'ready', tab: 'events', sheet: 'sheet-new' }));
  assert.equal(v.target, '#sheet-new .sheet-card');
  assert.match(v.text, /Guest PIN/);
  assert.equal(v.done, false);
  assert.equal(t.view(i, S({ phase: 'ready', tab: 'events', added: 1, events: 1 })).done, true);
  const last = t.view(t.STEPS.length - 1, S({ phase: 'ready' }));
  assert.equal(last.last, true);
  assert.match(last.text, /End event/);
  assert.match(last.text, /Turn off/);
  assert.equal(t.view(0, S()).last, false);
  assert.equal(t.next(0, S(), -1), -1, 'nothing before the first step');
});

test('D-141: the tour card keeps its buttons on screen; sideways it is a side panel and the page moves beside it', async () => {
  const css = await (await req('GET', '/app.css')).text();
  assert.match(css, /\.tour-card \{[^}]*display: flex; flex-direction: column; overflow: hidden;/);
  assert.match(css, /#tour-text \{[^}]*overflow-y: auto;/, 'only the text scrolls');
  assert.match(css, /\.tour-card\[hidden\] \{ display: none; \}/);
  assert.match(css, /@media \(orientation: landscape\) and \(max-height: 519px\) \{[^@]*body\.touring main \{[^}]*margin-right: calc\(var\(--tour-side\) \+ 16px\)/);
  const js = await (await req('GET', '/app.js')).text();
  assert.match(js, /if \(h < 520 && w > h\) card\.className = 'tour-card side'/);
});
