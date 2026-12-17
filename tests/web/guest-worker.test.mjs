// Tests of the guest site Worker and its event room (D-117), with small stand-ins for Cloudflare's KV, Durable Objects
// and WebSockets: node --test tests/web/*.test.mjs (also run by `dotnet test`, WebScriptTests).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFileSync, mkdtempSync, readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { createHash, webcrypto } from 'node:crypto';
import { build } from '../../tools/cloudflare/build-guest-worker.mjs';

// ---- stand-ins for the Workers runtime

// Node's Response can't have status 101; Workers' can (the WebSocket upgrade).
const BaseResponse = globalThis.Response;
globalThis.Response = class extends BaseResponse {
  constructor(body, init) {
    if (init && init.status === 101) {
      super(null, { ...init, status: 200 });
      Object.defineProperty(this, 'status', { value: 101 });
      this.webSocket = init.webSocket;
    } else super(body, init);
  }
  static json(data, init) { return BaseResponse.json(data, init); }
};

class FakeSocket {
  constructor() { this.sent = []; this.closed = null; this.att = null; }
  send(d) { if (this.closed) throw new Error('closed'); this.sent.push(d); }
  close(code) { if (!this.closed) { this.closed = code; this.onClosed && this.onClosed(this); } }
  serializeAttachment(a) { this.att = structuredClone(a); }
  deserializeAttachment() { return structuredClone(this.att); }
  events(name) { return this.sent.filter((s) => s !== 'pong').map((s) => JSON.parse(s)).filter((m) => m.e === name).map((m) => m.a); }
}
globalThis.WebSocketPair = class { constructor() { this[0] = new FakeSocket(); this[1] = new FakeSocket(); } };

class FakeStorage {
  constructor() { this.map = new Map(); this.alarm = null; this.lists = []; this.sqlRows = new Map(); this.sql = new FakeSql(this.sqlRows); }
  async get(k) {
    if (Array.isArray(k)) return new Map(k.filter((x) => this.map.has(x)).map((x) => [x, structuredClone(this.map.get(x))]));
    return this.map.has(k) ? structuredClone(this.map.get(k)) : undefined;
  }
  async put(k, v) {
    if (typeof k === 'object') { for (const [a, b] of Object.entries(k)) this.map.set(a, structuredClone(b)); return; }
    this.map.set(k, structuredClone(v));
  }
  async delete(k) { if (Array.isArray(k)) { let n = 0; for (const x of k) n += this.map.delete(x) ? 1 : 0; return n; } return this.map.delete(k); }
  async deleteAll() { this.map.clear(); this.sqlRows.clear(); }
  async list({ prefix = '', start, reverse, limit } = {}) {
    this.lists.push(prefix);
    let keys = [...this.map.keys()].filter((k) => k.startsWith(prefix) && (!start || k >= start)).sort();
    if (reverse) keys.reverse();
    if (limit) keys = keys.slice(0, limit);
    return new Map(keys.map((k) => [k, structuredClone(this.map.get(k))]));
  }
  async getAlarm() { return this.alarm; }
  async setAlarm(t) { this.alarm = t; }
  async deleteAlarm() { this.alarm = null; }
}

/** Just the statements the room's index uses (D-129); the real thing runs in workerd (tools/cloudflare/workerd-check). */
class FakeSql {
  constructor(rows) { this.rows = rows; }
  exec(q, ...a) {
    const out = (rows) => ({ toArray: () => rows });
    if (/^CREATE/.test(q)) return out([]);
    if (/^INSERT INTO changed/.test(q)) { this.rows.set(a[0], a[1]); return out([]); }
    if (q === 'SELECT key FROM changed WHERE updated > ?') return out([...this.rows].filter(([, u]) => u > a[0]).map(([key]) => ({ key })));
    if (/^SELECT key FROM changed WHERE key >= 'b:'/.test(q)) {
      const b = [...this.rows].filter(([k]) => k.startsWith('b:')).sort((x, y) => x[1] - y[1]);
      return out(b.slice(0, 1).map(([key]) => ({ key })));
    }
    if (q === 'DELETE FROM changed WHERE key = ?') { this.rows.delete(a[0]); return out([]); }
    if (q === 'DELETE FROM changed') { this.rows.clear(); return out([]); }
    throw new Error('FakeSql: unexpected ' + q);
  }
}

class FakeKV {
  constructor() { this.map = new Map(); }
  async get(k, type) {
    const v = this.map.get(k);
    if (!v) return null;
    return type === 'json' ? JSON.parse(v.value) : v.value;
  }
  async getWithMetadata(k) { const v = this.map.get(k); return v ? { value: v.value, metadata: v.metadata } : { value: null, metadata: null }; }
  async put(k, value, opts) { this.map.set(k, { value, metadata: opts && opts.metadata }); }
  async delete(k) { this.map.delete(k); }
  // As KV: pages of keys (2 per page here, so paging is tested), sorted.
  async list({ prefix = '', cursor } = {}) {
    const all = [...this.map.keys()].filter((k) => k.startsWith(prefix)).sort();
    const from = cursor ? Number(cursor) : 0, keys = all.slice(from, from + 2).map((name) => ({ name }));
    return from + 2 >= all.length ? { keys, list_complete: true } : { keys, list_complete: false, cursor: String(from + 2) };
  }
}

