// Camera page guided tour (D-138), in a browser with Chromium's fake camera; no EventStudio needed: the page's PC
// calls are answered here, and a second page answers its WebRTC offer, so the camera really connects.
//   node tests/E2E/camera-guide.mjs [chromium|msedge] [shots]     (from the repository folder; needs Playwright)
// Checks: the guide opens by itself on a first visit, moves on when the phone is turned sideways and when the camera
// starts, points at Controls while the menu is closed over the full-screen picture, steps aside for the check before
// Go live, follows the page on air, and is not offered by itself again.
import { chromium } from 'playwright';
import assert from 'node:assert/strict';
import { readFileSync, existsSync } from 'node:fs';
import { join, extname, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const WEB = join(dirname(fileURLToPath(import.meta.url)), '..', '..', 'web');
const channel = process.argv.includes('msedge') ? 'msedge' : undefined;
const shots = process.argv.includes('shots');

const browser = await chromium.launch({ channel, args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream'] });
const ctx = await browser.newContext({ viewport: { width: 390, height: 844 }, hasTouch: true, deviceScaleFactor: shots ? 2 : 1 });
const answerer = await ctx.newPage();
const page = await ctx.newPage();
const errors = [];
page.on('pageerror', (e) => errors.push(String(e)));
await page.route('http://localhost/**', async (route) => {
  const p = new URL(route.request().url()).pathname;
  if (p === '/camera/api/session') return route.fulfill({ json: { title: 'Wedding', state: 'scheduled', home: 'https://control.invalid/' } });
  if (p === '/camera/api/log') return route.fulfill({ status: 204 });
  if (p === '/camera/whip') {
    const sdp = await answerer.evaluate(async (offer) => {
      const pc = new RTCPeerConnection(); window.pcs = (window.pcs || []).concat(pc);
      await pc.setRemoteDescription({ type: 'offer', sdp: offer });
      await pc.setLocalDescription(await pc.createAnswer());
      await new Promise((r) => { if (pc.iceGatheringState === 'complete') r(); pc.onicegatheringstatechange = () => pc.iceGatheringState === 'complete' && r(); setTimeout(r, 2000); });
      return pc.localDescription.sdp;
    }, route.request().postData());
    return route.fulfill({ status: 201, contentType: 'application/sdp', headers: { Location: '/camera/whip/s1' }, body: sdp });
  }
  if (p.startsWith('/hubs/')) return route.fulfill({ status: 404, body: 'no hub in this check' });
  const file = join(WEB, p === '/camera' ? 'camera/index.html' : p);
  if (!existsSync(file)) return route.fulfill({ status: 404, body: 'not found' });
  const type = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml' }[extname(file)] || 'application/octet-stream';
  return route.fulfill({ status: 200, contentType: type, body: readFileSync(file) });
});

let n = 0;
const snap = async (name) => { if (shots) { await page.waitForTimeout(400); await page.screenshot({ path: `cam${String(++n).padStart(2, '0')}-${name}.png` }); } };
const title = (t) => page.waitForFunction((x) => document.getElementById('guide-title').textContent === x, t, { timeout: 15000 });
const next = () => page.click('#guide-next');
// The ring is around the element (within a few pixels, clipped to the screen).
const ringOn = (sel) => page.waitForFunction((q) => {
  const a = document.getElementById('guide-spot').getBoundingClientRect(), b = document.querySelector(q).getBoundingClientRect();
  return !document.getElementById('guide-spot').hidden && Math.abs(a.left - Math.max(4, b.left - 6)) < 3 && Math.abs(a.top - Math.max(4, b.top - 6)) < 3;
}, sel, { timeout: 5000 });

await page.goto('http://localhost/camera');
await title("Let's get this phone filming"); // first visit: opened by itself
await snap('welcome');
await next();
await title('Turn the phone sideways');
assert.match(await page.textContent('#guide-text'), /rotation lock/);
await snap('rotate');
await page.setViewportSize({ width: 844, height: 390 }); // turned sideways
await title('Main or backup camera?');
await ringOn('#role');
await snap('role');
await next(); await title('Your camera settings');
await next(); await title('Start the camera');
assert.equal(await page.isDisabled('#guide-next'), true, 'Next waits for Start camera');
await ringOn('#camera-toggle');
await snap('start');
await page.click('#camera-toggle'); // the ring lets the tap through
await title('Check the picture');
await page.waitForFunction(() => document.body.classList.contains('immersive'));
await snap('picture');
await next(); await title('Go live');
await ringOn('#menu-btn');
assert.match(await page.textContent('#guide-text'), /^Tap Controls/);
await snap('golive-controls');
await page.click('#menu-btn');
await ringOn('#go-live');
assert.doesNotMatch(await page.textContent('#guide-text'), /^Tap Controls/);
await snap('golive');
await page.waitForFunction(() => !document.getElementById('go-live').disabled);
await page.click('#go-live');
await page.waitForSelector('#preflight:not([hidden])');
await page.waitForFunction(() => document.getElementById('guide-card').hidden, null, { timeout: 3000 });
await snap('preflight');
await page.click('#preflight-cancel');
await page.waitForFunction(() => !document.getElementById('guide-card').hidden, null, { timeout: 3000 });
await page.evaluate(() => window.esSetState('live')); // as the PC says after Go live
await title('Taking a break'); // the health light needs the PC: skipped
await next(); await title('When it is over');
await next(); await title('Back to the control page');
await page.waitForFunction(() => !document.body.classList.contains('ui-hidden'));
await ringOn('#host-link');
await snap('control');
await next(); await title("You're all set");
assert.equal(await page.textContent('#guide-next'), 'Done');
await page.click('#guide-back'); await title('Back to the control page');
await next(); await next();
assert.equal(await page.isVisible('#guide-card'), false);
// The bar fades again once the guide is closed.
await page.waitForFunction(() => document.body.classList.contains('ui-hidden'), null, { timeout: 15000 });

await page.reload();
await page.waitForSelector('#view-camera:not([hidden])');
await page.waitForTimeout(800);
assert.equal(await page.isVisible('#guide-card'), false, 'offered by itself only once');
await page.click('#guide-btn');
await title("Let's get this phone filming");
assert.deepEqual(errors, []);
await browser.close();
console.log('camera guide: OK');
