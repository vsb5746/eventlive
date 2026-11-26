// Opens the guest/test page in a real browser and checks that live video actually plays.
// Usage: node play.mjs <url> <outDir> [msedge|chrome|chromium]
// Reports AT-M0 #2 metrics: time to first frame and camera→viewer delay (via HLS program-date-time).
import { chromium } from 'playwright';
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [url, outDir = '.', channel = 'msedge'] = process.argv.slice(2);
const browser = await chromium.launch(channel === 'chromium' ? {} : { channel });
const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
const consoleLines = [];
page.on('console', m => consoleLines.push(`[${m.type()}] ${m.text()}`));
page.on('pageerror', e => consoleLines.push(`[pageerror] ${e.message}`));

let result = { url, channel, ok: false };
try {
  const t0 = Date.now();
  await page.goto(url, { waitUntil: 'domcontentloaded' });
  await page.waitForFunction(() => {
    const v = document.querySelector('video');
    return v && v.readyState >= 3 && v.currentTime > 0.2;
  }, null, { timeout: 30_000, polling: 100 });
  result.firstFrameMs = Date.now() - t0;

  await page.waitForTimeout(8_000);
  Object.assign(result, await page.evaluate(async () => {
    const v = document.querySelector('video');
    const h = window.esHls;
    // Delay: wall-clock of the frame on screen = PROGRAM-DATE-TIME of the first segment + currentTime
    // (event playlists start the media timeline at segment 0). Works for hls.js and native players.
    let latencyMs = null;
    try {
      const src = h ? h.url : v.currentSrc;
      const text = await (await fetch(src, { cache: 'no-store' })).text();
      const m = text.match(/#EXT-X-PROGRAM-DATE-TIME:(\S+)/);
      if (m) latencyMs = Math.round(Date.now() - (Date.parse(m[1]) + v.currentTime * 1000));
    } catch { /* leave null */ }
    return {
      currentTime: v.currentTime,
      videoWidth: v.videoWidth,
      videoHeight: v.videoHeight,
      paused: v.paused,
      muted: v.muted,
      unmuteButtonVisible: !document.getElementById('unmute').hidden,
      status: document.getElementById('status').textContent,
      player: h ? 'hls.js' : 'native',
      latencyMs,
    };
  }));
  result.ok = result.videoWidth > 0 && result.currentTime > 5 && !result.paused;
  if (result.latencyMs !== null && result.latencyMs > 15_000) { result.ok = false; result.error = 'delay above 15 s (NFR-01)'; }
  if (result.firstFrameMs > 10_000) { result.ok = false; result.error = 'first frame took more than 10 s'; }
} catch (e) {
  result.error = String(e);
} finally {
  await page.screenshot({ path: join(outDir, 'player.png') }).catch(() => {});
  result.console = consoleLines.slice(-30);
  writeFileSync(join(outDir, 'player-result.json'), JSON.stringify(result, null, 2));
  console.log(JSON.stringify(result, null, 2));
  await browser.close();
}
process.exit(result.ok ? 0 : 1);
