# Plan and current state

Update this file at the end of every piece of work, so the next chat knows where things stand. Newest state first.
Rules: `docs/INSTRUCTIONS.md`. Reasons: `docs/DECISIONS.md`.

_Last updated: 2026-12-21: 0.23.2 (control page blank after the GitHub deploy: bundled without keep_names, deploy checks the page, D-142) on branch `claude/control-bundle-fix-2026-12-21`; 0.23.1 (tours fit a sideways phone D-141, deploy Workers from GitHub D-140) merged (PR 62), control Worker deployed from GitHub (page blank, fixed in 0.23.2); 0.23.0 (EventStudio updates itself, Update now, D-139) merged (PR 61); 0.22.0 (guided tours on the control and camera pages, D-138) merged (PR 60), control Worker not redeployed; 0.21.1 (verified fix list, D-132–D-137) merged (PR 59), nothing deployed; 0.21.0 (review design fixes D1–D8 → D-124–D-131) merged (PR 58), not deployed; code review of 0.20.0 written (`docs/REVIEW-2026-12-16.md`); 0.20.0 (backup camera phone D-121, camera controls D-122, delay readout D-123) merged, guest Worker redeployed; 0.19.2 (guest pages move to the cloud copy, D-120, Worker redeployed) on a PR; 0.19.1 (guest links D-118, phone preview D-119) merged and tested; 0.19.0 (guest site, D-117) merged, Worker deployed; 0.18.9 (review batch 3, D-112–D-116) on a PR; 0.18.8 merged._

## Where things stand

**Version 0.17.2 is merged to `main`** (`release.yml` publishes it as GitHub Release `v0.17.2`). **0.18.7 and 0.18.8 are merged** (review batches 1–2, D-110/D-111; both checked in the owner's 16 Dec phone tests). **0.18.9 (review batch 3, D-112–D-116) is on a PR:** the 720p/480p copies keep H.264 level 4.0 after a restart, the FFmpeg integrity check works again, one shared playlist reader, the device-change line is information, and unit tests for the guest player's and camera page's decisions.

| Area | State |
|---|---|
| Studio app (Windows, Azure VM) | M0–M3 of the spec done: events, guest links/PINs, Go live, recording, replay, HTTPS, chat, moderation, self-healing, installer |
| Phone camera | Web page over WebRTC through the bundled MediaMTX (D-050), with pass-through (D-061), a health light (D-086), a pre-flight check (D-087), one Controls menu (D-093), and the picture edge to edge with full screen where the browser allows it (D-095) |
| Guests | Watch from the Cloudflare cloud copy (D-065), falling back to the PC; real playback is measured and logged (D-088); with the phone, the PC also makes 720p/480p copies and each guest's player picks one (D-097) |
| Control page | `livesetup.pureheartevents.com.au`, deployed with 0.17.0's page. Studio tab: Azure PC on/off, EventStudio running, on air. Events tab: create, guest links, PINs, this phone as camera, camera link for another device (D-090/D-092) |
| Host page on the PC | Removed in 0.17.0 (D-092) |
| Logs | Copies in R2 `eventstudio-logs` for 30 days (D-079) |
| Cloudflare | Everything in the new account and zone `pureheartevents.com.au` since 8 Dec (D-094). Addresses: `docs/INSTRUCTIONS.md` §1 |

## Waiting on the owner

- [ ] **0.23.2 control Worker (D-142):** the secrets for GitHub deploys (D-140) are set and control was deployed once
      (page blank, D-142). After merging 0.23.2, run Actions → Deploy Cloudflare Worker → control again. That brings the
      tour (D-138), its sideways layout (D-141), Update now (D-139) and SignInGuard (D-125) to the control page.
- [ ] **0.23.0 self-update (D-139):** merged (PR 61). Needs, in this order:
      1. The permanent signing certificate (operator guide, "Set up the permanent signing certificate"): run
         `tools/signing/new-signing-cert.ps1` on a Windows PC, add the GitHub secrets `SIGNING_CERT_PFX` and
         `SIGNING_CERT_PASSWORD`. Without them every release gets a throwaway certificate and self-update refuses it.
      2. Re-run the Release workflow (or merge the next version) so the release is signed with that certificate, and
         install it **by hand once** on the PC, as administrator (the setup registers the update task).
      3. Deploy the control Worker (Update now on the Studio tab): Actions → Deploy Cloudflare Worker → control.
      Test with the next release: the control page shows "EventStudio x.y.z is available", Update now, the Studio shows
      Ready again on the new version; Settings → Updates says "Updated from …".
- [ ] **0.22.0 guided tours (D-138):** merged (PR 60). The camera page guide comes with installing 0.23.0; the
      control page tour needs the control Worker redeployed (same deploy as step 4 below).
      Try both on a real phone: the control page from Off to an event made, then "Use this phone as the camera" and the
      camera guide to Go live (sideways, Controls, iPhone and Android).
- [ ] **0.21.0 + 0.21.1 (D-124–D-137):** 0.21.0 merged (PR 58); 0.21.1 (the verified fix list of 17 Dec) merged
      (PR 59). All tests pass; both Workers and the guest page were run in workerd
      (`tools/cloudflare/workerd-check`). **Nothing is deployed.** Owner's steps, in this order (commands in
      `tools/cloudflare/README.md`, "Deploying with Wrangler"):
      1. In the dashboard, change `UPLOAD_KEY` (`eventstudio-upload`) and `LOG_KEY` (`eventstudio-logs`) from plain
         text to type **Secret** (same values; they are plain text now, found 16 Dec).
      2. Merge 0.21.1, install it on the PC.
      3. Redeploy the guest Worker (`guest.jsonc`): `/pc/events`, room index and daily clean-up, cookie version 2,
         reactions sent together. Guests on PIN events enter the PIN once more; open guest pages show reactions again
         after a reload.
      4. Deploy the control Worker with `control.jsonc`: adds `SignInGuard` (`SIGN_IN`, migration v1) and the real wait
         in its messages. Until then wrong PINs are counted in KV as before (not exact).
      Test: change a link's PIN while a guest watches (they are asked for it again, chat closes); delete an event while
      the guest site is off, then turn it on (the event goes within the hour).
