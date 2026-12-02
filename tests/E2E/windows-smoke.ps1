<#
.SYNOPSIS
  Windows end-to-end test of the real desktop app (stand-in for AT-M0/AT-M1 without a test PC).

  1. Starts EventStudio.exe --self-test[=camera] --self-test-end-after=N with a scratch data folder.
     The app creates an event, goes live and writes selftest.json with the event's private link.
  2. Checks the access rules from outside: wrong token / no cookie / media without cookie → 404 (AT-M1 #1–2).
  3. Opens the private link in Microsoft Edge (Playwright): plays live, measures first frame + delay,
     then waits for the app to end the event and checks the open page switches to the replay by itself (AT-M1 #3).
  4. Screenshots the app (Studio while live, Events after) and the guest page (live, replay).
  5. Checks the master recording was finalised (FR-REC-02).
#>
param(
    [Parameter(Mandatory)] [string]$AppDir,
    [Parameter(Mandatory)] [string]$OutDir,
    [ValidateSet("pattern", "camera")] [string]$Source = "pattern",
    [int]$Port = 8080,
    [int]$EndAfterSeconds = 45
)
$ErrorActionPreference = "Stop"
$AppDir = (Resolve-Path $AppDir).Path
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$data = Join-Path $env:RUNNER_TEMP "es-data-$Source"
if (Test-Path $data) { Remove-Item -Recurse -Force $data }
$env:EVENTSTUDIO_DATA = $data
$failures = @()
$summary = [ordered]@{ source = $Source }

function Save-Screenshot([string]$path) {
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
}

function Get-Status([string]$url) {
    # curl.exe reports redirects as-is (Invoke-WebRequest throws on a 302 when redirects are disabled).
    # 0 = no answer at all: on the 2-core runner at ~99% CPU while live the first request can take >5 s (D-053), so
    # try again; any real answer (404, 302, 200, …) is returned at once and judged by the caller.
    for ($try = 1; $try -le 3; $try++) {
        $code = [int](& curl.exe -s -o NUL -w "%{http_code}" --max-time 15 $url)
        if ($code -ne 0) { return $code }
        Start-Sleep -Seconds 2
    }
    return 0
}

$sourceArg = if ($Source -eq "camera") { "--self-test=camera" } else { "--self-test" }
$sw = [Diagnostics.Stopwatch]::StartNew()
$app = Start-Process -FilePath (Join-Path $AppDir "EventStudio.exe") -ArgumentList $sourceArg, "--self-test-end-after=$EndAfterSeconds" -PassThru
Write-Host "Started EventStudio (pid $($app.Id)) with $sourceArg"

$selftestFile = Join-Path $data "selftest.json"
for ($i = 0; $i -lt 90 -and -not (Test-Path $selftestFile); $i++) { Start-Sleep -Milliseconds 500 }
$summary.liveAfterMs = $sw.ElapsedMilliseconds
if (-not (Test-Path $selftestFile)) {
    $failures += "app did not go live (no selftest.json)"
} else {
    $st = Get-Content $selftestFile | ConvertFrom-Json
    $summary.selftest = $st
    if (-not $st.live) { $failures += "self-test did not go live: $($st.error)" }

    # Access rules from outside (AT-M1 #1–2).
    $base = "http://localhost:$Port"
    $checks = [ordered]@{
        "slug without token" = "$base/e/$($st.slug)"
        "wrong token"        = "$base/e/$($st.slug)-AAAAAAAAAAAAAAAAAAAAAA"
        "media without cookie" = "$base/media/$($st.eventId.Replace('-', ''))/live/index.m3u8"
        "root"               = "$base/"
    }
    $summary.accessChecks = [ordered]@{}
    foreach ($k in $checks.Keys) {
        $code = Get-Status $checks[$k]
        $summary.accessChecks[$k] = $code
        if ($code -ne 404) { $failures += "$k returned $code (expected 404)" }
    }
    $summary.accessChecks["private link"] = Get-Status $st.localGuestUrl
    if ($summary.accessChecks["private link"] -ne 302) { $failures += "private link returned $($summary.accessChecks['private link']) (expected 302)" }

    Start-Sleep -Seconds 3
    Save-Screenshot (Join-Path $OutDir "app-$Source-live.png")

    # CPU while live: whole machine + main processes (is the UI competing with the encoder?)
    $cores = [Environment]::ProcessorCount
    $before = @{}; Get-Process EventStudio, ffmpeg, msedge -ErrorAction SilentlyContinue | ForEach-Object { $before[$_.Id] = $_.TotalProcessorTime.TotalSeconds }
    $total = (Get-Counter '\Processor(_Total)\% Processor Time' -SampleInterval 5 -MaxSamples 1).CounterSamples[0].CookedValue
    $cpu = [ordered]@{ machinePercent = [math]::Round($total, 1); cores = $cores }
    Get-Process EventStudio, ffmpeg, msedge -ErrorAction SilentlyContinue | Group-Object ProcessName | ForEach-Object {
        $secs = ($_.Group | ForEach-Object { if ($before.ContainsKey($_.Id)) { $_.TotalProcessorTime.TotalSeconds - $before[$_.Id] } else { 0 } } | Measure-Object -Sum).Sum
        $cpu[$_.Name] = [math]::Round(100 * $secs / 5 / $cores, 1)   # % of the whole machine over ~5 s
    }
    $summary.cpuWhileLive = $cpu
    Write-Host "CPU while live: $($cpu | ConvertTo-Json -Compress)"

    # Real browser: live playback, then automatic switch to replay.
    $playerOut = Join-Path $OutDir "player-$Source"
    New-Item -ItemType Directory -Force -Path $playerOut | Out-Null
    Push-Location $PSScriptRoot
    node play.mjs $st.localGuestUrl $playerOut msedge --expect-replay
    $playOk = $LASTEXITCODE -eq 0
    Pop-Location
    if (-not $playOk) { $failures += "browser check failed (see player-result.json)" }

    $ended = Join-Path $data "selftest-ended.json"
    for ($i = 0; $i -lt 60 -and -not (Test-Path $ended); $i++) { Start-Sleep -Milliseconds 500 }
    Start-Sleep -Seconds 2
    Save-Screenshot (Join-Path $OutDir "app-$Source-events.png")
    $settingsShown = Join-Path $data "selftest-settings.json"
    for ($i = 0; $i -lt 30 -and -not (Test-Path $settingsShown); $i++) { Start-Sleep -Milliseconds 500 }
    Start-Sleep -Seconds 2
    Save-Screenshot (Join-Path $OutDir "app-$Source-settings.png")

    # M2 exports (FR-EVT-09, FR-MOD-05): report with viewers + chat, chat transcript with the guest's message.
    $exports = Join-Path $data "events\$($st.eventId.Replace('-', ''))\exports"
    for ($i = 0; $i -lt 30 -and -not (Test-Path (Join-Path $exports "report.csv")); $i++) { Start-Sleep -Milliseconds 500 }
    if (Test-Path (Join-Path $exports "report.csv")) {
        $report = Get-Content (Join-Path $exports "report.csv") -Raw
        $summary.reportCsv = $report
        if ($report -notmatch '"Peak viewers","[1-9]') { $failures += "report shows no peak viewers" }
        if ($report -notmatch '"Chat messages","([2-9]|\d\d)') { $failures += "report shows fewer than 2 chat messages" }
        $chatTxt = Get-Content (Join-Path $exports "chat.txt") -Raw -ErrorAction SilentlyContinue
        if ($chatTxt -notmatch 'Hello from the E2E test') { $failures += "chat export is missing the guest message" }
        Copy-Item (Join-Path $exports "*") $OutDir -ErrorAction SilentlyContinue
    } else {
        $failures += "no report.csv exported"
    }

    # Master finalised (FR-REC-02): no leftovers, playable, index (moov) at the start.
    $masterDir = Join-Path $data "events\$($st.eventId.Replace('-', ''))\master"
    for ($i = 0; $i -lt 60 -and (Get-ChildItem $masterDir -Filter "*.finalising.mp4" -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
    $master = Get-ChildItem $masterDir -Filter "master_*.mp4" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($master) {
        $ffprobe = Join-Path $AppDir "ffmpeg\ffprobe.exe"
        $summary.masterBytes = $master.Length
        $summary.masterDurationSec = & $ffprobe -v error -show_entries format=duration -of csv=p=0 $master.FullName
        $head = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($master.FullName), 0, [Math]::Min(65536, $master.Length))
        $summary.masterFaststart = $head.IndexOf("moov") -ge 0 -and ($head.IndexOf("mdat") -lt 0 -or $head.IndexOf("moov") -lt $head.IndexOf("mdat"))
        if (-not $summary.masterFaststart) { $failures += "master not finalised with faststart" }
    } else {
        $failures += "no master recording found"
    }
}

$summary.appStillRunning = -not $app.HasExited
Stop-Process -Id $app.Id -Force -ErrorAction SilentlyContinue
Get-Process ffmpeg -ErrorAction SilentlyContinue | Stop-Process -Force

Copy-Item -Recurse -Force (Join-Path $data "logs") (Join-Path $OutDir "logs-$Source") -ErrorAction SilentlyContinue
Get-ChildItem (Join-Path $data "events") -Recurse -Filter "index.m3u8" -ErrorAction SilentlyContinue | Select-Object -First 1 |
    Copy-Item -Destination (Join-Path $OutDir "index-$Source.m3u8") -ErrorAction SilentlyContinue
$summary.failures = $failures
$summary | ConvertTo-Json -Depth 5 | Tee-Object -FilePath (Join-Path $OutDir "summary-$Source.json")

if ($failures.Count -gt 0) { Write-Error ("Smoke test failed: " + ($failures -join "; ")) }
