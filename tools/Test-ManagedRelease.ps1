#requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Assets,
    [psobject]$Release
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tool = Get-Content -LiteralPath "$PSScriptRoot/../tool.json" -Raw | ConvertFrom-Json
$v = $tool.version
if ($v -cnotmatch '^\d+\.\d+\.\d+(\.[1-9]\d*)?$' -or $tool.name -cne 'LanCamera' -or
    $tool.id -cne 'lan-camera' -or $tool.appId -cne 'KotorinToys.LanCamera' -or
    $tool.distributionStatus -cne 'published' -or $tool.repositoryUrl -cne 'https://github.com/KotorinChunChun/LanCamera') {
    throw '公開する製品情報が一致しません。'
}
$setup = "LanCamera-$v-setup.exe"
$manifest = 'LanCamera-packages.json'
$files = @(Get-ChildItem -LiteralPath $Assets -Force)
$expected = @($setup, $manifest, 'SHA256SUMS')
$hashes = @{}
foreach ($name in $expected) {
    $found = @($files | Where-Object Name -CEQ $name)
    if ($found.Count -ne 1 -or $found[0].PSIsContainer -or $found[0].Length -le 0 -or
        ($found[0].Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "必須ファイルの欠落・重複・空・リンクを検出しました。$name"
    }
    $hashes[$name] = (Get-FileHash -LiteralPath $found[0].FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
if ($files.Count -ne $expected.Count) { throw '公開フォルダーに対象外のファイルがあります。' }
if ((Get-Item -LiteralPath "$Assets/$manifest").Length -gt 32768) { throw '配布台帳が32 KiBを超えています。' }
$catalog = Get-Content -LiteralPath "$Assets/$manifest" -Raw | ConvertFrom-Json -AsHashtable
if ($catalog.schemaVersion -ne 1 -or $catalog.distributionStatus -cne 'published' -or
    $catalog.packages -isnot [array] -or $catalog.packages.Count -ne 1) { throw '製品別台帳の構成が不正です。' }
$p = $catalog.packages[0]
if ($p.id -cne $tool.id -or $p.name -cne $tool.name -or $p.appId -cne $tool.appId -or
    $p.version -cne $v -or $p.file -cne $setup -or $p.signature -cne 'unsigned-public-build' -or
    $p.sha256 -cne $hashes[$setup]) { throw '配布台帳の製品・版・ファイル名・署名区分・SHA-256が一致しません。' }
$info = (Get-Item -LiteralPath "$Assets/$setup").VersionInfo
$version = "$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)"
if ($info.FilePrivatePart) { $version += ".$($info.FilePrivatePart)" }
# Inno Setupの製品名は固定長のため、末尾に空白が入る。
if ($info.ProductName.TrimEnd(' ') -cne 'LanCamera' -or $version -cne $v -or
    (Get-AuthenticodeSignature -LiteralPath "$Assets/$setup").Status -ne 'NotSigned') {
    throw 'セットアップの製品・版・署名状態が一致しません。'
}
$lines = @(Get-Content -LiteralPath "$Assets/SHA256SUMS")
if ($lines.Count -ne 2 -or $lines -cnotcontains "$($hashes[$setup])  $setup" -or
    $lines -cnotcontains "$($hashes[$manifest])  $manifest") { throw 'SHA256SUMSが一致しません。' }
if ($PSBoundParameters.ContainsKey('Release')) {
    if ($Release.tag_name -cne "v$v" -or $Release.prerelease -ne $true -or $Release.assets.Count -ne $expected.Count) {
        throw 'GitHubのタグ、検証版設定または添付数が一致しません。'
    }
    foreach ($file in $files) {
        $remote = @($Release.assets | Where-Object name -CEQ $file.Name)
        if ($remote.Count -ne 1 -or $remote[0].state -cne 'uploaded' -or $remote[0].size -ne $file.Length -or
            $remote[0].digest -cne "sha256:$($hashes[$file.Name])") {
            throw "GitHubのファイル名・状態・長さ・SHA-256が一致しません。$($file.Name)"
        }
    }
}
Write-Host "LanCamera v$v 管理用セットアップ・配布台帳・SHA256SUMSの照合に合格しました。"
