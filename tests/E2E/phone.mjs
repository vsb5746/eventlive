// Phone camera end to end (FR-PHONE-01…06) against the real desktop app.
// Plays the phone in Microsoft Edge with Chromium's fake camera + microphone, and a guest in a second browser context.
// Usage: node phone.mjs <pairUrl> <guestUrl> <outDir> [msedge|chromium]
// Writes phone-result.json and touches phone-live.flag / phone-ended.flag so the PowerShell wrapper can screenshot the app.
import { chromium } from 'playwright';
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [pairUrl, guestUrl, outDir = '.', channel = 'msedge'] = process.argv.slice(2);
const flag = name => writeFileSync(join(outDir, name), String(Date.now()));
const sleep = ms => new Promise(r => setTimeout(r, ms));
const result = { pairUrl, guestUrl, channel, ok: false, steps: [] };
const step = s => { result.steps.push(s); console.log('[phone]', s); };
const logs = [];
// D-059/D-093: with the camera on, the controls are in the "Controls" drop-down and the bar fades after a few seconds.
// A person taps the picture to bring the bar back (the first tap only shows it), opens the menu, then taps the button.
async function tap(page, selector) {
  const ui = await page.evaluate(sel => {
    const b = document.body, el = document.querySelector(sel);
    return { immersive: b.classList.contains('immersive'), hidden: b.classList.contains('ui-hidden'),
      menuOpen: b.classList.contains('menu-open'), inMenu: !!(el && el.closest('#menu')) };
  }, selector);
  if (ui.immersive) {
    if (ui.hidden) await page.mouse.click(4, 400); // the bare picture, left edge, below the top bar
    if (ui.inMenu && !ui.menuOpen) await page.click('#menu-btn');
  }
  await page.click(selector);
}

