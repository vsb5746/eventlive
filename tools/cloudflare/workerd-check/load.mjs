// D-137: one guest-site room under load, in the Workers runtime (workerd): GUESTS guests connect and join at once, then
// every guest sends a reaction at the same moment, then a burst of chat, while the PC follows the room. Prints times and
// checks that every guest got every message. A local workerd is not Cloudflare's edge (no network between guests and
// the room, a faster CPU than the free plan's share): the numbers say whether the room's own work keeps up.
//   NODE_PATH=/tmp/wr/node_modules node tools/cloudflare/workerd-check/load.mjs [guests=200]
import { createRequire } from 'node:module';
import { mkdtempSync, writeFileSync, copyFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { build } from '../build-guest-worker.mjs';

const GUESTS = Number(process.argv[2]) || 200, CHAT = 50;
const here = dirname(fileURLToPath(import.meta.url));
const mf = createRequire(join(process.env.NODE_PATH || '.', 'x.js'))('miniflare');
const Miniflare = class extends mf.Miniflare { constructor(o) { super(mf.convertV4MiniflareOptions ? mf.convertV4MiniflareOptions(o) : o); } };
const work = mkdtempSync(join(tmpdir(), 'workerd-load-'));
writeFileSync(join(work, 'guest-worker.js'), build());
copyFileSync(join(here, 'guest-entry.js'), join(work, 'guest-entry.js'));

const PC_KEY = 'test-upload-key-0123456789', ID = '0123456789abcdef0123456789abcdef', ACCESS = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', TOKEN = 'AbCdEfGhIjKlMnOpQrStUv';
const sha = (s) => createHash('sha256').update(s).digest('hex');
const snap = { id: ID, slug: 'sam-and-alex', title: 'Sam & Alex', type: 'Wedding', startsAtUtc: '2026-12-20T09:00:00Z', timeZoneId: 'Australia/Sydney',
  durationMin: 90, hostMessage: null, accent: '#aa3366', hasCover: false, state: 'Live', replayUntil: null, cloudUntil: null, cloudMediaUrl: null,
  pcMediaUrl: 'https://live.example.com/media/x/live/index.m3u8', useCloud: true, chat: { enabled: true, slowModeSec: 0 }, showViewerCount: true, viewerCap: 0, words: [],
  access: [{ id: ACCESS, tokenHash: sha(TOKEN), pinHash: null, revoked: false, kind: 'View' }] };

const g = new Miniflare({ workers: [{
  name: 'guest', modulesRoot: work,
  modules: ['guest-entry.js', 'guest-worker.js'].map((f) => ({ type: 'ESModule', path: join(work, f) })), compatibilityDate: '2026-12-01',
  kvNamespaces: ['GUEST'], bindings: { PC_KEY }, durableObjects: { ROOMS: { className: 'TestRoom', useSQLite: true } },
}] });
const o = 'https://watch.example.com';
const pc = (path, method = 'GET', body) => g.dispatchFetch(o + path, { method, headers: { Authorization: 'Bearer ' + PC_KEY, 'Content-Type': 'application/json' }, body: body && JSON.stringify(body) });
assert.equal((await pc('/pc/events/' + ID, 'PUT', snap)).status, 204);
const link = await g.dispatchFetch(o + '/e/sam-and-alex-' + TOKEN, { redirect: 'manual' });
// Only the access cookie: without a viewer cookie each socket is a new viewer.
const cookie = link.headers.getSetCookie().map((c) => c.split(';')[0]).filter((c) => c.startsWith('es_')).join('; ');

const ms = (t) => `${Math.round(performance.now() - t)} ms`;
function guest(n) {
  return g.dispatchFetch(o + '/e/sam-and-alex/room', { headers: { Cookie: cookie, Upgrade: 'websocket', 'CF-Connecting-IP': '203.0.113.' + (n % 250) } }).then((up) => {
    assert.equal(up.status, 101);
    const ws = up.webSocket; ws.accept();
    const s = { ws, n, got: { Reaction: 0, Reactions: 0, Chat: 0, ViewerCount: 0 }, hearts: 0, replies: new Map(), i: 0 };
    ws.addEventListener('message', (e) => {
      const m = JSON.parse(e.data);
      if (m.e && s.got[m.e] !== undefined) s.got[m.e]++;
      if (m.e === 'Reactions') s.hearts += m.a.heart || 0;
      if (m.i != null) { const r = s.replies.get(m.i); if (r) { s.replies.delete(m.i); r(m); } }
    });
    s.call = (m, ...a) => new Promise((resolve) => { const i = ++s.i; s.replies.set(i, resolve); ws.send(JSON.stringify({ i, m, a })); });
    return s;
  });
}
const until = async (what, ok, limitMs = 120000) => {
  const t = performance.now();
  while (!ok()) {
    if (performance.now() - t > limitMs) throw new Error('timed out: ' + what);
    await new Promise((r) => setTimeout(r, 20));
  }
};

let t = performance.now();
const guests = await Promise.all(Array.from({ length: GUESTS }, (_, n) => guest(n)));
console.log(`${GUESTS} sockets open: ${ms(t)}`);
t = performance.now();
const joins = await Promise.all(guests.map((s) => s.call('Join', 'sam-and-alex', 'Guest ' + s.n)));
assert.ok(joins.every((j) => j.r && j.r.state === 'live'), 'every guest joined');
console.log(`${GUESTS} joined: ${ms(t)}; viewer count now ${(await (await pc(`/pc/events/${ID}/room?after=0&since=0`)).json()).viewerCount}`);

// Every guest reacts at once. D-137: they reach every guest as counts, a few messages each, not one per reaction.
t = performance.now();
guests.forEach((s) => s.ws.send(JSON.stringify({ m: 'SendReaction', a: ['heart'] })));
await until('reactions', () => guests.every((s) => s.hearts >= GUESTS));
const sent = guests.reduce((x, s) => x + s.got.Reactions, 0);
console.log(`${GUESTS} reactions at once, every guest told of all ${GUESTS}: ${ms(t)}, ${sent} messages (${(sent / GUESTS).toFixed(1)} per guest)`);

// Then every guest keeps reacting at the fastest rate allowed (one per 700 ms) for 10 s, while chat goes on.
t = performance.now();
const tapping = setInterval(() => guests.forEach((s) => s.ws.send(JSON.stringify({ m: 'SendReaction', a: ['clap'] }))), 720);
await new Promise((r) => setTimeout(r, 10000));
const probe = performance.now(), reply = await guests[0].call('SendChat', 'Still quick?');
clearInterval(tapping);
assert.ok(reply.r && reply.r.ok);
console.log(`10 s of every guest tapping as fast as allowed: a chat message still answered in ${ms(probe)}`);

// A burst of chat while the PC follows.
t = performance.now();
await Promise.all(guests.slice(0, CHAT).map((s) => s.call('SendChat', 'Congratulations from ' + s.n + '!')));
await until('chat', () => guests.every((s) => s.got.Chat >= CHAT));
console.log(`${CHAT} chat messages → ${CHAT * GUESTS} deliveries, all received: ${ms(t)}`);
t = performance.now();
const follow = await (await pc(`/pc/events/${ID}/room?after=0&since=0`)).json();
assert.equal(follow.messages.length, CHAT);
assert.equal(follow.viewers.length, GUESTS);
console.log(`PC follow (everything): ${ms(t)}, ${follow.viewers.length} viewers, ${follow.messages.length} messages`);
t = performance.now();
const again = await (await pc(`/pc/events/${ID}/room?after=${CHAT}&since=${follow.now}`)).json();
console.log(`PC follow (nothing changed): ${ms(t)}, ${again.messages.length} messages`);

t = performance.now();
guests.forEach((s) => s.ws.close(1000));
await until('leaves', () => true);
await new Promise((r) => setTimeout(r, 1000));
console.log(`all left; viewer count ${(await (await pc(`/pc/events/${ID}/room?after=0&since=0`)).json()).viewerCount}`);
await g.dispose();
