<#
.SYNOPSIS
  AT-M3 #5: install, run, upgrade (data kept), uninstall keeping data, uninstall deleting data;
  then "Install for me only" + run + uninstall with administrator rights removed (D-041).
  Needs two installers built from the same app with different versions.
#>
param(
    [Parameter(Mandatory)] [string]$SetupV1,
    [Parameter(Mandatory)] [string]$SetupV2,
    [Parameter(Mandatory)] [string]$OutDir
)
$ErrorActionPreference = "Stop"
# Any unexpected error: say exactly where (the default message only shows the caller's line).
trap {
    Write-Host "[installer-test] ERROR: $($_.Exception.Message)"
    Write-Host $_.InvocationInfo.PositionMessage
    Write-Host $_.ScriptStackTrace
    break
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$app = Join-Path ${env:ProgramFiles} "EventStudio"
$data = Join-Path $env:ProgramData "EventStudio"
$failures = @()
$r = [ordered]@{}
Remove-Item Env:\EVENTSTUDIO_DATA -ErrorAction SilentlyContinue

function Install($setup, $log) {
    $p = Start-Process -FilePath $setup -ArgumentList "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/LOG=`"$log`"" -PassThru
    if (-not $p.WaitForExit(180000)) {
        Write-Host "[installer-test] setup did not finish in 3 minutes. Log tail:"
        Get-Content $log -Tail 40 -ErrorAction SilentlyContinue | Write-Host
        Get-Process | Where-Object { $_.ProcessName -match 'setup|EventStudio|ffmpeg|netsh|is-' } | Format-Table Id, ProcessName, StartTime | Out-String | Write-Host
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        throw "setup hung"
    }
    return $p.ExitCode
}
function Uninstall([string]$extra) {
    $args = @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART")
    if ($extra) { $args += $extra }
    $p = Start-Process -FilePath (Join-Path $app "unins000.exe") -ArgumentList $args -Wait -PassThru
    # The uninstaller hands over to a temporary copy of itself: wait until it has really finished.
    for ($i = 0; $i -lt 120 -and ((Test-Path (Join-Path $app "EventStudio.exe")) -or (Get-Process -Name "_iu*", "unins*" -ErrorAction SilentlyContinue)); $i++) { Start-Sleep -Milliseconds 500 }
    Start-Sleep -Seconds 2
    return $p.ExitCode
}
function FirewallRule() { netsh advfirewall firewall show rule name="EventStudio (guests)" | Out-Null; return $LASTEXITCODE -eq 0 }
function InstalledVersion() {
    $k = Get-ChildItem "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall" | Get-ItemProperty | Where-Object { $_.DisplayName -eq "EventStudio" } | Select-Object -First 1
    return $k.DisplayVersion
}

# 1. Fresh install
Write-Host "[installer-test] 1/5 installing v1  $(Get-Date -Format HH:mm:ss)"
$r.installExit = Install $SetupV1 (Join-Path $OutDir "install-v1.log")
$r.v1Version = InstalledVersion
$r.exeInstalled = Test-Path (Join-Path $app "EventStudio.exe")
$r.ffmpegInstalled = Test-Path (Join-Path $app "ffmpeg\ffmpeg.exe")
$r.dataDirCreated = Test-Path $data
$r.firewallRule = FirewallRule
$r.dataAcl = (icacls $data | Out-String)
$r.usersCanModify = $r.dataAcl -match "BUILTIN\\Users:.*\(M\)"
$r.startMenu = Test-Path (Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\EventStudio.lnk")
foreach ($k in "exeInstalled", "ffmpegInstalled", "dataDirCreated", "firewallRule", "usersCanModify", "startMenu") { if (-not $r[$k]) { $failures += "install: $k is false" } }

# 2. Run the installed app (self-test) so there is real data to keep
Write-Host "[installer-test] 2/5 running installed self-test  $(Get-Date -Format HH:mm:ss)"
$p = Start-Process -FilePath (Join-Path $app "EventStudio.exe") -ArgumentList "--self-test", "--self-test-end-after=20" -PassThru
for ($i = 0; $i -lt 120 -and -not (Test-Path (Join-Path $data "selftest-ended.json")); $i++) { Start-Sleep -Milliseconds 500 }
$r.selfTestEnded = Test-Path (Join-Path $data "selftest-ended.json")
Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
Get-Process ffmpeg -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
$r.dbAfterRun = Test-Path (Join-Path $data "eventstudio.db")
if (-not $r.selfTestEnded) { $failures += "installed app self-test did not finish" }
$dbSize = (Get-Item (Join-Path $data "eventstudio.db")).Length

# 3. Upgrade in place, data kept
Write-Host "[installer-test] 3/5 upgrading  $(Get-Date -Format HH:mm:ss)"
$r.upgradeExit = Install $SetupV2 (Join-Path $OutDir "install-v2.log")
$r.v2Version = InstalledVersion
if ($r.v2Version -eq $r.v1Version) { $failures += "upgrade: version did not change ($($r.v2Version))" }
$r.dbKeptOnUpgrade = (Test-Path (Join-Path $data "eventstudio.db")) -and ((Get-Item (Join-Path $data "eventstudio.db")).Length -ge $dbSize)
if (-not $r.dbKeptOnUpgrade) { $failures += "upgrade lost the database" }
$r.uninstallEntries = @(Get-ChildItem "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall" | Get-ItemProperty | Where-Object { $_.DisplayName -eq "EventStudio" }).Count
if ($r.uninstallEntries -ne 1) { $failures += "expected one installed copy after upgrade, found $($r.uninstallEntries)" }

# 4. Uninstall, keep data (default)
Write-Host "[installer-test] 4/5 uninstall (keep data)  $(Get-Date -Format HH:mm:ss)"
$r.uninstallKeepExit = Uninstall ""
$r.appRemoved = -not (Test-Path (Join-Path $app "EventStudio.exe"))
$r.dataKept = Test-Path (Join-Path $data "eventstudio.db")
$r.firewallRemoved = -not (FirewallRule)
foreach ($k in "appRemoved", "dataKept", "firewallRemoved") { if (-not $r[$k]) { $failures += "uninstall(keep): $k is false" } }

# 5. Reinstall, uninstall deleting data
Write-Host "[installer-test] 5/5 reinstall + uninstall (delete data)  $(Get-Date -Format HH:mm:ss)"
Install $SetupV2 (Join-Path $OutDir "install-v2b.log") | Out-Null
$r.dataStillThereAfterReinstall = Test-Path (Join-Path $data "eventstudio.db")
$r.uninstallDeleteExit = Uninstall "/DELETEDATA=1"
$r.dataDeleted = -not (Test-Path $data)
if (-not $r.dataDeleted) { $failures += "uninstall(delete): data folder still exists" }

# 6. "Install for me only" with administrator rights removed (D-041).
# runas /trustlevel:0x20000 starts a program as this user with a "Basic User" token: the Administrators group is
# deny-only, so any write to Program Files, HKLM or the firewall is refused - exactly what a standard user gets.
# (Start-Process -Credential with a second account fails on hosted runners before setup even starts.)
Write-Host "[installer-test] 6/6 per-user install without admin rights  $(Get-Date -Format HH:mm:ss)"
$work = Join-Path $env:PUBLIC "es-basic"
New-Item -ItemType Directory -Force $work | Out-Null
$userLog = Join-Path $work "peruser-install.log"
function AsBasicUser([string]$name, [string]$commandLine, [int]$timeoutSec) {
    $done = Join-Path $work "$name.exit"
    $groups = Join-Path $work "$name.groups"
    Remove-Item $done, "$done.tmp", $groups -ErrorAction SilentlyContinue
    $cmdFile = Join-Path $work "$name.cmd"
    # The exit code is written to a temp file and then renamed, so the waiting loop never sees a half-written file.
    $lines = @(
        "@echo off",
        "whoami /groups /fo csv > `"$groups`"",
        $commandLine,
        # Redirection first: "echo 0> file" would mean "redirect stream 0" and write an empty file.
        "> `"$done.tmp`" echo %ERRORLEVEL%",
        "move /y `"$done.tmp`" `"$done`" >nul"
    )
    Set-Content -Encoding ascii -Path $cmdFile -Value $lines
    & runas.exe /trustlevel:0x20000 "cmd.exe /c `"$cmdFile`""
    for ($i = 0; $i -lt $timeoutSec * 2 -and -not (Test-Path $done); $i++) { Start-Sleep -Milliseconds 500 }
    $script:lastGroups = "$(Get-Content $groups -Raw -ErrorAction SilentlyContinue)"
    if (-not (Test-Path $done)) { return "timeout" }
    $code = "$(Get-Content $done -Raw -ErrorAction SilentlyContinue)".Trim()
    if (-not $code) { return "unknown" }
    return $code
}
try {
    $pubSetup = Join-Path $work (Split-Path $SetupV2 -Leaf)
    Copy-Item $SetupV2 $pubSetup -Force
    $r.perUserInstallExit = AsBasicUser "install" "start `"`" /wait `"$pubSetup`" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /LOG=`"$userLog`"" 180
    # Proof the token really had no admin rights: Administrators (S-1-5-32-544) present only as "deny only".
    $adminLine = ($script:lastGroups -split "`n") | Where-Object { $_ -match "S-1-5-32-544" } | Select-Object -First 1
    $r.adminGroupDenyOnly = [bool]($adminLine -and $adminLine -match "deny only")
    $userApp = Join-Path $env:LOCALAPPDATA "Programs\EventStudio"
    $r.perUserExe = Test-Path (Join-Path $userApp "EventStudio.exe")
    $r.perUserStartMenu = Test-Path (Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\EventStudio.lnk")
    $r.perUserNothingInProgramFiles = -not (Test-Path (Join-Path $app "EventStudio.exe"))
    $r.perUserNoFirewallRule = -not (FirewallRule)
    if ($r.perUserExe) {
        # The installed app, also without admin rights: starts, goes live, ends.
        $exe = Join-Path $userApp "EventStudio.exe"
        AsBasicUser "app" "start `"`" `"$exe`" --self-test --self-test-end-after=15" 30 | Out-Null
        # Data goes to %ProgramData%\EventStudio, or %LocalAppData%\EventStudio if that is not writable (D-041).
        $ended = @((Join-Path $data "selftest-ended.json"), (Join-Path $env:LOCALAPPDATA "EventStudio\selftest-ended.json"))
        for ($i = 0; $i -lt 120 -and -not ($ended | Where-Object { Test-Path $_ }); $i++) { Start-Sleep -Milliseconds 500 }
        $r.perUserDataFolder = ($ended | Where-Object { Test-Path $_ } | Select-Object -First 1)
        $r.perUserSelfTestEnded = [bool]$r.perUserDataFolder
        Get-Process EventStudio, ffmpeg -ErrorAction SilentlyContinue | Stop-Process -Force
        Start-Sleep -Seconds 2
        $r.perUserUninstallExit = AsBasicUser "uninstall" "start `"`" /wait `"$(Join-Path $userApp 'unins000.exe')`" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DELETEDATA=1" 120
        for ($i = 0; $i -lt 60 -and (Test-Path (Join-Path $userApp "EventStudio.exe")); $i++) { Start-Sleep -Milliseconds 500 }
        $r.perUserRemoved = -not (Test-Path (Join-Path $userApp "EventStudio.exe"))
    }
    else {
        Write-Host "[installer-test] per-user setup exit code: $($r.perUserInstallExit). Token groups:"
        Write-Host $script:lastGroups
        Write-Host "Setup log tail:"
        Get-Content $userLog -Tail 40 -ErrorAction SilentlyContinue | Write-Host
    }
}
catch {
    $r.perUserError = "$($_.Exception.Message) at line $($_.InvocationInfo.ScriptLineNumber): $("$($_.InvocationInfo.Line)".Trim())"
    Write-Host "[installer-test] per-user step error: $($r.perUserError)"
    Write-Host $_.ScriptStackTrace
    Write-Host "Token groups:"; Write-Host $script:lastGroups
    Get-ChildItem $work -ErrorAction SilentlyContinue | Format-Table Name, Length | Out-String | Write-Host
    Get-Content $userLog -Tail 40 -ErrorAction SilentlyContinue | Write-Host
}
foreach ($k in "adminGroupDenyOnly", "perUserExe", "perUserStartMenu", "perUserNothingInProgramFiles", "perUserNoFirewallRule", "perUserSelfTestEnded", "perUserRemoved") {
    if (-not $r[$k]) { $failures += "per-user: $k is false" }
}
if ($r.perUserError) { $failures += "per-user: $($r.perUserError)" }

# Keep the no-admin step's files with the other results (the workflow uploads only $OutDir).
Get-ChildItem $work -Include *.log, *.groups, *.cmd, *.exit -Recurse -ErrorAction SilentlyContinue |
    Copy-Item -Destination $OutDir -Force -ErrorAction SilentlyContinue

$r.failures = $failures
$r.Remove("dataAcl")
$r | ConvertTo-Json -Depth 4 | Tee-Object -FilePath (Join-Path $OutDir "installer-summary.json")
if ($failures.Count -gt 0) { Write-Error ("Installer test failed: " + ($failures -join "; ")) }
exit 0  # netsh's "rule not found" (expected after uninstall) must not become the step result
