# Changelog

## 0.23.2 — 2026-12-21 — Control page loads again after a GitHub deploy

- **Fix (D-142):** after the first deploy from GitHub (D-140) the control page stayed blank: Wrangler's bundling put
  `__name(...)` calls into the guided tour's steps, which the page sends to the browser, where that helper doesn't
  exist. `keep_names` is now off for the control Worker, and the deploy workflow checks the bundled page before
  deploying (it looks for the bundle by its full path; the first run looked in the wrong folder and stopped). Nothing changes on the PC.
- **Deploy:** run Actions → Deploy Cloudflare Worker → control again.

## 0.23.1 — 2026-12-21 — Guided tours fit a sideways phone; deploy Workers from GitHub

- **Guided tours on a sideways phone (D-141):** the camera page guide and the control page tour were a short strip
  across the screen whose Close / Back / Next buttons scrolled out of view. Now only the text scrolls and the buttons
  always show; on a sideways phone the card is a panel at the side, away from the highlighted button (the control page
  moves beside it). Upright phones look as before. Checked on 844×390, 800×360 and 667×375 screens and upright.
- **Deploy Workers from GitHub (D-140):** Actions → **Deploy Cloudflare Worker** → Run workflow (control, guest, upload
  or logs; optional dry run). It runs the tests, checks with Wrangler, then deploys main's code. Needs the secrets
  `CLOUDFLARE_API_TOKEN` and `CLOUDFLARE_ACCOUNT_ID` once (tools/cloudflare/README.md, "Deploy from GitHub").
- **Deploy:** the camera guide comes with installing this version; the control page needs the control Worker deployed
  (the new workflow does it).

## 0.23.0 — 2026-12-20 — EventStudio updates itself (Update now)

- **Self-update (D-139):** EventStudio checks its GitHub releases (at start, then hourly) and installs a newer version
  by itself in the first 15 minutes after it starts, unless an event starts within 2 hours. **Update now** in
  Settings → Updates, or on the control page's Studio tab when a newer version is shown, installs it any time.
  EventStudio closes and opens again in about a minute. Never while an event is live or a phone camera is connected.