- [ ] **Real-device tests still to do (fix list item 8; 17 Dec):** two real phones: the main drops → backup on air;
      main back after 30 s; both left on Main (the second says "Another phone is already the main camera"); the backup's
      picture right after a switch (it was at 1 Mbps on standby, D-134; check it sharpens within a few seconds, also on
      an iPhone); an iPhone guest watching through a switch. The 200-guest room was checked only in a local workerd
      (D-137), not on Cloudflare with real phones.

- [ ] **0.20.0 (D-121–D-123):** merged (PR 56); guest Worker redeployed on 16 Dec from f8bc3a2 (`--fetch-hls`). To test after install: pair two phones to one event, set one to **Backup
      camera**, go live, then close the main phone's page: the backup should be on air within about 2 s (Studio line
      and both phones say so); reopen the main phone: it returns after 30 s. On an Android phone, check Controls →
      Lens, Mic, Zoom, Torch, Focus lock and the sound meter. With guests watching, the Studio's viewer line and the
      phone's health light show "about N s behind live".
- [ ] **Guest site (0.19.0, D-117):** code and tests done. Deployed on 16 Dec with the owner's go-ahead: KV
      `eventstudio-guest` (id `4bc71998f08445eca055346770ff1258`), Worker `eventstudio-guest` (Durable Object
      `EventRoom`, built with `--fetch-hls` from 14df68c) on `watch.pureheartevents.com.au`. CORS origin
      `https://watch.pureheartevents.com.au` added to bucket `eventstudio-live` (GET, HEAD; owner approved, the
      `live.` origin kept). Left: the owner adds the secret `PC_KEY` (= upload key); install 0.19.0 and set Settings → Guest site address. Then test: a link with the PC off
      (countdown), a PIN, chat from two phones with moderation from the Studio, the health light and the report.

