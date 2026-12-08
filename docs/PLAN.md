# Plan and current state

Update this file at the end of every piece of work, so the next chat knows where things stand. Newest state first.
Rules: `docs/INSTRUCTIONS.md`. Reasons: `docs/DECISIONS.md`.

_Last updated: 2026-12-08: 0.17.0 merged; logs move to the new Cloudflare account planned._

## Where things stand

**Version 0.17.0 is merged to `main`.** `release.yml` publishes the installer as GitHub Release `v0.17.0`.

| Area | State |
|---|---|
| Studio app (Windows, Azure VM) | M0–M3 of the spec done: events, guest links/PINs, Go live, recording, replay, HTTPS, chat, moderation, self-healing, installer |
| Phone camera | Web page over WebRTC through the bundled MediaMTX (D-050), with pass-through (D-061), a health light (D-086), a pre-flight check (D-087) and one Controls menu (D-093) |
| Guests | Watch from the Cloudflare cloud copy (D-065), falling back to the PC; real playback is measured and logged (D-088) |
| Control page | `control.mayilabel.com`, deployed with 0.17.0's page. Studio tab: Azure PC on/off, EventStudio running, on air. Events tab: create, guest links, PINs, this phone as camera, camera link for another device (D-090/D-092) |
| Host page on the PC | Removed in 0.17.0 (D-092) |
| Logs | Copies in R2 `eventstudio-logs` for 30 days (D-079) |

## Waiting on the owner

- [ ] **Move the log copies to the new Cloudflare account** (owner request, 8 Dec).
  - The domain and Workers stay in the old account, and so does the video bucket `eventstudio-live`.
    `live-media.mayilabel.com` and the upload Worker's bucket link only work within the same account, so it moves
    only if the domain does.
  - The owner first turns on R2 in the new account and picks its `workers.dev` name.
  - Then the new account gets:
    - bucket `eventstudio-logs` (private, 30 days);
    - Worker `eventstudio-logs` (`tools/cloudflare/logs-worker.js`).
  - The owner adds `LOG_KEY` (= the upload key) as a Secret, sets Studio → Settings → Cloud delivery → Log copies
    address to the new address, then Test → Save.
  - After that: update `tools/cloudflare/README.md`, `docs/INSTRUCTIONS.md` §1/§7 and record D-094.
  - Old log copies expire by themselves within 30 days.
  - **Until then the connector sees only the new account, so the PC's logs can't be read.**
- [ ] Install 0.17.0 on the Azure PC from the GitHub Release.
- [ ] On Cloudflare, Worker `eventstudio-control` → Settings → Variables and Secrets: change `AZURE_CLIENT_SECRET`
      and `CONTROL_KEY` from **Text** to **Secret** (delete each, then add it again with type Secret and the same
      value).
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
