#requires -Version 7
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$version = (Get-Content "$root/tool.json" -Raw | ConvertFrom-Json).version
$folder = Join-Path $Out "LanCamera-WebPublisher-v$version"
$null = New-Item -ItemType Directory -Path $folder
foreach ($name in 'index.html','sample.js','lan-camera.js','lan-camera.d.ts','serve.mjs') {
    Copy-Item -LiteralPath "$root/sdk/$name" -Destination $folder
}
Copy-Item -LiteralPath "$root/LICENSE" -Destination $folder
Copy-Item -LiteralPath "$root/docs/web-publisher.md" -Destination "$folder/README.md"
$html = (ConvertFrom-Markdown -Path "$folder/README.md").Html
@"
<!doctype html>
<html lang="ja">
<head>
<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Web映像送信API v1 - LanCamera - v$version</title>
<style>
body{background:#f6f8fb;color:#162a3e;font:17px/1.8 system-ui,sans-serif;max-width:58rem;margin:auto;padding:24px 5% 6rem;overflow-wrap:anywhere}
h1,h2,h3{color:#11405d;line-height:1.4}h1{font-size:1.8rem}h2{border-top:2px solid #15827e;margin-top:2.2em;padding-top:1em;font-size:1.36rem}
pre{overflow:auto;background:#10283b;color:#ebffff;padding:1rem;border-radius:10px;line-height:1.56}code{font-size:16px}p code,li code,td code{background:#e2ebf3;padding:0 .22em}
table{display:block;overflow:auto;border-collapse:collapse}td,th{border:1px solid #c4d3e0;text-align:left;padding:.5rem .75rem}th{background:#e0eef4}
li{margin:.55em 0}li::marker{color:#00756c;font-weight:bold}
@media print{pre{white-space:pre-wrap;background:white;color:black}h2,h3{break-after:avoid}tr{break-inside:avoid}}
</style>
</head><body><main>
$html
</main></body></html>
"@ | Set-Content -LiteralPath "$folder/API.html" -Encoding utf8NoBOM
if (!$html.Contains('<table>') -or !$html.Contains('publish(')) { throw '手順書の変換に失敗しました' }
Compress-Archive -LiteralPath $folder -DestinationPath "$folder.zip"
Get-FileHash -LiteralPath "$folder.zip"
