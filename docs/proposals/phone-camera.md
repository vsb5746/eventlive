# Proposal: Phone as camera (web-based) — "M3.5 Phone Camera"

**Status:** **built in 0.6.0** (D-043); **since 0.8.0 the video goes over WebRTC to a bundled MediaMTX (D-050)** —
§4.3 below describes the original MediaRecorder design. Differences from this proposal: WebM is preferred over MP4 (Chromium holds MP4
back until the recording stops); an FFmpeg that starts mid-stream asks the phone for a new recording; no service
worker (FR-PHONE-07 offline shell dropped). Not yet tested on a real iPhone/Android phone.
**Date:** 2026-11-27 · **Owner request:** use a phone to stream an event, without third-party or subscription apps,
starting as a web page that can later become an app.

> Spec note: `EventStudio-Requirements-and-Design.md` §3.2 says "Phone/mobile apps — phones are viewers only" and lists
> them as out of scope **unless the owner asks**. The owner has asked; when this is built, record it as a decision
> (next free D-number) and add requirement IDs (proposed below as FR-PHONE-xx).

---

## 1. Goal

Use any modern phone (iPhone Safari, Android Chrome) as the event camera by opening a web page — no app install,
no app store, no subscriptions. The home PC keeps running EventStudio as the engine; the phone captures video and
can also run the live event (Go Live / Pause / End, viewers, chat).

```
 PHONE (browser)                                          HOME PC (EventStudio)
 https://<domain>/camera/…                                 ┌──────────────────────────┐
 camera + mic ── ① VIDEO (WebSocket, 1-s pieces) ────────► │ phone camera receiver    │
                                                           │  → FFmpeg → HLS (guests) │
 controls  ◄──── ② CONTROL (SignalR, both ways) ─────────► │  → master recording      │
                                                           └────────────┬─────────────┘
                                                                        ▼ guests
```

## 2. Why the PC (EventStudio) is still required

A phone browser cannot be the server:

| Job | Phone page? | Reason |
|---|---|---|
| Serve 20–100 guests | No | Phones on 4G/5G can't accept incoming connections; upload too small for many copies. |
| FFmpeg conversion for all devices | No | Browsers can't run it for hours. |
| Master recording + replays for days | No | Browser storage is limited and can be cleared. |
| Chat, viewer counts, links, HTTPS certificate | No | Needs an always-on machine at a fixed address. |
| Survive phone lock / incoming call | No | The page pauses; the PC keeps guests on "We'll be right back". |

A rented cloud server could replace the PC but costs monthly and conflicts with the self-hosted design (§3.2).

## 3. Chosen approach (Approach 1)

| Where | What |
|---|---|
| **PC app** (unchanged role) | Setup, create/edit events, settings, reports, backups. Pairs the phone. |
| **Phone web page** | Camera + mic, Go Live / Pause / End **for the paired event only**, live viewer count, read/delete/pin chat, battery + signal status. |

**Rejected for now — Approach 2 (everything in the browser):** PC app becomes a background service, every screen is a
web admin UI. ~4–6 weeks, replaces the WPF UI, and breaks SEC-01 (no admin features on the internet-facing web
server) — would need strong login (password + passkey/2FA) and ideally home-Wi-Fi-only admin. Would also make the app
usable from Mac/iPad. Revisit after the owner has used Approach 1.

## 4. How phone and PC communicate