const PC_KEY = 'test-upload-key-0123456789';
const ID = '0123456789abcdef0123456789abcdef';
const ACCESS = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
const TOKEN = 'AbCdEfGhIjKlMnOpQrStUv'; // 22 characters
const sha = (s) => createHash('sha256').update(s).digest('hex');

async function load(options) {
  const dir = mkdtempSync(join(tmpdir(), 'gw-'));
  const file = join(dir, 'guest-worker.mjs');
  writeFileSync(file, build(options));
  return import(pathToFileURL(file).href);
}
const W = await load();

function setup() {
  const rooms = new Map(), env = { PC_KEY, GUEST: new FakeKV() };
  env.ROOMS = {
    idFromName: (n) => n,
    get(id) {
      if (!rooms.has(id)) {
        const sockets = [];
        const ctx = { storage: new FakeStorage(), acceptWebSocket: (ws) => sockets.push(ws), getWebSockets: () => sockets.filter((s) => !s.closed) };
        const room = new W.EventRoom(ctx, env);
        room.clock = Date.parse('2026-12-20T10:00:00Z');
        room.now = () => room.clock;
        // As the real stub: its fetch follows the room's redirects unless the request says 'manual'.
        rooms.set(id, { room, ctx, sockets, fetch: (r) => { assert.equal(r.redirect, 'manual', 'a room request must not follow redirects'); return room.fetch(r); } });
      }
      return rooms.get(id);
    },
  };
  return { env, rooms, room: () => env.ROOMS.get(ID) };
}

function snapshot(over = {}) {
  return {
    id: ID, slug: 'sam-and-alex', title: 'Sam & Alex', type: 'Wedding', startsAtUtc: '2026-12-20T09:00:00Z', timeZoneId: 'Australia/Sydney',
    durationMin: 90, hostMessage: 'Welcome', accent: '#aa3366', hasCover: false, state: 'Live', replayUntil: null, cloudUntil: null,
    cloudMediaUrl: 'https://live-media.example.com/live/' + ID + '/index.m3u8', pcMediaUrl: 'https://live.example.com/media/' + ID + '/live/index.m3u8',
    useCloud: true, chat: { enabled: true, slowModeSec: 0 }, showViewerCount: true, viewerCap: 0, words: ['darn'],
    access: [{ id: ACCESS, tokenHash: sha(TOKEN), pinHash: null, revoked: false, kind: 'View' }],
    ...over,
  };
}

const origin = 'https://watch.example.com';
const call = (env, path, init = {}) => W.default.fetch(new Request(origin + path, init), env);
const pc = (env, path, method = 'GET', body) => call(env, path, {
  method, headers: { Authorization: 'Bearer ' + PC_KEY, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body),
});
async function publish(env, over) { const r = await pc(env, '/pc/events/' + ID, 'PUT', snapshot(over)); assert.equal(r.status, 204); }
function cookieFrom(r) { return r.headers.getSetCookie().map((c) => c.split(';')[0]).join('; '); }
async function guestCookie(env) {
  const r = await call(env, '/e/sam-and-alex-' + TOKEN, { redirect: 'manual' });
  assert.equal(r.status, 302);
  assert.equal(r.headers.get('Location'), '/e/sam-and-alex');
  return cookieFrom(r);
}
async function connect(t, cookie, ip = '203.0.113.5') {
  const r = await call(t.env, '/e/sam-and-alex/room', { headers: { Cookie: cookie, Upgrade: 'websocket', 'CF-Connecting-IP': ip, 'User-Agent': 'Mozilla/5.0 Safari/605' } });
  assert.equal(r.status, 101);
  const s = t.room().sockets.at(-1);
  s.onClosed = (ws) => { ws.closing = t.room().room.webSocketClose(ws); };
  let n = 0;
  s.call = async (m, ...a) => {
    const i = ++n;
    await t.room().room.webSocketMessage(s, JSON.stringify({ i, m, a }));
    const reply = s.sent.map((x) => JSON.parse(x)).find((x) => x.i === i);
    if (reply.x) throw new Error(reply.x);
    return reply.r;
  };
  return s;
}

// ---- the PC's side

test('the PC API needs the upload key', async () => {
  const t = setup();
  assert.equal((await call(t.env, '/pc/check')).status, 401);
  assert.equal((await call(t.env, '/pc/check', { headers: { Authorization: 'Bearer wrong' } })).status, 401);
  assert.equal((await pc(t.env, '/pc/check')).status, 200);
  assert.equal((await pc(t.env, '/pc/events/' + ID, 'PUT', { id: 'other' })).status, 400);
});

test('publishing maps the address to the event; a new address drops the old one; deleting removes it', async () => {
  const t = setup();
  await publish(t.env);
  assert.equal(await t.env.GUEST.get('slug:sam-and-alex'), ID);
  await publish(t.env, { slug: 'sam-alex' });
  assert.equal(await t.env.GUEST.get('slug:sam-and-alex'), null);
  assert.equal(await t.env.GUEST.get('slug:sam-alex'), ID);
  assert.equal((await pc(t.env, '/pc/events/' + ID, 'DELETE')).status, 204);
  assert.equal(await t.env.GUEST.get('slug:sam-alex'), null);
  assert.equal((await call(t.env, '/e/sam-alex')).status, 404);
});

