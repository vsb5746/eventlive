# EventStudio — complete setup guide

From zero to streaming an event that guests anywhere can watch, with a USB/HDMI camera or a phone as the camera.
Allow about **1–2 hours** the first time, most of it waiting on your internet provider and domain.

**What the installer includes:** the EventStudio app, the guest web page, the phone camera page, FFmpeg and the
firewall rule. **Nothing else needs to be installed or hosted** — no web hosting, no cloud, no app on the phone.
Your PC *is* the server. What you must arrange yourself is the internet side: a domain name, your router, and a
public internet address from your provider (steps 3–6).

---

## What you need

| Item | Notes |
|---|---|
| A Windows 10 (22H2) or Windows 11 PC | Desktop or laptop that stays on and plugged in during events. 4+ CPU cores recommended. Wired (Ethernet) connection to the router is best. |
| NBN internet with a **public IP address** | Not "CGNAT" (shared). Ideally a **static** IP. See step 3. Upload speed decides how many guests can watch at once. |
| Access to your router's settings page | To forward two ports to the PC (step 5). |
| A domain name | e.g. `pureheartevents.com.au`. We'll use a sub-address: `live.pureheartevents.com.au`. |
| A camera | USB webcam, HDMI camera + USB capture dongle, **or** a phone (iPhone with Safari, Android with Chrome). |

---

## 1. Install EventStudio

1. On GitHub: **Releases** (right-hand side of the repository page) → the newest **EventStudio x.y.z** →
   download **EventStudio-Setup-x.y.z.exe**.
2. Run `EventStudio-Setup-x.y.z.exe` (the newest version). Windows SmartScreen warns because the installer is self-signed ("EventStudio Live", see the operator guide to trust it):
   **More info → Run anyway**.
3. Choose **Install for all users (recommended)** — this needs an administrator once and also opens the Windows
   Firewall for guests. ("Install for me only" works without admin, but then an administrator must allow the
   firewall once — see `docs/OPERATOR-GUIDE.md`.)
4. Upgrading from an earlier version keeps your events and settings.

## 2. First start — the setup wizard

EventStudio opens a short wizard the first time:

1. **Welcome** — business name (shown as "Streamed by Pure Heart Events").
2. **Camera and sound** — pick your camera and microphone (skip if you'll use a phone).
3. **Encoder** — detected automatically (graphics card if available, otherwise the CPU).
4. **Internet access** — you can skip this now and do it in step 6 below.
5. **Upload speed** — enter your NBN plan's upload speed (or run a speed test, e.g. speedtest.net, and use the
   upload figure). EventStudio uses it to suggest how many guests can watch.
6. **Storage** — where recordings go (keep at least 50 GB free).
7. **Finish**.

You can re-run it any time: **Settings → Run setup again**.

> At this point EventStudio already works **on your own Wi-Fi**: create an event, go live, and open the guest link
> on a phone connected to the same Wi-Fi. Steps 3–6 make it work for guests everywhere — and are required for the
> phone camera (phones only allow the camera on secure `https://` addresses).

## 3. Get a public (ideally static) IP address from your NBN provider

Guests on the internet must be able to reach your PC, so your connection needs its own public IP address.

1. In EventStudio: **Settings → Internet access → 1. Run network checks**. It tells you if you're behind
   **CGNAT** (a shared address — guests can't reach you).
2. If you are, or if your address changes from time to time (dynamic), contact your provider and ask for a
   **static IP address** (many NBN providers offer it free or for a small monthly fee; some need you to opt out of
   CGNAT first). A **static** IP is strongly recommended: EventStudio does not update your domain automatically if
   the address changes.
3. Note your public IP address — the network check shows it (or search "what is my IP" in a browser).

## 4. Domain name and DNS record

1. **Buy the domain** if you don't have one (any registrar; `.com.au` needs an ABN). You keep using it for your
   website and email — we only add one sub-address for streaming.
2. In the domain's **DNS settings** (at your registrar, or wherever the DNS is managed), add:

   | Type | Name / Host | Value | TTL |
   |---|---|---|---|
   | **A** | `live` | your public IP from step 3 | 300 (5 minutes) |

   This creates `live.pureheartevents.com.au`.
3. **If your DNS is at Cloudflare:** set the record to **DNS only (grey cloud)**, not "Proxied" (orange) — Cloudflare's
   free plans don't allow video through their proxy (see `docs/proposals/phone-camera.md` §6c).
4. Wait a few minutes. EventStudio's network check confirms when the name points to your PC.

## 5. Router: give the PC a fixed address and forward two ports

1. **Fixed local address for the PC:** in the router, find **DHCP reservation** (or "static lease") and reserve the
   PC's current address (EventStudio's network check shows it, e.g. `192.168.1.20`). This stops the forwarding
   breaking after a restart.
