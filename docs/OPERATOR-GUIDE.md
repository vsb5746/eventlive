# Operator guide

> Full guide is written in M1–M3. Until M1b (internet access), guest links work on the **same Wi-Fi** only.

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

## Troubleshooting

| Problem | What to do |
|---|---|
| Camera not listed | Unplug/replug, press Refresh. Close Camera app, Teams, Zoom, OBS (only one app can use a camera). |
| "Could not start the stream" | Same as above; try 720p or another frame rate; check the log file. |
| Phone can't open the link | Phone must be on the same Wi-Fi (not 4G). Allow the app in Windows Firewall for private networks; set the Wi-Fi network profile to *Private*. |
| Black video from a laptop/Blu-ray HDMI source | HDCP-protected sources can't be captured (risk R6). Cameras are fine. |
