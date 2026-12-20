# EventStudio — Requirements & Technical Design

**Self-hosted live streaming for private celebrations and business events (Windows)**

| | |
|---|---|
| Document version | 1.0 (Draft for build) |
| Date | 26 Nov 2026 |
| Product name | *EventStudio* (working name — rename freely) |
| Platform | Windows 10/11 (x64) desktop app with built-in web server |
| Audience | The owner (business operator) and the developer / AI coding agent building it |

---

## 0. How to use this document (read first — implementer instructions)

1. **Build in the milestone order in §15.** Each milestone ends with acceptance tests (§16). Do not start the next milestone until the current one passes.
2. Requirements have IDs (`FR-xx`, `NFR-xx`, `SEC-xx`). Reference them in commits, code comments for non-obvious logic, and tests.
3. Words **MUST / SHOULD / MAY** have their usual meaning: MUST = required for that milestone, SHOULD = strongly expected, MAY = optional.
4. Commands and settings in this document (especially FFmpeg) are **reference templates**. Validate each against the actual FFmpeg build shipped, and adjust; do not assume they are correct without running them.
5. If a requirement is ambiguous or conflicts with another, **stop and list it in `DECISIONS.md`** with the chosen interpretation, rather than silently guessing.
6. Anything listed in §3.2 (Out of scope) MUST NOT be built unless the owner asks.
7. Keep a `CHANGELOG.md` and bump the app version on every installer build.

---

## 1. Background & problem

The owner runs an event management business (parties, home celebrations, business events). Family, friends and guests who cannot attend want to watch live and watch the replay later.

Existing options were rejected:

| Option | Why rejected |
|---|---|
| YouTube / Facebook Live | Platform limits and rules, ads, branding not ours, guests' data on third-party platforms |
| EventLive and similar apps | Pay per event (≈ US$50 per event, more for extras); cost adds up for a business streaming regularly |
| Cloud VM + separate streaming server (Azure + MediaMTX) | Monthly running cost and two systems to maintain |

**Decision:** build one Windows application ("EventStudio") that does **everything**: camera capture, encoding, streaming, the guest web pages, chat, event management and replays — running on the owner's own laptop/PC, with **no subscriptions and no third-party streaming services**.

---

## 2. Goals & success measures

### 2.1 Goals
- G1. **Build once, own forever.** No recurring software or platform fees.
- G2. **Works with any camera** Windows can see (webcam, HDMI camera via capture dongle, camera "webcam mode", IP camera).
- G3. **Simple for non-technical guests:** open a private link on phone/PC/tablet → watch. No app, no account.
- G4. **Simple for the operator:** Create event → copy link → Go Live → End. Replay is automatic.
- G5. **Private by default:** only people with the link (and optional PIN) can watch.
- G6. **Reliable for a 4-hour event** without the operator needing to touch it.

### 2.2 Success measures (for v1)
| Measure | Target |
|---|---|
| Time from opening app to live (after first setup) | < 2 minutes |
| Guest time from clicking link to seeing video | < 10 seconds |
| Delay (camera → guest screen) | 6–15 seconds |
| Continuous stream without manual intervention | ≥ 4 hours |
| Viewers supported | Limited only by upload speed (see §9.4); typical 10–60 |
| First-time setup | < 15 minutes with the setup wizard |

---

## 3. Scope

### 3.1 In scope (v1)
- Windows desktop app ("Studio") with: camera/audio selection, preview, Go Live, recording, event manager, settings, setup wizard.
- Built-in web server that serves guest pages, live video (HLS) and replays over HTTPS.
- Private event links + optional PIN, countdown page, live chat, viewer count, replay.
- Two operating modes (§5): **All-in-One** (one machine) and **Venue → Home Base** (two machines, both running EventStudio).
- Installer, portable build, logs, diagnostics, backups.

### 3.2 Out of scope (v1) — do NOT build unless asked
- Phone/mobile apps (iOS/Android). Phones are viewers only.
- Multi-camera switching (planned v2, §15).
- Multiple quality levels / adaptive bitrate (planned v2).
- Payments, invoicing, client portal logins.
- Public listing/discovery of events; social sharing integrations.
- Using any third-party streaming, CDN, analytics, email or chat service.
- DRM.
- Running more than **one live event at a time** (v1 constraint).

---

## 4. Users & key scenarios

### 4.1 Personas
| Persona | Description | Needs |
|---|---|---|
| **Operator** (owner/staff) | Sets up camera and laptop at the event | Few clicks, clear "are we live?" status, warnings before problems |
| **Event host / client** | Person celebrating (birthday, wedding, business) | Branded private page, replay to keep, guest list privacy |
| **Guest viewer** | Family/friends, any age, any device | Tap link, watch, chat. No install, no account |

### 4.2 Key scenarios (user stories)
- **US-1** As an operator, I create an event with title, date/time, cover image and host message, and get a private link + QR code to send to the client.
- **US-2** As a guest, before the event starts I see a countdown, the event title and an "Add to calendar" button.
- **US-3** As an operator, I choose the camera and microphone, check the preview and sound levels, and press **Go Live**.
- **US-4** As a guest, I watch live, enter my name once, and send chat messages.
- **US-5** As an operator, I see live status (bitrate, dropped frames, viewer count, disk space, CPU) and get warnings early.
- **US-6** As an operator, I press **End**; the page automatically becomes a replay page.
- **US-7** As a client, I receive a high-quality MP4 of the event to keep.
- **US-8** As an operator at a client venue, I stream from the venue laptop to my home/office PC, which serves the guests.
- **US-9** As an operator, I can delete an event and all its data (video, chat, guest names) when the client asks.

---

## 5. Operating modes

The **same app** runs in one of two modes (chosen in setup wizard; changeable in Settings).

### 5.1 Mode A — All-in-One (single machine)
```
Camera → capture dongle → [EventStudio on laptop: capture + encode + web server] → Internet → Guests
```
- Use when streaming **from the owner's home/office** (internet the owner controls).
- Requirements: router port forwarding, public IPv4 (no CGNAT), enough **upload** speed for all viewers.
- **Will NOT work on venue Wi-Fi or a phone hotspot** (they block incoming connections). The app MUST detect and warn (FR-NET-04).

### 5.2 Mode B — Venue → Home Base (two machines, both ours)
```
Camera → dongle → [EventStudio "Venue" on laptop: capture + encode + local master recording]
              ── SRT (outbound, encrypted) ──►
[EventStudio "Home Base" on home/office PC: receive + web server + chat + replays] → Internet → Guests
```
- Use when streaming **from client venues**.
- Venue laptop only needs **outbound** internet for one stream (~3–5 Mbps upload): venue Wi-Fi, 4G/5G hotspot OK.
- Home Base needs the same network setup as Mode A (port forwarding, public IP, upload for viewers).
- Venue and Home Base are **paired** once (FR-PAIR-01).

