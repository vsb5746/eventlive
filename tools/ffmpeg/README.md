# Bundled FFmpeg

`ffmpeg.exe` / `ffprobe.exe` are **not committed**. Fetch them with:

```powershell
pwsh tools\ffmpeg\get-ffmpeg.ps1
```

The build copies them to `ffmpeg\` next to `EventStudio.exe`. At runtime the app looks for FFmpeg in:
`settings.json → FfmpegPath`, then `<app>\ffmpeg\`, then `tools\ffmpeg\` (dev), then `PATH`.

Required features (check with `ffmpeg -hide_banner -encoders` / `-protocols`): `h264_nvenc`, `h264_qsv`,
`h264_amf`, `libx264`, `aac`, `mjpeg`, `dshow` input, `srt` protocol (Mode B).

**Pinned (SEC-10, D-106):** `SOURCE.txt` (URL + version) and `SHA256` (archive hash) are committed; the script
downloads exactly that build and refuses any other. Linux (development, CI tests) uses `get-ffmpeg.sh`, the same
build's linux64 archive.

To update: pick a newer BtbN **month-end** release (`autobuild-YYYY-MM-<last day>-…`; daily builds are deleted after a
while), put its win64 GPL archive URL + SHA-256 in `SOURCE.txt`/`SHA256` and its linux64 GPL archive in
`get-ffmpeg.sh`, then run the Media tests with it on PATH.
