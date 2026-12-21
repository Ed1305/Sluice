<#
    Creates a self-signed code-signing certificate for LOCAL testing.

    This proves the signing pipeline works end to end. It does NOT stop SmartScreen for
    anyone else: a self-signed certificate is only trusted on machines that have been told
    to trust it. For a real release see docs/SIGNING.md.

        pwsh tools\make-dev-cert.ps1
        pwsh build.ps1 -Installer -Sign -CertPath keys\sluice-dev.pfx -CertPassword dev
#>
[CmdletBinding()]
param(
    [string]$Subject  = "CN=Sluice Development, O=Sluice, C=ZA",
    [string]$OutDir   = "$PSScriptRoot\..\keys",
    [string]$Password = "dev",
    [switch]$Trust
)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$pfx = Join-Path $OutDir 'sluice-dev.pfx'
$cer = Join-Path $OutDir 'sluice-dev.cer'

Write-Host "Creating a self-signed code-signing certificate…" -ForegroundColor Cyan

$cert = New-SelfSignedCertificate `
    -Type CodeSigningCert `
    -Subject $Subject `
    -CertStoreLocation Cert:\CurrentUser\My `
    -KeyUsage DigitalSignature `
    -KeyLength 3072 `
    -NotAfter (Get-Date).AddYears(3) `
    -HashAlgorithm SHA256

$secure = ConvertTo-SecureString -String $Password -Force -AsPlainText
Export-PfxCertificate -Cert $cert -FilePath $pfx -Password $secure | Out-Null
Export-Certificate   -Cert $cert -FilePath $cer | Out-Null

Write-Host "  thumbprint : $($cert.Thumbprint)"
Write-Host "  pfx        : $pfx"
Write-Host "  cer        : $cer"

if ($Trust) {
    # Only ever on your own machine: this tells Windows to believe anything you sign.
    Import-Certificate -FilePath $cer -CertStoreLocation Cert:\CurrentUser\Root | Out-Null
    Write-Host "  trusted in CurrentUser\Root (this machine only)" -ForegroundColor Yellow
}

Write-Host ""
Write-Host "Next:" -ForegroundColor Green
Write-Host "  pwsh build.ps1 -Installer -Sign -CertPath `"$pfx`" -CertPassword $Password"
Write-Host ""
Write-Host "Remember this signature means nothing on anyone else's machine." -ForegroundColor Yellow
