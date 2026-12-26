#requires -Version 7
<#
.SYNOPSIS
  exe / dll / msi に Authenticode (SHA256) 署名する。
.DESCRIPTION
  -Path にはファイルまたはフォルダーを複数指定できる (フォルダーは再帰的に *.exe, *.dll, *.msi を対象)。
  証明書は CurrentUser\My から探す。-Thumbprint 省略時は CN=LanCamera Test Signing の最新の有効な証明書を使う。
  タイムスタンプはネットワーク送信になるため既定では付けない (-TimestampUrl 指定時のみ RFC 3161 で付ける)。
  既に別の署名者で署名済みのファイル (Microsoft 配布の DLL など) は署名を上書きしないよう既定で飛ばす (-Force で上書き)。
.EXAMPLE
  pwsh tools/Sign-Artifacts.ps1 -Path .artifacts/stage
  pwsh tools/Sign-Artifacts.ps1 -Path out\LanCamera-0.1.13-x64.msi -Thumbprint 0123... -TimestampUrl http://timestamp.example
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Path,
    [string]$Thumbprint = '',
    [string]$TimestampUrl = '',
    [string]$SignToolPath = '',
    [switch]$Force
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Find-SignTool {
    $preferred = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe'
    if (Test-Path -LiteralPath $preferred) { return $preferred }
    $kits = 'C:\Program Files (x86)\Windows Kits\10\bin'
    if (Test-Path -LiteralPath $kits) {
        $found = Get-ChildItem -LiteralPath $kits -Directory |
            Where-Object { $_.Name -match '^10\.' } |
            Sort-Object { [version]$_.Name } -Descending |
            ForEach-Object { Join-Path $_.FullName 'x64\signtool.exe' } |
            Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        if ($found) { return $found }
    }
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw 'signtool.exe が見つかりません。Windows SDK をインストールするか -SignToolPath を指定してください。'
}

if (-not $SignToolPath) { $SignToolPath = Find-SignTool }

if ($Thumbprint) {
    $Thumbprint = ($Thumbprint -replace '\s', '').ToUpperInvariant()
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$Thumbprint" -ErrorAction SilentlyContinue
    if (-not $cert) { throw "CurrentUser\My に拇印 $Thumbprint の証明書がありません。" }
} else {
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.Subject -eq 'CN=LanCamera Test Signing' -and $_.NotAfter -gt (Get-Date) } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) { throw '署名用証明書がありません。pwsh tools/New-TestSigningCert.ps1 で作成するか -Thumbprint を指定してください。' }
}
if (-not $cert.HasPrivateKey) { throw "証明書 $($cert.Thumbprint) に秘密鍵がありません。" }

$files = [Collections.Generic.List[string]]::new()
foreach ($p in $Path) {
    $full = [IO.Path]::GetFullPath($p)
    if (Test-Path -LiteralPath $full -PathType Container) {
        Get-ChildItem -LiteralPath $full -Recurse -File |
            Where-Object { $_.Extension -in '.exe', '.dll', '.msi' } |
            ForEach-Object { $files.Add($_.FullName) }
    } elseif (Test-Path -LiteralPath $full -PathType Leaf) {
        $files.Add($full)
    } else {
        throw "見つかりません: $full"
    }
}

$toSign = [Collections.Generic.List[string]]::new()
foreach ($f in $files) {
    $sig = Get-AuthenticodeSignature -LiteralPath $f
    if (-not $Force -and $sig.SignerCertificate -and $sig.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
        Write-Host "スキップ (別の署名者で署名済み: $($sig.SignerCertificate.Subject)): $f"
        continue
    }
    $toSign.Add($f)
}

if ($toSign.Count -eq 0) { Write-Host '署名対象のファイルはありません。'; return }

$signArgs = @('sign', '/fd', 'SHA256', '/s', 'My', '/sha1', $cert.Thumbprint)
if ($TimestampUrl) { $signArgs += @('/tr', $TimestampUrl, '/td', 'SHA256') }
$signArgs += '/q'

# Sign in batches to keep the command line short.
for ($i = 0; $i -lt $toSign.Count; $i += 32) {
    $batch = $toSign[$i..([Math]::Min($i + 31, $toSign.Count - 1))]
    & $SignToolPath @signArgs @batch
    if ($LASTEXITCODE -ne 0) { throw "signtool sign に失敗しました (終了コード $LASTEXITCODE)" }
}

foreach ($f in $toSign) {
    $sig = Get-AuthenticodeSignature -LiteralPath $f
    if (-not $sig.SignerCertificate -or $sig.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
        throw "署名を確認できません: $f"
    }
}
Write-Host ("{0} 個のファイルに署名しました (拇印 {1}{2})" -f $toSign.Count, $cert.Thumbprint, ($TimestampUrl ? ", タイムスタンプ $TimestampUrl" : ', タイムスタンプなし'))
