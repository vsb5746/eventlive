// Camera page, main/backup roles (D-133, D-134), in a browser with Chromium's fake camera; no EventStudio needed: the
// page's PC calls are answered here, and a second page answers its WebRTC offer, so the connection is real.
//   node tests/E2E/camera-roles.mjs [chromium|msedge]     (from the repository folder; needs Playwright)
// Checks: a phone left on Main while another phone is the main camera shows the PC's message and keeps trying; as the
// backup it connects at 1 Mbps (standby), goes to full bitrate when the PC puts it on air, and back down after.
import { chromium } from 'playwright';
import assert from 'node:assert/strict';
import { readFileSync, existsSync } from 'node:fs';
import { join, extname, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const WEB = join(dirname(fileURLToPath(import.meta.url)), '..', '..', 'web');
const channel = process.argv[2] === 'msedge' ? 'msedge' : undefined;
const TAKEN = 'Another phone is already the main camera. To use this phone too, choose Backup camera in Controls.';

const browser = await chromium.launch({ channel, args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream'] });
const ctx = await browser.newContext({ viewport: { width: 1200, height: 800 } });
const answerer = await ctx.newPage();
const page = await ctx.newPage();
const errors = [], logs = [];
page.on('pageerror', (e) => errors.push(String(e)));
let refuse = true;
await page.route('http://localhost/**', async (route) => {
  const p = new URL(route.request().url()).pathname;
  if (p === '/camera/api/session') return route.fulfill({ json: { title: 'Wedding', state: 'scheduled' } });
  if (p === '/camera/api/log') { logs.push(route.request().postData() || ''); return route.fulfill({ status: 204 }); }
  if (p === '/camera/whip') {
    if (refuse) return route.fulfill({ status: 409, contentType: 'text/plain', body: TAKEN });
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
// Every maxBitrate the page sets on its video sender. (The guided tour, D-138, is marked as seen: it opens by itself
// on a first visit.)
await page.addInitScript(() => {
  localStorage.setItem('es_cam_guide_seen', '1');
  window.rates = [];
  const set = RTCRtpSender.prototype.setParameters;
  RTCRtpSender.prototype.setParameters = function (p) { if (p.encodings && p.encodings[0]) window.rates.push(p.encodings[0].maxBitrate); return set.call(this, p); };
});

await page.goto('http://localhost/camera');
await page.waitForSelector('#camera-toggle');
await page.click('#camera-toggle'); // as the main camera
await page.waitForFunction((t) => document.getElementById('warning').textContent.startsWith(t), TAKEN, { timeout: 15000 });
assert.equal(await page.textContent('#warning'), TAKEN + ' This phone takes over if the other one stops.');

refuse = false;
await page.selectOption('#role', 'backup');
await page.waitForFunction(() => /Sending/.test(document.getElementById('status').textContent), null, { timeout: 20000 });
assert.equal(await page.evaluate(() => window.rates.at(-1)), 1000000, 'the backup connects at the standby bitrate');
const feeds = (active) => page.evaluate((a) => window.esShowFeeds({ main: { connected: true }, backup: { connected: true }, active: a }), active);
await feeds('Backup');
assert.ok(await page.evaluate(() => window.rates.at(-1)) > 1000000, 'on air: the full bitrate');
await feeds('Main');
assert.equal(await page.evaluate(() => window.rates.at(-1)), 1000000, 'back on standby');
assert.ok(logs.some((l) => /video bitrate 1\.0 Mbps \(backup on standby\)/.test(l)));
assert.deepEqual(errors, []);
await browser.close();
console.log('camera roles: OK');