const browser = await chromium.launch({
  ...(channel === 'chromium' ? {} : { channel }),
  args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream', '--autoplay-policy=no-user-gesture-required'],
});
try {
  const phoneCtx = await browser.newContext({
    viewport: { width: 390, height: 844 }, deviceScaleFactor: 2, isMobile: true, hasTouch: true, permissions: ['camera', 'microphone'],
  });
  // The camera page's guided tour (D-138) opens by itself on a first visit; this run tests the camera flow, not the tour
  // (tests/E2E/camera-guide.mjs does), so it is marked as seen.
  await phoneCtx.addInitScript(() => { try { localStorage.setItem('es_cam_guide_seen', '1'); } catch { /* not this page */ } });
  const phone = await phoneCtx.newPage();
  phone.on('console', m => logs.push(`[phone ${m.type()}] ${m.text()}`));
  phone.on('pageerror', e => logs.push(`[phone pageerror] ${e.message}`));
  phone.on('dialog', d => d.accept()); // consent (PRIV-04) and End confirmations
  const pill = () => phone.textContent('#state-pill');
  const waitPill = (text, timeout = 30_000) =>
    phone.waitForFunction(t => document.querySelector('#state-pill').textContent === t, text, { timeout });

  // 1. Scan the QR → paired camera page.
  await phone.goto(pairUrl);
  await phone.click('#pair-confirm'); // D-057: the pairing link needs a tap (link previews can't use the code)
  await phone.waitForSelector('#view-camera:not([hidden])', { timeout: 15_000 });
  result.landedOn = new URL(phone.url()).pathname;
  step('paired');

  // 2. Start camera → video flows to the PC.
  await phone.click('#camera-toggle');
  await phone.waitForSelector('#send-badge:not([hidden])', { timeout: 20_000 });
  result.sending = await phone.textContent('#status');
  // "ready to go live", or already "receiving" when the Studio's phone preview (D-051) reads it before the first status.
  await phone.waitForFunction(() => /ready to go live|receiving your video/.test(document.querySelector('#pc-status').textContent), null, { timeout: 20_000 })
    .then(() => { result.pcSeesCamera = true; }, () => { result.pcSeesCamera = false; });
  step('camera started');
  // D-095: "Start camera" on a phone-sized screen goes full screen where the browser can (Chromium can; iPhone Safari
  // can't), the Controls menu offers Exit full screen, and the picture fills the screen edge to edge.
  result.fullscreen = await phone.evaluate(() => ({
    available: !!document.fullscreenEnabled, on: !!document.fullscreenElement,
    button: document.getElementById('fullscreen').hidden ? null : document.getElementById('fullscreen-text').textContent,
    fit: getComputedStyle(document.getElementById('preview')).objectFit,
  }));
  result.fullscreenOk = result.fullscreen.fit === 'cover' &&
    (!result.fullscreen.available || (result.fullscreen.on && result.fullscreen.button === 'Exit full screen'));
  // D-100: a preview that stops drawing (as on the iPhone in the 15 Dec test; here: paused) is shown again by itself.
  await phone.evaluate(() => document.getElementById('preview').pause());
  await phone.waitForFunction(() => window.esPreviewFixes() >= 1 && !document.getElementById('preview').paused, null, { timeout: 8_000 })
    .then(() => { result.previewRecovered = true; }, () => { result.previewRecovered = false; });
  // Real use: the camera runs for a while before the operator goes live, so the PC's encoder starts mid-recording.
  await sleep(10_000);

  // 3. Go live from the phone: the pre-flight check (D-087, at most 20 s) runs to the end, then "Go live" and the
  // consent dialog (accepted).
  await tap(phone, '#go-live');
  await phone.waitForSelector('#preflight:not([hidden])', { timeout: 5_000 });
  await phone.waitForFunction(() => document.querySelector('#preflight-go').textContent === 'Go live', null, { timeout: 25_000 });
  result.preflight = await phone.$$eval('.preflight-list li', lis => lis.map(li => li.className + ': ' + li.querySelector('.val').textContent));
  await phone.screenshot({ path: join(outDir, 'phone-preflight.png') });
  const shownBefore = await phone.evaluate(() => window.esPreviewShown());
  await tap(phone, '#preflight-go');
  await waitPill('Live', 45_000);
  // The consent pop-up froze the iPhone's preview (15/16 Dec tests): after it the preview gets its stream again.
  result.previewAfterDialog = await phone.waitForFunction((n) => window.esPreviewShown() > n && !document.getElementById('preview').paused, shownBefore, { timeout: 5_000 })
    .then(() => true, () => false);
  flag('phone-live.flag');
  await phone.waitForFunction(() => document.querySelector('#pc-status').textContent.includes('receiving'), null, { timeout: 20_000 })
    .then(() => { result.pcReceiving = true; }, () => { result.pcReceiving = false; });
  step('live');
  // D-086: the health light shows on the phone once the PC answers.
  await phone.waitForFunction(() => { const h = document.getElementById('health'); return !h.hidden && !/ready to go live/.test(h.textContent); }, null, { timeout: 15_000 })
    .then(async () => { result.health = (await phone.getAttribute('#health', 'class')) + ': ' + (await phone.textContent('#health-text')); },
      () => { result.health = null; });
  await sleep(2_000);
  await phone.screenshot({ path: join(outDir, 'phone-live.png') });

  // 4. Guest watches; measure first frame and delay (HLS program-date-time; excludes the phone's own ~1 s chunking).
  const guestCtx = await browser.newContext({ viewport: { width: 1280, height: 800 } });
  const guest = await guestCtx.newPage();
  guest.on('pageerror', e => logs.push(`[guest pageerror] ${e.message}`));
  const t0 = Date.now();
  await guest.goto(guestUrl);
  await guest.waitForFunction(() => { const v = document.querySelector('video'); return v && v.readyState >= 3 && v.currentTime > 0.2; },
    null, { timeout: 45_000, polling: 100 });
  result.guestFirstFrameMs = Date.now() - t0;
  await sleep(6_000);
  result.guestLatencyMs = await guest.evaluate(async () => {
    const v = document.querySelector('video');
    const h = window.esHls;
    try {
      const text = await (await fetch(h ? h.url : v.currentSrc, { cache: 'no-store' })).text();
      const m = text.match(/#EXT-X-PROGRAM-DATE-TIME:(\S+)/);
      return m ? Math.round(Date.now() - (Date.parse(m[1]) + v.currentTime * 1000)) : null;
    } catch { return null; }
  });
  result.guestVideo = await guest.evaluate(() => { const v = document.querySelector('video'); return `${v.videoWidth}x${v.videoHeight}`; });
  step('guest playing');

  // 5. Host message from the phone reaches the guest.
  await tap(phone, '#chat-open'); // D-093: the chat opens from the Controls menu
  await phone.fill('#host-input', 'Hello from the phone camera!');
  await tap(phone, '#host-form button');
  await guest.waitForFunction(() => document.body.textContent.includes('Hello from the phone camera!'), null, { timeout: 15_000 });
  result.hostChatToGuest = true;
  await guest.screenshot({ path: join(outDir, 'guest-live.png') });
  await phone.screenshot({ path: join(outDir, 'phone-chat.png') });
  step('host chat');

  // 6. Be right back from the phone, and back.
  await tap(phone, '#pause');
  await waitPill('Be right back');
  await guest.waitForSelector('#paused-overlay:not([hidden])', { timeout: 15_000 });
  await tap(phone, '#pause');
  await waitPill('Live');
  result.pauseFromPhone = true;
  step('pause and resume');

  // 7. Phone stops sending (app switched, signal lost): guests get "We'll be right back" by themselves,
  //    and the stream comes back when the camera restarts (FR-PHONE-05, D-035).
  await tap(phone, '#camera-toggle');
  await guest.waitForSelector('#paused-overlay:not([hidden])', { timeout: 90_000 });
  result.autoPausedWhenPhoneStopped = true;
  await phone.click('#camera-toggle');
  await waitPill('Live', 90_000);
  await guest.waitForSelector('#paused-overlay[hidden]', { state: 'attached', timeout: 30_000 });
  result.recoveredAfterPhoneReturned = true;
  step('recovered');
  await sleep(4_000);

  // 8. End from the phone → guest page switches to the replay without reloading.
  await tap(phone, '#end');
  await waitPill('Ended', 60_000);
  flag('phone-ended.flag');
  await guest.waitForSelector('#replay-badge:not([hidden])', { timeout: 60_000 });
  result.guestReplay = true;
  result.cameraOffAfterEnd = await phone.evaluate(() => !document.querySelector('#preview').srcObject);
  await phone.screenshot({ path: join(outDir, 'phone-ended.png') });
  await guest.screenshot({ path: join(outDir, 'guest-replay.png') });
  step('ended');
  // D-096: held sideways (an iPhone with Safari's bar is ~330 px tall), the pre-flight's buttons must stay on screen.
  await phone.setViewportSize({ width: 844, height: 330 });
  result.preflightSideways = await phone.evaluate(() => {
    document.getElementById('preflight').hidden = false;
    const inView = id => { const r = document.getElementById(id).getBoundingClientRect(); return r.top >= 0 && r.bottom <= innerHeight; };
    const ok = inView('preflight-go') && inView('preflight-cancel');
    document.getElementById('preflight').hidden = true;
    return ok;
  });
  // D-097: the phone's weak-signal rules (no network shaping for WebRTC in the browser, so the rules are checked as such).
  result.weakSignalRules = await phone.evaluate(() => {
    const F = 4.5e6, S = (n, o) => Array.from({ length: n }, () => Object.assign({ avail: 6.6e6, loss: 0, limited: false }, o));
    const c = window.esNextCap;
    return c(F, F, S(10)) === F                                        // healthy: full quality
      && c(F, F, [...S(5), { avail: 3e6, loss: 0, limited: true }]) === F // one bad moment: no change
      && c(F, F, S(2, { avail: 3.5e6, limited: true })) === 2.8e6       // held back at ~3.5 Mbps: a fifth below
      && c(F, F, S(2, { loss: 0.08 })) === 3825000                       // packets lost: 15% down
      && c(F, F, S(2, { avail: 0.5e6, limited: true })) === 1575000      // never below 35%
      && c(F, 2.8e6, S(7, { avail: 3e6 })) === 2.8e6                     // up only after 16 s without trouble
      && c(F, 2.8e6, S(8, { avail: 3e6 })) === 3.5e6                     // then a quarter up
      && c(F, 2.8e6, S(10, { avail: 3e6 }), 16) === 2.8e6;               // longer wait after a step up was taken back
  });
  result.ok = Boolean(result.previewRecovered && result.previewAfterDialog && result.weakSignalRules && result.preflightSideways && result.fullscreenOk && result.pcSeesCamera && result.pcReceiving && result.cameraOffAfterEnd && result.health && result.preflight?.length === 4);
} catch (e) {
  result.error = String(e && e.message || e).split('\n')[0];
} finally {
  result.logs = logs.filter(l => /error|warn/i.test(l)).slice(-20);
  writeFileSync(join(outDir, 'phone-result.json'), JSON.stringify(result, null, 2));
  console.log(JSON.stringify(result, null, 2));
  await browser.close();
  process.exit(result.ok ? 0 : 1);
}
