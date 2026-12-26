#requires -Version 7
<#
.SYNOPSIS
  LanCamera build / test / analysis entry point.
.EXAMPLE
  pwsh ./build.ps1                       # Debug: native + managed build, unit tests
  pwsh ./build.ps1 -Configuration Release -Analyze
  pwsh ./build.ps1 -Tag agent1 -NativeOnly
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [string]$Tag = 'main',                 # isolates outputs for parallel builds (.build/<Tag>)
    [switch]$NativeOnly,
    [switch]$ManagedOnly,
    [switch]$NoTest,
    [switch]$Analyze,                      # MSVC /analyze for native code
    [switch]$Clean,
    [string]$TestFilter = ''
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = $PSScriptRoot
$msbuild = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe'
if (-not (Test-Path $msbuild)) {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $msbuild = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Invoke-Step([string]$name, [scriptblock]$block) {
    Write-Host "== $name" -ForegroundColor Cyan
    $sw = [Diagnostics.Stopwatch]::StartNew()
    & $block
    if ($LASTEXITCODE -ne 0) { throw "$name failed (exit $LASTEXITCODE)" }
    Write-Host ("   {0} ok ({1:n1}s)" -f $name, $sw.Elapsed.TotalSeconds) -ForegroundColor Green
}

if ($Clean) {
    Remove-Item -Recurse -Force (Join-Path $root ".build/$Tag") -ErrorAction SilentlyContinue
}

$nativeProjects = @(
    'src/LanCamera.Media/LanCamera.Media.vcxproj',
    'src/LanCamera.VirtualCamera/LanCamera.VirtualCamera.vcxproj',
    'tests/LanCamera.Media.Tests/LanCamera.Media.Tests.vcxproj',
    'tests/LanCamera.VirtualCamera.Tests/LanCamera.VirtualCamera.Tests.vcxproj'
) | Where-Object { Test-Path (Join-Path $root $_) }

if (-not $ManagedOnly) {
    foreach ($p in $nativeProjects) {
        $extra = @()
        if ($Analyze) { $extra += '-p:RunCodeAnalysis=true'; $extra += '-p:EnablePREfast=true' }
        Invoke-Step "native $p" { & $msbuild (Join-Path $root $p) "-p:Configuration=$Configuration" '-p:Platform=x64' "-p:LcmBuildTag=$Tag" -m -nologo -v:m @extra }
    }
    $nativeTest = Join-Path $root ".build/$Tag/native/$Configuration/LanCamera.Media.Tests.exe"
    if (-not $NoTest -and (Test-Path $nativeTest)) {
        Invoke-Step 'native tests' {
            # The groups are independent of each other: side by side they take less than a minute.
            $codes = @(1..4 | ForEach-Object -Parallel { & $using:nativeTest --group $_ 2>&1 | ForEach-Object { "$_" }; [int]$LASTEXITCODE } -ThrottleLimit 4 |
                ForEach-Object { if ($_ -is [int]) { $_ } else { Write-Host $_ } })
            # A crash ends with a negative code.
            $global:LASTEXITCODE = ($codes.Count -eq 4 -and -not ($codes -ne 0)) ? 0 : 1
        }
    }
    $vcamTest = Join-Path $root ".build/$Tag/native/$Configuration/LanCamera.VirtualCamera.Tests.exe"
    if (-not $NoTest -and (Test-Path $vcamTest)) {
        Invoke-Step 'virtual camera tests' { & $vcamTest }
    }
}

if (-not $NativeOnly) {
    Invoke-Step 'dotnet build' { dotnet build (Join-Path $root 'LanCamera.slnx') -c $Configuration "-p:LcmBuildTag=$Tag" -nologo -v q }
    if (-not $NoTest) {
        $args2 = @('test', (Join-Path $root 'LanCamera.slnx'), '-c', $Configuration, '--no-build', "-p:LcmBuildTag=$Tag", '--nologo', '-v', 'q')
        if ($TestFilter) { $args2 += @('--filter', $TestFilter) }
        Invoke-Step 'dotnet test' { dotnet @args2 }
    }
}
Write-Host "Build outputs: $(Join-Path $root ".build/$Tag")"
