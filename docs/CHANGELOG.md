# Changelog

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
