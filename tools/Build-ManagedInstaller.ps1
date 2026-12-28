#Requires -Version 7
param([Parameter(Mandatory)][string]$KotorinToysRoot)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$parent = (Resolve-Path $KotorinToysRoot).Path
. "$parent/dev/scripts/distribution-products.ps1"
$def = Get-Content "$root/tool.json" -Raw | ConvertFrom-Json
$v = $def.version
if (!(Test-ToolReleaseVersion $v) -or $def.id -cne 'lan-camera' -or $def.name -cne 'LanCamera' -or
    $def.appId -cne 'KotorinToys.LanCamera' -or $def.installedExecutable -cne 'LanCamera.exe' -or
    $def.distributionStatus -cne 'published' -or $def.repositoryUrl -cne 'https://github.com/KotorinChunChun/LanCamera') {
    throw 'LanCamera の配布定義が一致しません。'
}
$compiler = "$parent/artifacts/dependencies/inno-7.1.0/ISCC.exe"
if (!(Test-Path $compiler)) { & "$parent/dev/scripts/prepare-inno.ps1" }
if ((Get-FileHash $compiler).Hash -ne 'D06EBD38F38E3CEE60A3C50CC45BD449D77E0BC6A5CABC607EA9886808E4DE1A') {
    throw 'Inno Setup の照合失敗'
}
$id = 'managed-' + [guid]::NewGuid().ToString('N').Substring(0,10)
$work = "$root/dev/history/v$v/logs/$id"
$output = "$work/assets"
$parentVersion = (Get-Content "$parent/catalog/host.json" -Raw | ConvertFrom-Json).version
$reports = "$parent/dev/history/v$parentVersion/logs/$id"
# KotorinToysの検査対象は親プロジェクト内に限られる。独立した作業ツリーでも同じ場所で検査・梱包する。
$payload = "$reports/files"
New-Item -ItemType Directory -Path $output | Out-Null
& "$root/build.ps1" -Configuration Release -NativeOnly -NoTest
if ($LASTEXITCODE) { throw '映像処理 DLL のビルド失敗' }