// ---- guests: links, cookies, PIN (SEC-03/04/05, D-018)

test('D-127: the PC can ask which events the site holds (all pages of KV), and only with the key', async () => {
  const t = setup();
  assert.equal((await call(t.env, '/pc/events')).status, 401);
  const ids = ['0123456789abcdef0123456789abcdef', '11111111111111111111111111111111', '22222222222222222222222222222222'];
  for (const [n, id] of ids.entries()) {
    assert.equal((await pc(t.env, '/pc/events/' + id, 'PUT', snapshot({ id, slug: 'event-' + n }))).status, 204);
  }
  t.env.GUEST.map.set('cover:33333333333333333333333333333333', { value: 'x' }); // a cover left without an address
  const r = await pc(t.env, '/pc/events');
  assert.equal(r.status, 200);
  assert.deepEqual((await r.json()).ids, [...ids, '33333333333333333333333333333333']);
  assert.equal((await pc(t.env, '/pc/events/' + ids[1], 'DELETE')).status, 204);
  assert.deepEqual((await (await pc(t.env, '/pc/events')).json()).ids, [ids[0], ids[2], '33333333333333333333333333333333']);
});

test('a private link sets the cookie and opens the page; without it the page is "not found"', async () => {
  const t = setup();
  await publish(t.env);
  assert.equal((await call(t.env, '/e/sam-and-alex')).status, 404);
  assert.equal((await call(t.env, '/e/sam-and-alex-' + 'x'.repeat(22), { redirect: 'manual' })).status, 404);
  const cookie = await guestCookie(t.env);
  assert.match(cookie, new RegExp('es_' + ID + '=.+; esv_' + ID + '='));
  const page = await call(t.env, '/e/sam-and-alex', { headers: { Cookie: cookie } });
  assert.equal(page.status, 200);
  const html = await page.text();
  assert.doesNotMatch(html, /signalr/);
  assert.match(html, /room-socket\.js/);
  const csp = page.headers.get('Content-Security-Policy');
  assert.match(csp, /media-src 'self' blob: https:\/\/live-media\.example\.com https:\/\/live\.example\.com;/);
  assert.match(csp, /script-src 'self';/);
  assert.equal(page.headers.get('X-Frame-Options'), 'DENY');
});

test('info gives the cloud video with the PC as fallback (with a ticket), and the room', async () => {
  const t = setup();
  await publish(t.env);
  const cookie = await guestCookie(t.env);
  const info = await (await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: cookie } })).json();
  assert.equal(info.state, 'live');
  assert.equal(info.mediaUrl, snapshot().cloudMediaUrl);
  assert.equal(info.room, '/e/sam-and-alex/room');
  const m = new RegExp('^https://live\\.example\\.com/media/' + ID + '/t/([A-Za-z0-9_-]+)/live/index\\.m3u8$').exec(info.fallbackMediaUrl);
  assert.ok(m, info.fallbackMediaUrl);
  // The PC checks the ticket: event, expiry (12 h), HMAC with the "media-ticket" key.
  const bytes = Buffer.from(m[1], 'base64url');
  assert.equal(bytes.length, 40);
  assert.equal(bytes.subarray(0, 16).toString('hex'), ID);
  assert.equal(Number(bytes.readBigInt64BE(16)) * 1000, t.room().room.clock + 12 * 3600000);
  const key = new Uint8Array(await webcrypto.subtle.sign('HMAC', await webcrypto.subtle.importKey('raw', new TextEncoder().encode(PC_KEY), { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']), new TextEncoder().encode('media-ticket')));
  const mac = new Uint8Array(await webcrypto.subtle.sign('HMAC', await webcrypto.subtle.importKey('raw', key, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']), bytes.subarray(0, 24)));
  assert.deepEqual(Buffer.from(mac.subarray(0, 16)), bytes.subarray(24));
});

test('after the cloud copy is gone a replay plays from the PC alone; past its date the replay has ended', async () => {
  const t = setup();
  await publish(t.env, { state: 'Ended', replayUntil: '2026-12-27T10:00:00Z', cloudUntil: '2026-12-19T10:00:00Z' });
  const cookie = await guestCookie(t.env);
  let info = await (await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: cookie } })).json();
  assert.equal(info.state, 'replay');
  assert.match(info.mediaUrl, /^https:\/\/live\.example\.com\/media\/.+\/t\//);
  assert.equal(info.fallbackMediaUrl, null);
  t.room().room.clock = Date.parse('2026-12-28T00:00:00Z');
  info = await (await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: cookie } })).json();
  assert.equal(info.state, 'ended');
  assert.equal(info.mediaUrl, null);
});

test('a revoked link stops working at once, also with its cookie (FR-EVT-04)', async () => {
  const t = setup();
  await publish(t.env);
  const cookie = await guestCookie(t.env);
  const ws = await connect(t, cookie);
  await ws.call('Join', 'sam-and-alex', 'Ann');
  await publish(t.env, { access: [{ ...snapshot().access[0], revoked: true }] });
  assert.equal(ws.closed, 4003);
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: cookie } })).status, 404);
  assert.equal((await call(t.env, '/e/sam-and-alex-' + TOKEN, { redirect: 'manual' })).status, 404);
});

