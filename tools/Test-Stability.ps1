#requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$Out,
    [ValidateRange(5, 600)][int]$Seconds = 15,
    [switch]$CpuLimited
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Cli).Path
$dest = [IO.Path]::GetFullPath($Out)
if (Test-Path -LiteralPath $dest) { throw '新規の出力先を指定してください' }
$prior = $env:LCM_LAB_CASES
$self = [Diagnostics.Process]::GetCurrentProcess()
$affinity = $self.ProcessorAffinity
try {
    if ($CpuLimited) {
        if (([long]$affinity -band 5) -ne 5) { throw '論理CPU 0・2が利用できません' }
        # Only this pwsh and its new children inherit the test mask.
        $self.ProcessorAffinity = [IntPtr]5
        $env:LCM_LAB_CASES = 'baseline'
    } else {
        $env:LCM_LAB_CASES = 'baseline,bottleneck6000,bottleneck3000'
    }
    & $exe lab --scenario impair --seconds $Seconds --out $dest
    if ($LASTEXITCODE) { throw "lab exit $LASTEXITCODE" }
    $report = Get-Content -LiteralPath "$dest/impair-report.json" -Raw | ConvertFrom-Json
    $failed = $null -eq $report.blackout2s_recoveryMs -or $report.blackout2s_recoveryMs -lt 0 -or $report.blackout2s_recoveryMs -gt 3000
    $summary = foreach ($case in $env:LCM_LAB_CASES.Split(',')) {
        $m = $report.$case.output
        if (!$m -or !$m.outputFrames -or $m.regions.Count -ne 2) { throw "$case 未計測" }
        foreach ($region in $m.regions) {
            if (!$region.valid -or !$region.newSourceFrames -or $region.invalidOrPlaceholder -or
                $region.framesOlderThan200ms -or $m.unobservedOutputs -or $m.maxOutputGapMs -gt 200) { $failed = $true }
        }
        [ordered]@{
            case = $case
            mask = [long]$self.ProcessorAffinity
            seconds = $m.seconds
            fps = $m.outputFps
            newFrames = $m.regions.newSourceFrames
            invalid = $m.regions.invalidOrPlaceholder
            missed = $m.unobservedOutputs
            maxGapMs = $m.maxOutputGapMs
            p95Ms = $m.regions.latencyMsP95
            late = $m.regions.framesOlderThan200ms
            quality = $report.$case.remoteAfter.Quality
            recoveryMs = $report.blackout2s_recoveryMs
        }
    }
    $summary | ConvertTo-Json -Depth 4 | Tee-Object -FilePath "$dest/summary.json"
    if ($failed) { throw '200ms超・停止・観測漏れ・復帰のいずれかに未達があります。summary.jsonを確認してください。' }
}
finally {
    if ($CpuLimited) { $self.ProcessorAffinity = $affinity }
    $env:LCM_LAB_CASES = $prior
}
