#requires -Version 7
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$log = Join-Path $Directory 'soak.jsonl'
$report = Join-Path $Directory 'soak-report.json'
$checkpoint = Join-Path $Directory 'soak-2h.json'
$final = if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report -Raw | ConvertFrom-Json }
$rows = @(Get-Content -LiteralPath $log | ConvertFrom-Json)
if (!$rows.Count) { throw '完了した測定区間がありません' }
$cpu = @($rows | Where-Object { $null -ne $_.cpuTotalPercent })
function Get-OutputMeasurement([string]$Node, [array]$Windows = $rows) {
    $outputs = @($Windows | ForEach-Object { $_.$Node })
    $regions = @($outputs | ForEach-Object { $_.regions })
    $late = ($regions | Measure-Object framesOlderThan200ms -Sum).Sum
    $valid = ($regions | Measure-Object valid -Sum).Sum
    [ordered]@{
        frames = ($outputs | Measure-Object outputFrames -Sum).Sum
        unobserved = ($outputs | Measure-Object unobservedOutputs -Sum).Sum
        placeholders = ($outputs | Measure-Object placeholderFrames -Sum).Sum
        maxGapMs = ($outputs | Measure-Object maxOutputGapMs -Maximum).Maximum
        minWindowFps = ($outputs | Measure-Object outputFps -Minimum).Minimum
        invalidRegions = ($regions | Measure-Object invalidOrPlaceholder -Sum).Sum
        olderThan200msRegions = $late
        latePer10000ValidRegions = if ($valid) { [math]::Round(10000 * $late / $valid, 2) } else { $null }
        worstWindowP95Ms = ($regions | Measure-Object latencyMsP95 -Maximum).Maximum
        maxRepeats = ($regions | Measure-Object maxConsecutiveRepeats -Maximum).Maximum
    }
}
$byCpu = [ordered]@{}
foreach ($group in ($rows | Group-Object {
    if ($null -eq $_.cpuTotalPercent) { 'unknown' }
    elseif ($_.cpuTotalPercent -ge 95) { 'atLeast95' }
    else { 'below95' }
})) {
    $byCpu[$group.Name] = [ordered]@{
        windows = $group.Count
        B = Get-OutputMeasurement 'B' $group.Group
        C = Get-OutputMeasurement 'C' $group.Group
    }
}
$processes = [ordered]@{}
foreach ($node in 'A','B','C') {
    $property = "proc$node"
    $samples = @($rows | ForEach-Object { $_.$property })
    $processes[$node] = [ordered]@{
        privateMB = @($samples[0].privateMb, $samples[-1].privateMb)
        handles = @($samples[0].handles, $samples[-1].handles)
        peakPrivateMB = ($samples | Measure-Object privateMb -Maximum).Maximum
    }
}
[ordered]@{
    windows = $rows.Count
    start = $rows[0].t
    lastWindowStart = $rows[-1].t
    finalReport = [bool]$final
    durationReached = [bool]($final -and $final.durationReached)
    checkpoint2h = Test-Path -LiteralPath $checkpoint
    unexpectedSourceWindows = @($rows | Where-Object { !$_.expectedSources }).Count
    cpuTotalMeanPercent = if ($cpu.Count) { [math]::Round(($cpu | Measure-Object cpuTotalPercent -Average).Average, 2) } else { $null }
    B = Get-OutputMeasurement 'B'
    C = Get-OutputMeasurement 'C'
    processes = $processes
    bySystemCpuPercent = $byCpu
} | ConvertTo-Json -Depth 5