test('a cookie made with another key or for another event is refused', async () => {
  const t = setup();
  await publish(t.env);
  const good = await guestCookie(t.env);
  const value = good.split(';')[0].split('=')[1];
  const forged = await W.protectCookie(new TextEncoder().encode('other'), ID, ACCESS, null, Date.now() + 86400000);
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: `es_${ID}=${forged}` } })).status, 404);
  const tampered = value.slice(0, -2) + (value.endsWith('AA') ? 'BB' : 'AA');
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: `es_${ID}=${tampered}` } })).status, 404);
});

async function pinHash(pin, iterations = 1000) {
  const salt = webcrypto.getRandomValues(new Uint8Array(16));
  const key = await webcrypto.subtle.importKey('raw', new TextEncoder().encode(pin), 'PBKDF2', false, ['deriveBits']);
  const bits = await webcrypto.subtle.deriveBits({ name: 'PBKDF2', hash: 'SHA-256', salt, iterations }, key, 256);
  return `pbkdf2-sha256$${iterations}$${Buffer.from(salt).toString('base64')}$${Buffer.from(bits).toString('base64')}`;
}

test('PIN: the right one opens the event; 5 wrong ones lock that address for 10 minutes (SEC-05)', async () => {
  const t = setup();
  await publish(t.env, { access: [{ ...snapshot().access[0], pinHash: await pinHash('4821') }] });
  const cookie = await guestCookie(t.env);
  const info = await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: cookie } });
  assert.equal(info.status, 401);
  assert.equal((await info.json()).state, 'pin');
  const tryPin = (pin, ip = '198.51.100.7') => call(t.env, '/e/sam-and-alex/pin', {
    method: 'POST', headers: { Cookie: cookie, 'CF-Connecting-IP': ip, 'Content-Type': 'application/json' }, body: JSON.stringify({ pin }),
  });
  for (let k = 0; k < 5; k++) assert.equal((await tryPin('0000')).status, 401);
  const locked = await tryPin('4821');
  assert.equal(locked.status, 429);
  assert.equal(locked.headers.get('Retry-After'), '600');
  const other = await tryPin('4821', '198.51.100.8'); // another address isn't locked
  assert.equal(other.status, 200);
  const opened = cookieFrom(other);
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: opened } })).status, 200);
  t.room().room.clock += 10 * 60000 + 1;
  assert.equal((await tryPin('4821')).status, 200);
  // The address is never stored, only a keyed hash of it (PRIV-01).
  assert.ok([...t.room().ctx.storage.map.keys()].every((k) => !k.includes('198.51')));
});

test('D-124: a PIN added or changed later asks guests already in for it; their chat socket is closed', async () => {
  const t = setup();
  await publish(t.env);
  const cookie = await guestCookie(t.env);
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: cookie } })).status, 200);
  const ws = await connect(t, cookie);
  await ws.call('Join', 'sam-and-alex', 'Ann');
  // A PIN is added: the old cookie no longer opens the event, the open socket is closed.
  const first = await pinHash('4821');
  await publish(t.env, { access: [{ ...snapshot().access[0], pinHash: first }] });
  assert.equal(ws.closed, 4003);
  const info = await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: cookie } });
  assert.equal(info.status, 401);
  assert.equal((await info.json()).state, 'pin');
  const tryPin = (c, pin) => call(t.env, '/e/sam-and-alex/pin', {
    method: 'POST', headers: { Cookie: c, 'CF-Connecting-IP': '198.51.100.9', 'Content-Type': 'application/json' }, body: JSON.stringify({ pin }),
  });
  const ok = await tryPin(cookie, '4821');
  assert.equal(ok.status, 200);
  const withPin = cookieFrom(ok);
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: withPin } })).status, 200);
  // Opening the link again keeps the PIN entered.
  const again = cookieFrom(await call(t.env, '/e/sam-and-alex-' + TOKEN, { redirect: 'manual', headers: { Cookie: withPin } }));
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: again } })).status, 200);
  const ws2 = await connect(t, withPin);
  await ws2.call('Join', 'sam-and-alex', 'Ann');
  // The PIN changes (same digits: a new hash): asked again, socket closed.
  await publish(t.env, { access: [{ ...snapshot().access[0], pinHash: await pinHash('4821') }] });
  assert.equal(ws2.closed, 4003);
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: withPin } })).status, 401);
  // Publishing the same PIN again closes nothing.
  const now = cookieFrom(await tryPin(withPin, '4821'));
  const ws3 = await connect(t, now);
  await ws3.call('Join', 'sam-and-alex', 'Ann');
  const snap = t.room().room._snap;
  await publish(t.env, { access: snap.access, title: 'Sam & Alex (renamed)' });
  assert.equal(ws3.closed, null);
  // PIN removed: everyone in.
  await publish(t.env);
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: cookie } })).status, 200);
});

test('D-124: a cookie from before (PIN ok byte, no stamp) still opens an event without a PIN, and asks for the PIN otherwise', async () => {
  const t = setup();
  await publish(t.env);
  const key = await W.purposeKey(PC_KEY, 'guest-cookie');
  const legacy = await legacyCookie(key, true);
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: `es_${ID}=${legacy}` } })).status, 200);
  await publish(t.env, { access: [{ ...snapshot().access[0], pinHash: await pinHash('4821') }] });
  assert.equal((await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: `es_${ID}=${legacy}` } })).status, 401);
});