### 5.3 Mode selection guidance (shown in wizard)
| Where is the camera? | Mode |
|---|---|
| At my home/office | A — All-in-One |
| At a client venue | B — Venue → Home Base |
| Both, depending on event | Install on both machines; laptop uses "Venue" or "All-in-One" per event |

---

## 6. Functional requirements

### 6.1 Video & audio sources (FR-SRC)
| ID | Requirement |
|---|---|
| FR-SRC-01 | MUST list all video capture devices Windows exposes (DirectShow), refreshed on demand and on device plug/unplug. |
| FR-SRC-02 | MUST list all audio capture devices separately (camera HDMI audio, USB mic, mixer, built-in mic). |
| FR-SRC-03 | MUST let the operator choose resolution (720p, 1080p) and frame rate. **Default 25 fps** (Australia 50 Hz mains → avoids light flicker); offer 25, 30, 50, 60. |
| FR-SRC-04 | MUST query and show only the resolutions/frame rates/pixel formats the selected device actually supports. Fall back to closest supported. |
| FR-SRC-05 | MUST support **network cameras** via URL: `rtsp://`, `srt://`, `rtmp://` (input). RTSP over TCP by default. |
| FR-SRC-06 | MUST provide an **audio/video sync offset** slider (−500 ms … +500 ms). |
| FR-SRC-07 | MUST provide **deinterlace** toggle (Auto/On/Off) for 1080i camcorders, plus rotate (0/90/180/270) and mirror. |
| FR-SRC-08 | MUST show live **preview** (≥10 fps) and **audio level meters** (L/R, dBFS, peak hold) before and during live. |
| FR-SRC-09 | MUST detect camera/audio **disconnect** during live, show a clear red alert, keep the guest stream alive (see FR-LIVE-07) and auto-reconnect when the device returns. |
| FR-SRC-10 | MUST remember the last used devices/settings per machine. |
| FR-SRC-11 | NDI sources are **out of scope** (proprietary SDK/licensing). Document as v2 candidate only. |

### 6.2 Going live (FR-LIVE)
| ID | Requirement |
|---|---|
| FR-LIVE-01 | **Pre-flight check** before Go Live, each shown as ✅/⚠️/❌: device present, preview OK, audio signal present, disk space ≥ estimated need × 1.5, encoder available, web server reachable, (Mode B) Home Base connected, upload capacity vs expected viewers. ❌ blocks Go Live (with "Go live anyway" override for non-critical items). |
| FR-LIVE-02 | One big **Go Live** button; one big **End Event** button with confirmation ("Guests will see the replay page"). |
| FR-LIVE-03 | **Quality presets** in plain words: *Strong internet* (1080p ~4.5 Mbps), *Normal* (720p ~2.5 Mbps, default), *Weak* (480p ~1.2 Mbps). Advanced panel MAY expose bitrate/keyframe values. |
| FR-LIVE-04 | MUST prefer **hardware encoders** in order: NVIDIA (`h264_nvenc`) → Intel (`h264_qsv`) → AMD (`h264_amf`) → software (`libx264` or OpenH264). Auto-detect at startup by test-encoding 1 second. |
| FR-LIVE-05 | Live status panel: LIVE timer, outgoing bitrate, encoder FPS, dropped/duplicated frames, CPU %, GPU encoder in use, disk free + estimated time remaining, viewer count, chat count. |
| FR-LIVE-06 | **Pause / Be Right Back:** guests see a "We'll be right back" overlay (pushed via SignalR) while the stream continues or stalls. v2 MAY insert a slate image into the video itself. |
| FR-LIVE-07 | **Self-healing:** if FFmpeg exits unexpectedly, restart automatically with back-off (1s, 2s, 5s, 10s…), continue the same HLS playlist with a discontinuity, and log the incident. Guests' players MUST recover without refreshing. |
| FR-LIVE-08 | **Branding overlay (MAY in v1, SHOULD in v1.1):** optional logo watermark (PNG, corner position, opacity) burned into the video. |
| FR-LIVE-09 | Prevent the PC from **sleeping/screen-off** while live (`SetThreadExecutionState`), and warn if on battery power. |
| FR-LIVE-10 | Warn if **Windows Update** restart is pending or active hours not set; show how to pause updates. |

### 6.3 Recording & replay (FR-REC)
| ID | Requirement |
|---|---|
| FR-REC-01 | MUST always record a **master MP4** locally at full source quality (e.g. 1080p, ~8 Mbps) in parallel with the live stream. Written as **fragmented MP4** so a crash/power loss does not corrupt it. |
| FR-REC-02 | After End, MUST finalise the master to a normal MP4 (`+faststart`) in the background. |
| FR-REC-03 | The **live HLS** playlist MUST keep all segments (event playlist) so that (a) guests can rewind during live (DVR), and (b) the same files become the **replay** instantly at End (append `#EXT-X-ENDLIST`). |
| FR-REC-04 | Replay availability per event: On/Off, and expiry (Never, 7, 30, 90 days). Expired replays are deleted automatically (files + playlist), with a log entry. |
| FR-REC-05 | Operator can **export** the master MP4 (open folder / copy to USB) and optionally publish a **download link** for the client (separate token). |
| FR-REC-06 | Disk estimate shown before live: `(live bitrate + master bitrate) × planned hours`. Example: (2.6 + 8.2 Mbps) × 3 h ≈ 14.6 GB. |
| FR-REC-07 | Mode B: master recording is made on the **Venue laptop** (best quality, immune to internet drops); Home Base keeps the HLS replay. Venue app offers "Upload master to Home Base" after the event (resumable). |

### 6.4 Event management (FR-EVT) — desktop app only
| ID | Requirement |
|---|---|
| FR-EVT-01 | Create/edit/duplicate/delete events. Fields: Title, Event type (Birthday, Wedding, Anniversary, Corporate, Other), Date & start time, Expected duration, Time zone (default system, e.g. Australia/Sydney), Client name, Client phone, Client email, Venue name/address, Host message (shown on page), Cover image, Accent colour, Expected viewers, Notes (internal). |
| FR-EVT-02 | Event states: `Draft → Scheduled → Live → (Paused) → Ended → Archived`, and `Deleted`. State changes are logged with timestamp. |
| FR-EVT-03 | On create, generate a **private link** `https://<domain>/e/<slug>-<token>` where token is ≥128-bit random (URL-safe). Optional **PIN** (4–8 digits). |
| FR-EVT-04 | Operator can **regenerate** the link/PIN (old link stops working immediately). |
| FR-EVT-05 | Generate a **QR code** (PNG, printable) for the link — locally, no online service. |
| FR-EVT-06 | **"Copy invite"** button: ready-to-paste text for WhatsApp/SMS/email containing title, date/time, link, PIN. No automatic email/SMS sending in v1 (avoids third-party services). |
| FR-EVT-07 | Event list with filters (Upcoming, Live, Past) and search. |
| FR-EVT-08 | **Delete event** removes: HLS files, master recording (with extra confirmation), chat, viewer records, cover image. Irreversible; requires typing the event title to confirm. |
| FR-EVT-09 | **Post-event report** (view + export CSV/PDF): peak and total viewers, watch time, chat message count, duration, incidents. |
| FR-EVT-10 | One event can be **Live** at a time (v1). Starting a second shows an error. |

