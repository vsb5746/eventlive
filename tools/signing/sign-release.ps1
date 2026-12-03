# D-063: sign EventStudio's own files as "EventStudio Live" (Authenticode, SHA-256, RFC 3161 timestamp).
# Certificate: the SIGNING_CERT_PFX (base64) + SIGNING_CERT_PASSWORD secrets (stable, see new-signing-cert.ps1); without
# them a throwaway self-signed "EventStudio Live" certificate is made for this build (signed, but trust doesn't carry
# over to the next version). Writes the public certificate (.cer) for the release page and sets these outputs:
#   signtool = command for Inno Setup's SignTool (uses $q/$f), thumbprint, stable = true/false.
param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string]$CerOut
)
$ErrorActionPreference = "Stop"
$work = Join-Path $env:RUNNER_TEMP "es-sign"
New-Item -ItemType Directory -Force -Path $work | Out-Null
$pfx = Join-Path $work "sign.pfx"

if ($env:SIGNING_CERT_PFX -and $env:SIGNING_CERT_PASSWORD) {
    [IO.File]::WriteAllBytes($pfx, [Convert]::FromBase64String($env:SIGNING_CERT_PFX.Trim()))
    $password = $env:SIGNING_CERT_PASSWORD
    $stable = $true
} else {
    Write-Host "::warning::SIGNING_CERT_PFX/SIGNING_CERT_PASSWORD secrets are not set: signing with a throwaway 'EventStudio Live' certificate (see tools/signing/new-signing-cert.ps1)."
    $c = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=EventStudio Live, O=Pure Heart Events" -FriendlyName "EventStudio Live" `
        -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy Exportable -CertStoreLocation Cert:\CurrentUser\My `
        -NotAfter (Get-Date).AddYears(3)
    $password = [Guid]::NewGuid().ToString("N")
    Export-PfxCertificate -Cert $c -FilePath $pfx -Password (ConvertTo-SecureString $password -AsPlainText -Force) | Out-Null
    Remove-Item "Cert:\CurrentUser\My\$($c.Thumbprint)"
    $stable = $false
}
Write-Host "::add-mask::$password"

$cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($pfx, $password)
if ($cert.Subject -notmatch 'CN=EventStudio Live') { throw "Signing certificate subject is '$($cert.Subject)', expected CN=EventStudio Live" }
[IO.File]::WriteAllBytes($CerOut, $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
Write-Host "Signing as $($cert.Subject), thumbprint $($cert.Thumbprint), valid until $($cert.NotAfter.ToString('yyyy-MM-dd')) (stable: $stable)"

$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
if (-not $signtool) { throw "signtool.exe (Windows SDK) not found" }
$signArgs = @("sign", "/f", $pfx, "/p", $password, "/fd", "sha256", "/tr", "http://timestamp.digicert.com", "/td", "sha256", "/d", "EventStudio")

function Invoke-Sign([string[]]$files) {
    for ($try = 1; $try -le 3; $try++) {   # the timestamp server is occasionally slow
        & $signtool @signArgs $files
        if ($LASTEXITCODE -eq 0) { return }
        Start-Sleep -Seconds (5 * $try)
    }
    throw "signtool failed"
}

# Only our own files: FFmpeg, MediaMTX and the .NET runtime keep their own publishers' signatures (or none).
$own = Get-ChildItem $PublishDir -File | Where-Object { $_.Name -like "EventStudio*.exe" -or $_.Name -like "EventStudio*.dll" }
if (-not $own) { throw "No EventStudio files in $PublishDir" }
Invoke-Sign ($own.FullName)
foreach ($f in $own) {
    $s = Get-AuthenticodeSignature $f.FullName
    if ($s.SignerCertificate.Thumbprint -ne $cert.Thumbprint) { throw "$($f.Name) is not signed as EventStudio Live" }
}
Write-Host ("Signed {0} files: {1}" -f $own.Count, (($own.Name) -join ", "))

# Inno Setup command (ISCC /S): $q is a quote, $f the quoted file name.
"signtool=`$q$signtool`$q sign /f `$q$pfx`$q /p $password /fd sha256 /tr http://timestamp.digicert.com /td sha256 /d EventStudio `$f" >> $env:GITHUB_OUTPUT
"thumbprint=$($cert.Thumbprint)" >> $env:GITHUB_OUTPUT
"stable=$($stable.ToString().ToLowerInvariant())" >> $env:GITHUB_OUTPUT
