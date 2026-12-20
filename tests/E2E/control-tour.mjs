// Control page guided tour (D-138), in a browser; no Azure or EventStudio needed: the page's calls are answered here by
// a scripted PC (Off → Turning on → Studio starting → Ready), and the page itself comes from control-worker.js.
//   node tests/E2E/control-tour.mjs [chromium|msedge] [shots]     (from the repository folder; needs Playwright)
// Checks: opens by itself on a first visit, sign-in, Next waits for Turn on and for Ready, the ring lets taps through,
// making an event moves the tour on, the last step switches to Studio, not offered by itself again, ring position.
import { chromium } from 'playwright';
import worker from '../../tools/cloudflare/control-worker.js';
const kv = new Map();
const env = { CONTROL: { get: async (k) => kv.get(k) ?? null, put: async (k, v) => kv.set(k, v), delete: async (k) => kv.delete(k) } };
let signed = false, phase = 'off', t0 = 0, events = [];
const shot = process.argv.includes('shots');
const browser = await chromium.launch({ channel: process.argv.includes('msedge') ? 'msedge' : undefined });
const page = await browser.newPage({ viewport: { width: 390, height: 844 }, deviceScaleFactor: shot ? 2 : 1 });
const errors = [];
page.on('pageerror', (e) => errors.push(e.message));
page.on('console', (m) => { if (m.type() === 'error' && !/401/.test(m.text())) errors.push(m.text()); });
await page.route('https://control.test/**', async (route) => {
  const u = new URL(route.request().url()), m = route.request().method();
  const j = (b, status = 200) => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(b) });
  if (!u.pathname.startsWith('/api/')) {
    const r = await worker.fetch(new Request(u.href), env);
    return route.fulfill({ status: r.status, headers: Object.fromEntries(r.headers), body: Buffer.from(await r.arrayBuffer()) });
  }
  if (u.pathname === '/api/session') return signed ? j({ ok: true }) : j({ error: 'no' }, 401);
  if (u.pathname === '/api/login') { signed = true; return j({ ok: true }); }
  if (u.pathname === '/api/status') {
    if (phase === 'starting' && Date.now() - t0 > 3000) phase = 'waiting';
    else if (phase === 'waiting' && Date.now() - t0 > 6000) phase = 'ready';
    return j({ phase, studio: phase === 'ready' ? { version: '0.22.0', onAir: null } : null, checkedAt: Date.now() });
  }
  if (u.pathname === '/api/vm/start') { phase = 'starting'; t0 = Date.now(); return j({ ok: true }); }
  if (u.pathname === '/api/events' && m === 'GET') return j({ events });
  if (u.pathname === '/api/events' && m === 'POST') {
    const b = JSON.parse(route.request().postData());
    const e = { id: 'e1', title: b.title, state: 'scheduled', startsAt: b.startsAt, durationMin: b.durationMin, pin: b.pin, guestUrl: 'https://guest.test/e/abc' };
    events = [e]; return j(e, 201);
  }
  return j({ error: 'unexpected ' + u.pathname }, 500);
});
const step = async () => (await page.textContent('#tour-title')).trim();
const expectStep = async (title, ms = 15000) => { await page.waitForFunction((t) => document.getElementById('tour-title').textContent === t, title, { timeout: ms }); console.log('step:', title, '|', await page.textContent('#tour-count')); };
let n = 0; const snap = async (name) => { if (shot) await page.waitForTimeout(450), await page.screenshot({ path: `c${String(++n).padStart(2, '0')}-${name}.png` }); };

await page.goto('https://control.test/');
await expectStep("Welcome! Let's get you live"); // first visit: offered by itself
await snap('welcome');
await page.click('#tour-next');
await expectStep('Sign in');
await snap('signin');
await page.fill('#pin', '246810'); await page.click('#login-btn');
await expectStep('The Studio PC'); await snap('status');
await page.click('#tour-next'); await expectStep('The three lights');
await page.click('#tour-next'); await expectStep('Turn on the Studio PC');
if (!(await page.isDisabled('#tour-next'))) throw new Error('Next must wait for Turn on');
await snap('turnon');
// The ring must not block the real button.
await page.click('#power');
await expectStep('Wait for Ready'); await snap('starting');
await page.waitForFunction(() => /EventStudio is opening/.test(document.getElementById('tour-text').textContent), null, { timeout: 15000 });
await snap('waiting');
await expectStep('Open Manage events', 20000); await snap('manage');
await page.click('#go-events');
await expectStep('Create the event'); await snap('new');
await page.click('#new-event');
await page.waitForFunction(() => /Guest PIN/.test(document.getElementById('tour-text').textContent));
await snap('form');
await page.fill('#f-title', 'Asha 1st birthday'); await page.fill('#f-pin', '4321');
await page.click('#new-save');
await expectStep('The guest link'); await snap('link');
for (const t of ['Share and PIN', 'Choose the camera', 'Optional: a backup camera', 'While you are live', 'After the event']) {
  await page.click('#tour-next'); await expectStep(t);
  if (t === 'Choose the camera') await snap('camera');
}
if (await page.isVisible('#view-studio') !== true) throw new Error('the last step switches to Studio');
await snap('finish');
if ((await page.textContent('#tour-next')) !== 'Done') throw new Error('last step says Done');
await page.click('#tour-back'); await expectStep('While you are live');
await page.click('#tour-close');
if (await page.isVisible('#tour-card')) throw new Error('close hides it');
await page.reload();
await page.waitForSelector('#view-studio:not([hidden])');
await page.waitForTimeout(800);
if (await page.isVisible('#tour-card')) throw new Error('only offered by itself once');
await page.click('#tour-open'); await expectStep("Welcome! Let's get you live");
await page.click('#tour-next'); await expectStep('The Studio PC'); // signed in: no sign-in step
await page.waitForTimeout(900);
const ok = await page.evaluate(() => { const a = document.getElementById('tour-spot').getBoundingClientRect(), b = document.getElementById('status-card').getBoundingClientRect(); return Math.abs(a.left - (b.left - 6)) < 2 && Math.abs(a.width - (b.width + 12)) < 2; });
if (!ok) throw new Error('ring is not around the status card');
if (errors.length) throw new Error('page errors: ' + errors.join(' | '));
console.log('CONTROL TOUR OK');
await browser.close();
