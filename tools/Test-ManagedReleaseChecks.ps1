#requires -Version 7
# 実際に生成した3点を読み取る。破損試験は専用の複製に限る。
param([Parameter(Mandatory)][string]$Assets)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$test = "$PSScriptRoot/Test-ManagedRelease.ps1"
& $test -Assets $Assets
$v = (Get-Content "$PSScriptRoot/../tool.json" -Raw | ConvertFrom-Json).version
$files = @(Get-ChildItem -LiteralPath $Assets -File)
$release = [pscustomobject]@{
    tag_name="v$v"; prerelease=$true
    assets=@(foreach ($file in $files) {
        [pscustomobject]@{name=$file.Name; state='uploaded'; size=$file.Length
            digest='sha256:' + (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant()}
    })
}
& $test -Assets $Assets -Release $release
function Assert-Blocked([string]$Case, [scriptblock]$Action, [string]$Message) {
    try { & $Action } catch {
        if (!$_.Exception.Message.Contains($Message)) { throw }
        Write-Host "PASS $Case"
        return
    }
    throw "検査をすり抜けました。$Case"
}
$dir = [IO.Directory]::CreateTempSubdirectory('LanCamera-check-').FullName
try {
    foreach ($file in $files) { Copy-Item -LiteralPath $file.FullName -Destination $dir }
    foreach ($file in $files) {
        $target = Join-Path $dir $file.Name
        Rename-Item -LiteralPath $target -NewName 'missing'
        Assert-Blocked "欠落 $($file.Name)" { & $test -Assets $dir } $file.Name
        Rename-Item -LiteralPath "$dir/missing" -NewName $file.Name
    }
    Add-Content -LiteralPath "$dir/SHA256SUMS" -Value 'extra'
    Assert-Blocked '照合行の混入' { & $test -Assets $dir } 'SHA256SUMSが一致しません'
    Copy-Item -LiteralPath "$Assets/SHA256SUMS" -Destination $dir -Force
    $json = "$dir/LanCamera-packages.json"
    $catalog = Get-Content -LiteralPath $json -Raw | ConvertFrom-Json
    $catalog.packages[0].version = '9.99.999'
    $catalog | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $json
    Assert-Blocked '別版の台帳' { & $test -Assets $dir } '配布台帳の製品'
    Copy-Item -LiteralPath "$Assets/LanCamera-packages.json" -Destination $dir -Force
    Add-Content -LiteralPath "$dir/LanCamera-$v-setup.exe" -Value 'changed'
    Assert-Blocked 'EXE改変' { & $test -Assets $dir } '配布台帳の製品'
} finally {
    foreach ($name in @($files.Name) + 'missing') {
        $path = Join-Path $dir $name
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }
    [IO.Directory]::Delete($dir)
}
foreach ($key in 'name','state','size','digest') {
    $asset = $release.assets[0]
    $original = $asset.$key
    $asset.$key = switch ($key) { 'name' {$release.assets[1].name} 'size' {1} default {'invalid'} }
    Assert-Blocked "GitHub $key" { & $test -Assets $Assets -Release $release } 'GitHubのファイル名'
    $asset.$key = $original
}
$release.prerelease = $false
Assert-Blocked '検証版の指定漏れ' { & $test -Assets $Assets -Release $release } '検証版設定'