async function legacyCookie(key, pinOk) {
  const buf = new Uint8Array(57);
  buf.set(Buffer.from(ID, 'hex'), 0);
  buf.set(Buffer.from(ACCESS, 'hex'), 16);
  buf[32] = pinOk ? 1 : 0;
  new DataView(buf.buffer).setBigInt64(33, BigInt(Math.floor(Date.parse('2027-01-01T00:00:00Z') / 1000)));
  const k = await webcrypto.subtle.importKey('raw', key, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  buf.set(new Uint8Array(await webcrypto.subtle.sign('HMAC', k, buf.subarray(0, 41))).subarray(0, 16), 41);
  return Buffer.from(buf).toString('base64url');
}

test('the calendar file and the privacy page', async () => {
  const t = setup();
  await publish(t.env);
  const cookie = await guestCookie(t.env);
  const ics = await (await call(t.env, '/e/sam-and-alex/event.ics', { headers: { Cookie: cookie } })).text();
  assert.match(ics, /DTSTART:20261220T090000Z\r\nDTEND:20261220T103000Z\r\n/);
  assert.match(ics, /URL:https:\/\/watch\.example\.com\/e\/sam-and-alex\r\n/);
  assert.ok(ics.split('\r\n').every((l) => Buffer.byteLength(l) <= 75));
  assert.equal((await call(t.env, '/e/sam-and-alex/event.ics')).status, 404);
  assert.equal((await call(t.env, '/privacy')).status, 200);
  assert.equal((await call(t.env, '/vendor/hls.js/hls.light.min.js')).status, 200);
  assert.equal((await call(t.env, '/vendor/signalr/signalr.min.js')).status, 404);
  assert.equal((await call(t.env, '/assets/camera.js')).status, 404);
});

// ---- the room: chat, reactions, viewers (FR-WEB-05/06/08, FR-MOD-*)

test('join, chat with the rules from ChatService, and the PC sees it all', async () => {
  const t = setup();
  await publish(t.env);
  const cookie = await guestCookie(t.env);
  const a = await connect(t, cookie);
  const j = await a.call('Join', 'sam-and-alex', '  Ann   Lee ');
  assert.equal(j.state, 'live');
  assert.equal(j.viewerCount, 1);
  assert.deepEqual(j.chat, { enabled: true, slowModeSec: 0 });
  assert.equal((await a.call('SendChat', '   ')).error, 'Type a message first.');
  assert.equal((await a.call('SendChat', 'x'.repeat(301))).error, 'Messages can be up to 300 characters.');
  const sent = await a.call('SendChat', 'Oh darn, so lovely! Darned good.');
  assert.ok(sent.ok);
  assert.equal(sent.message.text, 'Oh ****, so lovely! Darned good.');
  assert.equal(sent.message.author, 'Ann Lee');
  assert.match((await a.call('SendChat', 'again')).error, /^Slow mode — you can send another message in 2 s\.$/);
  t.room().room.clock += 2000;
  assert.ok((await a.call('SendChat', 'again')).ok);
  assert.equal(a.events('Chat').length, 2);

  const follow = await (await pc(t.env, `/pc/events/${ID}/room?after=0&since=0`)).json();
  assert.equal(follow.viewerCount, 1);
  assert.equal(follow.messages.length, 2);
  assert.equal(follow.viewers[0].name, 'Ann Lee');
  assert.equal(follow.viewers[0].ua, 'Safari');
  t.room().room.clock += 30000;
  const after = await (await pc(t.env, `/pc/events/${ID}/room?after=${follow.messages[0].id}&since=${follow.now}`)).json();
  assert.equal(after.messages.length, 1);
  assert.equal(after.viewers.length, 1); // still watching: always listed, with the time so far
  assert.equal(after.viewers[0].watchS, 32);
  a.close(1000);
  await a.closing;
  const left = await (await pc(t.env, `/pc/events/${ID}/room?since=${after.now - 1000}`)).json();
  assert.equal(left.viewers[0].watchS, 32);
});

test('D-129: after the first follow, the PC gets only what changed, read from the index, not every viewer and report', async () => {
  const t = setup();
  await publish(t.env);
  const a = await connect(t, await guestCookie(t.env), '203.0.113.5'), b = await connect(t, await guestCookie(t.env), '203.0.113.6');
  await a.call('Join', 'sam-and-alex', 'Ann');
  await b.call('Join', 'sam-and-alex', 'Bob');
  const beacon = { session: '0123456789abcdef', stalls: 0, stalledS: 0, watchedS: 10, source: 'cloud', player: 'hlsjs' };
  await a.call('PlayerStats', beacon);
  const first = await (await pc(t.env, `/pc/events/${ID}/room?after=0&since=0`)).json();
  assert.equal(first.beacons.length, 1);
  t.room().room.clock += 5000;
  b.close(1000);
  await b.closing; // Bob leaves: his record changes
  const storage = t.room().ctx.storage;
  storage.lists = [];
  const next = await (await pc(t.env, `/pc/events/${ID}/room?after=0&since=${first.now}`)).json();
  assert.deepEqual(storage.lists.filter((p) => p === 'v:' || p === 'b:'), [], 'no whole-list reads');
  assert.equal(next.beacons.length, 0, 'the report did not change');
  assert.equal(next.viewers.length, 2, 'Bob (changed) and Ann (still watching)');
  await a.call('PlayerStats', { ...beacon, watchedS: 20 });
  const third = await (await pc(t.env, `/pc/events/${ID}/room?after=0&since=${next.now - 1}`)).json();
  assert.deepEqual(third.beacons.map((x) => x.watchedS), [20]);
});

test('D-129: a new player\u2019s report is counted, not listed; at the limit the oldest goes', async () => {
  const t = setup();
  await publish(t.env);
  const ws = await connect(t, await guestCookie(t.env));
  await ws.call('Join', 'sam-and-alex', 'Ann');
  const beacon = (session) => ({ session, stalls: 0, stalledS: 0, watchedS: 1, source: 'pc', player: 'native' });
  await ws.call('PlayerStats', beacon('000000000000000a'));
  t.room().room.clock += 1000;
  await ws.call('PlayerStats', beacon('000000000000000b'));
  const storage = t.room().ctx.storage;
  assert.equal(storage.map.get('bcount'), 2);
  storage.lists = [];
  storage.map.set('bcount', 5000); // as if full
  t.room().room.clock += 1000;
  await ws.call('PlayerStats', beacon('000000000000000c'));
  assert.deepEqual(storage.lists, [], 'no list');
  assert.ok(!storage.map.has('b:000000000000000a'), 'the oldest report went');
  assert.ok(storage.map.has('b:000000000000000c'));
  assert.equal(storage.map.get('bcount'), 5000);
});

test('D-129: once the replay has expired the room removes guests\u2019 data (PRIV-03); address hashes go after 30 days (PRIV-01)', async () => {
  const t = setup();
  await publish(t.env);
  const cookie = await guestCookie(t.env);
  const ws = await connect(t, cookie);
  await ws.call('Join', 'sam-and-alex', 'Ann');
  await ws.call('SendChat', 'Lovely');
  const room = t.room().room, storage = t.room().ctx.storage;
  assert.equal(storage.alarm, room.clock + 24 * 3600000, 'the daily check is set once there is data');
  ws.close(1000);
  await ws.closing;

  // 31 days later, still before the replay ends: only the address hash goes.
  await publish(t.env, { state: 'Ended', replayUntil: '2027-03-01T00:00:00Z', dataUntil: '2027-03-01T00:00:00Z' });
  room.clock += 31 * 86400000;
  await room.alarm();
  const viewer = [...storage.map].find(([k]) => k.startsWith('v:'))[1];
  assert.equal(viewer.ip, null);
  assert.equal(viewer.name, 'Ann');
  assert.ok([...storage.map.keys()].some((k) => k.startsWith('m:')), 'chat kept until the replay expires');
  assert.ok(storage.alarm > room.clock, 'checks again tomorrow');

  // After the replay's end: chat, viewers, reports go; the event stays (its page says it has ended).
  room.clock = Date.parse('2027-03-01T00:00:01Z');
  await room.alarm();
  assert.deepEqual([...storage.map.keys()].filter((k) => k !== 'snap'), []);
  assert.equal(storage.sqlRows.size, 0);
  const info = await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: await guestCookie(t.env) } }); // the first cookie has expired by now
  assert.equal(info.status, 200);
  assert.equal((await info.json()).state, 'ended');
});

