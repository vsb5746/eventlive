<#
.SYNOPSIS
  Opens the first-run setup wizard (FR-SETUP) at several steps on a fresh data folder and screenshots each,
  so the layout can be reviewed without a Windows PC. Fails if the app exits on its own (crash).
#>
param(
    [Parameter(Mandatory)] [string]$AppDir,
    [Parameter(Mandatory)] [string]$OutDir,
    [int[]]$Steps = @(1, 2, 4, 5, 7)
)
$ErrorActionPreference = "Stop"
$AppDir = (Resolve-Path $AppDir).Path
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$failures = @()

foreach ($step in $Steps) {
    $data = Join-Path $env:RUNNER_TEMP "es-wizard-$step"
    if (Test-Path $data) { Remove-Item -Recurse -Force $data }
    $env:EVENTSTUDIO_DATA = $data
    $app = Start-Process -FilePath (Join-Path $AppDir "EventStudio.exe") -ArgumentList "--setup-step=$step" -PassThru
    Start-Sleep -Seconds 14   # startup + encoder probe + (step 4) network checks
    if ($app.HasExited) { $failures += "app exited during wizard step $step (code $($app.ExitCode))" }

    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $bmp.Save((Join-Path $OutDir "wizard-step$step.png"), [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()

    Stop-Process -Id $app.Id -Force -ErrorAction SilentlyContinue
    Get-Process ffmpeg -ErrorAction SilentlyContinue | Stop-Process -Force
    Copy-Item -Recurse -Force (Join-Path $data "logs") (Join-Path $OutDir "logs-wizard-$step") -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}
if ($failures.Count -gt 0) { Write-Error ($failures -join "; ") }
Write-Host "Wizard screenshots saved."
