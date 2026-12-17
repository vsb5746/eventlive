// The guest page on the guest site, in a browser, with the built Worker running in workerd (D-137): the page opens a
// live event and joins its room; ten other guests react at once; the page floats them from the batched counts.
// Needs miniflare (with wrangler) and Playwright:
//   NODE_PATH=/tmp/wr/node_modules node tools/cloudflare/workerd-check/guest-page.mjs
import { createRequire } from 'node:module';
import { mkdtempSync, writeFileSync, copyFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createHash } from 'node:crypto';
import assert from 'node:assert/strict';
import { build } from '../build-guest-worker.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const need = createRequire(join(process.env.NODE_PATH || '.', 'x.js'));
const mf = need('miniflare');
let chromium;
try { ({ chromium } = need('playwright')); } catch { ({ chromium } = createRequire(join(here, '..', '..', '..', 'tests', 'E2E', 'x.js'))('playwright')); }

const work = mkdtempSync(join(tmpdir(), 'guest-page-'));
writeFileSync(join(work, 'guest-worker.js'), build());
copyFileSync(join(here, 'guest-entry.js'), join(work, 'guest-entry.js'));
const PC_KEY = 'test-upload-key-0123456789', ID = '0123456789abcdef0123456789abcdef', TOKEN = 'AbCdEfGhIjKlMnOpQrStUv';
const options = { port: 0, workers: [{ name: 'guest', modulesRoot: work,
  modules: ['guest-entry.js', 'guest-worker.js'].map((f) => ({ type: 'ESModule', path: join(work, f) })), compatibilityDate: '2026-12-01',
  kvNamespaces: ['GUEST'], bindings: { PC_KEY }, durableObjects: { ROOMS: { className: 'TestRoom', useSQLite: true } } }] };
const g = new mf.Miniflare(mf.convertV4MiniflareOptions ? mf.convertV4MiniflareOptions(options) : options);
const base = String(await g.ready).replace(/\/$/, '');
const start = new Date(Date.now() - 600000).toISOString();
const snap = { id: ID, slug: 'sam-and-alex', title: 'Sam & Alex', type: 'Wedding', startsAtUtc: start, timeZoneId: 'Australia/Sydney',
  durationMin: 600, hostMessage: null, accent: '#aa3366', hasCover: false, state: 'Live', replayUntil: null, cloudUntil: null, cloudMediaUrl: null,
  // A made-up video address: this check is about the page and its room, not the video (the request is answered here).
  pcMediaUrl: 'https://media.invalid/live/index.m3u8', useCloud: false, chat: { enabled: true, slowModeSec: 0 }, showViewerCount: true, viewerCap: 0, words: [],
  access: [{ id: 'a'.repeat(32), tokenHash: createHash('sha256').update(TOKEN).digest('hex'), pinHash: null, revoked: false, kind: 'View' }] };
assert.equal((await fetch(base + '/pc/events/' + ID, { method: 'PUT', headers: { Authorization: 'Bearer ' + PC_KEY, 'Content-Type': 'application/json' }, body: JSON.stringify(snap) })).status, 204);

const browser = await chromium.launch();
const page = await browser.newPage();
const errors = [];
page.on('pageerror', (e) => errors.push(String(e)));
await page.route('https://media.invalid/**', (r) => r.fulfill({ status: 404, body: '' }));
let joined = false;
page.on('websocket', (ws) => ws.on('framereceived', (f) => { if (/"i":\d+.*"state":"live"/.test(String(f.payload))) joined = true; }));
await page.goto(base + '/e/sam-and-alex-' + TOKEN);
await page.waitForFunction(() => !document.getElementById('view-player').hidden, null, { timeout: 15000 });
for (let i = 0; i < 100 && !joined; i++) await page.waitForTimeout(50);
assert.ok(joined, 'the page joined its room');
await page.evaluate(() => {
  window.floats = {};
  new MutationObserver((ms) => ms.forEach((m) => m.addedNodes.forEach((n) => {
    if (n.classList && n.classList.contains('floater')) window.floats[n.textContent] = (window.floats[n.textContent] || 0) + 1;
  }))).observe(document.body, { childList: true, subtree: true });
});

const cookie = (await page.context().cookies()).filter((c) => c.name.startsWith('es_')).map((c) => c.name + '=' + c.value).join('; ');
const others = [];
for (let i = 0; i < 10; i++) {
  const r = await g.dispatchFetch(base + '/e/sam-and-alex/room', { headers: { Cookie: cookie, Upgrade: 'websocket' } });
  const ws = r.webSocket; ws.accept(); others.push(ws);
  ws.send(JSON.stringify({ i: 1, m: 'Join', a: ['sam-and-alex', 'Guest ' + i] }));
}
await new Promise((r) => setTimeout(r, 500));
others.forEach((ws, i) => ws.send(JSON.stringify({ m: 'SendReaction', a: [i === 0 ? 'clap' : 'heart'] })));
await page.waitForTimeout(2000);
const floats = await page.evaluate(() => window.floats);
const total = Object.values(floats).reduce((a, b) => a + b, 0);
assert.equal(total, 7, 'nine hearts show as six (the most of one kind per batch), plus the clap: ' + JSON.stringify(floats));
assert.deepEqual(errors, []);
await browser.close();
await g.dispose();
console.log('guest page on the guest site: OK', floats);
