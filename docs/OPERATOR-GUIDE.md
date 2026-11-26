# Operator guide

> Full guide is written in M1–M3. This section covers the **M0 spike test** (AT-M0).

## M0 test: stream to a phone on the same Wi-Fi

1. Build and start the app (see README), or run the published `EventStudio.exe`.
2. If Windows Firewall asks, tick **Private networks** and click **Allow**.
3. Choose **Video source**:
   - *Camera / capture dongle* → pick your webcam or HDMI dongle and the microphone. Press **Refresh** after plugging in.
   - *Test pattern* → no camera needed.
4. Leave **1080p / 25 fps** and **Normal (720p)** unless you are testing something specific.
5. Press **● Go Live**. Within a few seconds the preview, L/R sound meters and stats appear.
6. On a phone connected to the **same Wi-Fi**, open the link shown under "Watch on a phone" (e.g. `http://192.168.1.20:8080/`).
   Video should start within ~10 s, muted — tap **Tap to unmute**.
7. Clap in front of the camera and compare: delay should be **≤ 15 s**.
8. Press **■ End**. The recording is in the data folder: `events\spike\master\master_*.mp4` — open it in VLC.

## AT-M0 checklist (please report results)

| # | Check | Result |
|---|---|---|
| 1 | USB webcam appears in the camera list | |
| 1 | HDMI capture dongle appears in the camera list | |
| 2 | Phone on same Wi-Fi plays within 10 s of pressing Go Live | |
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