test('D-129: without dataUntil (a PC from before), the replay\u2019s end is used; deleting the event removes its timer', async () => {
  const t = setup();
  await publish(t.env, { state: 'Ended', replayUntil: '2027-01-10T00:00:00Z' });
  const room = t.room().room, storage = t.room().ctx.storage;
  await room.addMessage({ author: 'Host', text: 'Thanks', host: true });
  room.clock = Date.parse('2027-01-10T00:00:01Z');
  await room.alarm();
  assert.ok(![...storage.map.keys()].some((k) => k.startsWith('m:')));
  await room.addMessage({ author: 'Host', text: 'Again', host: true });
  assert.ok(storage.alarm);
  assert.equal((await pc(t.env, '/pc/events/' + ID, 'DELETE')).status, 204);
  assert.equal(storage.alarm, null);
  assert.equal(storage.map.size, 0);
});

test('host moderation from the PC: post, delete, pin, mute', async () => {
  const t = setup();
  await publish(t.env);
  const a = await connect(t, await guestCookie(t.env));
  await a.call('Join', 'sam-and-alex', 'Ann');
  const m = (await a.call('SendChat', 'hello')).message;
  const host = await (await pc(t.env, `/pc/events/${ID}/chat`, 'POST', { author: 'Sam', text: 'Thanks all' })).json();
  assert.equal(host.message.isHost, true);
  await pc(t.env, `/pc/events/${ID}/pin`, 'POST', { id: host.message.id });
  assert.equal(a.events('Pinned').at(-1).text, 'Thanks all');
  await pc(t.env, `/pc/events/${ID}/delete`, 'POST', { id: host.message.id });
  assert.deepEqual(a.events('ChatDeleted'), [host.message.id]);
  assert.equal(a.events('Pinned').at(-1), null);
  const viewer = a.deserializeAttachment().viewer;
  assert.equal((await pc(t.env, `/pc/events/${ID}/mute`, 'POST', { viewer, muted: true })).status, 200);
  t.room().room.clock += 5000;
  assert.equal((await a.call('SendChat', 'hi')).error, "You can't post messages in this chat.");
  const b = await connect(t, await guestCookie(t.env));
  const j = await b.call('Join', 'sam-and-alex', 'Bo');
  assert.deepEqual(j.messages.map((x) => x.id), [m.id]);
});

