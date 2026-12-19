#requires -Version 7
<#
.SYNOPSIS
  LanCamera の試験用コード署名証明書 (自己署名, CN=LanCamera Test Signing, 有効 1 年) を
  CurrentUser\My に作成し、公開鍵 (.cer) を書き出す。
.DESCRIPTION
  一般ユーザーで実行できる。LocalMachine のストアや信頼ストア (Root / TrustedPublisher) には一切入れない。
  秘密鍵はエクスポート不可で作成する。既に有効な同名証明書があればそれを再利用する (-New で作り直す)。
  試験 PC でこの署名を信頼させる場合は、出力される管理者向けコマンドを管理者が実行する。
.EXAMPLE
  pwsh tools/New-TestSigningCert.ps1
  pwsh tools/New-TestSigningCert.ps1 -OutFile .artifacts/signing/LanCamera-TestSigning.cer -New
#>
[CmdletBinding()]
param(
    [string]$OutFile = (Join-Path $PSScriptRoot '..\.artifacts\signing\LanCamera-TestSigning.cer'),
    [switch]$New
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$subject = 'CN=LanCamera Test Signing'
$codeSigningEku = '1.3.6.1.5.5.7.3.3'

$cert = $null
if (-not $New) {
    $cert = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object {
            $_.Subject -eq $subject -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(7) -and
            ($_.EnhancedKeyUsageList | Where-Object { $_.ObjectId -eq $codeSigningEku })
        } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
}

if ($cert) {
    Write-Host "既存の試験用証明書を再利用します: $($cert.Thumbprint) (有効期限 $($cert.NotAfter.ToString('yyyy-MM-dd')))"
} else {
    $cert = New-SelfSignedCertificate -Type CodeSigningCert `
        -Subject $subject `
        -CertStoreLocation Cert:\CurrentUser\My `
        -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 `
        -KeyExportPolicy NonExportable `
        -KeyUsage DigitalSignature `
        -NotAfter (Get-Date).AddYears(1) `
        -FriendlyName 'LanCamera Test Signing (self-signed, test only)'
    Write-Host "試験用証明書を作成しました (CurrentUser\My): $($cert.Thumbprint) (有効期限 $($cert.NotAfter.ToString('yyyy-MM-dd')))"
}

$OutFile = [IO.Path]::GetFullPath($OutFile)
New-Item -ItemType Directory -Force -Path (Split-Path $OutFile) | Out-Null
Export-Certificate -Cert $cert -FilePath $OutFile -Type CERT | Out-Null
Write-Host "公開鍵を書き出しました: $OutFile"
Write-Host ''
Write-Host '--- この署名を試験 PC で信頼させる場合 (管理者の PowerShell で実行。試験後は削除してください) ---'
Write-Host "  Import-Certificate -FilePath '$OutFile' -CertStoreLocation Cert:\LocalMachine\Root"
Write-Host "  Import-Certificate -FilePath '$OutFile' -CertStoreLocation Cert:\LocalMachine\TrustedPublisher"
Write-Host '--- 削除 (管理者) ---'
Write-Host "  Remove-Item Cert:\LocalMachine\Root\$($cert.Thumbprint), Cert:\LocalMachine\TrustedPublisher\$($cert.Thumbprint)"
Write-Host ''
# Pipeline output: the thumbprint, so callers can do $t = pwsh tools/New-TestSigningCert.ps1
$cert.Thumbprint
