#requires -Version 7
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Tag = 'main',
    [switch]$Sign,
    [switch]$SkipBuild
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot
Push-Location $root
try {
    if (-not $SkipBuild) {
        & ./build.ps1 -Tag $Tag -Configuration Release -Analyze
    }
    $native = Join-Path $root ".build/$Tag/native/Release"
    foreach ($name in 'LanCamera.VirtualCamera.dll','LanCamera.Media.dll') {
        if (!(Test-Path (Join-Path $native $name))) {throw "ネイティブビルドが必要です。$name"}
    }
    $out = Join-Path $root ('.artifacts/v0.1.17/release-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    $stage = Join-Path $out 'stage'
    New-Item -ItemType Directory -Path $stage | Out-Null
    foreach ($component in 'Cli','App','Broker') {
        $dest = if ($component -eq 'Broker') {Join-Path $stage 'broker'} else {$stage}
        dotnet publish "src/LanCamera.$component/LanCamera.$component.csproj" -r win-x64 -c Release "-p:LcmBuildTag=$Tag" --self-contained false -p:DebugType=None -p:DebugSymbols=false -o $dest -v q
        if ($LASTEXITCODE) {throw "$component の発行失敗"}
    }
    foreach ($name in 'lancam.exe','LanCamera.exe','LanCamera.Media.dll','LanCamera.VirtualCamera.dll','broker/LanCamera.Broker.exe','WinRT.Runtime.dll','Microsoft.Windows.SDK.NET.dll','Microsoft.Web.WebView2.Core.dll','WebView2Loader.dll') {
        if (!(Test-Path (Join-Path $stage $name))) { throw "成果物に $name がありません" }
    }
    & ./tools/Build-Installer.ps1 -Stage $stage -Out $out -Sign:$Sign
    $msi = Join-Path $out 'LanCamera-0.1.17-x64.msi'
    $thumb = ''
    if ($Sign) {
        $thumb = (Get-AuthenticodeSignature -FilePath $msi).SignerCertificate.Thumbprint
        foreach ($file in Get-ChildItem -LiteralPath $stage -Recurse -File | Where-Object Name -Match '^(LanCamera|lancam)(\..*)?\.(exe|dll)$') {
            $signature = Get-AuthenticodeSignature -FilePath $file.FullName
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $thumb) {
                throw "署名不一致 $($file.Name)"
            }
        }
    }
    & ./tools/Test-Installer.ps1 -MsiPath $msi -Stage $stage -Thumbprint $thumb
    if ($LASTEXITCODE) { throw 'MSI 検査失敗' }
    & ./tools/New-WebPublisherKit.ps1 -Out $out
    Copy-Item -LiteralPath ./tools/Start-Preview.ps1 -Destination $out
    Write-Host "Release $out"
}
finally { Pop-Location }