test('chat settings and state reach the guests; chat closes when the event ends', async () => {
  const t = setup();
  await publish(t.env);
  const a = await connect(t, await guestCookie(t.env));
  await a.call('Join', 'sam-and-alex', 'Ann');
  await publish(t.env, { chat: { enabled: true, slowModeSec: 30 } });
  assert.deepEqual(a.events('ChatSettings'), [{ enabled: true, slowModeSec: 30 }]);
  await publish(t.env, { chat: { enabled: true, slowModeSec: 30 }, state: 'Ended', replayUntil: '2026-12-27T10:00:00Z' });
  assert.deepEqual(a.events('State'), ['replay']);
  assert.equal((await a.call('SendChat', 'hi')).error, 'Chat is closed — the event has ended.');
  await publish(t.env, { chat: { enabled: false, slowModeSec: 30 }, state: 'Live' });
  assert.equal((await a.call('SendChat', 'hi')).error, 'Chat is turned off by the host.');
});

test('guests who opened the page before the cloud copy was ready are told when it is (D-120)', async () => {
  const t = setup();
  await publish(t.env, { cloudMediaUrl: null });
  const cookie = await guestCookie(t.env);
  const before = await (await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: cookie } })).json();
  assert.match(before.mediaUrl, /^https:\/\/live\.example\.com\/media\/.+\/t\//, 'the PC (with a ticket) until the cloud is ready');
  const a = await connect(t, cookie);
  await a.call('Join', 'sam-and-alex', 'Ann');
  await publish(t.env, { cloudMediaUrl: null, hostMessage: 'Hi' });
  assert.deepEqual(a.events('State'), [], 'nothing about the video changed');
  await publish(t.env);
  assert.deepEqual(a.events('State'), ['live'], 'the page asks for its info again');
  const after = await (await call(t.env, '/e/sam-and-alex/info', { headers: { Cookie: cookie } })).json();
  assert.equal(after.mediaUrl, snapshot().cloudMediaUrl);
});

test('viewers: one count per guest, a cap that still lets a guest back in, watch time on leaving (FR-WEB-08)', async () => {
  const t = setup();
  await publish(t.env, { viewerCap: 1 });
  const cookie = await guestCookie(t.env);
  const a = await connect(t, cookie);
  await a.call('Join', 'sam-and-alex', 'Ann');
  const a2 = await connect(t, cookie); // same guest, second tab
  assert.equal((await a2.call('Join', 'sam-and-alex', 'Ann')).full, false);
  const b = await connect(t, await guestCookie(t.env));
  const jb = await b.call('Join', 'sam-and-alex', 'Bo');
  assert.equal(jb.full, true);
  assert.deepEqual(a.events('ViewerCount'), [1, 1]);
  t.room().room.clock += 90000;
  a.close(1000);
  await a.closing; // Cloudflare runs a room's events one at a time
  a2.close(1000);
  await a2.closing;
  assert.deepEqual(b.events('ViewerCount'), []);
  const follow = await (await pc(t.env, `/pc/events/${ID}/room?after=0&since=0`)).json();
  assert.equal(follow.viewerCount, 0);
  assert.equal(follow.peak, 1);
  assert.equal(follow.viewers[0].watchS, 180);
});

test('D-137: reactions from many guests go out together, as counts, once per 250 ms', async () => {
  const t = setup();
  await publish(t.env);
  const cookie = await guestCookie(t.env);
  const guests = [];
  for (let i = 0; i < 5; i++) {
    const g = await connect(t, cookie, '203.0.113.' + (10 + i));
    await g.call('Join', 'sam-and-alex', 'G' + i);
    guests.push(g);
  }
  for (const g of guests) await g.call('SendReaction', g === guests[0] ? 'clap' : 'heart');
  for (const g of guests) assert.deepEqual(g.events('Reactions'), [], 'nothing yet: collected first');
  await new Promise((r) => setTimeout(r, 300)); // the room's own timer
  for (const g of guests) assert.deepEqual(g.events('Reactions'), [{ clap: 1, heart: 4 }], 'one message each');
  t.room().room.flushReactions();
  for (const g of guests) assert.equal(g.events('Reactions').length, 1, 'nothing more to send');
});

