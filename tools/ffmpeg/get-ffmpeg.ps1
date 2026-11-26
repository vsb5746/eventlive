<#
.SYNOPSIS
  Downloads the FFmpeg build EventStudio ships with into tools\ffmpeg\ (SEC-10).

.DESCRIPTION
  FFmpeg binaries are NOT committed to git. This script fetches a Windows x64 GPL build
  (includes libx264, libsrt, NVENC, QSV/oneVPL, AMF), verifies its SHA-256, and copies
  ffmpeg.exe, ffprobe.exe and the licence next to this script.

  First time (no pinned hash yet): run with -Url <a dated build URL> and without
  -ExpectedSha256. The script prints the hash and writes SOURCE.txt + SHA256 — commit
  both files so every later build is verified against them.

.EXAMPLE
  pwsh tools\ffmpeg\get-ffmpeg.ps1
#>
param(
    # Prefer a dated, immutable release (e.g. a BtbN "autobuild-YYYY-MM-DD-HH-MM" asset) over "latest".
    [string]$Url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n7.1-latest-win64-gpl-7.1.zip",
    [string]$ExpectedSha256 = ""
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$pinFile = Join-Path $here "SHA256"
$sourceFile = Join-Path $here "SOURCE.txt"

if (-not $ExpectedSha256 -and (Test-Path $pinFile) -and (Test-Path $sourceFile)) {
    $pinnedUrl = (Get-Content $sourceFile | Where-Object { $_ -like "Url:*" }) -replace "^Url:\s*", ""
    if ($pinnedUrl) { $Url = $pinnedUrl }
    $ExpectedSha256 = (Get-Content $pinFile | Where-Object { $_ -like "archive *" }) -replace "^archive\s+", ""
}

$download = Join-Path $here "download"
New-Item -ItemType Directory -Force -Path $download | Out-Null
$archive = Join-Path $download "ffmpeg.zip"

Write-Host "Downloading $Url"
Invoke-WebRequest -Uri $Url -OutFile $archive -UseBasicParsing
$hash = (Get-FileHash -Algorithm SHA256 $archive).Hash.ToLowerInvariant()
Write-Host "SHA-256: $hash"

if ($ExpectedSha256) {
    if ($hash -ne $ExpectedSha256.ToLowerInvariant()) {
        throw "Hash mismatch! Expected $ExpectedSha256 but got $hash. Do not use this build."
    }
    Write-Host "Hash verified."
}

$extract = Join-Path $download "x"
if (Test-Path $extract) { Remove-Item -Recurse -Force $extract }
Expand-Archive -Path $archive -DestinationPath $extract
$bin = Get-ChildItem -Path $extract -Recurse -Filter ffmpeg.exe | Select-Object -First 1
if (-not $bin) { throw "ffmpeg.exe not found in archive." }
Copy-Item $bin.FullName, (Join-Path $bin.DirectoryName "ffprobe.exe") -Destination $here -Force
$licence = Get-ChildItem -Path $extract -Recurse -Filter "LICENSE*" | Select-Object -First 1
if ($licence) { Copy-Item $licence.FullName -Destination (Join-Path $here "LICENSE.txt") -Force }

$version = (& (Join-Path $here "ffmpeg.exe") -hide_banner -version | Select-Object -First 1)
$exeHash = (Get-FileHash -Algorithm SHA256 (Join-Path $here "ffmpeg.exe")).Hash.ToLowerInvariant()

if (-not $ExpectedSha256) {
    @("Url: $Url", "Version: $version", "Fetched: $(Get-Date -Format o)",
      "Source code: https://ffmpeg.org/download.html (GPL build; see LICENSE.txt and docs/DECISIONS.md D-014)") |
        Set-Content -Encoding utf8 $sourceFile
    @("archive $hash", "ffmpeg.exe $exeHash") | Set-Content -Encoding utf8 $pinFile
    Write-Warning "No hash was pinned. SOURCE.txt and SHA256 were written - review and COMMIT them."
}

Remove-Item -Recurse -Force $download
Write-Host "Done: $version"
& (Join-Path $here "ffmpeg.exe") -hide_banner -encoders 2>$null | Select-String "h264_(nvenc|qsv|amf)|libx264"
