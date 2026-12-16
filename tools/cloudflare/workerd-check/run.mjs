// D-129 / D-125 check in the real Workers runtime (workerd), which the node tests only imitate: the guest room's SQL
// index, follow and retention alarm, the PIN socket close, and the control page's SignInGuard under 50 guesses at once.
// Needs miniflare (it comes with wrangler; not a dependency of the repo):
//   npm i --prefix /tmp/wr wrangler && NODE_PATH=/tmp/wr/node_modules node tools/cloudflare/workerd-check/run.mjs
import { createRequire } from 'node:module';
import { mkdtempSync, writeFileSync, copyFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from '../build-guest-worker.mjs';
import assert from 'node:assert/strict';
import { createHash, webcrypto } from 'node:crypto';
const here = dirname(fileURLToPath(import.meta.url));
const mf = createRequire(join(process.env.NODE_PATH || '.', 'x.js'))('miniflare');
// Miniflare 5 has a new option shape; it converts the older (v4) one, which is what is written here.
const Miniflare = class extends mf.Miniflare { constructor(o) { super(mf.convertV4MiniflareOptions ? mf.convertV4MiniflareOptions(o) : o); } };
const work = mkdtempSync(join(tmpdir(), 'workerd-check-'));
writeFileSync(join(work, 'guest-worker.js'), build());
copyFileSync(join(here, 'guest-entry.js'), join(work, 'guest-entry.js'));
const PC_KEY = 'test-upload-key-0123456789', ID = '0123456789abcdef0123456789abcdef', ACCESS = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', TOKEN = 'AbCdEfGhIjKlMnOpQrStUv';
const sha = (s) => createHash('sha256').update(s).digest('hex');
async function pinHash(pin) {
  const salt = webcrypto.getRandomValues(new Uint8Array(16));
  const k = await webcrypto.subtle.importKey('raw', new TextEncoder().encode(pin), 'PBKDF2', false, ['deriveBits']);
  const bits = await webcrypto.subtle.deriveBits({ name: 'PBKDF2', hash: 'SHA-256', salt, iterations: 1000 }, k, 256);
  return `pbkdf2-sha256$1000$${Buffer.from(salt).toString('base64')}$${Buffer.from(bits).toString('base64')}`;
}
const snap = (over = {}) => ({ id: ID, slug: 'sam-and-alex', title: 'Sam & Alex', type: 'Wedding', startsAtUtc: '2026-12-20T09:00:00Z', timeZoneId: 'Australia/Sydney',
  durationMin: 90, hostMessage: null, accent: '#aa3366', hasCover: false, state: 'Live', replayUntil: null, cloudUntil: null, cloudMediaUrl: null,
  pcMediaUrl: 'https://live.example.com/media/x/live/index.m3u8', useCloud: true, chat: { enabled: true, slowModeSec: 0 }, showViewerCount: true, viewerCap: 0, words: [],
  access: [{ id: ACCESS, tokenHash: sha(TOKEN), pinHash: null, revoked: false, kind: 'View' }], ...over });

// ---------------- guest site
const g = new Miniflare({ workers: [{
  name: 'guest', modulesRoot: work,
  modules: ['guest-entry.js', 'guest-worker.js'].map((f) => ({ type: 'ESModule', path: join(work, f) })), compatibilityDate: '2026-12-01',
  kvNamespaces: ['GUEST'], bindings: { PC_KEY }, durableObjects: { ROOMS: { className: 'TestRoom', useSQLite: true } },
}] });
const o = 'https://watch.example.com';
const pc = (path, method = 'GET', body) => g.dispatchFetch(o + path, { method, headers: { Authorization: 'Bearer ' + PC_KEY, 'Content-Type': 'application/json' }, body: body && JSON.stringify(body) });
assert.equal((await pc('/pc/events/' + ID, 'PUT', snap())).status, 204);
assert.deepEqual((await (await pc('/pc/events')).json()).ids, [ID]);
const link = await g.dispatchFetch(o + '/e/sam-and-alex-' + TOKEN, { redirect: 'manual' });
assert.equal(link.status, 302);
const cookie = link.headers.getSetCookie().map((c) => c.split(';')[0]).join('; ');
assert.equal((await g.dispatchFetch(o + '/e/sam-and-alex/info', { headers: { Cookie: cookie } })).status, 200);
// The chat socket, the change index and the follow.
const up = await g.dispatchFetch(o + '/e/sam-and-alex/room', { headers: { Cookie: cookie, Upgrade: 'websocket', 'CF-Connecting-IP': '203.0.113.5' } });
assert.equal(up.status, 101);
const ws = up.webSocket; ws.accept();
const replies = []; let closed = null;
ws.addEventListener('message', (e) => replies.push(JSON.parse(e.data)));
ws.addEventListener('close', (e) => { closed = e.code; });
const callWs = async (i, m, ...a) => { ws.send(JSON.stringify({ i, m, a })); for (let k = 0; k < 100 && !replies.find((r) => r.i === i); k++) await new Promise((r) => setTimeout(r, 20)); return replies.find((r) => r.i === i); };
assert.ok((await callWs(1, 'Join', 'sam-and-alex', 'Ann')).r, 'joined');
await callWs(2, 'PlayerStats', { session: '0123456789abcdef', stalls: 0, stalledS: 0, watchedS: 5, source: 'pc', player: 'native' });
assert.ok((await callWs(3, 'SendChat', 'Hello')).r.ok);
const f1 = await (await pc(`/pc/events/${ID}/room?after=0&since=0`)).json();
assert.equal(f1.viewers.length, 1); assert.equal(f1.beacons.length, 1); assert.equal(f1.messages.length, 1);
await new Promise((r) => setTimeout(r, 30));
const f2 = await (await pc(`/pc/events/${ID}/room?after=1&since=${f1.now}`)).json();
assert.equal(f2.beacons.length, 0, 'nothing changed: from the SQL index');
assert.equal(f2.viewers.length, 1, 'still connected');
await callWs(4, 'PlayerStats', { session: '0123456789abcdef', stalls: 1, stalledS: 2, watchedS: 9, source: 'pc', player: 'native' });
const f3 = await (await pc(`/pc/events/${ID}/room?after=1&since=${f1.now}`)).json();
assert.deepEqual(f3.beacons.map((b) => b.watchedS), [9]);
// D-124: a PIN added closes the socket; the cookie asks for the PIN.
await pc('/pc/events/' + ID, 'PUT', snap({ access: [{ ...snap().access[0], pinHash: await pinHash('4821') }] }));
for (let k = 0; k < 50 && closed === null; k++) await new Promise((r) => setTimeout(r, 20));
assert.equal(closed, 4003);
assert.equal((await g.dispatchFetch(o + '/e/sam-and-alex/info', { headers: { Cookie: cookie } })).status, 401);
const pin = await g.dispatchFetch(o + '/e/sam-and-alex/pin', { method: 'POST', headers: { Cookie: cookie, 'Content-Type': 'application/json', 'CF-Connecting-IP': '198.51.100.1' }, body: JSON.stringify({ pin: '4821' }) });
assert.equal(pin.status, 200);
const withPin = pin.headers.getSetCookie().map((c) => c.split(';')[0]).join('; ');
assert.equal((await g.dispatchFetch(o + '/e/sam-and-alex/info', { headers: { Cookie: withPin } })).status, 200);
// D-129: retention, in the real runtime (SQL and alarms).
const room = (await g.getDurableObjectNamespace('ROOMS')).get((await g.getDurableObjectNamespace('ROOMS')).idFromName(ID));
const t = (kind, shift = 0) => room.fetch('https://x/', { headers: { 'X-Test': kind, 'X-Shift': String(shift) } }).then((r) => r.json());
const before = await t('look');
assert.ok(before.alarm > Date.now(), 'a daily check is set');
assert.ok(before.idx >= 2, 'viewer and report indexed');
await pc('/pc/events/' + ID, 'PUT', snap({ state: 'Ended', replayUntil: '2026-12-21T00:00:00Z', dataUntil: '2026-12-21T00:00:00Z', access: [{ ...snap().access[0], pinHash: null }] }));
const after = await t('alarm', 400 * 86400000);
assert.deepEqual(after.keys, ['snap'], 'only the event is left');
assert.equal(after.idx, 0);
assert.equal((await pc('/pc/events/' + ID, 'DELETE')).status, 204);
assert.deepEqual((await (await pc('/pc/events')).json()).ids, []);
await g.dispose();
console.log('guest site in workerd: OK');

// ---------------- control page
const c = new Miniflare({ workers: [{
  name: 'control', modules: true, modulesRoot: join(here, '..'), scriptPath: join(here, '..', 'control-worker.js'), compatibilityDate: '2026-12-01',
  kvNamespaces: ['CONTROL'], bindings: { CONTROL_KEY: 'k'.repeat(64), STUDIO_URL: 'https://live.example.com' },
  durableObjects: { SIGN_IN: { className: 'SignInGuard', useSQLite: true } },
}] });
const co = 'https://control.example.com';
assert.equal((await c.dispatchFetch(co + '/api/pin', { method: 'POST', headers: { Authorization: 'Bearer ' + 'k'.repeat(64), 'Content-Type': 'application/json' }, body: JSON.stringify({ pin: '246810' }) })).status, 200);
const login = (pin, ip) => c.dispatchFetch(co + '/api/login', { method: 'POST', headers: { Origin: co, 'Content-Type': 'application/json', 'CF-Connecting-IP': ip }, body: JSON.stringify({ pin }) });
const codes = (await Promise.all(Array.from({ length: 50 }, () => login('999999', '2.2.2.2')))).map((r) => r.status);
assert.equal(codes.filter((x) => x === 401).length, 5, JSON.stringify(codes));
assert.equal(codes.filter((x) => x === 429).length, 45);
assert.equal((await login('246810', '2.2.2.2')).status, 429);
assert.equal((await login('246810', '3.3.3.3')).status, 200);
await c.dispatchFetch(co + '/api/pin', { method: 'POST', headers: { Authorization: 'Bearer ' + 'k'.repeat(64), 'Content-Type': 'application/json' }, body: JSON.stringify({ pin: '13579135' }) });
assert.equal((await login('13579135', '2.2.2.2')).status, 200, 'a new PIN starts with no counts');
await c.dispose();
console.log('control page in workerd: OK (50 guesses at once: 5 counted wrong, 45 refused)');
