# Operator guide

> Full guide is written in M1–M3. Until internet access is set up (below), guest links work on the **same Wi-Fi** only.

## Install EventStudio

1. Download **EventStudio-Setup** from the latest green **Installer test** run on `main` (GitHub → Actions), unzip it and
   run `EventStudio-Setup-x.y.z.exe`. Windows SmartScreen: **More info → Run anyway** (the installer is signed as "EventStudio Live", a self-signed certificate; see *Trust the EventStudio Live signature* below).
2. The installer asks **who to install for**:
   - **Install for all users (recommended)** — needs an administrator once. Installs to Program Files and allows
     guests through Windows Firewall automatically.
   - **Install for me only** — **no administrator rights needed**. Installs to your own folder
     (`%LocalAppData%\Programs\EventStudio`) with a Start-menu shortcut for you only.
3. EventStudio itself always runs as a normal user; it never needs "Run as administrator".

**"Install for me only" and Windows Firewall.** Adding a firewall rule is the one thing Windows reserves for
administrators. Without it, you can preview and test on this PC (open the guest link in a browser on the same PC),
but phones and other computers cannot reach the guest page. To fix it once, any of:

- In EventStudio: **Settings → Internet access → Allow through Windows Firewall** and have an administrator type
  their password in the Windows prompt; or
- an administrator runs this once in an elevated PowerShell (adjust the user name in the path):

  ```powershell
  netsh advfirewall firewall add rule name="EventStudio (guests)" dir=in action=allow protocol=TCP localport=80,443,8080 program="C:\Users\<user>\AppData\Local\Programs\EventStudio\EventStudio.exe" profile=any
  ```
- or, when Windows Firewall pops up the first time you go live, an administrator approves it for **Private networks**.

Your events, recordings and settings are kept in `C:\ProgramData\EventStudio` (or `%LocalAppData%\EventStudio` if that
folder is locked on your PC). **Portable alternative:** unzip **EventStudio-portable-win-x64** anywhere in your own
folders and run `EventStudio.exe` — also no administrator needed, same firewall note.

## Use a phone as the camera (no app needed)

**First time?** The camera page has a guided tour: it opens by itself the first time on a phone, and **?** in the top
bar opens it again. It rings the next thing to tap, from turning the phone sideways to Go live and End event.

1. In EventStudio, go to **Studio**, choose the event, and set **Video source** to **Phone camera (web page)**.
2. Press **Pair phone**. A QR code appears (it works once, for 10 minutes).
3. Scan it with the phone's normal camera app and tap **Use this phone as the camera**. The EventStudio camera page
   opens in Safari (iPhone) or Chrome (Android). Allow the camera and microphone when asked. Scan the QR code rather
   than sending the link through a chat app.
4. On the phone press **Start camera**. The Studio shows "Phone sending video" and the phone's picture.
5. Press **Go live** — on the phone or on the PC. On the phone a **pre-flight check** runs first (up to 20 seconds):
   upload speed, battery, whether the screen stays on, and the network. It explains any problem but never stops you:
   press **Go live** when ready (it then asks you to confirm consent).
   Tip: hold the phone the way you'll film (upright or sideways) before you press **Go live**, and don't turn it in
   the first few seconds. If the PC gets no picture anyway, it restarts the phone's camera by itself within about
   15 seconds.
   Go live on the phone uses the Studio's current choices (quality and the two options below), even if the Studio
   shows another camera; the Studio then switches to the phone. If the PC is busy starting or ending, the phone says
   "EventStudio is busy — try again in a moment".
6. **Send the phone's own video to guests** (on by default) passes the phone's picture straight to guests: best
   quality, very little load on the PC. The Studio's stream quality then sets what the phone sends.
   **Also make smaller copies for guests with slow internet** (on by default, underneath it): the PC also makes 720p
   and 480p copies of the phone's picture, and each guest's player picks the best one their internet can carry
   instead of buffering. It uses about half a CPU core. The PC's log says which quality guests ended up watching.
   Guests can also pick a quality in the player's **⚙️** menu (Auto is the default); a picked quality still drops lower
   by itself when their internet can't carry it, and comes back when it can.
   If the phone shows **Weak signal**, its own upload is the problem: the phone sends a softer picture so that guests
   don't freeze. Move closer to the Wi-Fi router, or to a spot with better mobile signal.
