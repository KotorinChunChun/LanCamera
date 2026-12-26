#requires -Version 7
<#
.SYNOPSIS
  ステージング フォルダーから LanCamera の MSI (x64, perMachine) を作る。
.DESCRIPTION
  WiX Toolset v5.0.2 をリポジトリのローカル ツール (.config/dotnet-tools.json) として restore し、
  拡張 (Firewall / Netfx, 各 5.0.2) は .artifacts/wix/.wix/extensions に取得して使う (グローバルには入れない)。
  -Validate のとき ICE 検証 (wix msi validate) を行う。
  -Sign のとき、ステージ内の exe / dll を先に署名し (別署名者で署名済みのものは飛ばす)、MSI にも署名する。
  インストールは行わない。
.EXAMPLE
  pwsh tools/Build-Installer.ps1 -Stage .artifacts/stage -Out .artifacts/installer
  pwsh tools/Build-Installer.ps1 -Stage .artifacts/stage -Out .artifacts/installer -Sign
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Stage,
    [Parameter(Mandatory)][string]$Out,
    [switch]$Sign,
    [switch]$Validate,
    [string]$Thumbprint = '',
    [string]$TimestampUrl = ''
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$wxs = Join-Path $repo 'installer\LanCamera.wxs'
$wixWork = Join-Path $repo '.artifacts\wix'           # holds .wix\extensions (gitignored)
$wixVersion = '5.0.2'
$extensions = @('WixToolset.Firewall.wixext', 'WixToolset.Netfx.wixext')
$productVersion = '0.1.13'

$Stage = [IO.Path]::GetFullPath($Stage)
$Out = [IO.Path]::GetFullPath($Out)
foreach ($required in 'LanCamera.exe', 'LanCamera.VirtualCamera.dll') {
    if (-not (Test-Path -LiteralPath (Join-Path $Stage $required) -PathType Leaf)) {
        throw "ステージに $required がありません: $Stage"
    }
}
& (Join-Path $PSScriptRoot 'New-Guide.ps1') -Out (Join-Path $Stage 'guide.html')
if (Test-Path -LiteralPath (Join-Path $Stage 'zxing.dll')) {
    $manifest = Get-Content (Join-Path $Stage 'LanCamera.deps.json') -Raw | ConvertFrom-Json -AsHashtable
    $package = @($manifest.libraries.Keys | Where-Object { $_ -like 'ZXing.Net/*' })
    if ($package.Count -ne 1 -or $package[0] -notmatch '^ZXing\.Net/(\d+\.\d+\.\d+)$') { throw 'ZXing.Net の配布バージョンを特定できません' }
    Copy-Item -LiteralPath (Join-Path $repo "installer/ZXing.Net-$($Matches[1])-LICENSE.txt") -Destination (Join-Path $Stage 'ZXing.Net-LICENSE.txt') -ErrorAction Stop
}
if (Test-Path -LiteralPath (Join-Path $Stage 'BouncyCastle.Cryptography.dll')) {
    $manifest = Get-Content (Join-Path $Stage 'LanCamera.deps.json') -Raw | ConvertFrom-Json -AsHashtable
    $package = @($manifest.libraries.Keys | Where-Object { $_ -like 'BouncyCastle.Cryptography/*' })
    if ($package.Count -ne 1) { throw 'BouncyCastle の配布バージョンを特定できません' }
    $version = $package[0].Split('/')[1]
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'BouncyCastle の版が不正です' }
    Copy-Item -LiteralPath (Join-Path $repo "installer/BouncyCastle.Cryptography-$version-LICENSE.md") -Destination (Join-Path $Stage 'BouncyCastle-LICENSE.md') -ErrorAction Stop
}
if (Test-Path -LiteralPath (Join-Path $Stage 'Microsoft.Web.WebView2.Core.dll')) {
    $manifest = Get-Content (Join-Path $Stage 'LanCamera.deps.json') -Raw | ConvertFrom-Json -AsHashtable
    $package = @($manifest.libraries.Keys | Where-Object { $_ -like 'Microsoft.Web.WebView2/*' })
    if ($package.Count -ne 1 -or $package[0] -notmatch '^Microsoft\.Web\.WebView2/(\d+\.\d+\.\d+\.\d+)$') { throw 'WebView2 の配布バージョンを特定できません' }
    Copy-Item -LiteralPath (Join-Path $repo "installer/WebView2-$($Matches[1])-LICENSE.txt") -Destination (Join-Path $Stage 'WebView2-LICENSE.txt') -ErrorAction Stop
}
New-Item -ItemType Directory -Force -Path $Out, $wixWork | Out-Null

function Invoke-Wix {
    & dotnet tool run wix @args
    if ($LASTEXITCODE -ne 0) { throw "wix $($args -join ' ') に失敗しました (終了コード $LASTEXITCODE)" }
}

Push-Location $repo
try {
    & dotnet tool restore | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet tool restore に失敗しました' }
} finally { Pop-Location }

# wix resolves "-ext <id>" from .wix\extensions under the current directory.
Push-Location $wixWork
try {
    $actual = (& dotnet tool run wix --version) -replace '\+.*$', ''
    if ($actual -ne $wixVersion) { throw "WiX のバージョンが $wixVersion ではありません: $actual" }
    foreach ($ext in $extensions) {
        if (-not (Test-Path -LiteralPath (Join-Path $wixWork ".wix\extensions\$ext\$wixVersion"))) {
            Invoke-Wix extension add "$ext/$wixVersion"
        }
    }

    if ($Sign) {
        $signArgs = @{ Path = @($Stage) }
        if ($Thumbprint) { $signArgs.Thumbprint = $Thumbprint }
        if ($TimestampUrl) { $signArgs.TimestampUrl = $TimestampUrl }
        & (Join-Path $PSScriptRoot 'Sign-Artifacts.ps1') @signArgs
    }

    $msi = Join-Path $Out "LanCamera-$productVersion-x64.msi"
    $obj = Join-Path $Out 'obj'
    if (Test-Path -LiteralPath $msi) { Remove-Item -LiteralPath $msi -Force }
    $buildArgs = @('build', $wxs, '-arch', 'x64', '-bindpath', "stage=$Stage", '-bindpath', "icons=$repo\src\Icons", '-o', $msi, '-intermediatefolder', $obj, '-pdbtype', 'none')
    foreach ($ext in $extensions) { $buildArgs += @('-ext', $ext) }
    Invoke-Wix @buildArgs

    if ($Validate) {
        # ICE43 / ICE57: the non-advertised Start menu shortcut lives in ProgramMenuFolder, which these ICEs
        # treat as a per-user folder. With ALLUSERS=1 it is the all-users Start menu, so both are false positives.
        Invoke-Wix msi validate -sice ICE43 -sice ICE57 $msi
        Write-Host 'ICE 検証: 問題なし (ICE43 / ICE57 は perMachine のため除外)'
    }
} finally { Pop-Location }

if ($Sign) {
    $signArgs = @{ Path = @($msi) }
    if ($Thumbprint) { $signArgs.Thumbprint = $Thumbprint }
    if ($TimestampUrl) { $signArgs.TimestampUrl = $TimestampUrl }
    & (Join-Path $PSScriptRoot 'Sign-Artifacts.ps1') @signArgs
}

Write-Host "MSI を作成しました: $msi"
$msi