### 6.5 Guest web pages (FR-WEB)
| ID | Requirement |
|---|---|
| FR-WEB-01 | **Mobile-first** responsive page; works on: Chrome/Edge (Windows, Android), Safari (iPhone/iPad, macOS), Firefox, Samsung Internet. Last 2 major versions. |
| FR-WEB-02 | Page states driven by event state: **Before** (cover, title, host message, countdown, Add to calendar `.ics`), **Live** (player + chat), **Paused** (overlay), **Ended** (replay player or "Replay coming soon / not available"), **Expired/Deleted** (friendly "no longer available"). State changes push to open pages via SignalR — no refresh needed. |
| FR-WEB-03 | **Player:** native HLS on Safari/iOS; `hls.js` elsewhere (bundled locally, not from a CDN). Controls: play/pause, volume/unmute, fullscreen, "Go to live" button, DVR seek bar. Autoplay muted with a clear "Tap to unmute" button. |
| FR-WEB-04 | **PIN gate** if PIN set: one screen, numeric keypad on mobile, rate-limited (SEC-05). Success sets a secure cookie for that event. |
| FR-WEB-05 | **Chat:** guest enters display name once (stored in browser). Messages ≤ 300 chars, emoji allowed, no links/images in v1 (links shown as plain text). Last 200 messages loaded on join. Optional "reactions" (❤️ 🎉 👏) as floating animations. |
| FR-WEB-06 | **Viewer count** shown to guests (toggle per event, default on). |
| FR-WEB-07 | **Privacy notice** link + short line under chat: "This event is being streamed and recorded. Chat messages are visible to all viewers." |
| FR-WEB-08 | **Event full** page when viewer cap (FR-NET-06) reached: "This stream is at capacity, please try again shortly", auto-retry every 30 s. |
| FR-WEB-09 | Page weight < 300 KB excluding video and cover image; no external fonts, scripts, trackers or analytics. |
| FR-WEB-10 | Accessible: sufficient contrast, large tap targets (≥44 px), keyboard operable, captions-ready player (no captions content in v1). |
| FR-WEB-11 | Branding per event: accent colour, cover image, owner's business logo in footer ("Streamed by <Business Name>") configurable in Settings. |

### 6.6 Chat moderation (FR-MOD) — desktop app
| ID | Requirement |
|---|---|
| FR-MOD-01 | Live chat panel inside the desktop app, mirroring guests' chat. |
| FR-MOD-02 | Operator can delete a message (removed for everyone), mute a guest (by session), turn chat off/on, set slow mode (1 msg / N s). |
| FR-MOD-03 | Simple word filter (editable list) masks matched words. |
| FR-MOD-04 | Operator can post as "Host" (highlighted) and pin one message. |
| FR-MOD-05 | Export chat (TXT/CSV) for the client keepsake. |

### 6.7 Networking & reachability (FR-NET)
| ID | Requirement |
|---|---|
| FR-NET-01 | Built-in web server (Kestrel) listens on **443 (HTTPS)** and **80 (HTTP → redirect to HTTPS + ACME challenge)**. Ports configurable. |
| FR-NET-02 | Installer adds **Windows Firewall** inbound rules for the app (TCP 80, 443; UDP SRT port in Home Base mode). |
| FR-NET-03 | **Router setup helper:** try UPnP/NAT-PMP automatic port mapping; if it fails, show step-by-step manual instructions with this PC's local IP and the ports to forward. |
| FR-NET-04 | **CGNAT/public IP check:** compare router WAN IP (via UPnP) to the public IP. If the router's WAN IP is private (100.64.0.0/10, 10/8, 172.16/12, 192.168/16) → warn "Your internet provider shares your IP (CGNAT). Ask them for a public/static IPv4." |
| FR-NET-05 | **Reachability test:** the wizard shows a test URL + QR; operator opens it on a phone **with Wi-Fi turned off**; the app shows ✅ when that request arrives. (No third-party checker.) |
| FR-NET-06 | **Viewer cap:** `max_viewers = floor(usable_upload_Mbps / per_viewer_Mbps)` where usable = 75% of measured upload, per_viewer = video + audio bitrate. Operator can override. Shown on event screen. |
| FR-NET-07 | **Upload speed:** Mode B measures Venue→Home Base and Home Base→(guest test) using its own endpoints. Mode A: operator enters upload speed from their ISP plan/speed test (field with explanation), because measuring true internet upload without an external server is not possible. |
| FR-NET-08 | **Domain/IP handling:** support (a) owner's domain with A record to a static IP, or (b) owner's domain with dynamic IP updated via the registrar/DNS provider's API (pluggable "DNS updater" interface; implement a generic one first), or (c) raw public IP (no valid HTTPS certificate — warn strongly; not recommended). |
| FR-NET-09 | **HTTPS certificates:** automatic Let's Encrypt via ACME HTTP-01 (port 80) with auto-renewal at 30 days before expiry; store certificate in app data; alert if renewal fails. |

### 6.8 Mode B: Venue ↔ Home Base (FR-PAIR, FR-RELAY)
| ID | Requirement |
|---|---|
| FR-PAIR-01 | **Pairing:** Home Base shows a pairing code (6 words or QR) containing its address + one-time secret; Venue app enters/scans it; both store a shared device key. Unpair/rotate supported. |
| FR-PAIR-02 | Venue app sees the Home Base event list (read-only) and selects which event to stream. |
| FR-RELAY-01 | Venue → Home Base video over **SRT** (caller → listener), encrypted with AES passphrase derived from the device key (`pbkeylen=32`). Default SRT latency 2000 ms (configurable 500–8000 ms for poor networks). |
| FR-RELAY-02 | Control messages (start/stop/pause, health, viewer count, chat mirror) over HTTPS + SignalR from Venue to Home Base, authenticated with the device key. |
| FR-RELAY-03 | Home Base **does not re-encode**: it repackages SRT (MPEG-TS) into HLS with stream copy. |
| FR-RELAY-04 | If the Venue connection drops, Home Base keeps the playlist open, shows guests "Reconnecting…" and resumes automatically when SRT reconnects. |
| FR-RELAY-05 | Venue app shows Home Base health (connected, round-trip time, packet loss, SRT buffer) and remote viewer count + chat. |

