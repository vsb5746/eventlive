# D-139: installs a downloaded EventStudio update. Run by the scheduled task "\EventStudio\Update" as SYSTEM (made by
# the installer, register-task.ps1), started by EventStudio when it updates itself. Windows PowerShell 5.1.
#
# EventStudio (a normal user) can only ask: it leaves the installer and request.json in %ProgramData%\EventStudio\update.
# That folder is writable by users, so nothing in it is trusted. This script, as SYSTEM:
#   1. copies the installer named in request.json into a folder only SYSTEM and administrators can change,
#   2. runs it only if it is signed with the same certificate as the installed EventStudio.exe, and is a newer version
#      than the one installed,
#   3. waits for EventStudio to close, installs silently, and writes result.json (installed / refused / failed), which
#      EventStudio reads when it opens again (relaunch.ps1 opens it).
$ErrorActionPreference = 'Stop'
$app = Split-Path -Parent $PSScriptRoot                     # {app}\update\apply-update.ps1 -> {app}
$installedExe = Join-Path $app 'EventStudio.exe'
$base = Join-Path $env:ProgramData 'EventStudio\update'
$private = Join-Path $env:windir 'Temp\EventStudio-update'
$appId = '{5D7C3E91-4B6A-4E0F-9C2D-8A1B7F3E6C40}_is1'      # EventStudio.iss AppId (never changes)
$script:from = $null; $script:to = $null
$setup = $null

function Write-Result([string]$result, [string]$message) {
    try {
        foreach ($d in @((Split-Path $base -Parent), $base)) {
            # A user could replace the folder with a link to somewhere else: never write through one.
            if ((Test-Path -LiteralPath $d) -and ((Get-Item -LiteralPath $d -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { return }
        }
        $json = [ordered]@{ result = $result; from = $script:from; to = $script:to; message = $message; at = (Get-Date).ToString('o') } | ConvertTo-Json
        $tmp = Join-Path $private 'result.json'
        [IO.File]::WriteAllText($tmp, $json, (New-Object Text.UTF8Encoding $false))
        Move-Item -LiteralPath $tmp -Destination (Join-Path $base 'result.json') -Force
    } catch { }
}

function Get-InstalledVersion {
    foreach ($root in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall') {
        $k = Get-ItemProperty -LiteralPath (Join-Path $root $appId) -ErrorAction SilentlyContinue
        if ($k -and $k.DisplayVersion) { return [string]$k.DisplayVersion }
    }
    return $null
}

# Four parts always: [version]'0.23.0' (revision -1) would count as older than '0.23.0.0'.
function As-Version([string]$text) {
    if ($text -notmatch '^\s*v?(\d+\.\d+\.\d+(\.\d+)?)') { return $null }
    $v = [version]$Matches[1]
    return New-Object Version $v.Major, $v.Minor, $v.Build, ([Math]::Max(0, $v.Revision))
}

try {
    # A private folder: only SYSTEM and administrators (no inherited rights), made fresh each time.
    if (Test-Path -LiteralPath $private) { Remove-Item -LiteralPath $private -Recurse -Force }
    New-Item -ItemType Directory -Path $private -Force | Out-Null
    & icacls.exe $private /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "could not protect $private" }

    foreach ($d in @((Split-Path $base -Parent), $base)) {
        if ((Get-Item -LiteralPath $d -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$d is a link" }
    }
    $request = Get-Content -LiteralPath (Join-Path $base 'request.json') -Raw | ConvertFrom-Json
    $name = [string]$request.file
    if ($name -notmatch '^EventStudio-Setup-\d+\.\d+\.\d+(\.\d+)?\.exe$') { Write-Result 'refused' "unexpected file name '$name'"; exit 2 }
    $staged = Join-Path $base $name
    if ((Get-Item -LiteralPath $staged -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { Write-Result 'refused' 'the download is a link'; exit 2 }
    $setup = Join-Path $private $name
    Copy-Item -LiteralPath $staged -Destination $setup -Force

    # From here on only the private copy is used: nobody else can change it between the check and the install.
    $mine = Get-AuthenticodeSignature -LiteralPath $installedExe
    $theirs = Get-AuthenticodeSignature -LiteralPath $setup
    if (-not $mine.SignerCertificate) { Write-Result 'refused' 'the installed EventStudio is not signed, so the download cannot be compared with it'; exit 2 }
    if (-not $theirs.SignerCertificate -or $theirs.Status -in 'HashMismatch', 'NotSigned', 'NotSupportedFileFormat', 'Incompatible') {
        Write-Result 'refused' "the download's signature is missing or broken ($($theirs.Status))"; exit 2
    }
    if ($theirs.SignerCertificate.Thumbprint -ne $mine.SignerCertificate.Thumbprint) {
        Write-Result 'refused' "the download is signed by a different certificate ($($theirs.SignerCertificate.Thumbprint)) than the installed EventStudio ($($mine.SignerCertificate.Thumbprint))"; exit 2
    }
    # Valid: the certificate is trusted on this PC. UnknownError: the signature checks out but the self-signed
    # certificate isn't in this PC's trusted list (D-063); the thumbprint match above is what counts then.
    if ($theirs.Status -notin 'Valid', 'UnknownError') { Write-Result 'refused' "signature status $($theirs.Status): $($theirs.StatusMessage)"; exit 2 }

    $script:from = Get-InstalledVersion
    $toVersion = As-Version ((Get-Item -LiteralPath $setup).VersionInfo.FileVersion)   # signed with the file (VersionInfoVersion)
    $fromVersion = As-Version $script:from
    if ($toVersion) { $script:to = if ($toVersion.Revision -gt 0) { $toVersion.ToString(4) } else { $toVersion.ToString(3) } }
    if (-not $toVersion -or -not $fromVersion) { Write-Result 'refused' "could not read the versions (installed '$($script:from)', download '$($script:to)')"; exit 2 }
    if ($toVersion -le $fromVersion) { Write-Result 'refused' "$($script:to) is not newer than the installed $($script:from)"; exit 2 }

    # EventStudio closes itself after starting this task; give it up to 2 minutes (it saves and stops the camera relay).
    for ($i = 0; $i -lt 120 -and (Get-Process -Name 'EventStudio' -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Seconds 1 }

    $log = Join-Path $private 'setup.log'
    $p = Start-Process -FilePath $setup -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CLOSEAPPLICATIONS', "/LOG=`"$log`"" -PassThru -Wait
    $now = Get-InstalledVersion
    if ($p.ExitCode -ne 0 -or (As-Version $now) -ne $toVersion) {
        $tail = (Get-Content -LiteralPath $log -Tail 5 -ErrorAction SilentlyContinue) -join ' | '
        Write-Result 'failed' "setup exit code $($p.ExitCode), installed version now '$now'. $tail"; exit 1
    }
    Write-Result 'installed' ''
    Remove-Item -LiteralPath $staged -Force -ErrorAction SilentlyContinue
    exit 0
}
catch {
    Write-Result 'failed' $_.Exception.Message
    exit 1
}
finally {
    if ($setup) { Remove-Item -LiteralPath $setup -Force -ErrorAction SilentlyContinue }
}