- **Safety:** only a release signed with the same "EventStudio Live" certificate as the installed copy is accepted
  (checked before the download, and again by Windows' update task before it installs), the download must match the
  SHA-256 GitHub lists, and an older or same version is refused. No administrator prompt: the setup registers a task
  that runs the installer as SYSTEM, which users can start but not change.
- **Settings → Updates:** the current version and what's available, "Update by itself" (on by default), Check now and
  Update now.
- **Control page:** auto-off keeps the PC on while an update downloads or installs.
- **Needs once:** the permanent signing certificate set up for releases (operator guide), then this version, signed
  with it, installed by hand. Earlier releases were signed with a throwaway certificate, so they can't update
  themselves to it.
- **Tests:** unit and endpoint tests; node tests for the control page; on Windows CI a real self-update (v1 → v2)
  started without administrator rights, and refusals for another certificate, unsigned, changed and same-version
  installers.
- **Deploy:** the control page's Update now needs the control Worker redeployed.

## 0.22.0 — 2026-12-20 — Guided tours: control page and camera page

- **Control page guided tour (D-138):** tap **?** at the top (or **Guided tour** on the Studio tab); it opens by itself
  the first time on a device. It follows the PC as it is now: Turn on while off, waits through Turning on and Studio
  starting, then Manage events, New event (each field explained), guest link, Share, PIN, which phone films, a backup
  phone, and after the event End event and Turn off. The next button to tap is ringed; tap it yourself, the tour moves on.
- **Camera page guide (D-138):** **?** in the top bar; opens by itself the first time on a phone. Charger and Wi-Fi,
  turn sideways (rotation lock help), Main or Backup, settings, Start camera and Allow, check the picture, Controls,
  Go live, health light, Be right back, End event, back to the control page.
- **Tests:** node tests of both tours' rules, and both pages driven in a browser from start to live.
- **Deploy:** the control page's tour needs the control Worker redeployed; the camera guide comes with the PC update.

## 0.21.1 — 2026-12-17 — Fix list: guest-site safety, two phones, control-page wait, reactions

- **Guest site safety (D-132):** the hourly check removes only events deleted on this PC. A new PC, an empty database
  or a laptop with the same guest-site key no longer deletes the site's events.
- **Two phones on Main (D-133):** a second phone left on Main no longer knocks the first off; it says "Another phone is
  already the main camera" and takes over only if the first stops.
- **Backup phone on standby (D-134):** sends at most 1 Mbps until it goes on air, then full quality.
- **Control page (D-135):** after wrong PINs it shows the real wait (up to an hour), not always 15 minutes.
- **Reactions (D-137):** the guest site sends them together every quarter second (200 guests reacting at once:
  200 messages instead of 40,000).
- **Docs:** operator guide for the Azure setup (venue upload, Azure PC off, cloud uploads failing, backup phone, guest
  site problems); the spec's NFR-08 notes the approved Cloudflare pieces (D-136).
- **Tests:** new unit and node tests for each; browser checks of the camera page's roles and of the guest page on the
  guest site; a 200-guest room check in Cloudflare's runtime.

## 0.21.0 — 2026-12-16 — Review fixes: PIN changes, sign-in lock-out, sync, guest-site data

- **PIN changes count at once (D-124):** a PIN added or changed on a link now asks guests who entered the old one (or
  none) again, on the PC and on the guest site, and closes their open chat. Guests on PIN events enter the PIN once more
  after this update.
- **Control page sign-in (D-125):** wrong PINs are counted exactly, also when many are sent at once (after the control
  Worker is redeployed with its new file).
- **Pause after a restart (D-126):** Go live after an app restart resumes a pause the right way (operator or
  self-healing).
- **Guest site sync (D-127):** events deleted while the guest site was unreachable are removed from it later; host
  actions (delete message, mute) are kept in a file until sent.
- **Same rules on the PC and the guest site (D-128):** shared test cases; names and chat text treat spaces the same.
- **Guest-site rooms (D-129):** the PC's follow reads only what changed; guests' data is removed after the event's
  data date (after the guest Worker is redeployed).
- **Faster catch-up of the cloud copy (D-130):** three chunks at a time after a break.
- **Cloudflare files (D-131):** a Wrangler file per Worker, and deploy steps in `tools/cloudflare/README.md`.
- **Tests:** new unit and node tests for each, and a check of both changed Workers in Cloudflare's runtime (workerd).

## 0.20.0 — 2026-12-16 — Backup camera phone, camera controls, delay readout

- **Backup camera (D-121):** pair a second phone and choose **Backup camera** on it. If the main phone stops sending
  video, the backup goes on air within about a second; the main phone returns after 30 s of steady video. Guests see a
  short (about 1 s) jump at each switch. The Studio and both phones show which phone is on air.
- **Camera controls (D-122):** a sound meter with warnings for clipping or silence; in Controls, where the phone allows
  it: lens, microphone, zoom, torch and focus lock (long press on the picture to focus there). iPhone browsers allow
  only the meter and lens choice.
- **Delay readout (D-123):** guests' pages measure how many seconds behind live they watch. The Studio's viewer line,
  the phone's health light and the log show it. The guest site's Worker was redeployed on 16 Dec for this.
- **Tests:** backup switching rule and a real two-phone pipeline test, pairing of two phones, camera-logic and
  guest-logic node tests, delay measurement on the PC and in the Worker.

## 0.19.2 — 2026-12-16 — Guests on the guest site move to the cloud copy

- **Guest site (D-120):** a guest who opened the page in the first seconds after Go live, before the cloud copy was
  ready, watched from the PC for the whole event (16 Dec test: first picture 7.4 s, stalled 62% of the first minute;
  earlier tests from the cloud: 3–5 s, 0–14%). The guest site now tells open pages when the video's address changes,
  as the PC's own guest server does, so they move to the cloud a few seconds later. Redeployed on 16 Dec: nothing to
  install for this (the version number only keeps the repository's record).
- **Tests:** a guest who opened the page before the cloud was ready is told when it is (unit test; also run in
  Cloudflare's own runtime).

## 0.19.1 — 2026-12-16 — Guest links open on the guest site; the phone's preview no longer freezes after Go live

- **Guest site (D-118):** every guest link showed "Something went wrong" in the first real test. The Worker followed
  its event room's redirect (link → event page) itself, in a loop, instead of sending it to the guest. Fixed and
  redeployed on 16 Dec (Cloudflare only: no need to reinstall for this part). The uploaded file also exports only what
  the Workers runtime accepts.
- **Phone camera (D-119):** the iPhone's own preview stood still right after "Go live now?" (four tests on 15–16 Dec)
  while the video went on to the PC and guests. After each of the page's pop-ups the preview now gets its camera again.
- **Tests:** the Worker tests' event room behaves like the real one (redirects are followed unless asked not to), a
  check of what the uploaded file exports, and the phone E2E checks the preview after the consent pop-up. The fixed
  Worker was also run in Cloudflare's own runtime (workerd): link, page, info, chat socket, the PC's room view, .ics.

## 0.19.0 — 2026-12-16 — Guest site on Cloudflare (off until switched on)

- **Guest site (D-117):** guest pages, private links, PINs, chat, reactions and the viewer count can now run on
  Cloudflare (`watch.pureheartevents.com.au`), so guests can open their link, see the countdown and add the event to
  their calendar while the PC is off. The video still comes from the cloud copy or the PC. New in Settings → Cloud
  delivery: **Guest site address** (empty = as before). New links and invites use it; old links are redirected by the
  PC while it is on.
- **The Studio works as before with it:** chat and moderation (post as host, delete, pin, mute), the viewer count, the
  phone's health light, the playback log and the report are read from the guest site every 2 seconds while live.
- **Video for guests there:** the cloud copy as before; the PC's fallback address carries a 12-hour ticket instead of
  the PC's cookie (checked by the PC, which allows the guest site's address to read it).
- **Database:** chat messages remember their number on the guest site (one new column, added on start-up).
- **Cloudflare:** a new Worker (`tools/cloudflare/guest-worker.js`, built with `build-guest-worker.mjs`), a KV namespace
  and a Durable Object. **Not deployed yet:** waits for the owner's go-ahead (tools/cloudflare/README.md).
- **Tests:** the Worker and its event room (links, cookies, PIN lockout, revoked links, chat rules, moderation, viewer
  cap, players' reports), the page's room connection, and the PC's side (tickets made by the Worker, what is published,
  following the room, moderation, the redirect and the ticketed video).

## 0.18.9 — 2026-12-16 — Correct H.264 level on the lower qualities, FFmpeg check works again (review batch 3)

- **720p/480p copies:** after an automatic restart they declared H.264 level 6.2 (FFmpeg guessed 90,000 frames a
  second from the phone's stream), which some players and TVs refuse. They now always state level 4.0.
- **FFmpeg check (SEC-10):** since 0.18.5 the start-up check of ffmpeg.exe said "no pinned hash" and checked nothing.
  The hash is pinned again, and the build fails if it is ever missing or wrong.
- **Fewer playlist clashes:** the cloud upload, the guest server and the restart checks now share one read of each
  live playlist per change, so FFmpeg is blocked less often when it replaces a playlist (seen once on 16 Dec).
- **Quieter log:** "Device change detected while live" is now information, not a warning.
- **Tests:** the guest player's and the camera page's decisions are in two small files with fast unit tests
  (no change in what the pages do).

## 0.18.8 — 2026-12-15 — One place for Go live, pause and End (review batch 2)

- **Phone buttons no longer go through the Studio screen:** the phone's Go live, Be right back and End, and the
  Studio's own buttons, now use one shared service. The phone uses the Studio's current choices (quality,
  pass-through, copies), which the Studio now keeps as you change them. If the PC is in the middle of starting or
  ending, the other side is told "EventStudio is busy — try again in a moment".
- **Steadier self-healing:** the automatic "We'll be right back", the restart count and "stream healed" now change
  under one lock, which rules out rare timing problems such as guests being left on "We'll be right back".
- **Simpler code, more tests:** the Studio screen's code is split into four smaller files, and its status lines
  (cloud, phone, stats, restarts) now have tests.

## 0.18.7 — 2026-12-15 — Phone sound stays in step with the picture; clearer restart reasons

- **Sound and picture stay in step:** the PC now reads the phone camera from the bundled relay over SRT instead of
  RTSP. Over RTSP the timestamps jumped back up to half a second about 10 s after each start, so the recording and
  guests could get a short stutter and the sound could move against the picture (measured up to 0.4 s). Over SRT the
  offset stays under 25 ms. The first picture after a start comes about a second later (about 3 s).
- **Clearer restart reason:** when the PC restarts the stream because no new video arrived, the log and the Studio now
  say "no new video for 20 s" instead of FFmpeg's unrelated last line.
- **No silent failures:** background work (stall check, self-healing, finishing the cloud copy) now logs when it fails;
  a failed state change no longer stops self-healing; a recording that can't be finished is reported.
- **Simpler code:** one shared reader for files FFmpeg is writing and one playlist parser, instead of several copies.

## 0.18.6 — 2026-12-15 — The Studio says when the lower qualities can't reach the cloud

- **Studio:** if the cloud master playlist (the list of qualities) can't be uploaded for more than 8 s, the Studio's
  cloud line now says "Lower qualities not available yet — guests get the phone's quality". Before, this showed only
  in the log. Guests aren't affected: they keep watching the phone's own quality from the cloud.
- **Tests:** fixed two cloud tests that sometimes failed: one since the qualities upload at the same time (0.18.3), and
  one on Windows when the test replaced a playlist while the mirror was reading it.

## 0.18.5 — 2026-12-15 — Review fixes: rehearsals keep the PC on, pinned FFmpeg, simpler cloud upload

- **Auto-off and rehearsals:** the control page's auto-off now also keeps the PC on while a phone camera is connected,
  or while the control page has been open in the last 30 minutes, so a camera test for a later event isn't cut off.
- **Clearer cloud log:** a failing master playlist upload, and a failing copy at the end of an event, are now named
  as such instead of being blamed on the phone's own quality.
- **Less work for the 480p copy:** it is made from the 720p copy instead of from the phone's full picture.
- **FFmpeg pinned:** every build ships the same checked FFmpeg 9.1 build instead of whatever was newest that week.

## 0.18.4 — 2026-12-15 — Review fixes: each quality's own cloud health, quicker upload retries, safe auto-off

- **A quality that falls behind in the cloud is taken off the list:** each quality now has its own upload health. If
  the 720p or 480p copy's uploads fail or fall more than 8 s behind, guests' players are no longer offered it (they
  keep the others), the phone's light turns amber ("Cloud upload of 720p behind — guests get the other qualities"),
  and the Studio's cloud line says so. It comes back once it has kept up for 30 s. The log names the quality that
  fails.
- **Quicker retries:** a chunk upload that hangs is given up after 6 s instead of 15 s and tried again at once.
- **Auto-off (control page):** the control Worker can now turn the PC off after an hour with nothing live and no
  event starting within 2 hours. It replaces Azure's fixed-time auto-shutdown, which could end an event running
  late. To use it: deploy the new `tools/cloudflare/control-worker.js`, add a Cron Trigger (every 15 minutes), and
  turn Azure's auto-shutdown off (docs/CONTROL-PAGE-SETUP.md, A6 and C6).

## 0.18.3 — 2026-12-15 — Fewer guest stalls: the qualities upload to the cloud at the same time

- **Guest stalls from the cloud upload:** the 15 Dec test's new log lines showed that the PC uploaded one file at a
  time. With three qualities, one slow upload (up to 4 s) held back all the others, and some chunks reached the cloud
  only 7.6–10.5 s after the PC made them. Guests keep about 6 s in hand, so they stalled at those moments. The
  qualities now upload at the same time, each on its own, so a slow upload for one quality no longer delays the
  others.
- **Log:** "Cloud upload last minute" now ends with the total upload time in seconds instead of "busy uploading N% of
  the time" (with uploads running side by side, a percentage of the minute no longer applies). Watch the "worst" delay:
  it should now stay well under 6 s.

## 0.18.2 — 2026-12-15 — The phone's own picture no longer freezes

- **Phone preview:** on the iPhone the camera page's own picture could stand still right after **Start camera**,
  while the video went on to the PC and guests as usual (a camera restart fixed it). The page now notices when its
  picture stops moving for 2.5 s and shows it again by itself, with no effect on the video being sent. Each time,
  the PC's log says so ("the phone's own preview stood still…").

## 0.18.1 — 2026-12-15 — Guests pick their quality, and the log says how far behind the cloud is

- **Quality menu on the guest page:** next to the reactions, **⚙️ Auto · 720p** opens a list: Auto (the default) or a
  quality (1080p, 720p, 480p). A picked quality is the most the guest gets: when their internet can't carry it, the
  player drops lower by itself and the page says so ("Your internet can't carry 1080p right now…"), then goes back up
  to it when the connection is good again (in a browser test: down within 10–16 s of the connection slowing, back up
  34–42 s after it recovered). The choice is kept on that phone or computer. On iPhone and iPad, picking a quality
  switches the page to the player other browsers use (iOS 17.1 or newer; older ones keep Auto and see no menu). The
  menu only shows when there is more than one quality.
- Coming back to the better quality after the connection recovers is about twice as fast for every guest, Auto too.
- **Log:** once a minute while live, "Cloud upload last minute": how soon new chunks were in the cloud after the PC
  made them (median and worst), the slowest upload, Mbps sent, and how much of the minute was spent uploading. With
  the phone's line and the guests' line, a stall can now be traced to the phone, the PC's uploads, or the guest's own
  internet. The guest line also says which quality guests picked by hand.

## 0.18.0 — 2026-12-15 — Smoother viewing on slow internet, and a phone that copes with a weak signal

- **Guests choose their quality by themselves:** with the phone's own video going to guests, the PC now also makes
  720p and 480p copies. Each guest's player picks the best one their internet can carry, and drops to a smaller one
  instead of buffering (in a browser test, 12 s after the connection slowed, without stopping). A phone held upright
  doesn't download more than its screen shows. Studio: **Also make smaller copies for guests with slow internet**
  (on; uses about half a CPU core). Works the same from the cloud copy; nothing changes in Cloudflare.
- **A frozen picture no longer needs a refresh:** if a guest's video ran out and their connection dropped at the same
  moment, the picture stayed frozen after the connection came back until the guest refreshed (found while testing
  this release). It now plays on by itself.
- **Fewer stalls for guests on a jittery connection:** a guest whose video keeps running out gets a slightly bigger
  buffer (up to 4 s more delay, still within the 15 s target).
- **Weak signal on the phone:** when the phone's upload can't keep up, it now sends a little below what the connection
  carries (picture size unchanged), so guests see a softer picture instead of smearing or freezing, and goes back up
  once the signal recovers. The phone shows **Weak signal** with advice.
- **Better logs:** while live, the phone reports its connection once a minute (sent, upload estimate, packets lost,
  delay, frames per second), and the guest line says which quality guests watched. A buffering complaint can now be
  traced to the phone's upload or to the guests' own internet.

## 0.17.2 — 2026-12-14 — Go live sideways, and a faster recovery when Go live gets no picture

- **Go live sideways:** with the phone held sideways, the pre-flight check's **Go live now** and **Cancel** were below
  the screen and couldn't be reached. The check now always fits the screen (sideways it shows in two columns), so
  there's no need to turn the phone upright to go live.
- **No more 40–50 s of nothing after Go live:** when Go live starts while the phone is already sending but the PC gets
  no picture (seen 3 times in the 9–10 Dec tests, each when the phone turned at that moment), the PC now asks the phone
  for a fresh camera connection after 8 s instead of trying for about 40 s. Guests wait about 15 s at most.

## 0.17.1 — 2026-12-09 — Camera page full screen

- **Picture edge to edge:** with the camera on, the phone's picture fills the screen like its own Camera app, with no
  black bars. Guests still get the whole frame.
- **Full screen on Android and iPad:** **Start camera** hides the browser's bars, and the Controls menu has
  **Full screen / Exit full screen**. iPhone Safari doesn't allow this for web pages, so there the button doesn't show.
- **Cloudflare on pureheartevents.com.au:** guests watch on live.pureheartevents.com.au and the control page is
  livesetup.pureheartevents.com.au (moved on 8 Dec, no app change).

## 0.17.0 — 2026-12-07 — Run everything from the control page

- **Control page does it all:** a Studio tab (Azure PC, EventStudio "open and running", what's on air, Turn on/off)
  and an Events tab: create events, share or copy guest links, change guest PINs, use this phone as the camera, or
  send a camera link with QR code to another device.
- **The host page on live.mayilabel.com is gone,** and so is "Host page on phone" in the Studio. Guests still watch
  on live.mayilabel.com; the camera page's "‹ Control" link goes back to the control page.
- **Tidier camera page, upright or sideways:** with the camera on, only the picture shows. A tap brings up a slim bar
  with one **Controls** button; its drop-down holds every control (camera, Go live, Be right back, End, Front / Back,
  mic, quality, music, chat). Sideways, the menu opens in two columns. Tap the picture to hide everything again. With
  the camera off and the phone sideways, the controls sit beside the picture.

## 0.16.0 — 2026-12-07 — Control page: turn the Studio PC on and off from your phone

- **Control page (Pure Heart Event Live Management Studio):** a new phone page at your own address (e.g.
  control.mayilabel.com) shows whether the Azure Studio PC is off, turning on, starting EventStudio or ready; turns it
  on and off (off releases the PC so it costs nothing); and opens the host page signed in. Sign in with a PIN set in
  EventStudio (Settings → Control page). It warns before turning off while an event is live. Setup:
  docs/CONTROL-PAGE-SETUP.md.
- **Host page:** "Camera on another device" gives a one-time camera link and QR code for a second phone or tablet;
  "Change PIN" changes, adds or removes the guest link's PIN. The header now says Pure Heart Event Live.

## 0.15.1 — 2026-12-07 — Fixes from the first test with guest measurements

- **Guests stay on the cloud after a hiccup in the video:** a decoding error (for example right after the camera was
  stopped and started again) no longer moves a guest from the cloud to the PC for 5 minutes. Only a cloud that can't
  be reached does, and the log now says why ("players that left the cloud for the PC: …").
- **No false red light:** the phone's light turns red only when the problem lasts at least 3 seconds, so a
  second-long gap (seen after "Back live") no longer flashes red while guests watch smoothly.

## 0.15.0 — 2026-12-06 — What guests actually see

- **What guests actually see:** each guest page measures its own playback — time to the first picture, how often and
  how long the picture stood still, cloud or PC, which player — and sends the totals to the PC every 30 seconds. The
  Studio shows "38 watching, 2 buffering"; the log (and so the cloud log copies) gets one summary line a minute while
  live, e.g. "first picture median 2.1 s, slowest 10% 5.8 s · stalled 0.4% of 40 min watched", and a summary of the
  whole event after it ends. No personal data; the privacy notice template says so.
- **Phone health light:** the phone asks the PC for the light only when something changed and stops asking once the
  event has ended (no more errors in the log from a phone whose event is over).

## 0.14.0 — 2026-12-06 — A health light and a pre-flight check on the phone; faster recovery after camera pauses

- **Health light on the phone camera page:** one green, amber or red light tells the person filming whether guests
  are seeing video — worked out by the PC from the video arriving, the cloud uploads and how guests' players are
  doing. Tap it for the reason (e.g. "2 of 6 guests buffering").
- **Pre-flight check before Go live** on the phone (up to 20 seconds): upload speed, battery, whether the screen stays
  on, and the network. You can go live at any time; problems are explained.
- **Guest player:** its recovery steps (waiting for a cushion, restarting a stuck player, coming back to the page,
  errors, moving between the cloud and the PC) are now one state machine. Guests see no difference; it makes the
  player easier to keep reliable.
- **iPhone camera pause:** when the iPhone pauses its camera for a moment (Control Center, a notification), the phone
  now restarts only its camera and keeps the connection, so the stream on the PC carries on instead of restarting. If
  the video doesn't come back within 4 seconds, it reconnects as before.
- **Faster restart when the phone reconnects:** the PC no longer waits out its retry delay (up to 10 s) when the phone
  comes back; it restarts as soon as video arrives, and it waits for video rather than just a connection.
- **Safari guests stay closer to live** after a hiccup: the live playlist no longer keeps a longer chunk length for the
  rest of the event after one long chunk.
- **iPhone/iPad guests** retry the cloud video a few times right after Go Live instead of moving to the PC at once.

## 0.13.0 — 2026-12-06 — A copy of the logs in your Cloudflare account

- **Log copies:** with a logs address in Settings → Cloud delivery, EventStudio keeps a copy of its log files in a
  private Cloudflare bucket, updated every minute, so problems can be reviewed without copying logs off the PC. The
  logs on the PC stay as they are. Links that give access (phone pairing, host login, guest links) are blanked in the
  copy, which is deleted after 30 days. Set-up: `tools/cloudflare/README.md`.
- **Fixed (0.12.1):** when the phone can't keep its screen on, the tip about Auto-Lock no longer covers the chat
  button in full screen.

## 0.12.1 — 2026-12-06 — Fix: the phone camera stream no longer stops for good after a camera hiccup

- **Fixed (0.12.0 regression):** after the iPhone paused its camera for a moment, the stream could stop for good —
  the phone kept reconnecting every few seconds and guests saw nothing. During "We'll be right back" the phone sent a
  drawn card instead of the camera, and on an iPhone that card sent no video, so the PC could never resume. The phone
  now always sends its camera; while paused only its microphone is off. Guests still see the "We'll be right back"
  screen on their page.
- **Phone screen stays on more reliably** while the camera runs, so the phone doesn't lock itself and stop the camera.
  If the phone won't allow it, the camera page says so and shows how to set Auto-Lock to Never; the PC's log now
  records whether the screen was kept on.

## 0.12.0 — 2026-12-05 — Faster, steadier live video for guests and the phone camera

- **Guests are back on Live sooner** after Stop camera → Start camera: as soon as the first new piece of video exists
  (and has reached the cloud, when the cloud is used) — about 6–9 seconds instead of 13–14.
- **"Be right back" on the phone no longer stops the video.** The phone shows guests a "We'll be right back" card and
  mutes the microphone; after Back live guests see the camera again within a second.
- **Lighter guest page:** scripts are compressed over HTTPS too, and iPhones no longer download a video player they
  don't use. Guests watching from the PC get the newest five minutes of the live playlist instead of the whole event.
- **Many guests behind one address** (venue Wi-Fi, mobile carriers) are no longer cut off at about 20.
- **Cloud:** guests aren't moved back and forth between the cloud and the PC when uploads are unreliable; a hung upload
  is given up after a few seconds; a new cloud playlist is retried briefly before falling back to the PC.
- **Phone camera:** keeps its picture sharp on weak networks (lowers frame rate instead of resolution); starts again
  when you come back to the page; asks before Stop camera while live; reconnects faster; new **Music** toggle for
  performances (no automatic volume levelling).
- Guest player recovers from video decoding errors step by step instead of restarting at once.
- The phone page and the Studio are told about the phone connection only when something changes (the data counter
  every 5 seconds), instead of every second.
- New test: the saved recording must play from start to end with the right length.

## 0.11.5 — 2026-12-05 — Guests catch up straight away when they come back to the page

- **Fixed:** a guest whose browser had put the page in the background (another tab or window in front, or the screen
  off) during Stop camera → Start camera could see a frozen picture for up to 20 seconds after coming back. The page now
  checks as soon as it is shown again and, if the picture stood still, jumps straight back to the live video.
- After "We'll be right back", the guest player starts afresh whenever the picture stood still for 5 seconds (as in
  0.11.3); 0.11.4 waited longer if video was still arriving.
- A guest who paused the video themselves is left paused.

## 0.11.4 — 2026-12-04 — Guests start watching again without waiting

- **Fixed (0.11.3 regression):** a guest whose video took more than 12 seconds to start — common on an iPhone —
  had the player restarted again and again, so the video never began, even after a refresh. The player is now only
  restarted when it has played and then stays frozen with no video arriving.

## 0.11.3 — 2026-12-04 — Guests pick up again by themselves after the camera restarts

- **After Stop camera → Start camera, guests no longer need to refresh.** The guest page now waits for a few seconds
  of video before playing again after a stall, and starts afresh when the stream comes back from "We'll be right back".
  Before, it carried on at the very newest chunk and kept freezing.
- While the camera is stopped, guests now also read "The stream continues here by itself — no need to refresh."
- A guest player that stays stuck for 12 seconds during a live event restarts by itself.
- Fixed the "failed to rename … index.m3u8" messages on Windows: the PC no longer keeps the playlist open while a
  guest downloads it, which blocked FFmpeg from updating it.

## 0.11.2 — 2026-12-03 — Clearer cloud status, faster recovery

- **The Studio says when guests watch from this PC** instead of the cloud, and why (for example "set up but not turned
  on — tick the box in Settings → Cloud delivery"). The log says it too, at Go Live.
- **Going live right after the phone connects** no longer risks a false "no video" restart (guests could see "We'll be
  right back" for about 30 seconds). The first picture may take up to 20 seconds to arrive before the app reacts.
- **If the stream freezes while the phone is still sending video**, only the PC's video process restarts (about 2
  seconds) instead of the phone's camera (about 20 seconds).
- When the PC runs low on disk space during an event, the cloud upload now keeps going (it stopped before, sending
  guests to the PC).
- No more red "connection forcibly closed" errors in the log when a device drops its connection to port 443.

## 0.11.1 — 2026-12-03 — Cloud delivery: smarter fallback, smaller playlist, delete

- Guests now move from the cloud to the PC **only when the cloud really fails** (the PC notices uploads failing for
  12 seconds), and **move back automatically** when it works again. A guest's own weak signal no longer moves them
  to the PC.
- While live, guests can rewind **10 minutes** (the cloud playlist lists only the last 10 minutes, so it stays small
  all night). The full event is available as the replay after **End event**.
- **Deleting an event also deletes its cloud copy.** Cloudflare may keep already-watched chunks up to a day.
- Replays older than 6 days play from the PC (the cloud copy is removed after 7 days).

## 0.11.0 — 2026-12-03 — Cloud delivery: as many guests as you like

- **Cloud delivery (Cloudflare R2):** turn it on in **Settings → Cloud delivery** and the PC uploads one copy of the
  video; Cloudflare sends it to every guest. Your upload speed no longer limits how many can watch (720p needs about
  3 Mbps upload in total). Adds about 1 second of delay. Off by default.
- If the cloud stops working, guests switch back to watching from the PC by themselves; the Studio shows a warning.
- The Studio shows the cloud status while live (last upload, chunks uploaded).
- Pre-flight and Settings → Upload speed take cloud delivery into account (one copy, not one per guest).
- Event video in the cloud is deleted automatically after 7 days; the recording on the PC is unchanged.

## 0.10.1 — 2026-12-03 — Phone camera: safer "‹ Events", clearer log

- While live, tapping **‹ Events** on the camera page now asks first: leaving the page stops the camera, and guests
  would see "We'll be right back" until it starts again.
- The log now says **why** the phone ended its video connection (Stop camera pressed, page left or phone locked,
  network lost, camera restarted after a pause, …), so every "Failed reading RTSP data" warning has a cause next to it.
- The log no longer shows "undefined" for the PC's address on iPhone (Safari hides it).

## 0.10.0 — 2026-12-03 — Host page on your phone; signed as "EventStudio Live"

- **Host page on your phone:** create events, share the guest link (and PIN), and turn the same phone into the camera
  and go live — without touching the PC. On the PC press **Host page on phone** (Studio) and scan the QR code; tap
  **Sign in on this device**. The phone stays signed in for 30 days; **Sign out all phones** on the PC ends that at once.
- From the camera page, **‹ Events** goes back to the host page.
- The phone **pairing link** on the PC can now be copied or opened (**Copy**, **Open**).
- **Signed as "EventStudio Live":** the installer, uninstaller and app files are signed. Each release also has
  `EventStudio-Live.cer`; trusting it on a PC makes Windows show the publisher as verified there. (Other PCs still see
  SmartScreen's "More info → Run anyway" until a purchased certificate is used.)
- Fixed: on an upright phone, while live, the camera page's bottom buttons overlapped Front/Back.

## 0.9.0 — 2026-12-03 — Phone's own video for guests; works on stricter venue Wi-Fi

- **Guests get the phone's own video** (new, on by default): the PC no longer re-encodes the phone's picture — best
  quality and almost no load on the PC (a small VM or basic PC is enough). The Studio's stream quality now sets what
  the phone sends (the phone shows "set by EventStudio"). Untick **Send the phone's own video to guests** in the
  Studio to go back to re-encoding into a fixed 16:9 picture.
- **Phone video gets through stricter networks:** when venue Wi-Fi blocks the phone camera's video port (8189), the
  phone now falls back to the HTTPS port (443), which the PC already uses for the guest page. No extra router setup.
  Guests and the guest page are not affected.
- The log shows which way the phone's video arrived (direct, or via the HTTPS port).

## 0.8.3 — 2026-12-03 — Full-screen phone camera view

- **Full-screen camera view on the phone:** with the camera on, the picture fills the screen (upright or sideways) and
  the buttons float over it. They fade away after a few seconds; tap anywhere to bring them back (the first tap only
  shows them, so nothing is pressed by accident).
- **iPhone held sideways:** the preview no longer freezes after turning the phone, and the buttons (Front/Back,
  Be right back, End…) respond again.
- After the iPhone pauses its camera (for example while Control Center is open), the camera restarts within about
  2 seconds of coming back, instead of the PC noticing ~25 seconds later.
- Tidier log: Safari's hidden "Script error" is marked as harmless, and FFmpeg's start-up decoder messages are left out.
- Tip: **Share → Add to Home Screen** on the phone opens the camera page without Safari's address bar.

## 0.8.2 — 2026-12-03 — Phone camera fixes from the first full iPhone test

- **The phone camera restarts itself when its video stops.** An iPhone can stop its camera (for example while Control
  Center is open) while the sound and connection carry on; the stream then had no picture and kept restarting. The
  phone page now notices within about 6 seconds and restarts the camera, and the PC asks it to if it gets no video.
- **No more retry storm without a phone:** when the phone isn't connected (for example after EventStudio resumed an
  event by itself), it waits quietly, guests see "We'll be right back", and it continues as soon as the phone is back.
- **Pairing links can't be used up by chat apps:** opening the link now shows a "Use this phone as the camera" button.
  Skype's link preview had used the one-time code before the phone got there ("already used").
- **EventStudio runs once:** opening it again brings the running window to the front. Two copies had fought over the
  phone relay.
- The log now shows the picture size the phone sends (helps with rotation questions).
- Faster checks on GitHub pull requests (optional tests moved to a manual "full" run).

## 0.8.1 — 2026-12-02 — Fix: 0.8.0 closed at start-up

- Fix: EventStudio 0.8.0 closed with an error as soon as it started (the new phone preview was used before it was
  set up). Found by the Windows tests after merging; this release passes them.
- Phone camera page held sideways: the picture now fills the whole screen with the buttons floating over it, like
  the phone's camera app (before, it used about 60% of the screen next to a column of buttons). The picture is
  never cropped — it shows exactly what guests get.
- Guest page on a phone held sideways: the video now fills the screen like a video app (before, the title pushed it
  down and its bottom was cut off unless the guest chose full screen). Reactions and chat follow below; upright phones
  and computers are unchanged.
- Guests' video catches up by itself after a pause or a slow moment (it plays slightly faster for a few seconds), so
  the delay no longer creeps up during a long event.

## 0.8.0 — 2026-12-02 — Phone camera over WebRTC (the standard way)

- **The phone camera now uses WebRTC**, the technology behind video calls, instead of sending recorded pieces of video.
  It works the same on iPhone and Android, adjusts quality to the connection by itself, and has less delay (D-050).
- EventStudio now includes **MediaMTX**, a free, open-source media server, which receives the phone's video on the PC.
  It starts and restarts by itself; nothing to set up. The web server still checks the phone is paired.
- **The Studio shows the phone's picture as soon as it sends**, before you go live, so you can frame the shot (D-051).
- **Front/Back and 720p/1080p switch instantly** without interrupting the stream (no restart on the PC).
- The PC can start or restart its encoder at any moment; the phone no longer has to start a new recording.
- The recording is still the phone's own video, copied without re-encoding (best quality, low CPU).
- **One more port for phones on mobile data:** forward **UDP and TCP 8189** to the PC (EventStudio tries this
  automatically; see the setup guide). On the same Wi-Fi as the PC nothing extra is needed. The installer and
  **Settings → Allow through firewall** add the Windows Firewall rule.
- The log shows how the phone connected (Wi-Fi or internet address, UDP or TCP) and the phone's video format.

## 0.7.2 — 2026-12-02 — Fix: iPhone camera video not reaching the Studio

- Fix: with an iPhone as the camera, the phone page looked fine but the Studio and guests stayed blank. At Go Live
  the PC asked the phone twice for a new recording; the iPhone then ran two recordings at once and sent no video.
  The PC now asks once, and the page never runs two recordings on an iPhone (D-049).
- iPhone records MP4 (hardware H.264: cooler phone, longer battery) and falls back to WebM by itself if needed. A format
  is only given up after it fails twice.
- Front/Back and quality changes on iPhone restart the camera directly (about a second's pause).
- Better diagnosis in the PC log: each phone recording's first data and totals, and the phone's chosen video format.

## 0.7.1 — 2026-12-02 — Fix: crash when the mouse left a busy button

- Fix: "'Effect' property does not point to a DependencyObject" errors when the mouse left a button that had just been
  disabled (e.g. Pair phone / Go live while EventStudio was busy). Disabled buttons now fade instead of losing their glow.
- A display error now shows its message once per session (repeats go to the log) and never stops the app.
- Phones and guest browsers fetch the new page scripts straight after an upgrade (no cached old script for up to an hour).
- Phone camera diagnosis: the log now records every pairing (accepted, or refused with the reason), each time the camera
  page checks in, and why a phone's video connection is refused. The phone page shows "Loading…" instead of a blank
  screen, and errors on the phone are shown on the page and written to the PC's log ("Phone page reported: …").

## 0.7.0 — 2026-12-02 — Lower CPU, original-quality phone recordings, smooth switches

- **Phone recordings are now the phone's original video** (saved as it arrives, repackaged losslessly to MP4 at the
  end; VP8 phones keep WebM). Best possible quality and **CPU for a phone stream down from 84 % to 34 % of a core**
  (measured, FFmpeg 9.1). It keeps the phone's own orientation changes (D-047).
- **USB cameras on PCs without a graphics chip:** the full-quality recording uses a lighter encoder setting —
  **111 % → 83 %** of a core for a 1080p camera, with no visible difference (PSNR 48.6 vs 49.6 dB). PCs with Intel,
  NVIDIA or AMD graphics are unchanged.
- **Studio window uses less CPU** on PCs without graphics acceleration or over Remote Desktop (preview 5 fps,
  animations 10 fps; nothing while minimized), and follows Remote Desktop connecting later.
- **Smooth phone switches:** Front/Back, quality changes and quick reconnects switch over at once — no "stream
  stopped" message, no crash entry, no gap in the guests' timeline (D-048). The new camera opens before the old one
  closes; if the new connection fails, the old one carries on. Front/Back during a test recording keeps recording.
- Fixes from a code review: the last moment of a phone recording is no longer lost at a switch; ending an event can no
  longer wait on a stalled encoder; finalising never overwrites an existing recording.
- Maintenance: GitHub Actions on Node 24 (no deprecation warnings); Serilog 4.4.1, Playwright 1.65.2; stays on
  .NET 10 LTS (D-046).

## 0.6.1 — 2026-12-02 — Phone camera: rotation

- Fix: when a phone was turned upright during a stream, the saved recording was stretched out of shape. Phones and
  network cameras now record into a fixed frame with the picture fitted inside (black bars, never stretched).
  The phone recording frame follows the stream quality (720p, or 1080p for "Strong"), so a 720p phone isn't upscaled.
- Phone page: a clear warning while the picture is upright or square ("Guests see a narrow picture — turn the phone
  sideways; switch off rotation lock"), based on the video itself so it also catches rotation lock.
- Phone page: the camera switch button now says "Front / Back" (the ⟲ icon looked like "rotate").
- Guides: rotation lock tips for iPhone and Android.

## 0.6.0 — 2026-12-01 — Phone as camera (web page, no app)

- **Use a phone as the camera**: Studio → Video source → "Phone camera (web page)" → **Pair phone** shows a QR code.
  Scanning it opens the camera page on the phone (Safari on iPhone, Chrome on Android) — nothing to install, served
  by EventStudio itself. The phone streams 720p (or 1080p) to the PC, which records the master and serves guests as
  usual (FR-PHONE-01…07, D-043).
- From the phone: Start camera, **Go live** (with the consent confirmation), **Be right back**, **End event**,
  viewer count, chat moderation and posting as host. The Studio follows along.
- If the phone drops out (signal, app switched, screen locked) guests see "We'll be right back" and the stream
  returns by itself when the phone comes back. **Disconnect phone** on the PC locks the phone out at once.
- Security: single-use pairing codes (10 minutes), one phone per event, its own cookie (separate from guest links),
  same-origin checks, camera permission only on the camera page, nothing after the event has ended.
- "Add to Home Screen" gives the page an app icon (PWA manifest).
- Fixes found while testing: a guest opening the link in the first seconds after Go Live could get a blank player
  (now retries); FFmpeg restarts within the same second could fail on the master file name; recordings from runs that
  never got video are removed instead of being reported as failed.

## 0.5.2 — 2026-11-27 — Install without administrator rights

- Installer now offers **Install for me only**: no administrator rights, installs to `%LocalAppData%\Programs`, Start-menu
  shortcut for that user, "Start with Windows" per user. "Install for all users" (with the firewall rule) stays the
  default. Silent per-user install: `/CURRENTUSER` (D-041, NFR-06).
- Data folder falls back to `%LocalAppData%\EventStudio` when `%ProgramData%` is not writable.
- Windows E2E: a real standard (non-admin) Windows account installs, runs (goes live, ends) and uninstalls the app.

## 0.5.1 — 2026-11-26 — Guest page matches the app

- Guest page restyled in the same "night event" look as the desktop app: dark background with a soft glow, the
  event's accent colour blended into the pink→violet→cyan brand gradient (title, buttons, countdown numbers),
  glowing video frame, pulsing LIVE badge, gradient Replay badge, chat bubbles with the host highlighted, reaction
  buttons that pop, cards and messages that ease in. Phone layout tidied (countdown on one row, reactions on their
  own row). Respects "reduce motion"; still no external fonts or scripts (NFR-08, FR-WEB-09), strict CSP kept (D-040).

## 0.5.0 — 2026-11-26 — M3: hardening (4-hour soak test deferred)

- New look for the desktop app: dark "night event" theme with pink→violet→cyan brand gradients, glowing buttons
  that lift on hover and press in on click, sidebar navigation with an animated selection bar, pages that fade in,
  banners that slide in, a pulsing LIVE badge and gradient sound meters. Narrow windows get a compact icon sidebar.
  Animations drop to 20 fps automatically on PCs without graphics acceleration so streaming is never starved (NFR-05, D-039).

- Self-healing stream: restarts by itself after an FFmpeg crash (1/2/5/10 s back-off, same playlist, guests' players
  continue) and after a frozen/unplugged camera (10 s frame watchdog); repeated failures show guests "We'll be right
  back" and switch back to live when the camera returns (FR-LIVE-07, FR-SRC-09).
- Crash handling: crash report file, offer to restart; after a crash or power cut the live event resumes
  automatically with the same camera settings (FR-OPS-04).
- Pre-flight checklist before Go Live with consent reminder (FR-LIVE-01, PRIV-04).
- Warnings: disk < 10 GB (and master recording stopped below 2 GB while live keeps going), battery, Windows Update
  restart pending / active hours, CPU % (NFR-05, FR-LIVE-05/09/10).
- FFmpeg integrity check against the packaged SHA-256 (SEC-10).
- Daily clean-up: expired replays and their chat/viewer data, IP hashes after 30 days, old crash reports (FR-REC-04,
  PRIV-01/03).
- Settings → Backup and support: back up / restore (optionally with recordings), diagnostics bundle, open logs
  (FR-OPS-02/03).
- Windows installer (Inno Setup): Program Files + shared data folder, firewall rule, shortcuts, optional start with
  Windows, upgrade in place, uninstall keeps data unless chosen (§14). Install/upgrade/uninstall tested in CI (AT-M3 #5).

## 0.4.0 — 2026-11-26 — M2: engagement

- Guest chat: name once (remembered), 300-character messages, emoji, links shown as text, last 200 on join, host messages
  highlighted, pinned message, slow mode, chat on/off, closed after the event (FR-WEB-05).
- Reactions ❤️ 🎉 👏 floating across everyone's screen (rate-limited).
- Viewer count for guests (per-event toggle) and in the Studio; viewer limit per event with an "at capacity" page that
  retries every 30 s and lets guests in when someone leaves (FR-WEB-06/08, FR-NET-06).
- Studio chat & moderation panel: delete for everyone, mute a guest, pin, post as host, chat on/off, slow mode,
  export chat (FR-MOD-01…05); word filter in Settings (FR-MOD-03).
- "Be right back" pause button (FR-LIVE-06).
- Add to calendar (.ics) on the countdown page; business logo in the guest page footer (FR-WEB-02/11).
- Post-event report: peak and total viewers, watch time, chat count, live duration, interruptions; export CSV +
  printable HTML + chat TXT/CSV (FR-EVT-09).
- Database upgrade adds Viewers and ChatMessages (backed up automatically before upgrading).

## 0.3.0 — 2026-11-26 — M1b: internet access

- HTTPS: in-house ACME (Let's Encrypt) client with HTTP-01, automatic renewal 30 days before expiry, certificate
  stored encrypted, hot-swapped into Kestrel without restart; renewal failures shown in the Studio (FR-NET-09, SEC-09).
- Web server listens on 443 (TLS 1.2+, HSTS) and 80 (ACME challenges + redirect) when a domain is set; the LAN port
  stays for guests on the same Wi-Fi (FR-NET-01, SEC-02).
- Network checks: router discovery + automatic port forwarding via UPnP, CGNAT detection with plain advice, domain DNS
  check, manual port-forwarding steps (FR-NET-03/04/08).
- Phone reachability test with QR code — no third-party checker (FR-NET-05).
- "Allow through firewall" button (UAC) for the portable build (FR-NET-02).
- Settings tab: business name (default "Pure Heart Events"), domain, certificate email, test certificates, upload speed
  → viewer cap per preset (FR-NET-06/07), storage, ports.
- First-run setup wizard: welcome, camera + 10-second test recording, encoder, internet, upload, storage, finish with a
  test event (FR-SETUP).

## 0.2.0 — 2026-11-26 — M1a: events, private links, guest page, replay

- Windows end-to-end workflow on a GitHub Windows runner (real Windows FFmpeg, virtual DirectShow camera, the WPF app in
  `--self-test` mode, Microsoft Edge playback, screenshots/metrics pushed to the `e2e-evidence` branch).
- Fixed: cameras were not detected with FFmpeg 8+ (new `[in#0 @ …]` log prefix) — found by the Windows run.
- SQLite database (EF Core, WAL, automatic backup before migrations) with Events, EventAccess, StreamSessions,
  Incidents, Recordings, AuditLog (§11).
- Events screen: create/edit/duplicate/delete (type title to confirm, optional recording deletion), list filters + search,
  private link (128-bit token, stored hashed), QR code, "Copy invite", optional PIN, new link (old one stops at once),
  cover image, recordings (FR-EVT-01…08).
- Guest page: PIN gate with lockout (SEC-05), countdown in the guest's local time, live player (hls.js / native on Safari),
  replay, "no longer available"; state changes pushed over SignalR — no refresh (FR-WEB-02…07, FR-WEB-11).
- Video files require the event's signed access cookie; same 404 for anything unauthorised (SEC-04).
- Studio: Go Live/End for the selected event, one live event at a time, guests switch to replay on End, master MP4
  finalised with +faststart in the background (FR-LIVE-02, FR-EVT-10, FR-REC-02/03).
- Resume after a crash or closing the app while live — same playlist, one discontinuity, guests' players continue
  (FR-LIVE-07 manual part, FR-OPS-04).
- Window fits small screens.

## 0.1.0 — 2026-11-26 — M0 technical spike

- Solution structure per §10.2 (App, Core, Media, Web, Data, Network + tests), central package pinning.
- DirectShow device + capture-mode enumeration via FFmpeg, closest-mode selection (FR-SRC-01/02/04).
- Hardware encoder auto-detection by 1-second test encode, NVENC → QSV → AMF → x264 (FR-LIVE-04).
- Pipeline builder: one FFmpeg process → live HLS (2 s segments, event playlist) + fragmented master MP4 + MJPEG preview + audio meters (§9.2/9.3).
- Quality presets Weak/Normal/Strong (FR-LIVE-03), A/V sync offset, deinterlace, rotate, mirror (FR-SRC-06/07).
- Graceful stop (`q` on stdin, 15 s timeout, `#EXT-X-ENDLIST`).
- Kestrel web server (LAN, port 8080) serving HLS with correct MIME/caching and SEC-07 security headers; test player with bundled hls.js.
- WPF Studio screen: source picker, preview, L/R meters, Go Live / End, live timer and stats, LAN link, sleep prevention while live (FR-LIVE-09).
- Settings remembered per machine (FR-SRC-10); daily rolling logs, 30-day retention (FR-OPS-01).
- 84 automated tests including an end-to-end run against real FFmpeg.
