# D-063: create the self-signed code-signing certificate "EventStudio Live" ONCE, then store it as GitHub secrets so
# every release is signed with the same certificate (PCs that trust it once keep trusting new versions).
#
# Run on any Windows PC (PowerShell 5.1 or 7):   powershell -ExecutionPolicy Bypass -File new-signing-cert.ps1
# Then on GitHub: repository → Settings → Secrets and variables → Actions → New repository secret:
#   SIGNING_CERT_PFX       = the contents of EventStudio-Live.pfx.base64.txt
#   SIGNING_CERT_PASSWORD  = the password this script prints
# Keep EventStudio-Live.pfx and the password somewhere safe (a password manager); delete the .txt after pasting it.
param(
    [string]$OutDir = (Join-Path $PWD "EventStudio-Live-cert"),
    [int]$Years = 10
)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=EventStudio Live, O=Pure Heart Events" `
    -FriendlyName "EventStudio Live" -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 `
    -KeyExportPolicy Exportable -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears($Years)

$bytes = New-Object byte[] 24
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$password = [Convert]::ToBase64String($bytes)
$secure = ConvertTo-SecureString $password -AsPlainText -Force

$pfx = Join-Path $OutDir "EventStudio-Live.pfx"
Export-PfxCertificate -Cert $cert -FilePath $pfx -Password $secure | Out-Null
Export-Certificate -Cert $cert -FilePath (Join-Path $OutDir "EventStudio-Live.cer") | Out-Null
[Convert]::ToBase64String([IO.File]::ReadAllBytes($pfx)) | Set-Content -NoNewline (Join-Path $OutDir "EventStudio-Live.pfx.base64.txt")
Remove-Item "Cert:\CurrentUser\My\$($cert.Thumbprint)"   # the .pfx is the only copy of the private key now

Write-Host ""
Write-Host "Created in $OutDir (thumbprint $($cert.Thumbprint), valid until $($cert.NotAfter.ToString('yyyy-MM-dd')))"
Write-Host "GitHub secret SIGNING_CERT_PFX      = contents of EventStudio-Live.pfx.base64.txt"
Write-Host "GitHub secret SIGNING_CERT_PASSWORD = $password"
