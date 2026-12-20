#requires -Version 7
param([Parameter(Mandatory)][string]$Runner)
$ErrorActionPreference = 'Stop'
$path = (Resolve-Path -LiteralPath $Runner).Path
$id = [Guid]::NewGuid().ToString('N')
$prior = $env:LCM_TEXTURE_ID
$writer = [Diagnostics.Process]::new()
$writer.StartInfo = [Diagnostics.ProcessStartInfo]::new($path, '--gpu-write')
$writer.StartInfo.UseShellExecute = $false
$writer.StartInfo.CreateNoWindow = $true
$writer.StartInfo.RedirectStandardOutput = $true
$writer.StartInfo.Environment['LCM_TEXTURE_ID'] = $id
$started = $false
try {
    $started = $writer.Start()
    if (!$started) { throw 'GPU writer failed to start' }
    $line = $writer.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    if ($line -ne 'ready') { throw "GPU writer: $line" }
    $env:LCM_TEXTURE_ID = $id
    & $path --gpu-read
    if ($LASTEXITCODE -ne 0 -or !$writer.WaitForExit(5000) -or $writer.ExitCode -ne 0) { throw 'GPU transfer failed' }
}
finally {
    $env:LCM_TEXTURE_ID = $prior
    if ($started -and !$writer.HasExited) { $writer.Kill() }
    $writer.Dispose()
}
