#requires -Version 7
# Placed next to stage/ by Publish-Release.ps1. Uses an isolated loopback-only profile.
[CmdletBinding()]
param([string]$Release = $PSScriptRoot)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path "$Release/stage/LanCamera.exe").Path
$data = Join-Path (Split-Path (Split-Path $exe)) 'preview'
$profile = Join-Path $data 'profile.json'
if (!(Test-Path -LiteralPath $data)) {
    New-Item -ItemType Directory -Path $data | Out-Null
    @{Name='動作確認';Role='Both';TestProfile=$true;ControlPort=0;MediaPort=0;RemotePort=0
      DiscoveryEnabled=$false;RemoteControlEnabled=$true;RemoteInsecureLoopbackHttp=$true
      PhysicalCamerasEnabled=$false;RegisterVirtualCamera=$false;OutputChannel=$null;TestSourcesAllowed=$false
      AutoUseReceived=$false;ConfirmBeforeProgram=$true
      TestSources=@(@{Index=1;Width=1280;Height=720;Fps=30;Label='疑似映像'})} |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $profile -Encoding utf8NoBOM
}
$settings = Get-Content -Raw -LiteralPath $profile | ConvertFrom-Json
if (!$settings.TestProfile -or $settings.PhysicalCamerasEnabled -or $settings.RegisterVirtualCamera) {throw '確認用の専用設定を使ってください'}
$arguments = @('--test','--data',('"' + $data + '"'))
$p = Start-Process -FilePath $exe -ArgumentList ($arguments + '--background') -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 3
$null = Start-Process -FilePath $exe -ArgumentList $arguments -PassThru
Start-Sleep -Milliseconds 800
Get-Process -Name LanCamera | Where-Object { $_.Path -eq $exe } | Select-Object Id,Responding,MainWindowTitle
Get-Content "$data/logs/*.log" -Tail 35 | Select-String 'browser page http' | Select-Object -Last 1
