# Guest site on Cloudflare (D-117)

Owner request, 16 Dec 2026: "Serve guest pages from Cloudflare … and anything else we can move to Cloudflare from PC."
Owner's choices: a **new address** for guests; **chat, reactions and the viewer count move to Cloudflare too**;
replays stay **7 days** in the cloud.

## Why

Today every guest page, link check, PIN check, chat message and "we're live" push comes from EventStudio on the Azure
PC (`live.pureheartevents.com.au`). Only the video comes from Cloudflare (D-065). With auto-off (D-103) the PC is off
most of the time, so invites, the countdown and the replay page don't open between events, and chat can't run before
the event starts.

## What moves, what stays

| Piece | Where after this |
|---|---|
| Guest pages (invite, countdown, player, replay, PIN, privacy, .ics, cover, logo) | **Cloudflare** Worker `eventstudio-guest` at `watch.pureheartevents.com.au` |
| Guest link and PIN check, access cookie | **Cloudflare** (same rules: SEC-03/04/05) |
| Chat, names, reactions, viewer count, viewer cap, mute/delete/pin, slow mode, word filter | **Cloudflare**: one Durable Object ("room") per event |
| Guests' player states and measurements (phone health light, quality log, D-086/D-088) | sent to the room; the PC reads them from there |
| Video for guests | unchanged: R2 `eventstudio-live` (D-065) |
| PC fallback when the cloud copy fails | **PC**, reached with a signed ticket in the video address (below) |
| Phone camera page, WebRTC video, recording, FFmpeg, the event database | **PC** (WebRTC must reach the PC directly, D-050; the recording is the archive) |
| Creating events, guest links, PINs | **PC** (the control page already relays to it, D-092); each change is published to Cloudflare |

Not moved: the phone camera (the video has to go into FFmpeg on the PC), the recordings, and event editing. Moving
those would mean Cloudflare Stream (paid per minute) and giving up the copied recording; not proposed.

## Addresses

- Guests: `https://watch.pureheartevents.com.au/e/<slug>-<token>` (new Worker custom domain; Cloudflare makes the DNS
  record). Nothing existing in Cloudflare changes. `live.pureheartevents.com.au` stays DNS-only and points at the PC.
- Links already sent (`live.…/e/…`) keep working while the PC is on: the PC answers them with a redirect to the same
  path on the guest site, where the token is checked.

## How it fits together

```
PC (EventStudio) ──PUT /pc/events/{id} (event, links, PIN hashes, state, video addresses)──▶ Worker ──▶ room (DO)
                 ──PUT /pc/events/{id}/cover, /pc/brand ─────────────────────────────────▶ Worker (KV)
                 ◀─GET /pc/events/{id}/room?after=… (chat, viewers, player states, measurements)── room
                 ──POST /pc/events/{id}/chat|pin|mute|delete (moderation) ───────────────▶ room
Guest browser    ──/e/… pages, /info, /pin ──▶ Worker          ──wss /e/{slug}/room ──▶ room
                 ──video ──▶ R2 (cloud)  or  ──▶ PC /media/{id}/t/{ticket}/live/… (fallback)
```

- **PC → Worker key:** the cloud upload key (as the log Worker, D-079), as secret `PC_KEY`. It already lets its holder
  change what guests watch, so the trust level is the same.
- **Event snapshot:** the PC publishes, on every change (event edited, link made/revoked, PIN changed, state changed,
  cloud copy healthy/not): title, type, times, time zone, host message, accent, cover yes/no, state, replay window,
  chat settings, viewer cap, show count, word filter, and the links as `{accessId, tokenHash, pinHash, revoked}`.
  Token hashes are the SHA-256 the PC already stores (D-016); PIN hashes are its PBKDF2 strings. No token or PIN
  leaves the PC in clear.
- **Slug → event:** KV `slug:<slug>` (written only when an event is published the first time or its slug changes).
- **Access cookie:** `es_<eventId>`: event, access id, PIN ok, expiry, HMAC (key derived from `PC_KEY`). Every request
  re-checks the access row in the snapshot, so revoking or regenerating a link locks existing cookies out
  (FR-EVT-04, as D-018). A changed PIN is asked of guests who haven't entered one yet, as on the PC.
- **Room (Durable Object, SQLite, WebSocket hibernation):** holds the snapshot, chat messages, viewers (random id from
  the `esv_` cookie, name, muted, watch time), peak, live count, reactions, player states and measurements. The same
  rules as `ChatService`/`ViewerTracker` (lengths, 1 message / 2 s or slow mode, mute, whole-word mask, cap). Pushes
  `State`, `Chat`, `ChatDeleted`, `Pinned`, `Reaction`, `ViewerCount`, `ChatSettings` to pages.
- **Guest page:** the same page and script. A small `room-socket.js` gives guest.js the same `invoke/on` calls it uses
  with SignalR, over a plain WebSocket, so the page works from either place (the PC keeps serving it while the new
  setting is empty).
- **PC fallback with no PC cookie:** `/info` gives `https://live…/media/{id}/t/{ticket}/live/master.m3u8`, ticket =
  HMAC(`PC_KEY`, event id + expiry), 12 h. The playlists' relative addresses keep the ticket for every chunk. The PC
  accepts a valid ticket instead of its cookie, and answers CORS for the guest site only.
- **The PC follows the room:** while EventStudio runs, it reads each active event's room every 2 s (chat for the
  moderation panel, viewers, count, player states for the phone's health light, measurements for the quality log) and
  stores chat and viewers in its database as now (reports, exports, FR-EVT-09). Moderation in the Studio is sent to
  the room.
- **PC off:** pages, PIN, countdown, pre-event chat and replay (while the cloud copy lasts, 7 days) all work. After 7
  days a replay plays from the PC only when it is on, otherwise the page says the replay isn't available right now.

## Switching it on

New Settings field **Guest site address** (empty = everything as today). When set: guest links use it, the PC
publishes events, follows the rooms, and redirects old links. Deploying the Worker (new Worker, new KV namespace,
Durable Object class, custom domain) needs the owner's go-ahead; nothing existing is changed.

## Costs (Workers Free)

Per 200-guest, 3-hour event: about 200 page loads + 200 `/info` + room traffic (≈ 1 message per guest per 30 s for
player states/measurements → ≈ 72 k WebSocket messages, billed 20:1 → ≈ 3.6 k requests) + the PC's 2-s reads (5.4 k).
Free plan: 100 k Worker requests/day, 100 k Durable Object requests/day, 100 k KV reads/day, 5 GB SQLite. Fits.

## Steps

1. Worker + room + tests — done (0.19.0).
2. PC: publisher, setting, redirect, ticket media, room sync into the Studio, moderation to the room; tests — done
   (0.19.0).
3. Docs — done. Deploy (with the owner's OK, tools/cloudflare/README.md "Guest site"), then a test event — waiting.
