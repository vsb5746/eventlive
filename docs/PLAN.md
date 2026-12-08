# Plan and current state

Update this file at the end of every piece of work, so the next chat knows where things stand. Newest state first.
Rules: `docs/INSTRUCTIONS.md`. Reasons: `docs/DECISIONS.md`.

_Last updated: 2026-12-08: Cloudflare moved to the new account and domain `pureheartevents.com.au` (D-094); owner steps pending._

## Where things stand

**Version 0.17.0 is merged to `main`.** `release.yml` publishes the installer as GitHub Release `v0.17.0`.

| Area | State |
|---|---|
| Studio app (Windows, Azure VM) | M0–M3 of the spec done: events, guest links/PINs, Go live, recording, replay, HTTPS, chat, moderation, self-healing, installer |
| Phone camera | Web page over WebRTC through the bundled MediaMTX (D-050), with pass-through (D-061), a health light (D-086), a pre-flight check (D-087) and one Controls menu (D-093) |
| Guests | Watch from the Cloudflare cloud copy (D-065), falling back to the PC; real playback is measured and logged (D-088) |
| Control page | `livesetup.pureheartevents.com.au`, deployed with 0.17.0's page. Studio tab: Azure PC on/off, EventStudio running, on air. Events tab: create, guest links, PINs, this phone as camera, camera link for another device (D-090/D-092) |
| Host page on the PC | Removed in 0.17.0 (D-092) |
| Logs | Copies in R2 `eventstudio-logs` for 30 days (D-079) |
| Cloudflare | Everything in the new account and zone `pureheartevents.com.au` since 8 Dec (D-094). Addresses: `docs/INSTRUCTIONS.md` §1 |

## Waiting on the owner

- [ ] **Finish the move to the new Cloudflare account and domain** (D-094). Done by Claude on 8 Dec: buckets,
      Workers, KV, `live-media` and `livesetup` domains, cache rule. The owner:
  - DNS: add `A live` → the Azure VM's public IP, **DNS only** (grey cloud). Not done yet.
  - Worker secrets (type Secret): `UPLOAD_KEY` on `eventstudio-upload` and `LOG_KEY` on `eventstudio-logs` (both = the
    upload key from Studio Settings); on `eventstudio-control` the 5 Azure text variables plus `AZURE_CLIENT_SECRET`
    and `CONTROL_KEY` as Secret.
  - Studio → Settings:
    - Internet access domain `live.pureheartevents.com.au` → Get certificate → phone test.
    - Cloud delivery: upload `https://eventstudio-upload.eventspureheart.workers.dev`, media
      `https://live-media.pureheartevents.com.au`, log copies `https://eventstudio-logs.eventspureheart.workers.dev` → Test.
    - Control page: `https://eventstudio-control.eventspureheart.workers.dev` → Copy control key → Test → Set PIN.
  - Guest links made before the move point at `live.mayilabel.com`: send the new links for upcoming events.
  - After a good test event: delete the old account's buckets, Workers, KV and DNS records (the owner, by hand).
- [ ] Install 0.17.0 on the Azure PC from the GitHub Release.
- [ ] On a real iPhone, try the new camera Controls menu, upright and sideways.
- [ ] Run a test at **720p** (Studio quality preset) to compare guest buffering with 1080p (see below).
- [ ] Calendar reminder: the Azure client secret expires 24 months after it was made (CONTROL-PAGE-SETUP A3).

## Known issues

- **Some minutes of guest buffering** (log review, 7 Dec):
  - The PC kept receiving and sending video; only the guest's player stalled (one minute was 72% stalled).
  - Most likely cause: the network. The phone sends 1080p at up to 4.5 Mbps on about 6.5 Mbps of upload.
  - The logs can't yet say which step was slow (phone to PC, PC to cloud, or cloud to guest).
  - Stopping and starting the camera clears it, because it reconnects everything.
  - The owner asked for an explanation only: no code change yet.
- The Settings screen doesn't say the control page address must be the `workers.dev` one (D-091). Only the docs say
  it.

## Next steps (proposed, not started; owner to choose)

1. **Find where guest buffering comes from**, if the 720p test still buffers. Log once a minute:
   - the bitrate the PC receives from the phone;
   - how far each chunk's cloud upload lags behind real time;
   - the guest's network type.

   One test run would then show which step is slow.
2. A hint in Settings → Control page: "use the `…workers.dev` address" (D-091).
3. Turn the `-10053` warning after "Stop camera pressed" into an information line, so the logs show only real
   problems.
4. Real code-signing certificate (D-063: self-signed for now).

## Not started from the spec (§15)

- **M4: Venue → Home Base** (pairing, SRT sender/receiver, control API, health, chat mirror, master upload). Not
  started. The phone camera and cloud delivery covered the owner's needs so far.
- **v2 backlog:** multi-camera switching, adaptive bitrate, slate image on pause, logo watermark, lower-thirds,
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