function Publish-ManagedComponent([string]$Project, [string]$Destination) {
    dotnet publish $Project -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -warnaserror -o $Destination -v q
    if ($LASTEXITCODE) { throw "$Project の発行失敗" }
}
Publish-ManagedComponent "$root/src/LanCamera.Cli" $payload
Publish-ManagedComponent "$root/src/LanCamera.App" $payload
Publish-ManagedComponent "$parent/src/KotorinToys.Maintenance" "$payload/maintenance"
Copy-Item "$root/README.md","$root/tool.json","$root/LICENSE" -Destination $payload
& "$root/tools/New-Guide.ps1" -Out "$payload/guide.html"
New-Item -ItemType Directory -Path "$payload/docs","$payload/sdk" | Out-Null
foreach ($name in 'guide.md','web-publisher.md',"release-v$v.md") {
    Copy-Item -LiteralPath "$root/docs/$name" -Destination "$payload/docs"
}
Copy-Item -LiteralPath "$root/docs/images" -Destination "$payload/docs" -Recurse
foreach ($name in 'lan-camera.js','lan-camera.d.ts','sample.js','index.html','serve.mjs') {
    Copy-Item -LiteralPath "$root/sdk/$name" -Destination "$payload/sdk"
}
Copy-Item "$parent/LICENSE" -Destination "$payload/maintenance/LICENSE"
$libraries = (Get-Content "$payload/LanCamera.deps.json" -Raw | ConvertFrom-Json -AsHashtable).libraries.Keys
foreach ($component in 'BouncyCastle.Cryptography','ZXing.Net','Microsoft.Web.WebView2') {
    $entries = @($libraries | Where-Object { $_ -like "$component/*" })
    if ($entries.Count -ne 1 -or $entries[0].Split('/')[1] -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
        throw "配布する $component の版が不明です。"
    }
    $version = $entries[0].Split('/')[1]
    $license = switch ($component) {
        'BouncyCastle.Cryptography' { "BouncyCastle.Cryptography-$version-LICENSE.md" }
        'ZXing.Net' { "ZXing.Net-$version-LICENSE.txt" }
        'Microsoft.Web.WebView2' { "WebView2-$version-LICENSE.txt" }
    }
    Copy-Item -LiteralPath "$root/installer/$license" -Destination $payload
}
$nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME/.nuget/packages" }
foreach ($framework in (Get-Content "$payload/LanCamera.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions.includedFrameworks) {
    $name = $framework.name
    $pack = "$nuget/$name.runtime.win-x64/$($framework.version)"
    $license = Get-ChildItem -LiteralPath $pack -File | Where-Object BaseName -eq 'LICENSE'
    Copy-Item -LiteralPath $license.FullName -Destination "$payload/$name-LICENSE.txt"
    if (Test-Path "$pack/THIRD-PARTY-NOTICES.TXT") {
        Copy-Item "$pack/THIRD-PARTY-NOTICES.TXT" -Destination "$payload/$name-THIRD-PARTY-NOTICES.txt"
    }
}
foreach ($file in 'LanCamera.Media.dll','LanCamera.VirtualCamera.dll','lancam.exe','maintenance/KotorinToys.Maintenance.exe',
    'guide.html','docs/web-publisher.md','sdk/lan-camera.js','WebView2Loader.dll','Microsoft.Web.WebView2.Core.dll','zxing.dll',
    'coreclr.dll','PresentationFramework.dll','Microsoft.AspNetCore.dll','maintenance/coreclr.dll','Microsoft.NETCore.App-THIRD-PARTY-NOTICES.txt') {
    if (!(Test-Path -LiteralPath "$payload/$file" -PathType Leaf)) { throw "不足 $file" }
}
$info = (Get-Item "$payload/LanCamera.exe").VersionInfo
if ($info.ProductName -cne $def.name -or (Get-ToolFileVersionText $info) -cne $v) { throw '製品または版が不一致' }
& "$parent/dev/scripts/test-public-payload-security.ps1" -Payload $payload -ReportDirectory $reports
$iss = "$work/managed.iss"
@"
#include "$parent\installers\product.iss"
[Setup]
VersionInfoVersion={#ProductVersion}
VersionInfoProductVersion={#ProductVersion}
"@ | Set-Content $iss -Encoding utf8BOM
& $compiler '--quiet-progress' '--define=RestoreStoppedApp=1' '--define=ProductName=LanCamera' "--define=ProductAppId=$($def.appId)" "--define=ProductVersion=$v" "--define=Payload=$payload" "--define=OutputDirectory=$output" $iss
if ($LASTEXITCODE) { throw '管理用セットアップの生成失敗' }
$file = "LanCamera-$v-setup.exe"
& "$parent/dev/scripts/test-installer-names.ps1" -Product LanCamera -Version $v -Managed "$output/$file"
if ((Get-ToolFileVersionText (Get-Item "$output/$file").VersionInfo) -cne $v -or
    (Get-AuthenticodeSignature "$output/$file").Status -ne 'NotSigned') { throw 'セットアップの版または署名状態が不一致' }
$package = [ordered]@{id=$def.id;name=$def.name;version=$v;appId=$def.appId;file=$file
    sha256=(Get-FileHash "$output/$file").Hash.ToLowerInvariant();signature='unsigned-public-build'}
[ordered]@{schemaVersion=1;distributionStatus='published';packages=@($package)} |
    ConvertTo-Json -Depth 5 | Set-Content "$output/LanCamera-packages.json" -Encoding utf8NoBOM
Get-ChildItem $output -File | Sort-Object Name | ForEach-Object {
    (Get-FileHash $_.FullName).Hash.ToLowerInvariant() + '  ' + $_.Name
} | Set-Content "$output/SHA256SUMS" -Encoding ascii
& "$PSScriptRoot/Test-ManagedRelease.ps1" -Assets $output
Write-Output $output
