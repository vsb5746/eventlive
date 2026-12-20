<#
.SYNOPSIS
  D-139: EventStudio's self-update on a real Windows: the installer's SYSTEM task "\EventStudio\Update", started by a
  user WITHOUT administrator rights (as EventStudio runs), installs only a newer installer signed like the installed
  copy; relaunch.ps1 opens EventStudio again afterwards; uninstall removes the task.
  -Dir holds v1.exe, v2.exe (same certificate, newer), v3-other-cert.exe, v4-unsigned.exe (installer.yml builds them).
#>
param(
    [Parameter(Mandatory)] [string]$Dir,
    [Parameter(Mandatory)] [string]$OutDir
)
$ErrorActionPreference = "Stop"
trap {
    Write-Host "[update-test] ERROR: $($_.Exception.Message)"
    Write-Host $_.InvocationInfo.PositionMessage
    break
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$app = Join-Path ${env:ProgramFiles} "EventStudio"
$exe = Join-Path $app "EventStudio.exe"
$upd = Join-Path $env:ProgramData "EventStudio\update"
$result = Join-Path $upd "result.json"
$failures = @()
$r = [ordered]@{}

function InstalledVersion() {
    (Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{5D7C3E91-4B6A-4E0F-9C2D-8A1B7F3E6C40}_is1" -ErrorAction SilentlyContinue).DisplayVersion
}
# From the numeric parts: Inno Setup pads the installer's version text with spaces ("0.23.0.1            ").
function FileVersion($file) { $i = (Get-Item $file).VersionInfo; "$($i.FileMajorPart).$($i.FileMinorPart).$($i.FileBuildPart).$($i.FilePrivatePart)" }

# As in windows-installer.ps1: run a command as this user with a "Basic User" token (Administrators deny-only).
$work = Join-Path $env:PUBLIC "es-update"
New-Item -ItemType Directory -Force $work | Out-Null
function AsBasicUser([string]$name, [string]$commandLine, [int]$timeoutSec) {
    $done = Join-Path $work "$name.exit"
    Remove-Item $done, "$done.tmp" -ErrorAction SilentlyContinue
    $cmdFile = Join-Path $work "$name.cmd"
    Set-Content -Encoding ascii -Path $cmdFile -Value @("@echo off", $commandLine, "> `"$done.tmp`" echo %ERRORLEVEL%", "move /y `"$done.tmp`" `"$done`" >nul")
    & runas.exe /trustlevel:0x20000 "cmd.exe /c `"$cmdFile`""
    for ($i = 0; $i -lt $timeoutSec * 2 -and -not (Test-Path $done); $i++) { Start-Sleep -Milliseconds 500 }
    if (-not (Test-Path $done)) { return "timeout" }
    return "$(Get-Content $done -Raw)".Trim()
}

# Stage an installer as EventStudio does (AppUpdater): the file and request.json in %ProgramData%\EventStudio\update,
# then start the task without administrator rights and wait for result.json.
function RequestUpdate([string]$setup, [string]$label) {
    New-Item -ItemType Directory -Force $upd | Out-Null
    # The last run writes result.json just before it ends: let it end, so this request is the one answered.
    for ($i = 0; $i -lt 60 -and (Get-ScheduledTask -TaskPath "\EventStudio\" -TaskName "Update").State -eq "Running"; $i++) { Start-Sleep -Milliseconds 500 }
    Remove-Item $result -ErrorAction SilentlyContinue
    $v = (FileVersion $setup) -replace '\.0$', ''
    $name = "EventStudio-Setup-$v.exe"
    Copy-Item $setup (Join-Path $upd $name) -Force
    @{ version = $v; file = $name; sha256 = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant(); from = (InstalledVersion); automatic = $false; requestedAt = (Get-Date).ToString("o") } |
        ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $upd "request.json")
    $code = AsBasicUser "run-$label" "schtasks /Run /TN `"\EventStudio\Update`"" 60
    $r["$label.runExit"] = $code
    if ($code -ne "0") { $script:failures += "${label}: a user without admin rights could not start the update task (exit $code)" }
    for ($i = 0; $i -lt 300 -and -not (Test-Path $result); $i++) { Start-Sleep -Seconds 1 }
    if (-not (Test-Path $result)) { $script:failures += "${label}: no result.json after 5 minutes"; return $null }
    $res = Get-Content $result -Raw | ConvertFrom-Json
    Write-Host "[update-test] $label -> $($res.result): $($res.message)"
    $r["$label.result"] = "$($res.result): $($res.message)"
    return $res
}

# 1. Install v1 (administrator, as the owner does once).
Write-Host "[update-test] 1. install v1  $(Get-Date -Format HH:mm:ss)"
$p = Start-Process (Join-Path $Dir "v1.exe") -ArgumentList "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/LOG=`"$OutDir\install-v1.log`"" -Wait -PassThru
$r.installExit = $p.ExitCode
$r.v1 = InstalledVersion
$task = Get-ScheduledTask -TaskPath "\EventStudio\" -TaskName "Update" -ErrorAction SilentlyContinue
$r.taskRegistered = [bool]$task
$r.taskRunsAsSystem = $task -and $task.Principal.UserId -match "SYSTEM"
$sd = (New-Object -ComObject Schedule.Service | ForEach-Object { $_.Connect(); $_.GetFolder("\EventStudio").GetTask("Update").GetSecurityDescriptor(4) })  # 4: the DACL
$r.taskSddl = $sd
# Authenticated users have an entry, and it isn't full control (Windows may show the mask as FRFX or as a number).
$r.usersMayRunNotChange = ($sd -match "\(A;;[^;]+;;;AU\)") -and ($sd -notmatch "\(A;;(FA|GA);;;AU\)")
$r.scriptsInstalled = (Test-Path (Join-Path $app "update\apply-update.ps1")) -and (Test-Path (Join-Path $app "update\relaunch.ps1"))
foreach ($k in "taskRegistered", "taskRunsAsSystem", "usersMayRunNotChange", "scriptsInstalled") { if (-not $r[$k]) { $failures += "install: $k is false" } }

# 2. Refused: another certificate, unsigned, tampered, not newer. Nothing may change.
Write-Host "[update-test] 2. refusals  $(Get-Date -Format HH:mm:ss)"
$res = RequestUpdate (Join-Path $Dir "v3-other-cert.exe") "otherCert"
if (-not $res -or $res.result -ne "refused" -or $res.message -notmatch "different certificate") { $failures += "other certificate: not refused as expected" }
$res = RequestUpdate (Join-Path $Dir "v4-unsigned.exe") "unsigned"
if (-not $res -or $res.result -ne "refused" -or $res.message -notmatch "signature is missing or broken") { $failures += "unsigned: not refused as expected" }
$tampered = Join-Path $work "v2-tampered.exe"
Copy-Item (Join-Path $Dir "v2.exe") $tampered -Force
$bytes = [IO.File]::ReadAllBytes($tampered); $bytes[[int]($bytes.Length / 2)] = $bytes[[int]($bytes.Length / 2)] -bxor 0xFF; [IO.File]::WriteAllBytes($tampered, $bytes)
$res = RequestUpdate $tampered "tampered"
if (-not $res -or $res.result -ne "refused" -or $res.message -notmatch "HashMismatch") { $failures += "tampered: not refused as expected" }
$res = RequestUpdate (Join-Path $Dir "v1.exe") "notNewer"
if (-not $res -or $res.result -ne "refused" -or $res.message -notmatch "not newer") { $failures += "same version: not refused as expected" }
$r.stillV1 = (InstalledVersion) -eq $r.v1
if (-not $r.stillV1) { $failures += "a refused update changed the installed version to $(InstalledVersion)" }

# 3. The real update: EventStudio is running (as the user), starts relaunch.ps1 and the task, then closes.
Write-Host "[update-test] 3. update to v2  $(Get-Date -Format HH:mm:ss)"
Remove-Item $result -ErrorAction SilentlyContinue
$ps = Join-Path $env:windir "System32\WindowsPowerShell\v1.0\powershell.exe"
AsBasicUser "app" "start `"`" `"$exe`"" 30 | Out-Null
for ($i = 0; $i -lt 60 -and -not (Get-Process EventStudio -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
$r.appRunningBefore = [bool](Get-Process EventStudio -ErrorAction SilentlyContinue)
$relaunch = "start `"`" /b `"$ps`" -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$(Join-Path $app 'update\relaunch.ps1')`" -Exe `"$exe`" -ResultFile `"$result`""
AsBasicUser "relaunch" $relaunch 30 | Out-Null
$before = Get-Date
$job = Start-Job { param($d) Start-Sleep -Seconds 5; Get-Process EventStudio -ErrorAction SilentlyContinue | Stop-Process -Force } -ArgumentList $Dir  # EventStudio closing itself
$res = RequestUpdate (Join-Path $Dir "v2.exe") "update"
Receive-Job $job -Wait -AutoRemoveJob | Out-Null
$r.v2 = InstalledVersion
$r.updated = $res -and $res.result -eq "installed" -and $r.v2 -ne $r.v1 -and ($r.v2 -replace '\.0$', '') -eq ((FileVersion (Join-Path $Dir "v2.exe")) -replace '\.0$', '')
if (-not $r.updated) { $failures += "update: not installed (installed version '$($r.v2)')" }
$r.downloadRemoved = -not (Test-Path (Join-Path $upd "EventStudio-Setup-*.exe"))
$reopened = $null
for ($i = 0; $i -lt 90 -and -not $reopened; $i++) { $reopened = Get-Process EventStudio -ErrorAction SilentlyContinue | Where-Object { $_.StartTime -gt $before }; Start-Sleep -Seconds 1 }
$r.reopenedAfterUpdate = [bool]$reopened
if (-not $r.reopenedAfterUpdate) { $failures += "update: EventStudio was not opened again by relaunch.ps1" }
$r.taskStillThere = [bool](Get-ScheduledTask -TaskPath "\EventStudio\" -TaskName "Update" -ErrorAction SilentlyContinue)
if (-not $r.taskStillThere) { $failures += "update: the task is gone after updating" }
Get-Process EventStudio, ffmpeg, mediamtx -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2

# 4. Uninstall removes the task.
Write-Host "[update-test] 4. uninstall  $(Get-Date -Format HH:mm:ss)"
Start-Process (Join-Path $app "unins000.exe") -ArgumentList "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/DELETEDATA=1" -Wait | Out-Null
for ($i = 0; $i -lt 120 -and (Test-Path $exe); $i++) { Start-Sleep -Milliseconds 500 }
$r.taskRemoved = -not (Get-ScheduledTask -TaskPath "\EventStudio\" -TaskName "Update" -ErrorAction SilentlyContinue)
if (-not $r.taskRemoved) { $failures += "uninstall: the update task is still there" }

$r.failures = $failures
$r | ConvertTo-Json -Depth 4 | Tee-Object -FilePath (Join-Path $OutDir "update-summary.json")
if ($failures.Count -gt 0) { Write-Error ("Self-update test failed: " + ($failures -join "; ")) }
exit 0
