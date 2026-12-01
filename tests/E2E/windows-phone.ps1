<#
.SYNOPSIS
  Phone camera end to end on Windows (FR-PHONE-01…06) with the real desktop app.

  1. Starts EventStudio.exe --self-test=phone with a scratch data folder: a test event, the "Phone camera" source and a
     pairing link in selftest-phone.json.
  2. phone.mjs plays the phone in Microsoft Edge with a fake camera: pair, start camera, Go Live (consent), guest plays,
     host chat, be right back, phone stops (auto "be right back") and returns, End → guest sees the replay.
  3. Screenshots the app (QR, live from the phone, after End) and checks the master recordings were finalised.
#>
param(
    [Parameter(Mandatory)] [string]$AppDir,
    [Parameter(Mandatory)] [string]$OutDir
)
$ErrorActionPreference = "Stop"
$AppDir = (Resolve-Path $AppDir).Path
$OutDir = (New-Item -ItemType Directory -Force -Path $OutDir).FullName
$data = Join-Path $env:RUNNER_TEMP "es-data-phone"
if (Test-Path $data) { Remove-Item -Recurse -Force $data }
$env:EVENTSTUDIO_DATA = $data
$failures = @()
$summary = [ordered]@{}

function Save-Screenshot([string]$path) {
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
}

$app = Start-Process -FilePath (Join-Path $AppDir "EventStudio.exe") -ArgumentList "--self-test=phone" -PassThru
Write-Host "Started EventStudio (pid $($app.Id)) with --self-test=phone"
$ready = Join-Path $data "selftest-phone.json"
for ($i = 0; $i -lt 90 -and -not (Test-Path $ready); $i++) { Start-Sleep -Milliseconds 500 }

if (-not (Test-Path $ready)) {
    $failures += "app did not prepare the phone self-test (no selftest-phone.json)"
} else {
    $st = Get-Content $ready | ConvertFrom-Json
    $summary.selftest = $st
    if ($st.error) { $failures += "phone self-test: $($st.error)" }
    Start-Sleep -Seconds 2
    Save-Screenshot (Join-Path $OutDir "app-phone-qr.png")

    $log = Join-Path $OutDir "phone-node.log"
    $node = Start-Process -FilePath "node" -ArgumentList "phone.mjs", $st.localPairUrl, $st.localGuestUrl, "`"$OutDir`"", "msedge" `
        -WorkingDirectory $PSScriptRoot -PassThru -NoNewWindow -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    $liveFlag = Join-Path $OutDir "phone-live.flag"
    $endFlag = Join-Path $OutDir "phone-ended.flag"
    $shotLive = $false; $shotEnd = $false
    for ($i = 0; $i -lt 720 -and -not $node.HasExited; $i++) {
        if (-not $shotLive -and (Test-Path $liveFlag)) { Start-Sleep -Seconds 5; Save-Screenshot (Join-Path $OutDir "app-phone-live.png"); $shotLive = $true }
        if (-not $shotEnd -and (Test-Path $endFlag)) { Start-Sleep -Seconds 3; Save-Screenshot (Join-Path $OutDir "app-phone-ended.png"); $shotEnd = $true }
        Start-Sleep -Milliseconds 500
    }
    if (-not $node.HasExited) { Stop-Process -Id $node.Id -Force; $failures += "phone script timed out" }
    Get-Content $log -ErrorAction SilentlyContinue | Select-Object -Last 60 | Write-Host
    Get-Content "$log.err" -ErrorAction SilentlyContinue | Select-Object -Last 20 | Write-Host

    $resultFile = Join-Path $OutDir "phone-result.json"
    if (Test-Path $resultFile) {
        $r = Get-Content $resultFile -Raw | ConvertFrom-Json
        $summary.phone = $r
        if (-not $r.ok) { $failures += "phone flow failed: $($r.error) (steps: $($r.steps -join ', '))" }
        foreach ($k in "hostChatToGuest", "pauseFromPhone", "autoPausedWhenPhoneStopped", "recoveredAfterPhoneReturned", "guestReplay") {
            if (-not $r.$k) { $failures += "phone: $k not reached" }
        }
        if ($r.guestLatencyMs -and $r.guestLatencyMs -gt 15000) { $failures += "guest delay $($r.guestLatencyMs) ms (NFR-01 limit 15 s)" }
    } else {
        $failures += "no phone-result.json"
    }

    # Masters (FR-REC-02): finalised, and no empty leftovers from restarts while the phone was away.
    $masterDir = Join-Path $data "events\$($st.eventId.Replace('-', ''))\master"
    for ($i = 0; $i -lt 90 -and (Get-ChildItem $masterDir -Filter "*.finalising.mp4" -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
    Start-Sleep -Seconds 3
    $masters = @(Get-ChildItem $masterDir -Filter "master_*.mp4" -ErrorAction SilentlyContinue)
    $summary.masters = $masters | ForEach-Object { [ordered]@{ name = $_.Name; bytes = $_.Length } }
    if ($masters.Count -eq 0) { $failures += "no master recording" }
    if ($masters | Where-Object { $_.Length -lt 4096 }) { $failures += "empty master file left behind" }
}

Stop-Process -Id $app.Id -Force -ErrorAction SilentlyContinue
Get-Process ffmpeg -ErrorAction SilentlyContinue | Stop-Process -Force
Copy-Item (Join-Path $data "logs\*") $OutDir -ErrorAction SilentlyContinue

$summary.failures = $failures
$summary | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $OutDir "phone-summary.json")
if ($failures.Count -gt 0) {
    Write-Host "PHONE TEST FAILED:"; $failures | ForEach-Object { Write-Host " - $_" }
    exit 1
}
Write-Host "Phone camera test passed."
exit 0
