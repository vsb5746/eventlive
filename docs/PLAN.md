# Plan and current state

Update this file at the end of every piece of work, so the next chat knows where things stand. Newest state first.
Rules: `docs/INSTRUCTIONS.md`. Reasons: `docs/DECISIONS.md`.

_Last updated: 2026-12-09: camera page full screen and edge to edge (0.17.1, D-095) on a PR; Cloudflare move done and tested._

## Where things stand

**Version 0.17.0 is merged to `main`.** `release.yml` publishes the installer as GitHub Release `v0.17.0`.

| Area | State |
|---|---|
| Studio app (Windows, Azure VM) | M0–M3 of the spec done: events, guest links/PINs, Go live, recording, replay, HTTPS, chat, moderation, self-healing, installer |
| Phone camera | Web page over WebRTC through the bundled MediaMTX (D-050), with pass-through (D-061), a health light (D-086), a pre-flight check (D-087), one Controls menu (D-093), and the picture edge to edge with full screen where the browser allows it (D-095) |
| Guests | Watch from the Cloudflare cloud copy (D-065), falling back to the PC; real playback is measured and logged (D-088) |
| Control page | `livesetup.pureheartevents.com.au`, deployed with 0.17.0's page. Studio tab: Azure PC on/off, EventStudio running, on air. Events tab: create, guest links, PINs, this phone as camera, camera link for another device (D-090/D-092) |
| Host page on the PC | Removed in 0.17.0 (D-092) |
| Logs | Copies in R2 `eventstudio-logs` for 30 days (D-079) |
| Cloudflare | Everything in the new account and zone `pureheartevents.com.au` since 8 Dec (D-094). Addresses: `docs/INSTRUCTIONS.md` §1 |

## Waiting on the owner

- [ ] **Old Cloudflare account:** the move (D-094) was tested on 9 Dec and works. The owner deletes the old account's
      buckets, Workers, KV and DNS records when ready, and sends new guest links for events made before the move.
- [ ] On a real iPhone, try the camera Controls menu and the edge-to-edge picture, upright and sideways. On an Android
      phone, check that Start camera goes full screen and Controls → Exit full screen works.
- [ ] Run a test at **720p** (Studio quality preset) to compare guest buffering with 1080p (see below).
- [ ] Calendar reminder: the Azure client secret expires 24 months after it was made (CONTROL-PAGE-SETUP A3).

## Known issues

- **Some minutes of guest buffering** (log review, 7 Dec):
  - The PC kept receiving and sending video; only the guest's player stalled (one minute was 72% stalled).
  - Most likely cause: the network. The phone sends 1080p at up to 4.5 Mbps on about 6.5 Mbps of upload.
  - The logs can't yet say which step was slow (phone to PC, PC to cloud, or cloud to guest).
  - Stopping and starting the camera clears it, because it reconnects everything.
  - The owner asked for an explanation only: no code change yet.
- **Test of 9 Dec (log review; the owner said leave both for now):**
  - Go live right after turning the phone sideways: about 50 s without video until the PC asked the phone to restart
    its camera (self-healing worked, but slowly). Likely the camera connection started upright and the new pipeline
    got a sideways picture. Possible fix: ask the phone for a fresh camera connection within a few seconds.
  - After Stop/Start camera, MediaMTX dropped about 1,500 frames for 3 s ("reader is too slow") and the guest buffered
    about 8 s.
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
