# Bundled FFmpeg

`ffmpeg.exe` / `ffprobe.exe` are **not committed**. Fetch them with:

```powershell
pwsh tools\ffmpeg\get-ffmpeg.ps1
```

The build copies them to `ffmpeg\` next to `EventStudio.exe`. At runtime the app looks for FFmpeg in:
`settings.json → FfmpegPath`, then `<app>\ffmpeg\`, then `tools\ffmpeg\` (dev), then `PATH`.

Required features (check with `ffmpeg -hide_banner -encoders` / `-protocols`): `h264_nvenc`, `h264_qsv`,
`h264_amf`, `libx264`, `aac`, `mjpeg`, `dshow` input, `srt` protocol (Mode B).

`SOURCE.txt` (URL + version) and `SHA256` (archive + exe hashes) are written the first time and must be committed (SEC-10).