7. With the camera on, the phone shows the picture edge to edge, like its own Camera app (the edges of the phone's
   picture are trimmed to the screen's shape; guests see the whole frame). The buttons fade after a few seconds: tap the
   screen to bring them back. On Android phones and iPads, **Start camera** also hides the browser's bars;
   **Controls → Exit full screen** brings them back. On an iPhone, Safari always keeps its own bar (Apple doesn't let
   web pages hide it).
8. During the event the phone can also do **Be right back**, **End event**, see how many are watching, and delete/pin
   chat messages or post as the host.
9. The **health light** on the phone tells you whether guests are seeing video: **green** = video flowing and guests
   watching smoothly; **amber** = something to keep an eye on (starting, paused, restarting, cloud upload behind,
   one lower quality (720p/480p) behind in the cloud so guests get the others for now, or a third of guests buffering); **red** = guests get no new video (shown once it has lasted 3 seconds, so a brief
   blip doesn't flash red). Tap it for the reason. When a lower quality falls behind, new guests no longer get it;
   a guest already watching it moves to another quality once their picture has stood still for a few seconds
   (their player starts again by itself).

Tips: turn the phone **sideways** before pressing Start camera — guests watch a wide (16:9) picture, so an upright
phone shows as a narrow strip with black sides. If the picture doesn't turn when you rotate the phone, switch off
**rotation lock** (iPhone: Control Center → 🔒 Portrait Orientation Lock off; Android: quick settings → Auto-rotate on).
Use the back camera (**Front / Back** switches), plug it into a charger or power bank, and keep the page open with
the screen on. If the phone loses signal or you switch apps, guests see "We'll be right back" and the stream returns
when the page is open again. **Disconnect phone** on the PC stops the phone at once (pair again to reconnect).

**Controls while filming.** Once the camera is on, the phone shows just the picture. Tap it to bring up the top bar,
then tap **☰ Controls** for everything: Stop camera, Go live, Be right back, End event, Front / Back, Mic, quality,
Music and Chat. The menu closes after Go live, Be right back or End. Tap the picture to close the menu, and tap it
again to hide the bar. The bar hides by itself after a few seconds. Sideways, the menu opens in two columns, so it fits
the screen.

**Phones need a secure address.** Phones only allow the camera on `https://` pages, so set up your domain first
(**Settings → Internet access**). Until then the phone page explains this instead of opening the camera.

**Phone on mobile data?** The phone's video travels over WebRTC to port **8189** (UDP and TCP) on the PC. On the same
Wi-Fi as the PC nothing more is needed; over mobile data the router must forward 8189 to the PC (see the setup guide,
step 5). Front/Back and 720p/1080p switch instantly while live.
Optional: on the phone, "Add to Home Screen" gives the camera page an app icon.

**A second phone as backup camera.** Pair a second phone to the same event (**Pair phone** again, or **⇄ Another
device** on the control page). On it open **☰ Controls** and change **Main camera** to **Backup camera**, then press **Start camera**.
If the main phone stops sending video (Wi-Fi drop, a call, overheating), the backup goes on air within about a second
by itself; guests see a short jump. The main phone goes back on air once it has sent steadily for 30 seconds. The
Studio and both phones say which one is on air. While it waits, the backup sends a lower-quality picture (about
1 Mbps) so it doesn't use up the venue's upload; the moment it goes on air it sends full quality (the picture sharpens
over the first few seconds). Leave only **one** phone on **Main camera**: a second phone set to Main is refused while
the first is sending, and says "Another phone is already the main camera" — set it to Backup.

## Before your first real event (checklist)

1. **The venue's upload is the phone's, not the guests'.** With the Studio PC on Azure and cloud delivery on, guests
   download from Cloudflare, so their number doesn't depend on any upload at the venue. What the venue must carry is
   the phone's own video to the Azure PC: about 3 Mbps at 720p and up to 6 Mbps at 1080p, plus about 1 Mbps for a
   backup phone. Run a speed test on the phone at the venue (on the Wi-Fi or mobile data you'll use): the **upload**
   should be at least twice that. The phone's pre-flight check (before Go live) measures it too.
2. **Only if EventStudio runs on your own PC at home or the venue** (not the Azure PC): every guest without cloud
   delivery gets their own copy from that PC (about 2.5 Mbps each at 720p; divide its upload by 2.5 and keep 20%
   spare), and Settings → Internet access checks that the PC isn't behind CGNAT.
3. **Test with the real phone** (iPhone/Android): pair, turn it sideways and back, press the buttons sideways, lock and
   unlock it once.
4. **Dress rehearsal on mobile data:** phone on 4G/5G (Wi-Fi off), two or three guests on other networks, at least
   30 minutes. Afterwards look at the log (Settings → Open logs folder) for "video connection closed by the phone" and
   "Self-healing" lines — each one says why.

## Run everything from your phone (control page)

Open `https://livesetup.pureheartevents.com.au` on your phone (add it to the Home Screen) and sign in with the control PIN
(set in EventStudio → Settings → Control page). **New here?** Tap **?** at the top (or **Guided tour** on the Studio
tab) for a step-by-step tour that follows the PC as it is right now: Turn on, wait for Ready, make the event, share the
link, start the camera, and turn off after. It opens by itself the first time on a device. Two tabs at the bottom:

**Studio**
- **Turn on** starts the Azure Studio PC. The page walks through Off → Turning on → Studio starting → Ready.
- Three checks: **Azure PC** (on/off), **EventStudio** ("Open and running" with its version), **On air** (what is live).
- **Turn off** when you're done (it releases the PC, so it costs nothing). If an event is live it asks first.

**Events** (once EventStudio shows Ready)
1. **＋ New event**: title, type, hours, start, optional guest PIN.
2. Each event shows its guest link (tap to copy) and PIN.
   - **Share link** opens the phone's share sheet (WhatsApp, Messages…).
   - **✱ PIN** changes, adds or removes the guest PIN; guests who already opened the page must enter the new one.
3. **Use this phone as the camera** opens the camera page for that event (tap **Use this phone**), then
   **Start camera** and **Go live**. **‹ Control** goes back to the control page.
4. **⇄ Another device** shows a one-time camera link and QR code (10 minutes) for a second phone or tablet.

Editing or deleting events, moderation settings and recordings stay on the PC. Guests still watch on
live.pureheartevents.com.au, and the camera page is there too: the video goes straight from the phone to the PC.

## Let guests watch from anywhere (one-time setup)

You need: a domain name you control, ports 80 and 443 forwarded to this PC, and a public (not shared/CGNAT) internet
address from your NBN provider. The setup wizard walks through this; you can redo it from **Settings → Run setup again**.

1. **Domain:** at your domain provider, create an **A record** (e.g. `live.pureheartevents.com.au`) pointing to your
   internet address (shown under Settings → Run network checks → "Internet address").
2. **Settings → Internet access:** enter the domain (and an email for certificate notices) → **Save settings**.
3. **1. Run network checks** — EventStudio asks the router to forward ports 80 and 443. If the router doesn't allow
   that, follow the "Set up port forwarding by hand" steps. If you see **CGNAT**, call your provider and ask for a
   public IPv4 address.
4. **2. Allow through firewall** — Windows asks for permission; choose **Yes**.
5. **3. Get certificate now** — the first time, tick "Use Let's Encrypt test certificates", get one, check the phone
   test works, then untick it and get the real certificate. Certificates renew by themselves.
6. **4. Phone test** — turn Wi-Fi **off** on your phone, scan the code. ✅ means guests anywhere can watch.

From then on, every event link starts with `https://your-domain/…`.

## Cloud delivery: more guests than your upload allows (optional)

Without it, every guest downloads their own copy from your PC, so your upload speed limits the audience (about
11 guests at 720p on a 40 Mbps upload). With cloud delivery the PC uploads **one** copy to Cloudflare R2 and guests
download from there — any number of guests, about 3 Mbps upload at 720p, about 1 second more delay.

1. **Settings → Cloud delivery (Cloudflare R2)**: tick **Guests download the video from the cloud**.
2. Fill in the two addresses and the upload key (already set up for Pure Heart Events):
   - Upload address: `https://eventstudio-upload.eventspureheart.workers.dev`
   - Media address: `https://live-media.pureheartevents.com.au`
   - Upload key: from the file you were given (keep it private — anyone with it can upload to the bucket).
3. Press **Test connection** (should say ✅), then **Save settings**. It applies from the next **Go Live**.

While live, the Studio shows "☁️ Guests watch from the cloud" with the last upload time. If it shows "🖥️ Guests
watch from this PC" instead, the message says why (most often: the box isn't ticked, or Save wasn't pressed). If uploads fail for more than
about 12 seconds it shows a warning and guests switch to watching from the PC by themselves; when uploads work again
they switch back to the cloud. Chat, reactions and the event page come from the PC, or from the guest site (below). If it adds "Lower qualities not available yet",
the list of qualities couldn't be uploaded yet: guests still watch, but only in the phone's own quality until it
goes up (it keeps trying).

While live, guests can rewind up to 10 minutes; after **End event** the whole event is available as the replay.

Event video in the cloud is deleted after 7 days, or when you delete the event in EventStudio (Cloudflare may keep
already-watched pieces up to a day). The recording on the PC is the one to keep. The guest link and PIN
protect the cloud copy too: each event's video sits at a long random address that only a guest who passed the link
and PIN check is given.

Cost: free for normal use. Cloudflare's free tier covers about 10 million guest downloads a month (a 3-hour event with
200 guests is about 2.2 million). If you go beyond that, it is $0.36 per million.

## Guest site: guest pages that work while the PC is off (optional)

With the guest site, guests' pages, links, PINs, chat, reactions and the viewer count run on Cloudflare instead of
this PC. Guests can open their link, see the countdown and add the event to their calendar while the PC is off, and
the page doesn't go down if the PC restarts. The video still comes from the cloud copy (above) or from this PC, so
**live video still needs the PC on**, and a replay older than the cloud's 7 days plays only while the PC is on.

1. **Settings → Cloud delivery → Guest site address**: `https://watch.pureheartevents.com.au`.
2. Press **Test guest site** (should say ✅; it uses the upload key above), then **Save settings**.
3. New links and invites now start with the guest site's address. Links sent before still work while this PC is on
   (the PC sends guests to the guest site).

Chat, moderation, the viewer count, the phone's health light and the event report work in the Studio as before; the
PC reads them from the guest site every 2 seconds while the event is on (and for 15 minutes after). If the PC can't
reach the guest site, the log says so and it keeps trying; guests' chat keeps working there meanwhile.

To go back, empty the address and save: links point to this PC again (links sent with the guest site's address then
stop working).

## Create an event and send the invite

1. **Events** tab → **＋ New event**. Enter the title, date, start time (24-hour, e.g. 18:30) and a message for guests → **Save**.
2. A private link and QR code appear on the right. Optional: type a 4–8 digit **PIN** → **Set PIN**; **Choose image…** for a cover.
3. **Copy invite** and paste it into WhatsApp/SMS/email to your client. **New link…** makes the old link stop working at once.

## Go live and end

1. Select the event → **● Go live with this event** (or pick it on the **Studio** tab).
2. Choose the camera and microphone, quality **Normal**, press **● Go Live**. Guests' pages switch from the countdown to the video by themselves.
3. Press **■ End Event** when finished. Guests' pages switch to the replay by themselves. The full-quality recording is saved and
   finalised in the background — **Events** tab → the event → **Open recordings folder**.
4. If EventStudio was closed or crashed while live, it opens on **Studio** with **▶ Resume stream** — guests keep their page and reconnect.

## During the event: chat, pause, viewers

- The **Studio** shows how many guests are watching (and how many are buffering right now, e.g. "38 watching,
  2 buffering") and the chat on the right. Guests' pages report how their playback went (time to the first picture,
  stalls, cloud or PC — no personal data); the log gets one summary line a minute and one for the whole event.
  - **Delete** removes a message for everyone; **Mute** stops that guest posting (they can still watch); **Pin** keeps a
    message at the top of everyone's chat.
  - **Post as host** — your message is highlighted for guests.
  - **Chat on** / **Slow mode** take effect immediately.
- **⏸ Be right back** shows guests a "We'll be right back" screen (the camera keeps recording). Press **▶ Back live** to remove it.
- Set a **viewer limit** on the event if your upload speed is limited (the editor suggests one). Extra guests see
  "at capacity" and get in automatically when someone leaves.
- Words to hide in chat and your **logo** for the guest page footer are in **Settings → Branding and chat**.

## After the event

Events → the event → **Report and exports…** shows viewers, watch time, chat and interruptions. **Export** saves
`report.csv`, `report.html` (open → Print → "Microsoft Print to PDF" for a PDF), `chat.txt` and `chat.csv` for the client.

## If something goes wrong during an event

- **The stream stops by itself** (camera cable knocked, FFmpeg crash): EventStudio restarts it automatically within
  seconds. A yellow banner says what's happening. If the camera was unplugged, plug it back in — guests see
  "We'll be right back" meanwhile and the video returns by itself.
- **The laptop crashes or loses power:** start EventStudio again — the event continues automatically.
- **Yellow warnings** at the top of the Studio: low disk space, battery, Windows Update. Each says what to do. Below 2 GB
  free, the full-quality recording stops so the live stream can continue — free up space.
- **The Azure PC is off or not answering:** open the control page (`livesetup.pureheartevents.com.au`) → **Studio**.
  If it says Off, press **Turn on**; it walks through Turning on → Studio starting → Ready (a few minutes). EventStudio
  starts with Windows and continues a live event by itself. Guests on the guest site keep their page (and chat) while
  the PC is down; the video comes back when it does. The PC never turns itself off while an event is live, paused, or
  starting within 2 hours.
- **Cloud uploads fail** (Studio shows a warning about the cloud upload): after about 12 seconds guests are moved to
  watch from the PC by themselves, and back to the cloud when uploads work again. Nothing to do unless it lasts; the
  log says why.
- **The main phone drops:** with a backup phone the backup goes on air by itself within about a second (see "A
  second phone as backup camera" above). Without one, guests see "We'll be right back" until the phone's page is open
  and sending again.
- **A phone says "Another phone is already the main camera":** two phones are set to Main. On the one that should be
  the backup, open **☰ Controls** and change **Main camera** to **Backup camera**.
- **Guest site problem** (guests' links on `watch.pureheartevents.com.au` don't open, or the log says the PC can't
  reach the guest site): guests already watching keep watching the video. The guest site runs on Cloudflare, not on
  the PC, so restarting EventStudio doesn't help; check Cloudflare's status page. As a last resort, empty **Settings →
  Cloud delivery → Guest site address** and send guests new links (they then open on the PC; links with the guest
  site's address don't work while it's down).

## Backups and support

Settings → **Backup and support**: **Back up now…** (keep the file on a USB drive), **Restore from backup…** (EventStudio
closes; open it again to finish), **Create diagnostics bundle…** (send it to your support person — it has no passwords
or guest details).

## Self-test without a camera

Run `EventStudio.exe --self-test` (add `--self-test-end-after=60` to end automatically). It creates a "Self-test" event,
goes live with a test pattern and writes the guest link to `selftest.json` in the data folder.

## First real-hardware test (please do this when you have a Windows PC)

1. Install/run EventStudio. If Windows Firewall asks, tick **Private networks** → **Allow**.
2. Create a test event, go live with your real camera/dongle, open the link on a phone **on the same Wi-Fi**.
3. Clap in front of the camera and compare: delay should be ≤ 15 s. End the event; the phone should switch to the replay.
4. Open the recording in VLC and Windows Media Player.

## Real-hardware checklist (AT-M0 / AT-M1 — please report results)

| # | Check | Result |
|---|---|---|
| 1 | USB webcam appears in the camera list | |
| 1 | HDMI capture dongle appears in the camera list | |
| 2 | Phone on same Wi-Fi plays within 10 s of pressing Go Live | |
| – | Phone switches countdown → live → replay without refreshing | |
| 2 | Delay camera → phone ≤ 15 s | |
| – | "Encoder:" in the status bar shows the expected GPU (NVIDIA / Intel / AMD) | |
| – | Master MP4 plays in VLC and Windows Media Player | |
| – | Preview and sound meters move in the app | |

If something fails, send the newest file from `%ProgramData%\EventStudio\logs\`.

## Updates: EventStudio updates itself (0.23.0 and later)

EventStudio checks for a new version when it starts and every hour after. When one is available:

- **By itself:** in the first 15 minutes after EventStudio starts (so right after you turn the PC on from the control
  page), when nothing is live, no phone camera is connected and no event starts within 2 hours. EventStudio closes and
  opens again about a minute later. Turn this off in **Settings → Updates → Update by itself**.
- **Update now:** on the control page's Studio tab (it shows "EventStudio x.y.z is available") or in **Settings →
  Updates**. It works any time except while an event is live or a phone camera is connected. Wait for the Studio to
  show Ready again (a few minutes, the download is about 180 MB).

Settings → Updates also shows the result of the last update ("Updated from 0.23.0 to 0.24.0", or why it was refused).
EventStudio only installs a release signed with the same "EventStudio Live" certificate as the copy on the PC, and
never an older one.

### Set up the permanent signing certificate (once, about 5 minutes)

Self-update only works when every release is signed with the same certificate. Until the two GitHub secrets below are
set, each release is signed with a throwaway certificate, and EventStudio refuses those updates ("signed with a different
certificate").

1. On any Windows PC, in PowerShell, from a copy of the repository:
   `powershell -ExecutionPolicy Bypass -File tools\signing\new-signing-cert.ps1` (valid 10 years; add `-Years 2` for
   2 years, but then every PC must be updated by hand once when it is replaced).
2. In GitHub: the repository → **Settings → Secrets and variables → Actions → New repository secret**:
   `SIGNING_CERT_PFX` = the contents of `EventStudio-Live.pfx.base64.txt`, `SIGNING_CERT_PASSWORD` = the password the
   script printed. Keep the `.pfx` and the password somewhere safe (a password manager) and delete the text file.
3. Make the next release (merge to main). **Install that release by hand once** on the PC (as administrator, for all
   users). From then on it updates itself.

A certificate from Cloudflare can't be used: those are for websites (HTTPS), not for signing programs.

## Trust the EventStudio Live signature (optional, once per PC)

Each release page also has **EventStudio-Live.cer**. On a PC where you install EventStudio, download it next to the
installer, open PowerShell **as administrator** in that folder and run:

```powershell
Import-Certificate EventStudio-Live.cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher
Import-Certificate EventStudio-Live.cer -CertStoreLocation Cert:\LocalMachine\Root
```

Windows then shows the publisher as **EventStudio Live** (verified) on that PC. Only trust a certificate you downloaded
from your own release page. Other PCs still see SmartScreen until a purchased code-signing certificate is used.

## Troubleshooting

| Problem | What to do |
|---|---|
| Camera not listed | Unplug/replug, press Refresh. Close Camera app, Teams, Zoom, OBS (only one app can use a camera). |
| "Could not start the stream" | Same as above; try 720p or another frame rate; check the log file. |
| Phone can't open the link | Phone must be on the same Wi-Fi (not 4G). Allow the app in Windows Firewall for private networks; set the Wi-Fi network profile to *Private*. |
| Black video from a laptop/Blu-ray HDMI source | HDCP-protected sources can't be captured (risk R6). Cameras are fine. |