Everything uses **one HTTPS connection to port 443** (already needed for guests). **No new router ports**
(unlike M4's laptop link, which needs a UDP port for SRT).

### 4.1 Pairing (once per event)
1. PC: open the event → **"Use a phone as camera"** → PC creates a **one-time pairing code** (10-minute expiry) and shows
   a QR code with `https://<domain>/camera/pair/<code>`.
2. Phone: scan with the normal camera app → camera page opens.
3. Phone exchanges the code for a **camera key** (128-bit, like guest tokens), stored in the phone's browser.
   The PC stores only its hash (as SEC-03 does for guest links).
4. Key is bound to **one event**; valid until the event ends or **"Disconnect phone"** is pressed on the PC.

### 4.2 Finding the PC
- **Domain set up (required for camera access):** `https://live.pureheartevents.com.au` — works at home and at venues.
- **Same Wi-Fi at home:** phone reaches the PC directly on the LAN (video does not go out to the internet).
  Still needs HTTPS for the camera: browsers block `getUserMedia` on plain `http://` (except `localhost`).

### 4.3 Video channel (phone → PC)
- Browser captures with `getUserMedia` (back camera by default, 720p/25 fps target, mic on).
- `MediaRecorder` produces ~1-second chunks: **iPhone Safari → MP4 (H.264/AAC)**, **Android Chrome → WebM (VP8 or
  H.264/Opus)**. Pick the first supported type from a preference list.
- Chunks are sent immediately over a **WebSocket** (`wss://…/camera/ingest`, authenticated with the camera key).
- PC writes the bytes to **FFmpeg stdin** (`-i pipe:0`) and re-encodes to the event's stream profile
  (re-encode needed: phone keyframe interval is not controllable, HLS needs 2-s GOPs). From there it is the **existing
  pipeline**: HLS for guests, master MP4, meters, self-healing. Arguments are built only in `PipelineBuilder` (CLAUDE.md).
- A reconnect produces a new init segment → FFmpeg is restarted with `append_list` (as in D-019/D-035).

### 4.4 Control channel (both ways, SignalR hub `/hubs/camera`)

| Phone → PC | PC → phone |
|---|---|
| Go Live / Pause / End | State: live / paused / ended |
| Delete / pin chat message | Viewer count |
| Battery %, network type, send backlog | New chat messages |
| | "Video arriving OK" / "No video for N s" |

### 4.5 Failure handling

| Situation | Behaviour |
|---|---|
| Brief signal loss | Chunks queue on the phone (bounded) and catch up; if > ~5 s missing, PC sets Paused → guests see "We'll be right back". |
| Signal back / page reopened | Phone reconnects with its stored key; stream continues on the same guest page, guests don't reload. |
| Phone locked / call / app switched | Page stops sending; PC keeps guests on "We'll be right back"; Studio shows "phone disconnected". |
| End pressed | Works from phone or PC. |

## 5. Security (to satisfy SEC-xx)

| Measure | Detail |
|---|---|
| Encryption | HTTPS/WSS only, using the Let's Encrypt certificate (SEC-02). |
| Authentication | Camera key required on both channels; stored hashed on the PC; constant-time compare. |
| Least privilege | Key can stream to and control **one event** only — no event creation, settings, other events. |
| Revocation | "Disconnect phone" on the PC, automatic expiry at event end; pairing codes single-use, 10-min expiry. |
| Separation from guests | Guest links and camera keys are different credentials; guests can't send video or press Go Live. |
| Abuse limits | One active camera per event; ingest size/rate limits; pairing attempts rate-limited (like PIN, SEC-05). |
| SEC-01 | Only event-scoped live controls are exposed (same class as the M4 Venue control API); all admin stays on the PC. |

## 6. Limits of a web page (tell the operator)

| Limit | Mitigation |
|---|---|
| Page must stay open and on screen | Screen Wake Lock API; big "keep this page open" notice; PC shows disconnects. |
| Needs HTTPS (domain + certificate first) | Done in the setup wizard (M1b); until then only test on CI. |
| Recording is made on the PC, not the phone | Poor 4G also affects the master; recommend good Wi-Fi/5G. |
| Fewer camera controls | Front/back + resolution everywhere; zoom/torch/focus where `MediaTrackCapabilities` allow. |
| Battery and heat | Power bank; warn at 20 % battery. |
| Extra delay | ~2–4 s more than USB; total must stay < 15 s (NFR-01). |

## 6a. Where the phone page is deployed

**Nowhere separate.** The phone page is part of EventStudio, exactly like the guest page: its files live in
`/web/camera/`, are copied to `wwwroot` at build time and are served by the **home PC's own web server** (Kestrel).

- No web hosting, no cloud, no app store, nothing to install on the phone.
- The phone opens it by scanning the pairing QR: `https://<domain>/camera/pair/<code>` (e.g.
  `https://live.pureheartevents.com.au/camera/pair/…`).
- Updating EventStudio on the PC updates the phone page automatically (the browser loads the new version).
- Optional "Add to Home Screen" (PWA) gives it an icon — still served from the PC.
- Requirement: domain + HTTPS certificate set up (phones only allow camera access on `https://`).

## 6b. Video quality (HD)

Phone browsers capture HD. The real limits are the **phone's upload** (phone → PC) and the **home upload** (PC → guests).

| Quality | Phone browser support | Phone upload needed | Notes |
|---|---|---|---|
| **720p HD, 25/30 fps** (default) | All current iPhones (Safari) and Android phones (Chrome) | ~3–4 Mbps | Recommended: reliable on venue Wi-Fi/4G, cooler phone, longer battery. |
| **1080p Full HD, 25/30 fps** | Most phones from the last ~5 years, back camera | ~6–8 Mbps | Needs good Wi-Fi or 5G. More heat/battery. |
| 4K | Some phones | 20+ Mbps | Not offered: guests receive at most 1080p and 4K uploads are unreliable. |

- The page requests the chosen resolution with `getUserMedia` constraints and sets `MediaRecorder.videoBitsPerSecond`;
  it shows what the phone actually delivered (e.g. "1920×1080 @ 30 fps").
- The PC re-encodes to the event's preset (Normal 720p / Strong 1080p, §9.4), so guests get a steady stream even if
  the phone's bitrate varies. Re-encoding costs PC CPU similar to a USB camera today.
- Guest count is still set by the **home upload**: about 2.75 Mbps per viewer at 720p, 4.9 Mbps at 1080p (§9.4
  capacity planner).
- Auto-fallback: if the phone's send queue grows (weak signal), the page drops to 720p and warns the operator.

## 6c. Cloudflare Pages / Workers / Tunnel — considered (2026-12-01)

Owner asked whether the phone page can be hosted on Cloudflare Pages/Workers. Findings (Cloudflare docs, 2026-12):

| Use | Supported? | Verdict |
|---|---|---|
| **Phone page static files on Cloudflare Pages** | Yes (free, automatic HTTPS, custom domain) | Possible, but little gain: the page still has to send video to the PC, and an `https://` page can only connect to a **secure** `wss://` address, so the PC still needs its domain + certificate. Adds a second deployment that must stay in step with the PC version. |
| **Video through a Worker / Durable Object relay** (phone → Cloudflare → PC) | Technically (WebSockets) | Not on free plans: Cloudflare's terms require a paid video product (e.g. Stream) to carry video. Workers cannot run FFmpeg, so the PC still does the conversion. |
| **Cloudflare Tunnel** (no router port forwarding, works behind CGNAT) | Yes for normal web traffic | Public-hostname routes on Free/Pro/Business are bound by the same terms: **video needs a paid Cloudflare video service** (docs: Tunnel routing note, "Delivering videos with Cloudflare"). Guests' HLS video through a free tunnel risks redirects/suspension. Private-network routes are exempt but need the Cloudflare One client on every guest device — not practical. |
| **Cloudflare DNS only** ("grey cloud", DNS-only record pointing to the home IP) | Yes, free | **Fine and recommended if the domain is on Cloudflare.** Traffic goes straight to the PC; Cloudflare only answers DNS. |

Also: §3.2 excludes third-party streaming/CDN services, and with Cloudflare proxying, video would be decrypted at
Cloudflare (privacy). **Decision for now:** keep the phone page served by the PC (§6a); Cloudflare only as DNS.
Revisit only if the owner accepts a paid Cloudflare video service (e.g. Stream) — that would be a different
architecture (Cloudflare delivers video to guests, PC upload no longer limits viewers) and needs its own proposal.

## 7. Path from web page to app

1. **PWA now:** manifest + service worker → "Add to Home Screen", full-screen, own icon. Free, no store.
2. **Store app later (optional):** wrap the same page with **Capacitor** (open source). Adds background operation,
   more camera control. Needs Apple Developer (A$149/yr) and Google Play (US$25 once) accounts.

## 8. Proposed requirements

| ID | Requirement |
|---|---|
| FR-PHONE-01 | Pair a phone to an event from the PC via QR (single-use code, 10-min expiry). |
| FR-PHONE-02 | Phone web page captures camera + mic and streams to the PC over WSS; works on current iPhone Safari and Android Chrome. |
| FR-PHONE-03 | PC ingests phone video into the existing pipeline (HLS, master, meters, self-healing). |
| FR-PHONE-04 | Phone shows and controls Go Live / Pause / End, viewer count, chat (delete/pin) for the paired event only. |
| FR-PHONE-05 | Disconnects show guests "We'll be right back"; reconnect resumes automatically without guest reload. |
| FR-PHONE-06 | "Disconnect phone" on the PC revokes immediately; keys expire at event end. |
| FR-PHONE-07 | PWA installable (manifest, icon, offline shell). No external CDNs/fonts/scripts (NFR-08); strict CSP. |
| NFR-PHONE-01 | Glass-to-glass delay with phone camera < 15 s (NFR-01). |

## 9. Work plan (estimate 2–3 weeks + ~1 week for controls)

1. Pairing: codes, camera keys (hashed), QR in Events/Studio, revoke. Unit tests.
2. Ingest endpoint (WebSocket, auth, limits) → FFmpeg stdin pipeline variant in `PipelineBuilder`; integration test
   feeding recorded MP4/WebM chunks through real FFmpeg.
3. Phone page (`/web/camera/`, served by the PC like the guest page): preview, camera switch, 720p/1080p quality with
   auto-fallback, Start/Stop, wake lock, reconnect queue, battery/signal.
4. Control hub + phone controls (Go Live / Pause / End, viewers, chat moderation).
5. Studio: "Phone camera" source, connection status, "Disconnect phone".
6. Windows E2E: Playwright (Chromium with fake camera `--use-fake-device-for-media-stream`) pairs, streams, guest
   plays in Edge, latency measured; reconnect test.
7. Docs: operator guide section, DECISIONS, CHANGELOG, version bump.

## 10. Prerequisites and open questions

- **Domain + HTTPS** must be configured for real phones (owner: "will map later").
- **Owner's phone model** (iPhone or Android) for a real-device test — CI can only use a simulated camera.
- Decide: should the phone page also allow switching to a USB camera mid-event (multi-camera is v2, §3.2)? Proposed: no.
- Decide: build before M4 (recommended: covers "venue without laptop" with a phone) or after.

## 11. Related options discussed (for reference)

- **Phone as webcam via third-party apps** (DroidCam, Iriun, Camo, Windows Phone Link) or RTSP apps ("IP Webcam") —
  works today through "Camera" / "Network camera" sources; rejected by owner (no third-party/subscription apps).
- **Phone app (Larix) sending SRT to Home Base** in M4 — rejected for the same reason; the web page replaces it.
- **Native EventStudio mobile app from scratch** — 2–3 months; unnecessary given the PWA → Capacitor path.
