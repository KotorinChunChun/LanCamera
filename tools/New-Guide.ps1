#requires -Version 7
param([Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
$docs = Join-Path $PSScriptRoot '../docs'
$html = (ConvertFrom-Markdown -Path (Join-Path $docs 'guide.md')).Html
$html = $html -replace 'src="(images/[a-z-]+\.png)"', {
    $file = Join-Path $docs $_.Groups[1].Value
    'src="data:image/png;base64,' + [Convert]::ToBase64String([IO.File]::ReadAllBytes($file)) + '"'
}
if ($html.Contains('src="images/') -or ([regex]::Matches($html,'data:image/png;base64,')).Count -lt 3) {throw '説明書の画像を確認してください'}
@"
<!doctype html>
<html lang="ja"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>操作ガイド - LanCamera</title>
<style>
body{max-width:54rem;margin:auto;padding:1rem 4%;font:17px/1.8 "Yu Gothic UI",sans-serif;color:#172741}
h1,h2{line-height:1.35;color:#093770}h2{border-top:2px solid #09a5af;margin-top:2em;padding-top:.65em}
li{margin:.65em 0}img{width:100%;height:auto;border-radius:.45em}strong{color:#074f8e}
@media print{h1,h2{break-after:avoid}li,img{break-inside:avoid}img{width:78%}}
</style><body><main>
$html
</main></body></html>
"@ | Set-Content -LiteralPath $Out -Encoding utf8NoBOM
