<#
.SYNOPSIS
  AT-M3 #5: install, run, upgrade (data kept), uninstall keeping data, uninstall deleting data;
  then "Install for me only" + run + uninstall as a standard (non-admin) user (D-041).
  Needs two installers built from the same app with different versions.
#>
param(
    [Parameter(Mandatory)] [string]$SetupV1,
    [Parameter(Mandatory)] [string]$SetupV2,
    [Parameter(Mandatory)] [string]$OutDir
)
$ErrorActionPreference = "Stop"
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

# 6. "Install for me only" as a real standard user (no administrator rights at all, D-041)
Write-Host "[installer-test] 6/6 per-user install as a standard user  $(Get-Date -Format HH:mm:ss)"
$userName = "esstd"
$plain = "Es-" + [guid]::NewGuid().ToString("N").Substring(0, 16) + "!a1"
net user $userName $plain /add /y | Out-Null
net localgroup Administrators | Out-String | ForEach-Object { $r.stdUserIsAdmin = $_ -match "\b$userName\b" }
$cred = New-Object System.Management.Automation.PSCredential($userName, (ConvertTo-SecureString $plain -AsPlainText -Force))
$userLog = Join-Path $env:PUBLIC "es-peruser-install.log"
# Start-Process -Credential passes on this (admin) session's TEMP, which a standard user cannot write to; a real
# logon would give the user their own. Give the test user a temp folder it owns (Inno Setup and .NET need one).
$userTemp = Join-Path $env:PUBLIC "es-std-temp"
New-Item -ItemType Directory -Force $userTemp | Out-Null
icacls $userTemp /grant "${userName}:(OI)(CI)F" | Out-Null
$userEnv = @{ TEMP = $userTemp; TMP = $userTemp }
function AsUser($file, [string[]]$argList, [int]$timeoutMs) {
    $p = Start-Process -FilePath $file -ArgumentList $argList -Credential $cred -LoadUserProfile -WorkingDirectory $env:PUBLIC -Environment $userEnv -PassThru
    if (-not $p.WaitForExit($timeoutMs)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; return "timeout" }
    return $p.ExitCode
}
# The standard user must be able to read the setup file.
$pubSetup = Join-Path $env:PUBLIC (Split-Path $SetupV2 -Leaf)
Copy-Item $SetupV2 $pubSetup -Force
$r.perUserInstallExit = AsUser $pubSetup @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CURRENTUSER", "/LOG=`"$userLog`"") 180000
$userApp = "C:\Users\$userName\AppData\Local\Programs\EventStudio"
$r.perUserExe = Test-Path (Join-Path $userApp "EventStudio.exe")
$r.perUserStartMenu = Test-Path "C:\Users\$userName\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\EventStudio.lnk"
$r.perUserNothingInProgramFiles = -not (Test-Path (Join-Path $app "EventStudio.exe"))
$r.perUserNoFirewallRule = -not (FirewallRule)
if ($r.perUserExe) {
    # Run the installed app as the standard user: it must start, go live and end without elevation.
    Start-Process -FilePath (Join-Path $userApp "EventStudio.exe") -ArgumentList "--self-test", "--self-test-end-after=15" -Credential $cred -LoadUserProfile -WorkingDirectory $env:PUBLIC -Environment $userEnv | Out-Null
    for ($i = 0; $i -lt 120 -and -not (Test-Path (Join-Path $data "selftest-ended.json")); $i++) { Start-Sleep -Milliseconds 500 }
    $r.perUserSelfTestEnded = Test-Path (Join-Path $data "selftest-ended.json")
    Get-Process EventStudio, ffmpeg -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 2
    $r.perUserUninstallExit = AsUser (Join-Path $userApp "unins000.exe") @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/DELETEDATA=1") 120000
    for ($i = 0; $i -lt 60 -and (Test-Path (Join-Path $userApp "EventStudio.exe")); $i++) { Start-Sleep -Milliseconds 500 }
    $r.perUserRemoved = -not (Test-Path (Join-Path $userApp "EventStudio.exe"))
}
else {
    Write-Host "[installer-test] per-user setup exit code: $($r.perUserInstallExit). Log tail:"
    Get-Content $userLog -Tail 40 -ErrorAction SilentlyContinue | Write-Host
}
foreach ($k in "perUserExe", "perUserStartMenu", "perUserNothingInProgramFiles", "perUserNoFirewallRule", "perUserSelfTestEnded", "perUserRemoved") {
    if (-not $r[$k]) { $failures += "per-user: $k is false" }
}
if ($r.stdUserIsAdmin) { $failures += "per-user: test account is unexpectedly an administrator" }
net user $userName /delete | Out-Null

$r.failures = $failures
$r.Remove("dataAcl")
$r | ConvertTo-Json -Depth 4 | Tee-Object -FilePath (Join-Path $OutDir "installer-summary.json")
if ($failures.Count -gt 0) { Write-Error ("Installer test failed: " + ($failures -join "; ")) }
exit 0  # netsh's "rule not found" (expected after uninstall) must not become the step result
