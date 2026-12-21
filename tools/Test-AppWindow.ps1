#requires -Version 7
<#
Main window end to end on this PC (v0.1.0): the real App plus one sending test node, loopback only.
Works through UI Automation patterns (no mouse, no keyboard, no screen capture) with a throwaway profile.
Usage: pwsh tools/Test-AppWindow.ps1 [-App EXE]     Needs a Release build.
#>
param([string]$App)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
if (-not $App) { $App = Join-Path $root 'src/LanCamera.App/bin/Release/net10.0-windows10.0.19041.0/LanCamera.exe' }
$cli = Join-Path $root 'src/LanCamera.Cli/bin/Release/net10.0-windows/lancam.exe'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -Namespace T -Name W -MemberDefinition '[DllImport("user32.dll")] public static extern bool PostMessageW(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l); [DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);'
$A = [Windows.Automation.AutomationElement]
$tree = [Windows.Automation.TreeScope]::Descendants
$work = Join-Path ([IO.Path]::GetTempPath()) "lancamera-window-$([guid]::NewGuid().ToString('N'))"
$data = New-Item -ItemType Directory (Join-Path $work 'app')
$failed = 0
$script:id = 0
$script:logs = $false

function Check($name, $ok, $detail = '') { if (-not $ok) { $script:failed++ }; '{0} {1}  {2}' -f ($ok ? 'OK  ' : 'NG  '), $name, $detail | Write-Host }
function Until($what, [scriptblock]$test, $seconds = 15) {
    $end = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $end) { $r = & $test; if ($r) { return $r }; Start-Sleep -Milliseconds 150 }
    Write-Host "  (時間切れ: $what)"; $script:logs = $true; return $null
}
function StartApp { Start-Process $App -ArgumentList '--test', '--data', "`"$data`"" -PassThru }
function Window($p) { Until 'window' { $p.Refresh(); if ($p.MainWindowHandle -ne 0 -and $p.MainWindowTitle -like 'メイン*') { $p.MainWindowHandle } } }
# Always from the handle: an element taken while the window was still being built stays empty.
function Root { $A::FromHandle($script:win) }
function Find($name) { (Root).FindFirst($tree, [Windows.Automation.PropertyCondition]::new($A::NameProperty, $name)) }
function FindLike($pattern) {
    # Tiles are rebuilt while cameras come and go: an element may vanish during the search.
    foreach ($e in (Root).FindAll($tree, [Windows.Automation.Condition]::TrueCondition)) { try { if ($e.Current.Name -like $pattern -and -not $e.Current.IsOffscreen) { return $e } } catch { } }
}
function Press($name) { $e = Until $name { Find $name }; $e.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Toggle($name) { $e = Until $name { Find $name }; $e.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() }
function IsOn($name) { $e = Find $name; $e -and $e.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'On' }
function Shown($name) { $e = Find $name; [bool]($e -and -not $e.Current.IsOffscreen) }
function Send($cmd, $more = @{}) {
    $script:id++
    $node.StandardInput.WriteLine((@{ id = "$script:id"; cmd = $cmd } + $more | ConvertTo-Json -Compress -Depth 5))
    while ($line = $node.StandardOutput.ReadLine()) {
        $m = $line | ConvertFrom-Json
        if ($m.event -eq 'error') { throw $m.Message }
        if ($m.event -eq 'result' -and $m.Id -eq "$script:id") { return $m.Result }
    }
}
function Capturing { @((Send 'status').Sources | Where-Object Users -gt 0).Count }

$node = $null; $p = $null
try {
    $own = 1..2 | ForEach-Object { @{ Index = $_; Width = 1280; Height = 720; Fps = 30; Label = "自席$_" } }
    @{ Name = '画面試験'; Role = 'Both'; TestProfile = $true; ControlPort = 0; MediaPort = 0; RemotePort = 0; DiscoveryEnabled = $false; PhysicalCamerasEnabled = $false
        RegisterVirtualCamera = $false; TestSourcesAllowed = $false; TestSources = @($own) } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $data 'profile.json') -Encoding utf8NoBOM
    $si = [Diagnostics.ProcessStartInfo]::new($cli)
    '--data', (Join-Path $work 'node'), '--name', '別室', '--role', 'both', '--test', '--no-cameras', '--test-source', '1280:720:30:X1', '--test-source', '1280:720:30:X2', '--output', 'none' | ForEach-Object -Begin { $si.ArgumentList.Add('node') } -Process { $si.ArgumentList.Add($_) }
    $si.RedirectStandardInput = $si.RedirectStandardOutput = $true
    $si.StandardOutputEncoding = $si.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $node = [Diagnostics.Process]::Start($si)
    do { $started = $node.StandardOutput.ReadLine() | ConvertFrom-Json } until ($started.event -eq 'started')
    $p = StartApp
    $win = Window $p
    Check 'ウィンドウ名' ($p.MainWindowTitle -match '^メイン - LanCamera - v\d+\.\d+\.\d+$') $p.MainWindowTitle
    Check '使用がないとき本番と切替を隠す' ((Until 'tiles' { Find '使用 自席1（この端末）' }) -and -not (Shown '本番') -and -not (Shown 'プレビュー') -and -not (Shown '本番に反映'))
    Check 'カメラは起動時に撮影され、使用と配信はオフ' ((Until 'capture' { FindLike '*撮影中 2台*' }) -and -not (IsOn '使用 自席1（この端末）') -and -not (IsOn '配信 自席1（この端末）'))

    # 「＋」: another PC
    Press '追加'
    Press 'この PC の PIN を表示（2分）'
    $pin = if ((Until 'PIN' { FindLike 'PIN *残り*' }).Current.Name -match 'PIN (\S+)') { $Matches[1] }
    $port = if ((FindLike 'この PC のアドレス*').Current.Name -match 'ポート (\d+)') { [int]$Matches[1] }
    $null = Send 'pair' @{ host = '127.0.0.1'; port = $port; pin = $pin }
    Check '「＋」の PIN で別の端末を登録' ([bool](Until 'paired' { Find '登録されました' }))
    Press 'QR コードを表示（2分）'
    Check '「＋」で QR・コード・アドレスを表示' ((Until 'code' { FindLike 'コード ??????　残り*' }) -and (Shown '登録用の QR コード') -and (Shown 'ブラウザーで開くアドレス'))
    Press '閉じる'

    # arriving cameras
    Check '届いたカメラが自動で使用になり本番に出る' ((Until 'auto' { (IsOn '使用 X1（別室）') -and (IsOn '使用 X2（別室）') }) -and (Shown '本番'))
    Check '即時反映ではプレビューと「本番に反映」を出さない' (-not (Shown 'プレビュー') -and -not (Shown '本番に反映'))
    Check '自分のカメラは自動で使用にしない' (-not (IsOn '使用 自席1（この端末）'))
    Check '番号は使用にした順' ((FindLike '`[1`] X1*') -and (FindLike '`[2`] X2*'))
    Toggle '使用 自席1（この端末）'
    Check '自分のカメラを使用にすると続きの番号' ([bool](Until '[3]' { FindLike '`[3`] 自席1*' }))
    Toggle '使用 X2（別室）'
    Check '外すと番号が詰まる' ([bool](Until '[2]' { FindLike '`[2`] 自席1*' }))

    # sending
    Toggle '配信 自席2（この端末）'
    $offer = Until 'offer' { (Send 'status').Peers[0].Inputs | Where-Object Key -eq 'test-2' }
    Check '配信をオンにしたカメラだけが相手に見える' ($offer -and @((Send 'status').Peers[0].Inputs).Count -eq 1)
    $null = Send 'use' @{ input = "$((Send 'status').Peers[0].DeviceId)/test-2" }
    Check '配信先を表示' ([bool](Until 'to' { FindLike '*配信中：別室 へ' }))
    Press '配信を停止'
    Check '1回で配信を止める' ([bool](Until 'stopped' { FindLike '*配信停止中' }))
    Press '配信を再開'

    # adjust window
    Press '調整 X1（別室）'
    $adjust = Until 'adjust' { (Root).FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like 'カメラ調整*' } | Select-Object -First 1 }
    Check '「調整」で色・切り出しの画面を開く' ([bool]$adjust)
    if ($adjust) { $adjust.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close() }

    # confirm mode
    Press '設定'
    Toggle '本番前に確認する（「本番に反映」を押すまで切り替えない）'
    Press '閉じる'
    Check '「本番前に確認する」でプレビューと「本番に反映」を出す' ([bool](Until 'confirm' { (Shown 'プレビュー') -and (Shown '本番に反映') }))
    Toggle '使用 自席1（この端末）'
    # Names over プレビュー and 本番: both show one camera only after the take.
    Check '反映するまで本番は変わらない' ([bool](Until 'kept' { (Shown 'X1') -and (Shown 'X1＋自席1') }))
    Press '本番に反映'
    Check '「本番に反映」で変わる' ([bool](Until 'taken' { -not (Shown 'X1＋自席1') }))

    # tray: only used cameras keep running
    $before = Until 'both' { (Capturing) -eq 2 }
    $h = $win
    $null = [T.W]::PostMessageW($h, 0x10, 0, 0)
    Check 'ウィンドウを閉じると使わないカメラの受信と撮影が止まる' ($before -and (Until 'released' { (Capturing) -eq 1 }) -and -not [T.W]::IsWindowVisible($h))
    $second = StartApp # asks the running one to show its window, then ends
    Check '二重に起動しない' ($second.WaitForExit(10000))
    Check '開き直すと再開する' ([bool](Until 'resumed' { (Capturing) -eq 2 }))

    # restart (the output is saved half a second after the last change)
    Start-Sleep -Milliseconds 700
    $p.Kill(); $null = $p.WaitForExit(5000)
    $p = StartApp
    $win = Window $p
    Check '再起動後に使用と配信を復元' ([bool](Until 'restored' { (IsOn '使用 X1（別室）') -and -not (IsOn '使用 X2（別室）') -and (IsOn '配信 自席2（この端末）') }))
    Check '確認の設定も残る' ([bool](Until 'confirm kept' { Shown '本番に反映' }))
    if ($script:logs) { Get-Content (Join-Path $data 'logs/*') | Select-Object -Last 30 }
} catch { $failed++; Write-Host "NG   $($_.Exception.Message) ($($_.InvocationInfo.ScriptLineNumber))" }
finally {
    if ($p -and $p.HasExited -and $p.ExitCode -notin 0, -1) { $failed++; Write-Host "NG   アプリが異常終了しました（$($p.ExitCode)）" }
    foreach ($x in $p, $node) { if ($x -and -not $x.HasExited) { $x.Kill(); $null = $x.WaitForExit(5000) } }
    Start-Sleep -Milliseconds 300
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
$failed -eq 0 ? 'すべて合格' : "$failed 件が不合格"
exit $failed
