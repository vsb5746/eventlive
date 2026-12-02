<#
.SYNOPSIS
  Downloads the MediaMTX build EventStudio ships with (phone camera WebRTC relay, D-050) into tools\mediamtx\ (SEC-10).

.DESCRIPTION
  MediaMTX binaries are NOT committed to git. This script fetches the pinned release, checks its SHA-256 against the
  hash pinned below (taken from the release's checksums.sha256), and copies mediamtx.exe and its licence next to
  this script. To move to a newer release: change $Version and $Sha256 together, after running the phone tests
  (tests/EventStudio.Media.Tests/PhonePipelineTests.cs) against it — 1.22.0 crashed on WebRTC input (D-050).

.EXAMPLE
  pwsh tools\mediamtx\get-mediamtx.ps1
#>
param(
    [string]$Version = "v1.21.4",
    [string]$Sha256 = "835645b2700ffce4d2b6cb04bfa0aadce95335da6dfc0d7c2114e6da585734f8"
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$name = "mediamtx_$($Version)_windows_amd64.zip"
$url = "https://github.com/bluenviron/mediamtx/releases/download/$Version/$name"
$download = Join-Path $here "download"
New-Item -ItemType Directory -Force -Path $download | Out-Null
$archive = Join-Path $download $name

Write-Host "Downloading $url"
Invoke-WebRequest -Uri $url -OutFile $archive -UseBasicParsing
$hash = (Get-FileHash -Algorithm SHA256 $archive).Hash.ToLowerInvariant()
if ($hash -ne $Sha256.ToLowerInvariant()) { throw "Hash mismatch! Expected $Sha256 but got $hash. Do not use this build." }
Write-Host "Hash verified."

Expand-Archive -Path $archive -DestinationPath $download -Force
Copy-Item (Join-Path $download "mediamtx.exe") -Destination $here -Force
Copy-Item (Join-Path $download "LICENSE") -Destination (Join-Path $here "LICENSE.txt") -Force
Remove-Item -Recurse -Force $download
& (Join-Path $here "mediamtx.exe") --version
