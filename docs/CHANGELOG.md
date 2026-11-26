# Changelog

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