### 6.9 Setup wizard (FR-SETUP)
Runs on first launch; can be re-run from Settings. Steps:
1. Welcome, business name, logo, admin PIN for the desktop app (optional lock).
2. Choose mode: All-in-One / Venue / Home Base.
3. Camera & audio: select, preview, meters, test recording 10 s and play back.
4. Encoder detection result.
5. (All-in-One / Home Base) Network: local IP, UPnP attempt, CGNAT check, domain entry, DNS check (domain resolves to our public IP), certificate issue, reachability test from phone.
6. (Venue) Pair with Home Base.
7. Upload speed entry/measurement → recommended quality + viewer cap.
8. Storage folder (default `%ProgramData%\EventStudio\`, allow another drive) and free-space check.
9. Summary + "Create your first test event".

### 6.10 Settings (FR-SET)
Business profile; mode; devices defaults; quality presets; storage location; retention defaults; ports; domain & certificate; DNS updater; chat filter list; privacy notice text; backup/restore; updates (manual check against a file the owner hosts, or off; *superseded by D-139: automatic from signed GitHub releases, or Update now*); logging level; reset to defaults.

### 6.11 Backup, logs & diagnostics (FR-OPS)
| ID | Requirement |
|---|---|
| FR-OPS-01 | Structured logs (rolling daily files, 30-day retention) for app, web server, FFmpeg stderr, SRT stats. |
| FR-OPS-02 | **"Create diagnostics bundle"** zip: logs, settings (secrets removed), device list, encoder test, system info. |
| FR-OPS-03 | **Backup/Restore** of database + settings + certificates (+ optionally recordings) to a chosen folder/USB. |
| FR-OPS-04 | Crash handler writes a crash report and offers to restart; if a live event was running, resume it automatically. |

---

## 7. Non-functional requirements

| ID | Category | Requirement |
|---|---|---|
| NFR-01 | Latency | Camera → guest 6–15 s (HLS, 2 s segments). |
| NFR-02 | Reliability | 4-hour soak test with no manual action; recovers from FFmpeg crash ≤ 10 s; from Venue internet drop ≤ 15 s after reconnect. |
| NFR-03 | Performance | With hardware encoder: CPU ≤ 40% on Core i5 (8th gen+)/Ryzen 5, RAM ≤ 1.5 GB for the app. Web server handles 100 concurrent viewers on that hardware (bandwidth permitting). |
| NFR-04 | Startup | App ready (preview showing) ≤ 10 s. |
| NFR-05 | Storage | Data folder self-contained; app works on a second drive; warns at <10 GB free; stops master recording (not live) at <2 GB. |
| NFR-06 | Compatibility | Windows 10 22H2 and Windows 11, x64. Non-admin user can run the app after install. |
| NFR-07 | Offline-safe | App starts and manages events without internet. |
| NFR-08 | No external calls | App MUST NOT call third-party services at runtime except: Let's Encrypt ACME, the owner's DNS provider API (if configured), and the optional update-check URL the owner sets. Guest pages load nothing from other domains. **Amended by the owner's decisions:** the owner's own Cloudflare account is allowed as well: cloud video copy in R2 and its upload/log Workers (D-065, D-079), the control page (D-090) and the guest site (D-117; its pages load the video from the R2 media address, still nothing from third parties; its Worker fetches the video player file hls.js once from the npm CDN and checks its SHA-256 against the copy in `/web`, `tools/cloudflare/README.md`). See `docs/DECISIONS.md` (D-136). |
| NFR-09 | Usability | Operator can go live with ≤ 3 clicks after selecting an event; all errors in plain language with "what to do". |
| NFR-10 | Maintainability | Clean layered solution (§10), unit tests for core logic, ≥ 60% coverage on Core/Media services. |
| NFR-11 | Time | All times stored UTC, displayed in event time zone; guests see their local time on the countdown. |

---

## 8. Security & privacy

| ID | Requirement |
|---|---|
| SEC-01 | **Admin functions are NOT exposed on the internet.** Event management, moderation and settings exist only in the desktop app. The web server exposes only guest routes, the HLS/replay files, the SignalR guest hub, ACME challenge, and (Home Base) the authenticated Venue control API. |
| SEC-02 | HTTPS everywhere; HSTS; HTTP only for redirect + ACME. TLS 1.2+. |
| SEC-03 | Event tokens ≥128-bit random; stored **hashed** (SHA-256) in DB; compare in constant time. |
| SEC-04 | Video segments and playlists require a valid event access cookie (HttpOnly, Secure, SameSite=Lax, scoped to path `/e/{id}` and `/media/{id}`). No directory listing; file names not guessable. |
| SEC-05 | PIN attempts: max 5 per 10 min per IP + per event, then 10-min lockout. |
| SEC-06 | Rate limits: chat 1 msg/2 s per session (default), page/API requests per IP; request size limits. |
| SEC-07 | Chat text HTML-encoded on output; strict Content-Security-Policy (self only); X-Frame-Options DENY; Referrer-Policy no-referrer. |
| SEC-08 | Venue↔Home Base: device key stored with Windows DPAPI; SRT AES-256; control API requires HMAC/bearer device key; rotate on unpair. |
| SEC-09 | Secrets (device keys, DNS API keys, certificate private key) encrypted at rest with DPAPI. |
| SEC-10 | Dependencies pinned; FFmpeg build source and hash recorded; app checks FFmpeg hash at startup. |
| SEC-11 | Optional desktop app lock (PIN) for shared computers. |

**Privacy (not legal advice — owner to confirm obligations):**
- PRIV-01 Collect the minimum: guest display name (self-chosen), chat text, viewer session (random ID, approximate join/leave time, IP kept only in logs for security, max 30 days).
- PRIV-02 Privacy notice page (editable template) linked from every guest page.
- PRIV-03 Retention: chat and viewer data deleted with the event or after the replay expiry.
- PRIV-04 Operator checklist reminder in pre-flight: "Host has agreed to streaming; guests informed (signage/announcement)."
- PRIV-05 Check whether the Australian Privacy Act / APPs apply to the business and adjust the notice accordingly.

---

## 9. Media pipeline design

### 9.1 Why these technologies
- **FFmpeg** (bundled `ffmpeg.exe`, run as a child process): reads any DirectShow device or network URL, deinterlaces, scales, encodes with hardware encoders, writes HLS + MP4, speaks SRT. Avoids writing low-level video code.
- **HLS** (HTTP Live Streaming): plays on every browser/phone; just files served by our web server → our web server *is* the streaming server. Trade-off: 6–15 s delay (acceptable for celebrations).
- **SRT** for Venue → Home Base: designed for unreliable networks (retransmits lost packets), encrypted.

### 9.2 Single-process rule
A capture device can usually be opened by only **one** process. Therefore one FFmpeg process opens the device and produces **all** outputs (live HLS or SRT, master recording, preview frames) using `split`/`asplit`.

### 9.3 Reference pipelines (validate before use)

**Encoding parameters (Normal preset, 25 fps):**
- Video: H.264 High, 1280×720, 2500 kbps CBR-ish (`-b:v 2500k -maxrate 2500k -bufsize 5000k`), keyframe every 2 s via `-force_key_frames "expr:gte(t,n_forced*2)"` (works for all encoders), `yuv420p`.
- Audio: AAC-LC 128 kbps, 48 kHz, stereo.
- HLS: `-hls_time 2`, event playlist (keep all segments), `independent_segments`, `program_date_time`.

**Mode A — All-in-One (illustrative, NVENC):**
```text
ffmpeg -hide_banner -loglevel warning -stats_period 1 -progress pipe:2
  -f dshow -rtbufsize 512M -video_size 1920x1080 -framerate 25
  -i video="{VideoDevice}":audio="{AudioDevice}"
  -filter_complex
    "[0:v]yadif=mode=0:deint=interlaced,format=yuv420p,split=3[vmaster][vlive0][vprev0];
     [vlive0]scale=1280:720[vlive];
     [vprev0]scale=640:-2,fps=10[vprev];
     [0:a]adelay={audioDelayMs}|{audioDelayMs},asplit=2[alive][amaster]"
  -map [vlive] -map [alive]
    -c:v h264_nvenc -preset p4 -b:v 2500k -maxrate 2500k -bufsize 5000k
    -force_key_frames "expr:gte(t,n_forced*2)"
    -c:a aac -b:a 128k -ar 48000
    -f hls -hls_time 2 -hls_playlist_type event
    -hls_flags independent_segments+program_date_time
    -hls_segment_filename "{EventDir}\live\seg_%05d.ts" "{EventDir}\live\index.m3u8"
  -map [vmaster] -map [amaster]
    -c:v h264_nvenc -preset p5 -b:v 8000k -c:a aac -b:a 192k
    -f mp4 -movflags +frag_keyframe+empty_moov+default_base_moof
    "{EventDir}\master\master_{timestamp}.mp4"
  -map [vprev] -c:v mjpeg -q:v 6 -f mjpeg pipe:1
```
Notes for the implementer:
- Device names come from enumeration (`ffmpeg -list_devices true -f dshow -i dummy` parsed, or a DirectShow/Media Foundation library). Use the **alternative name** (`@device_pnp_...`) if two devices share a name.
- Negative A/V offset (audio early) → delay video with `setpts=PTS+{x}/TB` instead of `adelay`.
- Deinterlace only when Auto detects interlaced or user forces On (`deint=interlaced` handles Auto).
- Rotation/mirror: `transpose`, `hflip`.
- Logo watermark (FR-LIVE-08): add `movie=logo.png` / second input + `overlay` on `[vlive]` and `[vmaster]`.
- Network camera input: replace dshow input with `-rtsp_transport tcp -i "rtsp://..."` (or `srt://`).
- **Graceful stop:** write `q` to FFmpeg stdin and wait up to 15 s; only kill if it does not exit. Then append `#EXT-X-ENDLIST` if missing, and remux master with `-c copy -movflags +faststart`.
- Restart after crash (FR-LIVE-07): restart with `-hls_flags append_list+discont_start+independent_segments+program_date_time` and continue segment numbering (`-start_number`).
- Parse `-progress` output for fps, bitrate, dropped/dup frames → status panel.
- Preview: read JPEG frames from stdout (split on SOI/EOI markers) → WPF `BitmapImage`/`WriteableBitmap`.
- Audio meters: add `astats=metadata=1:reset=1,ametadata=print:key=lavfi.astats.Overall.Peak_level` on a third `asplit` branch to stderr/file, or capture audio separately via NAudio *only if* the device allows shared access — test both.

**Mode B — Venue (sender):** same as Mode A but the live output is:
```text
  -f mpegts "srt://{homebase-host}:{srtPort}?mode=caller&latency=2000000&passphrase={key}&pbkeylen=32&streamid={eventId}"
```
(FFmpeg's SRT `latency` is in **microseconds**.) Master recording stays local on the Venue laptop.

**Mode B — Home Base (receiver/packager):**
```text
ffmpeg -hide_banner -loglevel warning -progress pipe:2
  -i "srt://0.0.0.0:{srtPort}?mode=listener&latency=2000000&passphrase={key}&pbkeylen=32"
  -c copy -f hls -hls_time 2 -hls_playlist_type event
  -hls_flags independent_segments+program_date_time+append_list+discont_start
  -hls_segment_filename "{EventDir}\live\seg_%05d.ts" "{EventDir}\live\index.m3u8"
```
Home Base keeps the listener running while event is Live and restarts it after each disconnect.

### 9.4 Capacity planning (shown in app)
Per-viewer bandwidth ≈ video + audio + ~5% overhead.

| Preset | Per viewer | 20 Mbps upload (usable 15) | 50 Mbps (usable 37.5) | 100 Mbps (usable 75) |
|---|---|---|---|---|
| Weak 480p | ~1.4 Mbps | 10 viewers | 26 | 53 |
| Normal 720p | ~2.75 Mbps | 5 | 13 | 27 |
| Strong 1080p | ~4.9 Mbps | 3 | 7 | 15 |

Venue upload in Mode B only needs one stream: ~3 Mbps (Normal) to ~5.5 Mbps (Strong) plus headroom → **≥ 6–10 Mbps recommended**.

### 9.5 Disk usage
| Stream | Per hour |
|---|---|
| Live HLS 720p (2.6 Mbps) | ~1.2 GB |
| Master 1080p (8.2 Mbps) | ~3.7 GB |
| Total (Mode A, Normal) | ~4.9 GB/hour |

---

## 10. Software architecture

### 10.1 Technology stack (all free)
| Area | Choice | Notes |
|---|---|---|
| Runtime | **.NET 10 (LTS)** | .NET 8 support ended Nov 2026 — do not use it. Self-contained publish, win-x64. |
| Desktop UI | **WPF** + CommunityToolkit.Mvvm | Mature, stable on Windows 10/11. |
| Web server | ASP.NET Core **Kestrel** hosted inside the WPF app (Generic Host) | Minimal APIs + static files + Razor Pages or plain HTML/JS for guest pages. |
| Real-time | **SignalR** (ASP.NET Core) | Chat, state changes, viewer counts, Venue control. |
| Database | **SQLite** via EF Core | Single file in data folder; WAL mode. |
| Media | **FFmpeg** (Windows build incl. libsrt, nvenc/qsv/amf) | Bundled `ffmpeg.exe` + `ffprobe.exe`; record version + SHA-256. |
| Player | **hls.js** (bundled) + native HLS on Safari | |
| QR codes | QRCoder (MIT) | |
| ACME/TLS | An ACME client library for .NET (e.g. Certes) — **verify it is maintained at build time**; alternatively implement ACME HTTP-01 minimal client | Store cert in data folder; load into Kestrel with SNI callback for hot renewal. |
| UPnP | Open.NAT or Mono.Nat | Verify maintenance status; fall back to manual instructions. |
| Logging | Serilog (file sink) | |
| Installer | **Inno Setup** | Also produce portable ZIP. |
| Tests | xUnit, FluentAssertions, Playwright (guest page E2E) | |

### 10.2 Solution structure
```text
EventStudio.sln
├─ src/
│  ├─ EventStudio.App        (WPF: windows, views, view-models, tray icon, wizard)
│  ├─ EventStudio.Core       (domain models, services, interfaces, event state machine)
│  ├─ EventStudio.Media      (device discovery, encoder detection, FFmpeg process mgr,
│  │                          pipeline builders, progress parser, preview reader, SRT)
│  ├─ EventStudio.Web        (Kestrel host, guest pages, media file endpoints w/ auth,
│  │                          SignalR hubs, ACME, rate limiting, Venue control API)
│  ├─ EventStudio.Data       (EF Core DbContext, migrations, repositories)
│  └─ EventStudio.Network    (UPnP, CGNAT check, DNS updater, reachability test, pairing)
├─ web/                      (guest page HTML/CSS/JS, hls.js, images, privacy template)
├─ tools/ffmpeg/             (ffmpeg.exe, ffprobe.exe, LICENSE, SOURCE.txt, SHA256)
├─ installer/EventStudio.iss
├─ tests/ (Core.Tests, Media.Tests, Web.Tests, E2E)
├─ docs/  (this file, DECISIONS.md, CHANGELOG.md, OPERATOR-GUIDE.md)
```

### 10.3 Main components & responsibilities
| Component | Responsibility |
|---|---|
| `DeviceService` | Enumerate video/audio devices + capabilities; watch plug/unplug. |
| `EncoderProbe` | Detect available hardware encoders at startup. |
| `PipelineBuilder` | Build FFmpeg argument lists from `StreamProfile` + mode (pure function → unit-testable). |
| `FfmpegSupervisor` | Start/stop/restart FFmpeg, graceful stop, back-off, parse progress, raise health events. |
| `PreviewService` | Read MJPEG frames from pipe → UI. |
| `EventService` | CRUD, state machine, tokens, QR, invite text, deletion, retention job. |
| `LiveSessionService` | Orchestrates Go Live/Pause/End across Media, Web, Data; single active event. |
| `GuestHub` (SignalR) | Join event, chat, reactions, state push, viewer count. |
| `MediaEndpoints` | Serve `.m3u8`/`.ts`/`.mp4` with access check, correct MIME, range requests, caching headers (playlist: no-cache; segments: immutable). |
| `CertificateService` | ACME issue/renew; hot-reload in Kestrel. |
| `NetworkService` | UPnP mapping, WAN/public IP, CGNAT detect, reachability test, DNS updater. |
| `PairingService` / `VenueLinkService` | Mode B pairing and control channel. |
| `RetentionJob` | Daily: expire replays, purge logs, purge viewer IP data. |
| `HealthMonitor` | CPU, disk, power, Windows Update pending, encoder stats → warnings. |

### 10.4 Data folder layout
```text
%ProgramData%\EventStudio\
├─ eventstudio.db
├─ settings.json            (non-secret settings)
├─ secrets.bin              (DPAPI-encrypted)
├─ certs\
├─ logs\
└─ events\{eventId}\
   ├─ live\index.m3u8, seg_00001.ts …
   ├─ master\master_*.mp4
   ├─ assets\cover.jpg, logo.png, qr.png
   └─ exports\chat.csv, report.pdf
```

---

## 11. Data model (SQLite)

| Table | Key fields |
|---|---|
| `Events` | Id (GUID), Slug, Title, Type, StartsAtUtc, TimeZoneId, DurationMin, State, ClientName, ClientPhone, ClientEmail, VenueName, VenueAddress, HostMessage, AccentColor, CoverPath, ExpectedViewers, ViewerCap, ShowViewerCount, ChatEnabled, SlowModeSec, ReplayEnabled, ReplayExpiresAtUtc, Notes, CreatedAtUtc, UpdatedAtUtc |
| `EventAccess` | Id, EventId, Kind (View/Download), TokenHash, PinHash (nullable), CreatedAtUtc, RevokedAtUtc |
| `StreamSessions` | Id, EventId, StartedAtUtc, EndedAtUtc, Mode, Preset, Encoder, Device, Incidents (count) |
| `Incidents` | Id, SessionId, AtUtc, Type (FfmpegCrash, DeviceLost, SrtDrop, DiskLow…), Detail |
| `Viewers` | Id (random session id), EventId, DisplayName, FirstSeenUtc, LastSeenUtc, WatchSeconds, IpHash, UserAgentFamily, Muted |
| `ChatMessages` | Id, EventId, ViewerId (nullable for Host), Text, SentAtUtc, DeletedAtUtc, IsHost, IsPinned |
| `Recordings` | Id, EventId, Path, SizeBytes, DurationSec, Finalized, Location (Local/Venue/Uploaded) |
| `PairedDevices` | Id, Name, Role (Venue/HomeBase), Address, KeyRef, PairedAtUtc, LastSeenUtc |
| `AuditLog` | Id, AtUtc, Actor (Operator/System), Action, EntityId, Detail |
| `SchemaVersion` | via EF migrations |

---

## 12. Web routes & real-time contract

### 12.1 Public (guest) HTTP routes
| Method & path | Purpose |
|---|---|
| `GET /e/{slug}-{token}` | Validate token → set access cookie → redirect to `/e/{slug}` |
| `GET /e/{slug}` | Guest page (state-dependent) |
| `POST /e/{slug}/pin` | PIN check (rate-limited) |
| `GET /e/{slug}/event.ics` | Calendar file |
| `GET /media/{eventId}/live/index.m3u8` | Playlist (auth cookie, `no-cache`) |
| `GET /media/{eventId}/live/seg_{n}.ts` | Segment (auth cookie, long cache) |
| `GET /download/{slug}-{token}` | Master MP4 download (separate token, range support) |
| `GET /privacy` | Privacy notice |
| `GET /.well-known/acme-challenge/{t}` | ACME (port 80) |
| `GET /healthz` | Returns 200 (used by reachability test with a one-time code) |

### 12.2 SignalR `GuestHub` (`/hubs/guest`)
- Client → server: `Join(eventSlug, displayName?)`, `SendChat(text)`, `SendReaction(kind)`, `SetName(name)`.
- Server → client: `State(state, message?)`, `Chat(msg)`, `ChatDeleted(id)`, `Pinned(msg)`, `Reaction(kind)`, `ViewerCount(n)`, `ChatSettings(enabled, slowModeSec)`.
- Auth: access cookie required; connection rejected otherwise.

### 12.3 Home Base control API (Mode B only; device key auth)
`GET /api/venue/events`, `POST /api/venue/{eventId}/start|pause|resume|end`, `POST /api/venue/health`, `PUT /api/venue/{eventId}/master` (resumable chunked upload), SignalR `/hubs/venue` for chat mirror + viewer count.

---

## 13. Desktop app screens

1. **Home / Events list** — Upcoming / Live / Past tabs, "New event" button, status badges.
2. **Event editor** — fields (FR-EVT-01), cover image, PIN toggle, replay settings, viewer cap; side panel with link, QR, "Copy invite", "Open guest page".
3. **Studio (Go Live) screen** — large preview; source picker; quality preset; audio meters + sync slider; pre-flight checklist; **Go Live / Pause / End**; live status panel; chat & moderation panel; viewer count; incident banner.
4. **Post-event** — summary report, replay status, finalise/export master, export chat, delete.
5. **Settings** (FR-SET), **Setup wizard** (FR-SETUP), **Diagnostics** (logs, bundle, encoder test, network test).
6. **Tray icon** — status (idle/live/warning), open, quit (blocked while live with confirmation).

UX rules: plain language, colour + icon + text for status (not colour alone), big buttons, never more than one modal dialog, every error has a "What to do" line.

---

## 14. Installation, configuration & distribution

- **Build:** `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false` (keep FFmpeg as separate files).
- **Installer (Inno Setup):** installs to `Program Files\EventStudio`, creates `%ProgramData%\EventStudio`, adds firewall rules (`netsh advfirewall firewall add rule …` for TCP 80/443, UDP SRT port), Start-menu + desktop shortcuts, optional "Start with Windows", uninstaller that **keeps data** unless the user ticks "Delete all events and recordings".
- **Portable ZIP:** same files; firewall rules added on first run with UAC prompt.
- **Upgrade:** install over existing; EF migrations run on startup with automatic DB backup before migrating.
- **Code signing:** not required for owner's own use (Windows SmartScreen will show "More info → Run anyway"). Required only if distributing to clients (yearly certificate cost).
- **Updates:** manual (download new installer). Optional update check against a URL the owner hosts on their own Home Base.
  *Superseded by D-139 (owner request): EventStudio updates itself from its signed GitHub releases, automatically after
  start or with Update now (Settings, control page).*

### 14.1 Licensing checklist
- FFmpeg: ship its license text + exact source reference (`tools/ffmpeg/SOURCE.txt`). Using a GPL build (with libx264) is fine for own use; if distributing EventStudio to others, comply with GPL for FFmpeg (provide source offer) or use an LGPL build relying on hardware encoders / OpenH264. FFmpeg runs as a separate process (not linked).
- hls.js (Apache-2.0), QRCoder (MIT), Serilog (Apache-2.0), others: include `THIRD-PARTY-NOTICES.txt`.
- H.264/AAC patent licensing: generally not a concern for small private use; review if the product is sold.

---

## 15. Delivery plan (milestones)

| Milestone | Scope | Exit criteria |
|---|---|---|
| **M0 — Technical spike** (1 wk) | WPF shell; device enumeration; FFmpeg capture → HLS on disk; Kestrel serving it; plays on phone over LAN; preview in app | AT-M0 |
| **M1 — All-in-One MVP** (3–4 wks) | Events CRUD + tokens + QR + invite text; guest page states + player; Go Live/End; master recording + finalise; replay; HTTPS (ACME); firewall; UPnP/CGNAT/reachability; setup wizard; encoder auto-detect; quality presets | AT-M1 |
| **M2 — Engagement** (2 wks) | Chat + moderation; viewer count + cap + event-full; pause overlay; reactions; .ics; branding (colour, cover, footer logo); post-event report; exports | AT-M2 |
| **M3 — Hardening** (2 wks) | Self-healing FFmpeg; device loss/reconnect; disk/power/Windows Update warnings; sleep prevention; retention job; backup/restore; diagnostics bundle; installer + portable; 4-hour soak | AT-M3 |
| **M4 — Venue → Home Base** (2–3 wks) | Pairing; SRT sender/receiver; control API; health; chat mirror; master upload | AT-M4 |
| **v2 backlog** | Multi-camera switching; adaptive bitrate (3 renditions — needs more upload); slate image on pause; logo watermark in video (if not in v1.1); lower-thirds/titles; captions; client download portal; NDI; Windows app code signing | — |

Estimates assume one experienced .NET developer (or a developer working with an AI coding agent).

---

## 16. Acceptance tests (minimum)

**AT-M0**
1. USB webcam and HDMI capture dongle both appear in the device list.
2. Phone on the same Wi-Fi plays the stream within 10 s of start; delay ≤ 15 s.

**AT-M1**
1. Create event → link + QR generated; opening link without token → 404/"not found" page.
2. Wrong token or revoked token → no access to page **or** media files (test media URLs directly).
3. From a phone on 4G (Wi-Fi off): Before page with countdown → Live auto-switch → End auto-switch to replay, no refresh.
4. Master MP4 plays in VLC and Windows Media Player; duration matches ±2 s.
5. Kill power (or end task) mid-stream → master MP4 still playable up to the last ~2 s.
6. Certificate issued and valid in browsers; renewal simulated (forced) succeeds.
7. CGNAT simulated (private WAN IP) → wizard shows CGNAT warning.
8. Wizard completed by a non-technical tester in < 15 min.

**AT-M2**
1. 20 simulated viewers (load script) + chat at 1 msg/s for 30 min: no errors, CPU within NFR-03.
2. Deleted message disappears for all guests ≤ 1 s; muted guest cannot post.
3. Viewer cap = 5 → 6th viewer sees "event full" and gets in automatically when one leaves.
4. iPhone Safari, Android Chrome, Windows Edge, macOS Safari, Firefox: play, unmute, fullscreen, chat all work.

**AT-M3**
1. 4-hour soak at Normal preset: no manual action, no memory growth > 20%, A/V sync drift ≤ 100 ms.
2. Kill FFmpeg process during live → guests resume ≤ 10 s without refresh; incident logged.
3. Unplug and re-plug capture dongle → alert shown, stream resumes automatically.
4. Disk < threshold → warnings and behaviour per NFR-05.
5. Install, upgrade (with data kept), uninstall (with/without data) all behave as specified.

**AT-M4**
1. Venue on phone hotspot → Home Base: live works; guests on 4G watch.
2. Turn venue hotspot off for 30 s → guests see "Reconnecting…", stream resumes automatically.
3. Wrong/rotated device key → SRT and control API rejected.
4. Master upload interrupted and resumed → file identical (hash match).

### 16.1 Test matrix
| Dimension | Values |
|---|---|
| Video sources | USB webcam; HDMI camcorder via UVC dongle (1080p25, 1080i50); camera USB webcam utility; RTSP IP camera |
| Encoders | NVENC, QSV, AMF, software |
| OS | Windows 10 22H2, Windows 11 |
| Guest devices | iPhone (Safari), Android (Chrome), Windows (Edge/Chrome), Mac (Safari), Firefox, a smart TV browser (best effort) |
| Networks | Home NBN, 4G viewer, venue Wi-Fi/hotspot (Mode B) |

---

## 17. Risks & mitigations

| # | Risk | Impact | Mitigation |
|---|---|---|---|
| R1 | ISP uses **CGNAT** (no public IP) | Guests can't reach the server | FR-NET-04 detect; ask ISP for public/static IPv4 (some charge a small fee) |
| R2 | **Upload too slow** for viewers | Buffering for everyone | Viewer cap (FR-NET-06), Weak preset, Mode B with Home Base on faster line |
| R3 | Venue Wi-Fi unreliable | Drops | SRT with larger latency, phone hotspot as backup, local master recording |
| R4 | Laptop **sleeps / Windows Update restarts** | Stream dies | FR-LIVE-09/10, pre-flight warnings, operator checklist |
| R5 | Camera **auto power-off** / HDMI shows menus / overheats | Black or messy video | Operator checklist: disable auto-off, enable clean HDMI, use dummy battery/AC power |
| R6 | HDMI source is **HDCP-protected** (e.g. a laptop/Blu-ray as source) | Black screen | Document: cameras are fine; protected sources can't be captured |
| R7 | Antivirus blocks ffmpeg.exe or ports | Won't start | Clear error; doc on allow-listing; signed build if distributing |
| R8 | Home server exposed to internet | Security attacks | SEC-01 (no admin on web), rate limits, auto updates of the app, minimal routes, HTTPS |
| R9 | Browser/hls.js changes over years | Playback breaks | Pin version; annual maintenance check (see §18) |
| R10 | Library abandonment (ACME/UPnP libs) | Can't renew certs | Abstract behind interfaces; verify maintenance at build time; fallback implementations |
| R11 | Privacy complaint from a guest | Reputation/legal | PRIV-01…05, deletion workflow, consent checklist |
| R12 | Single machine failure on event day | No stream | Backup plan in operator guide (second laptop with app installed + paired; phone hotspot) |

---

## 18. Operations & maintenance ("build once" reality)

- **Before every event (operator checklist, also in app):** charge/plug everything; camera auto-off disabled; clean HDMI on; test event 5 min with a relative; pause Windows Update; close other apps; check free disk; Mode B: Home Base PC on and reachable.
- **Monthly (5 min):** check certificate status, disk space, run diagnostics test.
- **Yearly (≈ half a day):** update .NET runtime patch, FFmpeg, hls.js; re-run acceptance smoke tests; review privacy notice.

---

## 19. Costs summary

| Item | Type | Approx. |
|---|---|---|
| Software stack (.NET, FFmpeg, SQLite, hls.js, Inno Setup, VS Code) | Free | $0 |
| HTTPS certificates (Let's Encrypt) | Free | $0 |
| Domain name | Yearly | Small (registrar fee) |
| Public/static IPv4 from ISP | One-off or monthly, ISP dependent | Varies; some ISPs free |
| Internet plan with good upload | Existing/upgrade | Varies |
| Capture dongle (UVC, USB 3.0, 1080p) | One-off | Low–moderate |
| Optional: Windows code-signing certificate (only if distributing) | Yearly | Moderate |

No per-event fees. No streaming/CDN/cloud subscriptions.

---

## 20. Hardware requirements

| Machine | Minimum | Recommended |
|---|---|---|
| Laptop (All-in-One / Venue) | Windows 10/11 x64, Core i5 8th gen / Ryzen 5 3000, 8 GB RAM, USB 3.0, 256 GB SSD | Core i7 / Ryzen 7 or NVIDIA GPU (NVENC), 16 GB RAM, 512 GB+ SSD, Ethernet port |
| Home Base PC | Any Windows 10/11 x64, 8 GB RAM, wired Ethernet, 500 GB+ disk | 16 GB RAM, 1 TB+ disk, UPS (power backup) |
| Capture | UVC HDMI→USB 3.0, 1080p60 | Known-good brand; spare HDMI cable |
| Camera | Any with HDMI out (clean HDMI) or webcam mode | AC adapter / dummy battery; external mic input |
| Audio | Camera mic | Wireless lavalier or USB mixer for speeches |
| Network | Mode A/Home Base: public IPv4, ≥ 20 Mbps upload; Venue: ≥ 10 Mbps upload | Fibre with 50–100 Mbps+ upload |

---

## 21. Open decisions (owner to confirm)

| # | Question | Default if not answered |
|---|---|---|
| D1 | Mostly stream from own premises (Mode A) or client venues (Mode B)? | Build M1–M3 (Mode A) first, then M4 |
| D2 | Typical and maximum viewers per event? | Design for 10–60 |
| D3 | Default replay retention? | 30 days |
| D4 | PIN on by default? | Off (link only) |
| D5 | Domain name to use? | Owner to register |
| D6 | Will clients ever install the app themselves? | No (affects code signing & FFmpeg licence choice) |
| D7 | Business name/logo for page footer | Owner to supply |
| D8 | Show viewer count to guests by default? | Yes |

---

## 22. Glossary (plain English)

| Term | Meaning |
|---|---|
| **Capture dongle / card** | Small adapter: HDMI from camera in, USB to laptop out. Makes the camera look like a webcam. |
| **UVC** | "USB Video Class" — standard that makes webcams/dongles work without drivers. |
| **Clean HDMI** | Camera setting that sends only the picture, without on-screen menus/icons. |
| **Encoder / encoding** | Compressing video so it fits through the internet. Hardware encoder = the graphics chip does it (fast, cool). |
| **FFmpeg** | Free, industry-standard video tool our app runs in the background. |
| **HLS** | Way of sending video as small 2-second files that every browser/phone can play. |
| **Segment / playlist** | The 2-second video files / the list that tells the player which files to play. |
| **SRT** | Reliable, encrypted way to send live video over bad internet (venue → home base). |
| **Bitrate (Mbps)** | How much internet the video uses per second. |
| **Upload speed** | How fast your internet can *send* data; decides how many guests can watch. |
| **Port forwarding** | Router setting that lets guests from the internet reach your PC. |
| **CGNAT** | When your ISP shares one public IP between many customers — blocks incoming viewers. |
| **Static / public IP** | Your own fixed internet address that guests can reach. |
| **Let's Encrypt / HTTPS** | Free security certificate so browsers show the padlock. |
| **SignalR** | Technology that pushes chat and updates instantly to every open page. |
| **DVR** | Guests can rewind the live stream. |
| **Master recording** | High-quality MP4 saved on the laptop for the client to keep. |