test('reactions are limited per socket; player state and measurements reach the PC (D-086, D-088)', async () => {
  const t = setup();
  await publish(t.env);
  const a = await connect(t, await guestCookie(t.env));
  await a.call('Join', 'sam-and-alex', 'Ann');
  await a.call('SendReaction', 'heart');
  await a.call('SendReaction', 'heart');
  await a.call('SendReaction', 'bomb');
  t.room().room.clock += 700;
  await a.call('SendReaction', 'clap');
  t.room().room.flushReactions();
  assert.deepEqual(a.events('Reactions'), [{ heart: 1, clap: 1 }]);

  await a.call('PlayerState', 'loading');
  let p = (await (await pc(t.env, `/pc/events/${ID}/room`)).json()).playback;
  assert.deepEqual(p, { watching: 1, buffering: 0 });
  t.room().room.clock += 8001;
  p = (await (await pc(t.env, `/pc/events/${ID}/room`)).json()).playback;
  assert.deepEqual(p, { watching: 1, buffering: 1 });
  await a.call('PlayerState', 'away');
  p = (await (await pc(t.env, `/pc/events/${ID}/room`)).json()).playback;
  assert.deepEqual(p, { watching: 0, buffering: 0 });

  const beacon = { session: '0123456789abcdef', firstFrameMs: 900, stalls: 1, stalledS: 2.5, watchedS: 60, source: 'cloud', player: 'hlsjs', fallbacks: 0, fallbackWhy: null, quality: 720, picked: 0 };
  await a.call('PlayerStats', beacon);
  await a.call('PlayerStats', { ...beacon, session: 'nope' });
  await a.call('PlayerStats', { ...beacon, session: 'fedcba9876543210', quality: 99999 });
  const f = await (await pc(t.env, `/pc/events/${ID}/room?since=0`)).json();
  assert.deepEqual(f.beacons, [beacon]);
});

test('the room is closed to a guest without access, and to calls before Join', async () => {
  const t = setup();
  await publish(t.env);
  const r = await call(t.env, '/e/sam-and-alex/room', { headers: { Upgrade: 'websocket' } });
  assert.equal(r.status, 403);
  const cookie = await guestCookie(t.env);
  const other = await call(t.env, '/e/sam-and-alex/room', { headers: { Upgrade: 'websocket', Cookie: cookie, Origin: 'https://evil.example' } });
  assert.equal(other.status, 403);
  const a = await connect(t, await guestCookie(t.env));
  assert.equal((await a.call('SendChat', 'hi')).error, 'Not joined.');
  await assert.rejects(a.call('Nope'), /Unknown call/);
});

test('beacon checks match GuestPlaybackTracker', () => {
  const ok = { session: '0123456789abcdef', stalls: 0, stalledS: 0, watchedS: 0, source: 'pc', player: 'native' };
  assert.ok(W.validBeacon(ok));
  assert.ok(!W.validBeacon({ ...ok, stalls: -1 }));
  assert.ok(!W.validBeacon({ ...ok, watchedS: 172801 }));
  assert.ok(!W.validBeacon({ ...ok, source: 'x' }));
  assert.ok(!W.validBeacon({ ...ok, firstFrameMs: 600001 }));
  assert.ok(!W.validBeacon({ ...ok, picked: 4321 }));
  assert.ok(W.validBeacon({ ...ok, behindS: 7.4 }), 'D-123');
  assert.ok(!W.validBeacon({ ...ok, behindS: -1 }));
  assert.ok(!W.validBeacon({ ...ok, behindS: 601 }));
});

test('names and words are cleaned as on the PC', () => {
  assert.equal(W.cleanName('  a\u0007b   c  '), 'ab c');
  assert.equal(W.cleanName('x'.repeat(50)).length, 40);
  assert.equal(W.cleanName('   '), null);
  assert.equal(W.cleanText('a\n\n\n\nb'), 'a\n\nb');
  assert.equal(W.mask('Café café cafés', ['café']), '**** **** cafés');
});

test('without the player inside, the Worker fetches it once, checks its SHA-256 and keeps it', async () => {
  const S = await load({ fetchHls: true });
  const real = readFileSync(new URL('../../web/vendor/hls.js/hls.light.min.js', import.meta.url));
  const env = { PC_KEY, GUEST: new FakeKV() };
  const urls = [];
  const saved = globalThis.fetch;
  try {
    globalThis.fetch = async (url) => { urls.push(url); return new BaseResponse(urls.length === 1 ? 'tampered' : real); };
    const r = await S.default.fetch(new Request(origin + '/vendor/hls.js/hls.light.min.js'), env);
    assert.equal(r.status, 200);
    assert.equal(Buffer.from(await r.arrayBuffer()).length, real.length);
    assert.match(urls[0], /^https:\/\/cdn\.jsdelivr\.net\/npm\/hls\.js@[\d.]+\/dist\/hls\.light\.min\.js$/);
    assert.equal(urls.length, 2, 'the tampered copy was refused, the second address used');
    globalThis.fetch = async () => { throw new Error('no network'); };
    assert.equal((await S.default.fetch(new Request(origin + '/vendor/hls.js/hls.light.min.js'), env)).status, 200, 'kept in KV');
    assert.equal((await S.default.fetch(new Request(origin + '/vendor/hls.js/hls.light.min.js'), { PC_KEY, GUEST: new FakeKV() })).status, 503);
  } finally { globalThis.fetch = saved; }
});

test('the file to upload exports only what the Workers runtime accepts (the handler and the room class)', async () => {
  const code = build({ fetchHls: true, deploy: true });
  assert.deepEqual(code.match(/^export \S+ \S+/gm), ['export default {', 'export class EventRoom']);
  const dir = mkdtempSync(join(tmpdir(), 'gw-'));
  writeFileSync(join(dir, 'w.mjs'), code);
  const D = await import(pathToFileURL(join(dir, 'w.mjs')).href);
  assert.deepEqual(Object.keys(D).sort(), ['EventRoom', 'default']);
});
