#requires -Version 7
# 公開用の作業ツリーで実行する。通常は検査だけ。pushやタグ作成は行わない。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Assets,
    [switch]$Publish,
    [string]$NotesFile
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot
$repo = 'KotorinChunChun/LanCamera'
$version = (Get-Content -LiteralPath "$root/tool.json" -Raw | ConvertFrom-Json).version
$tag = "v$version"
$test = Join-Path $PSScriptRoot 'Test-ManagedRelease.ps1'
& $test -Assets $Assets
if (!$Publish) { return }
if (!$NotesFile -or !(Get-Content -LiteralPath $NotesFile -Raw).Trim()) { throw '検証版の公開本文が必要です。' }
$sha = git -C $root rev-parse HEAD
if ($LASTEXITCODE -or $sha -cnotmatch '^[a-f0-9]{40}$') { throw '公開コミットが不明です。' }
$changes = git -C $root status --porcelain
if ($LASTEXITCODE -or $changes) { throw '未反映の変更があります。公開専用の作業ツリーを使ってください。' }
$refs = @(git ls-remote "https://github.com/$repo.git" refs/heads/main "refs/tags/$tag")
if ($LASTEXITCODE -or $refs.Count -ne 2 -or $refs -cnotcontains "$sha`trefs/heads/main" -or
    $refs -cnotcontains "$sha`trefs/tags/$tag") { throw '公開先のmain・タグと作業ツリーの版が一致しません。' }

# 名前を固定し、余分なファイルは一切送らない。既存リリースは上書きしない。
$paths = @("LanCamera-$version-setup.exe",'LanCamera-packages.json','SHA256SUMS') |
    ForEach-Object { (Get-Item -LiteralPath (Join-Path $Assets $_)).FullName }
gh release create $tag @paths --repo $repo --draft --prerelease --verify-tag --title "LanCamera $tag (beta)" --notes-file $NotesFile
if ($LASTEXITCODE) { throw '下書きを作成できませんでした。公開していません。' }
$draft = gh release view $tag --repo $repo --json databaseId,isDraft,tagName
if ($LASTEXITCODE) { throw '下書きを取得できません。' }
$draft = $draft | ConvertFrom-Json
if (!$draft.isDraft -or $draft.tagName -cne $tag -or $draft.databaseId -notmatch '^[0-9]+$') { throw '下書きの識別に失敗しました。' }
$api = "repos/$repo/releases/$($draft.databaseId)"
$json = gh api $api
if ($LASTEXITCODE) { throw '下書きの配布物を確認できません。' }
$release = $json | ConvertFrom-Json
if (!$release.draft) { throw '下書き状態を確認できません。' }
& $test -Assets $Assets -Release $release
$json = gh api --method PATCH $api -F draft=false -F prerelease=true -f make_latest=false
if ($LASTEXITCODE) { throw '検証版の公開結果を取得できません。' }
$release = $json | ConvertFrom-Json
if ($release.draft) { throw '下書きのままです。' }
& $test -Assets $Assets -Release $release
Write-Output $release.html_url
