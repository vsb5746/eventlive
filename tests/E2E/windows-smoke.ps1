<#
.SYNOPSIS
  Windows end-to-end smoke test of the real desktop app (stand-in for AT-M0 when no test PC is available).

  1. Starts EventStudio.exe --self-test[=camera] with a scratch data folder.
  2. Waits for the web server and the first HLS segments.
  3. Screenshots the desktop (app window with preview/meters/stats).
  4. Plays the stream in Microsoft Edge via Playwright and measures first-frame time and delay.
  5. Kills the app + FFmpeg abruptly and checks the master MP4 is still playable (FR-REC-01 / AT-M1 #5).
#>
param(
    [Parameter(Mandatory)] [string]$AppDir,
    [Parameter(Mandatory)] [string]$OutDir,
    [ValidateSet("pattern", "camera")] [string]$Source = "pattern",
    [int]$Port = 8080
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

$arg = if ($Source -eq "camera") { "--self-test=camera" } else { "--self-test" }
$sw = [Diagnostics.Stopwatch]::StartNew()
$app = Start-Process -FilePath (Join-Path $AppDir "EventStudio.exe") -ArgumentList $arg -PassThru
Write-Host "Started EventStudio (pid $($app.Id)) with $arg"

# Web server up?
$up = $false
for ($i = 0; $i -lt 60 -and -not $up; $i++) {
    try { $up = (Invoke-WebRequest -UseBasicParsing "http://localhost:$Port/healthz" -TimeoutSec 2).StatusCode -eq 200 } catch { Start-Sleep -Milliseconds 500 }
}
$summary.webServerUpMs = $sw.ElapsedMilliseconds
if (-not $up) { $failures += "web server did not answer on port $Port" }

# First segments written?
$playlist = Join-Path $data "events\spike\live\index.m3u8"
for ($i = 0; $i -lt 60 -and -not ((Test-Path $playlist) -and (Select-String -Path $playlist -Pattern "seg_00001.ts" -Quiet)); $i++) { Start-Sleep -Milliseconds 500 }
$summary.firstSegmentsMs = $sw.ElapsedMilliseconds
if (-not (Test-Path $playlist)) { $failures += "no HLS playlist was written" }

Start-Sleep -Seconds 4
Save-Screenshot (Join-Path $OutDir "app-$Source.png")

# Real browser playback.
$playerOut = Join-Path $OutDir "player-$Source"
New-Item -ItemType Directory -Force -Path $playerOut | Out-Null
Push-Location $PSScriptRoot
node play.mjs "http://localhost:$Port/" $playerOut msedge
$playOk = $LASTEXITCODE -eq 0
Pop-Location
if (-not $playOk) { $failures += "browser playback failed (see player-result.json)" }
Save-Screenshot (Join-Path $OutDir "app-$Source-after.png")

# Crash test: kill everything, master must remain playable.
$summary.appStillRunning = -not $app.HasExited
Stop-Process -Id $app.Id -Force -ErrorAction SilentlyContinue
Get-Process ffmpeg -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1
$master = Get-ChildItem (Join-Path $data "events\spike\master") -Filter "master_*.mp4" -ErrorAction SilentlyContinue | Select-Object -First 1
if ($master) {
    $ffprobe = Join-Path $AppDir "ffmpeg\ffprobe.exe"
    $dur = & $ffprobe -v error -show_entries format=duration -of csv=p=0 $master.FullName
    $summary.masterBytes = $master.Length
    $summary.masterDurationSec = $dur
    if (-not $dur -or [double]$dur -lt 5) { $failures += "master MP4 not playable after kill (duration '$dur')" }
} else {
    $failures += "no master recording found"
}

# Collect evidence.
Copy-Item -Recurse -Force (Join-Path $data "logs") (Join-Path $OutDir "logs-$Source") -ErrorAction SilentlyContinue
Copy-Item -Force $playlist (Join-Path $OutDir "index-$Source.m3u8") -ErrorAction SilentlyContinue
$summary.failures = $failures
$summary | ConvertTo-Json | Tee-Object -FilePath (Join-Path $OutDir "summary-$Source.json")

Get-Content (Join-Path $playerOut "player-result.json") -ErrorAction SilentlyContinue | Write-Host
if ($failures.Count -gt 0) { Write-Error ("Smoke test failed: " + ($failures -join "; ")) }