2. **Port forwarding** (sometimes "Virtual servers" or "NAT"): add these rules to the PC's address:

   | Name | External port | Internal port | Protocol | Device / IP |
   |---|---|---|---|---|
   | EventStudio HTTP | 80 | 80 | TCP | the PC |
   | EventStudio HTTPS | 443 | 443 | TCP | the PC |
   | EventStudio phone camera | 8189 | 8189 | **UDP and TCP** (or "Both") | the PC |

   Port 80 is needed for the free certificate (Let's Encrypt checks it) and redirects guests to the secure address.
   Port 8189 carries the phone camera's video (WebRTC) when the phone uses **mobile data**; a phone on the same Wi-Fi
   as the PC doesn't need it. If a venue's Wi-Fi blocks 8189, the phone falls back to 443 by itself (0.9.0). On a cloud PC (e.g. Azure), allow the same ports in its network security group.
3. **Tip:** many routers support "UPnP"; EventStudio's network check tries to open the ports (including 8189) automatically. If it
   reports the ports open, you can skip the manual rules (manual rules are more reliable).
4. If something else on your network already uses ports 80/443 (another web server, a NAS), it must be moved.

## 6. Turn on internet access in EventStudio

**Settings → Internet access:**

1. **Domain:** `live.pureheartevents.com.au`. **Email:** your email (for certificate notices). Press **Save settings**.
   - Optional: tick **"Use Let's Encrypt test certificates while setting up"** for the first try (avoids Let's Encrypt
     rate limits if something isn't right yet; browsers will warn). Untick and repeat step 4 below once it works.
2. **1. Run network checks** — every line should be ✅ (public IP, no CGNAT, domain points here, ports reachable).
   Each ❌ says what to do.
3. **2. Allow through firewall** — shows ✅ if the installer already did it.
4. **3. Get certificate now** — gets a free HTTPS certificate for your domain. It renews itself automatically.
5. **4. Phone test** — on your phone, **turn Wi-Fi off** (use mobile data), and open the address shown. If it opens,
   guests anywhere can watch. 🎉

From now on, every guest link and QR code uses `https://live.pureheartevents.com.au/…`.
Links you sent **before** this step pointed to your Wi-Fi address — use **Copy invite** again to send the new ones.

## 7. Each event

1. **Events → New event**: title, date and time, guest message, cover photo, accent colour, expected viewers. Save.
2. **Share:** **Copy invite** (text with the link), **Save QR…** for printed invitations, optional PIN.
3. **On the day — Studio:** pick the event, pick the camera, check the preview and sound meters,
   **Go live** (the checklist runs first), then **End event** when finished. Guests are switched to the replay.
4. After the event: **Events → Report** (viewers, watch time, chat) and the recording (master MP4) in the event's
   folder.

### Using a phone as the camera

1. **Studio** → choose the event → **Video source: Phone camera (web page)** → **Pair phone** (QR code, valid once
   for 10 minutes).
2. Scan the QR with the phone's camera app → tap **Use this phone as the camera** → the EventStudio camera page opens
   (Safari on iPhone, Chrome on Android) → allow camera and microphone.
3. **Start camera** on the phone; the Studio shows "Phone sending video" and the phone's picture. Then **Go live** (on the phone — it asks
   you to confirm consent — or on the PC).
4. During the event the phone has **Be right back**, **End event**, the viewer count and the chat.
5. Turn the phone **sideways** (an upright phone shows as a narrow strip with black sides). If the picture doesn't turn,
   switch off rotation lock (iPhone: Control Center 🔒; Android: Auto-rotate on). Use a tripod, plug it into a power bank, keep the page open and the screen on.
6. Optional: on the phone, **Share → Add to Home Screen** for an app icon.

## 8. Do a rehearsal before the first real event

Create a test event and stream for 20–30 minutes:

- [ ] Guest link plays on a phone on **mobile data** (not Wi-Fi), and on a laptop/TV browser.
- [ ] Sound is in sync (adjust **Sound / picture sync** if not), and loud enough.
- [ ] Chat works; the PIN works if you use one.
- [ ] Pull out the camera (or close the phone page) for 20 seconds: guests see "We'll be right back", then it
      recovers by itself.
- [ ] End the event: guests see the replay; the recording opens on the PC.
- [ ] Watch the delay: guests should be less than about 15 seconds behind.

## Troubleshooting

| Problem | What to do |
|---|---|
| Network check says **CGNAT** | Ask your NBN provider for a public (static) IP — step 3. Nothing on the PC can fix CGNAT. |
| **Domain doesn't point here** | Check the A record (step 4) has your *current* public IP; wait 5–30 minutes. Cloudflare: grey cloud. |
| **Ports not reachable** | Check the port-forwarding rules point to the PC's *current* local address (step 5); restart the router; some providers block port 80 — ask them. |
| **Certificate failed** | Ports 80 must be reachable from the internet and the domain must point here. Fix the ❌ items, then try again. |
| Guests on your Wi-Fi can't open the link but mobile data works | Some routers can't "loop back". Guests at home can use the Wi-Fi address EventStudio shows; everyone else is fine. |
| **Phone camera page says it needs a secure address** | Finish steps 3–6; the phone must open the `https://` address. |
| Phone camera stops during the event | Keep the page open with the screen on and the phone charging; it reconnects by itself when reopened. |
| Phone camera page says **"the video can't get through"** | The page reached the PC but the video port didn't. On mobile data, forward **UDP and TCP 8189** to the PC (step 5) and press **Allow through firewall** in Settings. On the same Wi-Fi as the PC it works without. |
| Video stutters for guests | Lower **Stream quality** (Normal 720p or Weak 480p) or cap viewers; check your upload speed. |
| Anything else | **Settings → Backup and support → Diagnostics bundle** and send the file to your support person. |
