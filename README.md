# EventStudio

Self-hosted live streaming for private celebrations and business events — one Windows app that captures the
camera, encodes, serves the guest web pages (HLS), chat and replays from your own PC. No subscriptions, no
third-party streaming services.

Full requirements & design: [docs/EventStudio-Requirements-and-Design.md](docs/EventStudio-Requirements-and-Design.md)

**Setting up:** [complete setup guide](docs/SETUP-GUIDE.md) (install, domain, router, phone camera).

Phone as camera via a web page: [design](docs/proposals/phone-camera.md) · [how to use](docs/OPERATOR-GUIDE.md).

## Status

| Milestone | Scope | Status |
|---|---|---|
| **M0 — Technical spike** | WPF shell, device enumeration, FFmpeg capture → HLS, Kestrel serving it, preview | Done — verified on a Windows runner (virtual camera); real camera/GPU/phone test pending |
| **M1a — Events & guest page** | Events, private links/PIN/QR/invite, guest page states, protected media, Go Live/End, replay | Done — verified on a Windows runner |
| **M1b — Internet access** | HTTPS (Let's Encrypt), firewall, UPnP/CGNAT/reachability, setup wizard, settings | Done — needs the owner's domain for a real Let's Encrypt test |
| **M2 — Engagement** | Chat + moderation, viewer count/cap, pause overlay, reactions, .ics, branding, reports | Done — verified on a Windows runner |
| **M3 — Hardening** | Self-healing FFmpeg, device reconnect, disk/power/update warnings, retention, backup/restore, installer | Done (4-hour soak test deferred) |
| M4 — Venue → Home Base | Pairing, SRT relay, control API, master upload | Next |
| M2 — Engagement | Chat, moderation, viewer cap… | Not started |
| M3 — Hardening | Self-healing, installer, soak test… | Not started |
| M4 — Venue → Home Base | Pairing, SRT relay… | Not started |

## Repository layout (§10.2)

```text
EventStudio.sln
src/
  EventStudio.App       WPF desktop app (Studio screen)            net10.0-windows
  EventStudio.Core      Domain models, presets, state machine, settings
  EventStudio.Media     Device discovery, encoder probe, pipeline builder, FFmpeg process mgmt
  EventStudio.Web       Kestrel host: guest pages + HLS media endpoints
  EventStudio.Data      EF Core + SQLite, EventService (events, links, PINs, QR, invite)
  EventStudio.Network   ACME (Let's Encrypt) client + certificates, UPnP, CGNAT/DNS checks
web/                    Guest page assets (hls.js bundled locally)
tools/ffmpeg/           get-ffmpeg.ps1 (binaries are not committed)
tests/                  xUnit v3 tests (Core, Media incl. real-FFmpeg integration, Web)
docs/                   Requirements, DECISIONS.md, CHANGELOG.md, OPERATOR-GUIDE.md, proposals/
```

## Testing without a Windows PC

`.github/workflows/windows-e2e.yml` runs on every push on a GitHub-hosted Windows machine: real Windows FFmpeg, a virtual
DirectShow camera, the published app in `--self-test` mode, playback of the private link in Microsoft Edge, and the
live → replay switch. Screenshots, logs and metrics are pushed to the **`e2e-evidence`** branch
(`summary-*.json`, `player-*/player-result.json`, `app-*.png`).

## Build & run (Windows 10/11 x64)

Prerequisites: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), PowerShell.

```powershell
pwsh tools\ffmpeg\get-ffmpeg.ps1          # one-off: fetch FFmpeg into tools\ffmpeg
dotnet build EventStudio.sln
dotnet test --solution EventStudio.sln
dotnet run --project src\EventStudio.App
```

The first time Windows asks, allow EventStudio through the firewall on **private networks** (needed so a phone on
your Wi-Fi can reach port 8080). See [docs/OPERATOR-GUIDE.md](docs/OPERATOR-GUIDE.md) for the M0 test procedure.

Set `EVENTSTUDIO_DATA=C:\some\folder` to use a scratch data folder instead of `%ProgramData%\EventStudio`.

On Linux/macOS everything except running the WPF app builds and tests (the FFmpeg integration tests need
`ffmpeg` on PATH).

## Install

Download **EventStudio-Setup** from the latest GitHub Release (Releases page) and run it. Windows SmartScreen may warn
because the installer is self-signed ("EventStudio Live"): **More info → Run anyway**. Upgrading = run a newer setup; your events stay.
Uninstalling keeps events and recordings unless you choose to delete them.

Build it yourself: install [Inno Setup 6](https://jrsoftware.org/isinfo.php), publish (below), then
`iscc /DAppVersion=0.5.0 /DPublishDir=..\publish installer\EventStudio.iss`.

## Publish

```powershell
dotnet publish src\EventStudio.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false
```
