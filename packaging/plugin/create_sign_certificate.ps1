<#
.SYNOPSIS
  Creates the self-signed code-signing certificate that build-plugin.ps1 signs the plugin package with.

  Run it once and sign every release with the same certificate: the VeeamHub Plugin Manager catalog
  lists the certificate's SHA-256 fingerprint, so a new certificate needs a catalog change.

  The password comes from -Password, else $env:CERT_PASSWORD, else the script asks for it. It is
  never stored. Keep the .p12 file out of the repository and its releases (the default location,
  %USERPROFILE%\.vspc-plugin-signing, is outside the repository).

.EXAMPLE
  .\create_sign_certificate.ps1
  .\create_sign_certificate.ps1 -Subject 'CN=Example MSP, O=Example MSP' -Path D:\keys\codesign.p12
#>
[CmdletBinding()]
param(
    [SecureString]$Password,
    [string]$Path = (Join-Path $env:USERPROFILE '.vspc-plugin-signing\VspcAutotaskPlugin.p12'),
    [string]$Subject = 'CN=VSPC Autotask Plugin'
)

$ErrorActionPreference = 'Stop'

if (Test-Path -LiteralPath $Path) {
    throw ("'{0}' already exists; the signing certificate is created only once. Keep using it. " +
           'To replace it on purpose, move it away first and list the new fingerprint in the catalog.') -f $Path
}
if ($Subject -match 'NuGet Test Developer|testing purposes') {
    throw 'The catalog refuses packages signed by a certificate with that subject; choose another one.'
}

function ConvertTo-PlainText([SecureString]$Value) {
    (New-Object System.Net.NetworkCredential('', $Value)).Password
}

if (-not $Password) {
    if ($env:CERT_PASSWORD) {
        $fromEnvironment = (New-Object System.Net.NetworkCredential('', $env:CERT_PASSWORD)).SecurePassword
        $Password = $fromEnvironment
    }
    else {
        $Password = Read-Host 'Password for the new certificate' -AsSecureString
        $confirm = Read-Host 'Repeat the password' -AsSecureString
        if ((ConvertTo-PlainText $Password) -cne (ConvertTo-PlainText $confirm)) {
            throw "The passwords don't match."
        }
    }
}
if ((ConvertTo-PlainText $Password).Length -lt 12) {
    throw 'Choose a password of at least 12 characters.'
}

$folder = Split-Path -Parent $Path
if ($folder -and -not (Test-Path -LiteralPath $folder)) { New-Item -ItemType Directory -Path $folder | Out-Null }

$cert = New-SelfSignedCertificate -Subject $Subject `
    -FriendlyName 'VSPC Autotask Plugin signing' -Type CodeSigning -KeyUsage DigitalSignature `
    -KeyLength 3072 -KeyAlgorithm RSA -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(10) `
    -Provider 'Microsoft Enhanced RSA and AES Cryptographic Provider' `
    -CertStoreLocation 'Cert:\CurrentUser\My'
try {
    Export-PfxCertificate -Cert $cert -FilePath $Path -Password $Password | Out-Null
}
finally {
    # The .p12 file is the only copy of the key: remove the certificate and its key from the store.
    Remove-Item -LiteralPath ('Cert:\CurrentUser\My\{0}' -f $cert.Thumbprint) -DeleteKey
}

$sha256 = [System.Security.Cryptography.SHA256]::Create()
$fingerprint = -join ($sha256.ComputeHash($cert.RawData) | ForEach-Object { $_.ToString('X2') })
Write-Host ('Certificate created: {0}' -f $Path)
Write-Host ('Subject: {0}' -f $Subject)
Write-Host ('SHA-256 fingerprint (the catalog''s signingCertificates): {0}' -f $fingerprint)
Write-Host 'Back up this file and its password somewhere safe: releases signed with another certificate are refused.'
