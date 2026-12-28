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
# 使用中の既定のポートとぶつからない設定。これ以外のファイルができたら、表示前に始まっている。
$null = New-Item -ItemType Directory $data
@{ Name = '管理試験'; TestProfile = $true; ControlPort = 0; MediaPort = 0; RemotePort = 0 } | ConvertTo-Json | Set-Content "$data/profile.json" -Encoding utf8NoBOM
function Started { @(Get-ChildItem -LiteralPath $data).Count -ne 1 }
$proc = Start-Process $exe -ArgumentList '--startup','--test','--data',('"' + $data + '"') -PassThru
try {
    if ((Send-ManagementRequest status $proc.Id) -ne 'completed' -or (Started) -or $proc.MainWindowHandle -ne 0) {throw '表示前に初期化されました'}
    if ((Send-ManagementRequest show ($proc.Id+1)) -ne 'refused' -or (Started)) {throw '対象外PID'}
    if ((Send-ManagementRequest show $proc.Id) -ne 'completed') {throw '表示要求'}
    for ($i=0; $i -lt 100; $i++) {
        Start-Sleep -Milliseconds 100
        $proc.Refresh()
        if ($proc.MainWindowHandle -ne 0) {break}
    }
    if ($proc.MainWindowHandle -eq 0) {throw '画面がありません'}
    if ($proc.MainWindowTitle -notlike '役割の選択*' -or (Test-Path "$data/identity")) {throw '役割を選ぶ前に始まりました'}
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $name = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, '送受信')
    [Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle).FindFirst('Descendants', $name).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    for ($i=0; $i -lt 100 -and $proc.MainWindowTitle -notlike 'メイン*'; $i++) { Start-Sleep -Milliseconds 100; $proc.Refresh() }
    if ($proc.MainWindowTitle -notlike 'メイン*') {throw '役割を選んでも始まりません'}
    if ((Send-ManagementRequest stop $proc.Id) -ne 'accepted' -or !$proc.WaitForExit(8000) -or $proc.ExitCode) {throw '終了失敗'}
    'OK  管理起動・別PID拒否・役割の選択・表示・終了'
} finally {
    if (!$proc.HasExited) {$proc.Kill(); $proc.WaitForExit()}
    $proc.Dispose()
}
