#requires -Version 7
param([Parameter(Mandatory)][string]$App)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $App).Path
$work = Join-Path $PSScriptRoot "../.artifacts/management/$([guid]::NewGuid().ToString('N'))"
$data = [IO.Path]::GetFullPath($work)
$key = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($data.ToLowerInvariant()))).Substring(0,16).ToLowerInvariant()
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$pipe = "KotorinToys.$sid.lan-camera-test-$key"
function Send-ManagementRequest([string]$command,[int]$expected) {
    $client = [IO.Pipes.NamedPipeClientStream]::new('.', $pipe, [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous)
    try {
        $client.Connect(5000)
        $writer = [IO.StreamWriter]::new($client)
        $writer.WriteLine((@{command=$command;expectedPid=$expected} | ConvertTo-Json -Compress))
        $writer.Flush()
        $reader = [IO.StreamReader]::new($client)
        $answer = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(4)).GetAwaiter().GetResult() | ConvertFrom-Json
        if ($answer.pid -ne $proc.Id -or !$answer.ready) { throw '応答元が一致しません' }
        return $answer.result
    } finally { $client.Dispose() }
}
$proc = Start-Process $exe -ArgumentList '--startup','--test','--data',('"' + $data + '"') -PassThru
try {
    if ((Send-ManagementRequest status $proc.Id) -ne 'completed' -or (Test-Path $data) -or $proc.MainWindowHandle -ne 0) {throw '表示前に初期化されました'}
    if ((Send-ManagementRequest show ($proc.Id+1)) -ne 'refused' -or (Test-Path $data)) {throw '対象外PID'}
    if ((Send-ManagementRequest show $proc.Id) -ne 'completed') {throw '表示要求'}
    for ($i=0; $i -lt 100; $i++) {
        Start-Sleep -Milliseconds 100
        $proc.Refresh()
        if ($proc.MainWindowHandle -ne 0) {break}
    }
    if ($proc.MainWindowHandle -eq 0 -or !(Test-Path "$data/profile.json")) {throw '画面がありません'}
    if ((Send-ManagementRequest stop $proc.Id) -ne 'accepted' -or !$proc.WaitForExit(8000) -or $proc.ExitCode) {throw '終了失敗'}
    'OK  管理起動・別PID拒否・表示・終了'
} finally {
    if (!$proc.HasExited) {$proc.Kill(); $proc.WaitForExit()}
    $proc.Dispose()
}
