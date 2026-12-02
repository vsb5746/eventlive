# Bundled MediaMTX (phone camera WebRTC relay, D-050)

`mediamtx.exe` is **not committed**. Fetch the pinned, hash-checked release with:

```powershell
pwsh tools\mediamtx\get-mediamtx.ps1
```

On Linux (development, CI tests): `tools/mediamtx/get-mediamtx.sh`.

The build copies it to `mediamtx\` next to `EventStudio.exe`. At runtime the app looks in `<app>\mediamtx\`, then
`tools\mediamtx\` (dev), then `PATH`. EventStudio writes MediaMTX's configuration itself at every start
(`%ProgramData%\EventStudio\mediamtx\mediamtx.yml`): only the WebRTC media port (8189 UDP/TCP) listens beyond the PC.

Pinned: v1.21.4 (MIT licence). v1.22.0 crashed on WebRTC input in our tests — re-run
`tests/EventStudio.Media.Tests/PhonePipelineTests.cs` before moving to a newer release.
