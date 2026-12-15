// Opens a guest link in a real browser and checks live playback, then (optionally) that the open page
// switches to the replay by itself when the operator ends the event (AT-M1 #3, FR-WEB-02).
// Usage: node play.mjs <guestUrl> <outDir> [msedge|chrome|chromium] [--expect-replay]
// Reports AT-M0 #2 metrics: time to first frame and camera→viewer delay (via HLS program-date-time).
import { chromium } from 'playwright';
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';

const args = process.argv.slice(2);
const expectReplay = args.includes('--expect-replay');
const [url, outDir = '.', channel = 'msedge'] = args.filter(a => !a.startsWith('--'));
const browser = await chromium.launch(channel === 'chromium' ? {} : { channel });
const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
const consoleLines = [];
page.on('console', m => consoleLines.push(`[${m.type()}] ${m.text()}`));
page.on('pageerror', e => consoleLines.push(`[pageerror] ${e.message}`));
let navigations = 0;
page.on('framenavigated', f => { if (f === page.mainFrame()) navigations++; });

const result = { url, channel, ok: false };

// Delay: wall-clock of the frame on screen = PROGRAM-DATE-TIME of the first segment + currentTime (runs in the page).
async function measureLatency() {
  const v = document.querySelector('video');
  const h = window.esHls;
  try {
    const src = h ? h.url : v.currentSrc;
    const text = await (await fetch(src, { cache: 'no-store' })).text();
    const m = text.match(/#EXT-X-PROGRAM-DATE-TIME:(\S+)/);
    return m ? Math.round(Date.now() - (Date.parse(m[1]) + v.currentTime * 1000)) : null;
  } catch { return null; }
}
try {
  const t0 = Date.now();
  const resp = await page.goto(url, { waitUntil: 'domcontentloaded' });
  result.landedOn = new URL(page.url()).pathname;
  result.status = resp?.status();
  await page.waitForFunction(() => {
    const v = document.querySelector('video');
    return v && v.readyState >= 3 && v.currentTime > 0.2;
  }, null, { timeout: 30_000, polling: 100 });
  result.firstFrameMs = Date.now() - t0;

  await page.waitForTimeout(8_000);
  Object.assign(result, await page.evaluate(async () => {
    const v = document.querySelector('video');
    const h = window.esHls;
    return {
      title: document.getElementById('title').textContent,
      currentTime: v.currentTime,
      videoWidth: v.videoWidth,
      videoHeight: v.videoHeight,
      paused: v.paused,
      muted: v.muted,
      liveBadge: !document.getElementById('live-badge').hidden,
      unmuteButtonVisible: !document.getElementById('unmute').hidden,
      player: h ? 'hls.js' : 'native',
    };
  }));
  result.latencyMs = await page.evaluate(measureLatency);
  await page.screenshot({ path: join(outDir, 'player-live.png') });

  // M2: chat as a guest, see the host's message and the viewer count (FR-WEB-05/06).
  try {
    await page.waitForSelector('#messages li.host', { timeout: 20_000 });
    result.hostMessageSeen = true;
    if (!(await page.isHidden('#name-form'))) {
      await page.fill('#name-input', 'E2E Guest');
      await page.click('#name-form button');
    }
    await page.waitForSelector('#chat-form:not([hidden])', { timeout: 10_000 });
    await page.fill('#chat-input', 'Hello from the E2E test 🎉');
    await page.click('#chat-form button');
    await page.waitForFunction(() => [...document.querySelectorAll('#messages li')].some(li => li.textContent.includes('Hello from the E2E test')), null, { timeout: 10_000 });
    result.chatRoundTrip = true;
    await page.click('.react[data-kind="heart"]');
    result.viewerCountText = await page.textContent('#viewers');
    await page.waitForTimeout(500);
    await page.screenshot({ path: join(outDir, 'player-chat.png') });
  } catch (e) {
    result.chatError = String(e);
  }
  // NFR-01 is about the delay guests settle at. On the 2-core runner (browser, FFmpeg and the app share it) the player
  // can stall at the start and then catch up (D-054), so a first reading above 15 s gets up to 30 s more to come down.
  result.latencyFirstMs = result.latencyMs;
  const settleUntil = Date.now() + 30_000;
  while (result.latencyMs !== null && result.latencyMs > 15_000 && Date.now() < settleUntil) {
    await page.waitForTimeout(2_000);
    result.latencyMs = await page.evaluate(measureLatency);
  }
  result.ok = result.videoWidth > 0 && result.currentTime > 5 && !result.paused && result.liveBadge;
  if (!result.hostMessageSeen || !result.chatRoundTrip) { result.ok = false; result.error = result.error || 'chat check failed'; }
  if (result.latencyMs !== null && result.latencyMs > 15_000) { result.ok = false; result.error = 'delay above 15 s (NFR-01)'; }
  if (result.firstFrameMs > 10_000) { result.ok = false; result.error = 'first frame took more than 10 s'; }
  // D-099: the quality menu shows exactly when the stream has more than one quality.
  result.quality = await page.evaluate(() => ({ list: window.esQuality.list(), menuShown: !document.getElementById('quality').hidden }));
  if (result.quality.menuShown !== result.quality.list.length > 1) { result.ok = false; result.error = 'quality menu shown wrongly'; }

  if (expectReplay && result.ok) {
    const navBefore = navigations;
    const t1 = Date.now();
    await page.waitForFunction(() => !document.getElementById('replay-badge').hidden, null, { timeout: 120_000, polling: 250 });
    result.switchedToReplayAfterMs = Date.now() - t1;
    result.reloadedPage = navigations !== navBefore;
    await page.waitForTimeout(3_000);
    result.replayStillPlaying = await page.evaluate(() => {
      const v = document.querySelector('video');
      return v.readyState >= 2 && v.videoWidth > 0;
    });
    await page.screenshot({ path: join(outDir, 'player-replay.png') });
    if (result.reloadedPage) { result.ok = false; result.error = 'page reloaded to switch to replay (must be pushed)'; }
  }
} catch (e) {
  result.ok = false;
  result.error = String(e);
  await page.screenshot({ path: join(outDir, 'player-error.png') }).catch(() => {});
} finally {
  result.console = consoleLines.slice(-30);
  writeFileSync(join(outDir, 'player-result.json'), JSON.stringify(result, null, 2));
  console.log(JSON.stringify(result, null, 2));
  await browser.close();
}
process.exit(result.ok ? 0 : 1);