- [ ] **Auto-off (0.18.4, D-103):** the new control Worker and its Cron Trigger (`*/15 * * * *`) were deployed on
      15 Dec with the owner's approval. Left for the owner: turn Azure's daily auto-shutdown **off** (CONTROL-PAGE-SETUP
      A6; no access from here), and install 0.18.4 on the PC. Until then the Worker leaves the PC on while EventStudio
      is open (an older one doesn't say when the next event starts), and turns it off an hour after EventStudio closes.
- [ ] **Old Cloudflare account:** the move (D-094) was tested on 9 Dec and works. The owner deletes the old account's
      buckets, Workers, KV and DNS records when ready, and sends new guest links for events made before the move.
- [ ] Test 0.18.1: on a guest page pick 1080p / 480p / Auto in the ⚙️ menu (also on an iPhone: the page switches
      player once), and check the log's "Cloud upload last minute" lines. 0.18.0 itself passed the owner's 15 Dec test
      (copies made, FFmpeg in real time on the Azure PC, phone 0% loss).
- [ ] Test 0.17.2 on the iPhone held sideways: the pre-flight's Go live now reachable, and the log shows no 40–50 s
      gap after Go live (if a start gets no picture, a camera restart after about 8 s).
- [ ] On a real iPhone, try the camera Controls menu and the edge-to-edge picture, upright and sideways. On an Android
      phone, check that Start camera goes full screen and Controls → Exit full screen works.
- [ ] With 0.18.7: in the next phone test check that the log has no `Non-monotonic DTS` lines and the recording's
      sound matches the picture all the way through (D-110).
- [x] With 0.18.8: Go live, Be right back and End from the phone and the Studio (16 Dec test: both followed, D-111).
- [ ] With 0.18.9: after the next test the log should say the FFmpeg check is **Verified** (D-113), and the cloud's
      720p/480p chunks level 4.0 also after a restart (D-112; read from R2 `eventstudio-live`).
- [ ] Run a test at **720p** (Studio quality preset) to compare guest buffering with 1080p (see below).
- [ ] Calendar reminder: the Azure client secret expires 24 months after it was made (CONTROL-PAGE-SETUP A3).

## Known issues

- **Some minutes of guest buffering** (log review, 7 Dec):
  - The PC kept receiving and sending video; only the guest's player stalled (one minute was 72% stalled).
  - Most likely cause: the network. The phone sends 1080p at up to 4.5 Mbps on about 6.5 Mbps of upload.
  - The logs can't yet say which step was slow (phone to PC, PC to cloud, or cloud to guest).
  - Stopping and starting the camera clears it, because it reconnects everything.
  - The owner asked for an explanation only: no code change yet.
  - 0.18.0 (D-097/D-098): guests on slow internet now drop to 720p/480p instead of stalling; the phone lowers its
    bitrate when its upload can't keep up, and warns the operator.
- **After Stop/Start camera** (9 Dec log), MediaMTX dropped about 1,500 frames for 3 s ("reader is too slow") and the
  guest buffered about 8 s. Not seen again in the 9–10 Dec tests.
- **No logs after 10 Dec 23:00** reached Cloudflare (checked 14 Dec). Ask the owner whether the PC was used since.
- The Settings screen doesn't say the control page address must be the `workers.dev` one (D-091). Only the docs say
  it.

## Next steps (proposed, not started; owner to choose)

0. **Code review of 16 Dec (0.20.0): `docs/REVIEW-2026-12-16.md`.** 10 problems found, 8 proven by a test run. Part 2's
   D1–D8 are done in 0.21.0 (D-124–D-131; fixes Part 1 items 1–6). Still open from Part 1: items 7–11 (camera log
   without pairing, a revoked guest chatting on the PC's hub, certificate loop, malformed URL → 500, smaller notes). Most important: a changed or added guest PIN doesn't lock out guests already in (PC and guest site);
   the control page's wrong-PIN limit can be bypassed and its lock-out advice doesn't work; after a crash while paused,
   guests stay on "We'll be right back"; deleted events can stay on the guest site. Suggested order at the end of the
   review.
1. **Find where guest buffering comes from** with the next test's logs: once a minute the phone's upload (D-098), the
   cloud upload's delay and load ("Cloud upload last minute", D-099), and the guests' quality and stalls. In the 15 Dec
   test a guest stalled 30% of one minute while the phone and FFmpeg were fine.
   The 0.18.1 test (15 Dec, 15:29–15:35) answered it: the phone and FFmpeg were fine, but each minute some chunks were
   in the cloud only 7.6–10.5 s after the PC made them (median 0.6–2.1 s), and the guest stalled at those times. The
   uploads run one at a time (now 3 qualities, ~8.5 Mbps, busy 41–65% of the time), so one slow upload (up to 4 s)
   holds the rest back. 0.18.3 (D-101) uploads the qualities at the same time: check the next test's "worst" figure
   (should stay under 6 s). 0.18.4 (D-102): also look for "upload of the … copy failed" and "… is N s behind;
   guests no longer get it" lines; one quality dropping out often points at the PC's upload speed.
2. A hint in Settings → Control page: "use the `…workers.dev` address" (D-091).
3. Turn the `-10053` warning after "Stop camera pressed" into an information line, so the logs show only real
   problems.
4. Real code-signing certificate (D-063: self-signed for now).
5. **Guest pages from Cloudflare:** built in 0.19.0 (D-117), with chat and viewers there too; waiting to be deployed
   (see "Waiting on the owner"). Still on the PC after it: the video's fallback and replays older than the cloud's
   7 days.
6. Later option (review, D-104): run the Studio's media part (FFmpeg, MediaMTX, web server) as a Windows service so a
   UI crash or a Windows sign-out can't stop a live event. A large change; only if that is ever seen.

## Not started from the spec (§15)

- **M4: Venue → Home Base** (pairing, SRT sender/receiver, control API, health, chat mirror, master upload). Not
  started. The phone camera and cloud delivery covered the owner's needs so far.
- **v2 backlog:** multi-camera switching, slate image on pause, logo watermark, lower-thirds,
  captions, client download portal, NDI.

## Version history in short

See `docs/CHANGELOG.md`. Recent:

| Version | What |
|---|---|
| 0.13.0 | Log copies to Cloudflare |
| 0.14.0 | Guest player state machine, health light, pre-flight check |
| 0.15.x | Guest playback measured; fixes from the first test |
| 0.16.0 | Control page: Azure PC on/off from a phone |
| 0.17.0 | Everything from the control page; host page removed; camera Controls menu |
| 0.17.x | Camera page full screen; Go live sideways; quick camera restart when Go live gets no picture |
| 0.18.0 | Several guest qualities; phone weak-signal handling; frozen-guest fix |
| 0.18.1 | Guest quality menu; cloud upload log |
| 0.18.2 | Phone preview shown again when it freezes |
| 0.18.7 | Phone read over SRT (sound in step); clear restart reasons; review batch 1 |
| 0.18.8 | One Go live/pause/End service for Studio and phone; session lock; review batch 2 |
| 0.19.2 | Guest-site pages move to the cloud copy once it is ready (D-120; Worker redeployed) |
| 0.19.1 | Guest links work on the guest site (Worker redeployed); phone preview after Go live (D-118, D-119) |
| 0.23.1 | Guided tours fit a sideways phone; deploy Workers from GitHub Actions (D-140, D-141) |
| 0.23.2 | Control page loads after a GitHub deploy: no keep_names, bundled page checked (D-142) |
| 0.23.0 | EventStudio updates itself from signed GitHub releases; Update now on the control page and in Settings (D-139) |
| 0.22.0 | Guided tours on the control page and the camera page (D-138) |
| 0.21.1 | Fix list: guest-site check only removes this PC's deletions, two phones on Main, backup standby bitrate, real control-page wait, reactions batched (D-132–D-137) |
| 0.21.0 | Review fixes: PIN changes, exact sign-in lock-out, one live state, sync list and outbox, room clean-up, Wrangler files (D-124–D-131) |
| 0.19.0 | Guest site on Cloudflare: pages, links, PINs, chat, viewers (D-117); Worker deployed 16 Dec |
| 0.18.3 | Qualities upload to the cloud at the same time |
| 0.18.4 | Review fixes: per-quality cloud health, quicker retries, control-page auto-off |
| 0.18.5 | Review round 2: rehearsal-safe auto-off, pinned FFmpeg, simpler cloud upload, 480p from 720p |
| 0.18.6 | Studio says when the lower qualities can't reach the cloud; master playlist has its own health record |
