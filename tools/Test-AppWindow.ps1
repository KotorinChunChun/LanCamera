#requires -Version 7
<#
Main window end to end on this PC (v0.1.19): the real App plus one sending test node, loopback only.
Works through UI Automation patterns (no mouse, no keyboard, no screen capture) with a throwaway profile.
Usage: pwsh tools/Test-AppWindow.ps1 [-App EXE] [-KeepImage PNG]     Needs a Release build.
#>
param([string]$App, [string]$KeepImage, [string]$UpgradeTo)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
if (-not $App) { $App = Join-Path $root 'src/LanCamera.App/bin/Release/net10.0-windows10.0.19041.0/LanCamera.exe' }
$cli = Join-Path $root 'src/LanCamera.Cli/bin/Release/net10.0-windows/lancam.exe'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -Namespace T -Name W -MemberDefinition '[DllImport("user32.dll")] public static extern bool PostMessageW(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l); [DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h); [DllImport("user32.dll")] public static extern bool PrintWindow(System.IntPtr h, System.IntPtr dc, uint flags);'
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
function StartApp { Start-Process $App -ArgumentList (@('--test', '--data', "`"$data`"") + $args) -PassThru }
function Running { Get-CimInstance Win32_Process -Filter "Name = '$(Split-Path $App -Leaf)'" | Where-Object { $_.CommandLine -like "*$data*" } | ForEach-Object { Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue } }
# A key for one window only: nothing is typed into other windows.
function Key($h, $vk) { $null = [T.W]::PostMessageW($h, 0x100, $vk, 1); $null = [T.W]::PostMessageW($h, 0x101, $vk, 0xC0000001) }
function Second($title) { (Root).FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like "$title*" } | Select-Object -First 1 }
function Enter($name, $text) { (Until $name { (Root).FindFirst($tree, [Windows.Automation.AndCondition]::new([Windows.Automation.PropertyCondition]::new($A::NameProperty, $name), [Windows.Automation.PropertyCondition]::new($A::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))) }).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($text) }
$testKey = 'HKCU:\Software\LanCamera.Test'
function AtStart { (Get-ItemProperty "$testKey\Run" -ErrorAction SilentlyContinue).LanCamera }
$script:role = '送受信'
# Started by a person, the app first asks for the role. $old: the window that a changed role replaces.
function Window($p, $old = 0) {
    Until 'window' {
        $p.Refresh()
        if ($p.MainWindowHandle -eq 0 -or $p.MainWindowHandle -eq $old) { return }
        if ($p.MainWindowTitle -like 'メイン*') { return $p.MainWindowHandle }
        if ($p.MainWindowTitle -like '役割の選択*') { $b = $A::FromHandle($p.MainWindowHandle).FindFirst($tree, [Windows.Automation.PropertyCondition]::new($A::NameProperty, $script:role)); if ($b) { $b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } }
    }
}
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
# 「追加」 or 「除外」: the button tells whether the camera is used.
function Tile($name) { (Find "追加 $name") ?? (Find "除外 $name") }
function Used($name) { [bool](Find "除外 $name") }
function Use($name) { (Until $name { Tile $name }).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Below($text, $over) { $b = Find $text; $o = Find $over; $b -and $o -and $b.Current.BoundingRectangle.Top -ge $o.Current.BoundingRectangle.Bottom }
function Choice($name) { (Root).FindFirst($tree, [Windows.Automation.AndCondition]::new([Windows.Automation.PropertyCondition]::new($A::NameProperty, $name), [Windows.Automation.PropertyCondition]::new($A::ControlTypeProperty, [Windows.Automation.ControlType]::RadioButton))) }
function Set-Choice($name) { (Until $name { Choice $name }).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }
function Chosen($name) { $e = Choice $name; [bool]($e -and $e.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) }
function Send($cmd, $more = @{}) {
    $script:id++
    $node.StandardInput.WriteLine((@{ id = "$script:id"; cmd = $cmd } + $more | ConvertTo-Json -Compress -Depth 5))
    while ($line = $node.StandardOutput.ReadLine()) {
        $m = $line | ConvertFrom-Json
        if ($m.event -eq 'error') { throw $m.Message }
        if ($m.event -eq 'result' -and $m.Id -eq "$script:id") { return $m.Result }
    }
}
# The window draws itself; nothing else on the screen is read.
function Picture($window, $file) {
    Add-Type -AssemblyName System.Drawing
    $size = $window.Current.BoundingRectangle
    $image = [Drawing.Bitmap]::new([int]$size.Width, [int]$size.Height)
    $g = [Drawing.Graphics]::FromImage($image); $dc = $g.GetHdc()
    $null = [T.W]::PrintWindow($window.Current.NativeWindowHandle, $dc, 2)
    $g.ReleaseHdc($dc); $image.Save($file); $g.Dispose(); $image.Dispose()
}
function Capturing { @((Send 'status').Sources | Where-Object Users -gt 0).Count }

$node = $null; $p = $null
try {
    $own = 1..2 | ForEach-Object { @{ Index = $_; Width = 1280; Height = 720; Fps = 30; Label = "自席$_" } }
    @{ Name = '画面試験'; Role = 'Both'; TestProfile = $true; ControlPort = 0; MediaPort = 0; RemotePort = 0; DiscoveryEnabled = $false; RemoteInsecureLoopbackHttp = $true; PhysicalCamerasEnabled = $false
        RegisterVirtualCamera = $false; TestSourcesAllowed = $false; TestSources = @($own) } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $data 'profile.json') -Encoding utf8NoBOM
    $si = [Diagnostics.ProcessStartInfo]::new($cli)
    '--data', (Join-Path $work 'node'), '--name', '別室', '--role', 'both', '--test', '--no-cameras', '--test-source', '1280:720:30:X1', '--test-source', '1280:720:30:X2', '--output', 'none' | ForEach-Object -Begin { $si.ArgumentList.Add('node') } -Process { $si.ArgumentList.Add($_) }
    $si.RedirectStandardInput = $si.RedirectStandardOutput = $true
    $si.StandardOutputEncoding = $si.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $node = [Diagnostics.Process]::Start($si)
    do { $started = $node.StandardOutput.ReadLine() | ConvertFrom-Json } until ($started.event -eq 'started')
    $p = StartApp
    $win = Until 'role' { $p.Refresh(); if ($p.MainWindowTitle -like '役割の選択*') { $p.MainWindowHandle } }
    Check '起動すると役割を選ばせ、選ぶまで通信も撮影も始めない' ((Until 'roles' { (Shown '送受信') -and (Shown '送信') -and (Shown '受信') -and (Shown '表示') }) -and -not (Test-Path (Join-Path $data 'identity')))
    if ($KeepImage) { Start-Sleep -Milliseconds 300; Picture (Root) ($KeepImage -replace '\.png$', '-role.png') }
    $null = (StartApp).WaitForExit(10000)
    $win = Window $p
    Check 'ウィンドウ名' ($p.MainWindowTitle -match '^メイン - LanCamera - v\d+\.\d+\.\d+$') $p.MainWindowTitle
    Check '使用がないとき本番と切替を隠す' ((Until 'tiles' { Tile '画面試験 自席1（この端末）' }) -and -not (Shown '本番') -and -not (Shown 'プレビュー') -and -not (Shown '反映'))
    Check 'カメラは起動時に撮影され、本番にも配信にも入れない' ((Until 'capture' { FindLike '*撮影中 2台*' }) -and -not (Used '画面試験 自席1（この端末）') -and -not (IsOn '配信 画面試験 自席1（この端末）'))

    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-initial.png') }
    # 「＋」: another PC
    Press 'カメラや端末を追加'
    $lan = 'このPCにLAN経由で直接'; $page = 'SharePointのページから'; $joinLan = '「＋」に出すQRコード LAN'; $joinPage = '「＋」に出すQRコード SharePoint'
    function Pin { $e = FindLike 'PIN ??????'; if ($e) { $e.Current.Name -replace '\D' } }
    function Code { $e = FindLike 'コード ??????'; if ($e) { $e.Current.Name -replace '\D' } }
    function Beside($one, $two) { $1, $2 = (Find $one), (Find $two); $1 -and $2 -and [Math]::Abs($1.Current.BoundingRectangle.Top - $2.Current.BoundingRectangle.Top) -lt 2 -and $1.Current.BoundingRectangle.Right -le $2.Current.BoundingRectangle.Left }
    Check '「＋」は「別端末のカメラを追加する」を開き、自分から接続するボタンはない' ((Until 'add' { Shown '別端末のカメラを追加する' }) -and (Shown 'このPCにLAN経由で直接') -and (Shown 'デスクトップアプリから') -and -not (Find 'デスクトップアプリへ接続する') -and -not (Shown '戻る'))
    Check 'ブラウザーからの接続がオフなら、開いただけでは待ち受けを始めない' ((Chosen "$lan 無効") -and -not (Shown '登録用の QR コード') -and -not (Code))
    Set-Choice "$lan 有効"
    $code = Until 'code' { Code }
    Check 'LANのQR・コード・アドレスを出し、デスクトップアプリのQRと横に並ぶ' ($code -and (Shown 'ブラウザーで開くアドレス') -and (Beside '登録用の QR コード' '接続用の QR コード'))
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-add.png') }
    Check '手動再発行をなくしコード・URL・PINの右にCopyを表示' (-not (Find 'QRコードを再発行') -and (Shown '登録コードをコピー') -and (Shown 'LAN URLをコピー') -and (Shown 'PINをコピー') -and (Find 'LAN URLをコピー').Current.BoundingRectangle.Left -ge (Find 'ブラウザーで開くアドレス').Current.BoundingRectangle.Right)
    Press '証明書の確認手順'
    Check '証明書の確認手順にアドレスと指紋を表示' ([bool](Until 'certificate' { (Shown 'このPCの証明書の指紋（SHA-256）') -and (Shown 'ブラウザーで開くアドレス') }))
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-certificate.png') }
    Press '登録画面に戻る'
    Check '確認手順から同じコードへ戻る' ([bool](Until 'certificate back' { (Code) -eq $code }))
    $origin = ([uri](Find 'ブラウザーで開くアドレス').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value).GetLeftPart('Authority')
    foreach ($i in 1..5) { $null = Invoke-WebRequest "$origin/api/pair" -Method Post -ContentType 'application/json' -Headers @{ Origin = $origin } -Body '{"code":"x","label":"x"}' -SkipHttpErrorCheck }
    Check 'コードを5回間違えたら受付停止' ((Until 'guarded' { FindLike 'コードの間違いが続いたため、受付を終了しました*' }) -and -not (Shown '登録用の QR コード') -and -not (Code))
    $oldPin = Until 'PIN' { Pin }
    $port = if ((Until 'here' { FindLike '画面試験　*ポート *' }).Current.Name -match 'ポート (\d+)') { [int]$Matches[1] }
    Set-Choice 'デスクトップアプリから 無効'
    Check 'PCの無効でPINとQRが消える' ([bool](Until 'no desktop' { -not (Pin) -and -not (Shown '接続用の QR コード') }))
    $refused = try { $null = Send 'pair' @{ host = '127.0.0.1'; port = $port; pin = $oldPin }; '' } catch { $_.Exception.Message }
    Check '無効にすると直前のPINも拒否する' ($port -and $oldPin -and $refused -ne '')
    Press '閉じる'
    Press 'カメラや端末を追加'
    $null = Until 'code again' { Code }
    Check 'PC受付の無効を保持しLANは再開' ((Chosen 'デスクトップアプリから 無効') -and -not (Pin) -and -not (Get-Content (Join-Path $data 'profile.json') -Raw | ConvertFrom-Json).DesktopPairingEnabled)
    Set-Choice 'デスクトップアプリから 有効'

    $pin = Until 'PIN' { Pin }
    Check 'デスクトップアプリ用のPIN・QR・残り時間を出す' ($pin -and (Shown '接続用の QR コード') -and (FindLike '残り *分*秒'))
    Press '閉じる'
    $refused = try { $null = Send 'pair' @{ host = '127.0.0.1'; port = $port; pin = $pin }; '' } catch { $_.Exception.Message }
    Check '閉じると待ち受けを終える' ($refused -ne '')
    Press '設定'
    Press '接続'
    Press '別端末のカメラを追加する'
    Check '設定の「別端末のカメラを追加する」も同じ画面を開く' ((Until 'same' { (Code) -and (Pin) }) -and (Shown '戻る') -and (Beside '登録用の QR コード' '接続用の QR コード'))
    $pin = Until 'PIN' { Pin }
    $null = Send 'pair' @{ host = '127.0.0.1'; port = $port; pin = $pin }
    Check '待つ画面の PIN で別の端末を登録し、名前を出す' ([bool](Until 'paired' { Shown '別室 を登録しました' }))
    $me = (Send 'status').Peers[0].DeviceId
    $null = Send 'receive' @{ deviceId = $me }
    $receive = '別室 の映像を受信する'
    Check '登録完了の画面で受信を選べ、最初はオフ' ((Until 'choice' { Shown $receive }) -and -not (IsOn $receive) -and (Capturing) -eq 0)
    Press 'もう 1 台登録する'
    $pin = Until 'new PIN' { Pin }
    $null = [T.W]::PostMessageW($win, 0x10, 0, 0) # to the tray
    $null = Until 'hidden' { -not [T.W]::IsWindowVisible($win) }
    Start-Sleep -Milliseconds 300
    $refused = try { $null = Send 'pair' @{ host = '127.0.0.1'; port = $port; pin = $pin }; '' } catch { $_.Exception.Message }
    $null = (StartApp).WaitForExit(10000)
    Check 'ウィンドウを隠すと待ち受けを終える' ($refused -ne '' -and (Until 'shown' { [T.W]::IsWindowVisible($win) }) -and -not (FindLike 'PIN ??????'))

    # connecting to another PC: from the settings only
    Press '設定'
    Press '接続'
    Press 'デスクトップアプリへ接続する'
    Check '接続する画面に PIN の表示はなく、カメラがあれば QR を読み取れる' ((Until 'connect' { Find 'カメラで QR コードを読み取る' }) -and (Find 'カメラで QR コードを読み取る').Current.IsEnabled -and -not (FindLike 'PIN ??????'))
    Press 'カメラで QR コードを読み取る'
    Check 'カメラが2台なら選んでから読み取る' ([bool](Until 'choose' { Shown '読み取りに使うカメラを選ぶ' }))
    Press '自席1'
    Check '読み取りの画面にカメラの映像を出す' ((Until 'scan' { Shown '相手の PC の QR コードを映す' }) -and (Shown '読み取り用のカメラの映像'))
    Press '戻る'
    $null = Until 'choose again' { Shown '接続する PC を選ぶ' }
    Press '閉じる'

    # QR below 「＋」
    Check '「＋」の下に LAN の QR を出し、種類がわかる' ([bool](Until 'join code' { (Shown 'スマホで読み取る QR コード') -and (Below 'LAN' 'スマホで読み取る QR コード') }))
    Press 'カメラや端末を追加'
    Check 'SharePointは無効で始まり、「＋」のQRも選べない。LANは選べる' ((Until 'page' { Choice "$page 有効" }) -and (Chosen "$page 無効") -and -not (Choice "$joinPage 有効").Current.IsEnabled -and (Chosen "$joinLan 有効"))
    Set-Choice "$page 有効"
    Check 'アドレスがなければ有効にせず、理由を出す' ((Until 'address' { FindLike 'SpLanCamera のページのアドレス*' }) -and (Until 'off again' { Chosen "$page 無効" }))
    Set-Choice "$joinLan 無効"
    Press '閉じる'
    Check '「＋」のQRを無効にすると消える' ([bool](Until 'no join code' { -not (Shown 'スマホで読み取る QR コード') }))
    Press 'カメラや端末を追加'
    $kept = [bool](Until 'kept' { Chosen "$joinLan 無効" })
    Set-Choice "$lan 無効"
    Check 'LANを無効にするとQRが消えて受付も止まり、「＋」のQRも選べない' ($kept -and (Until 'lan off' { -not (Shown '登録用の QR コード') -and -not (Code) -and -not (Choice "$joinLan 有効").Current.IsEnabled }) -and -not (Get-Content (Join-Path $data 'profile.json') -Raw | ConvertFrom-Json).RemoteControlEnabled)
    Set-Choice "$lan 有効"
    $null = Until 'lan on' { (Code) -and (Choice "$joinLan 有効").Current.IsEnabled }
    Set-Choice "$joinLan 有効"
    Press '閉じる'
    Check '有効に戻すと「＋」のQRも戻る' ([bool](Until 'join code again' { Shown 'スマホで読み取る QR コード' }))
    Press '設定'
    Press '接続'
    Check '設定の「接続」には、移した項目を残さない' ((Until 'connect' { Shown '別端末のカメラを追加する' }) -and -not (Find 'ブラウザーからの接続を使う') -and -not (Find 'このページで待機する') -and -not (Find '「＋」に出す QR コード'))
    Press '閉じる'

    # 映像を受信
    Check '受信オフの枠は名前と「受信する」だけを出す' ((Until 'off' { Shown '受信する 別室 X1' }) -and (Shown '受信オフ') -and -not (Tile '別室 X1') -and (Capturing) -eq 0)
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-off.png') }
    Press '受信する 別室 X1'

    # arriving cameras
    Check '届いたカメラが自動で使用になり本番に出る' ((Until 'auto' { (Used '別室 X1') -and (Used '別室 X2') }) -and (Shown '本番'))
    Check '即時反映ではプレビューと「反映」を出さない' (-not (Shown 'プレビュー') -and -not (Shown '反映'))
    Check '自分のカメラは自動で使用にしない' (-not (Used '画面試験 自席1（この端末）'))
    Check '番号は使用にした順' ((FindLike '`[1`] 別室 X1*') -and (FindLike '`[2`] 別室 X2*'))
    Use '画面試験 自席1（この端末）'
    Check '自分のカメラを使用にすると続きの番号' ([bool](Until '[3]' { FindLike '`[3`] 画面試験 自席1*' }))
    Use '別室 X2'
    Check '外すと番号が詰まる' ([bool](Until '[2]' { FindLike '`[2`] 画面試験 自席1*' }))

    # sending
    Toggle '配信 画面試験 自席2（この端末）'
    $offer = Until 'offer' { (Send 'status').Peers[0].Inputs | Where-Object Key -eq 'test-2' }
    Check '配信をオンにしたカメラだけが相手に見える' ($offer -and @((Send 'status').Peers[0].Inputs).Count -eq 1)
    Check '相手が受信していなければ「配信オン（受信なし）」' ([bool](Until 'nobody' { Shown '配信オン（受信なし）' }))
    $null = Send 'use' @{ input = "$((Send 'status').Peers[0].DeviceId)/test-2" }
    Check '配信先を表示' ([bool](Until 'to' { FindLike '*配信中：別室 へ' }))
    Check '枠にも配信中の札を出す' ([bool](Until 'badge' { Shown '配信中 1台' }))
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-sending.png') }
    Press '端末向け配信を停止'
    Check '1回で配信を止める' ([bool](Until 'stopped' { FindLike '*端末向け配信を停止中' }))
    Check '停止中は枠も「配信停止中」で、操作できない' ((Until 'badge' { Shown '配信停止中' }) -and -not (Shown '配信中 1台') -and -not (Find '配信 画面試験 自席2（この端末）').Current.IsEnabled)
    $status = Send 'status'
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-paused.png') }
    Check '相手は「配信オフ」とわかる' ($status.Peers[0].CamerasOff -ge 1)
    Press '端末向け配信を再開'

    # the other side stops: the reason is shown here
    $null = Send 'stop-sending'
    Check '届かない理由を表示' ([bool](Until 'reason' { FindLike '*別室*：相手の配信がオフです*' }))
    Check '上の一覧に「配信オフ」を付ける' ([bool](FindLike '*別室（配信オフ）*'))
    $null = Send 'resume-sending'
    $null = Until 'back' { (Tile '別室 X1') -and -not (FindLike '*：相手の配信がオフです*') }

    # The compact view shares selection with the normal studio.
    Check '画面を追加できる' (Shown '画面を追加')
    Press '簡易表示'
    Check '簡易表示で会議出力の状態を表示' ([bool](Until 'simple' { (Shown '詳細操作') -and (Shown '使用するカメラ') -and (FindLike '*試験用*会議*') }))
    Check '簡易表示でも画面を追加できる' (Shown '画面を追加')
    Press '選択 画面試験 自席1（この端末）'
    Check '簡易表示でカメラを変更し、映像の状態を表示' ([bool](Until 'input' { FindLike '*自席1*映像受信中*' }))
    if ($KeepImage) { Start-Sleep -Milliseconds 650; Picture (Root) ($KeepImage -replace '\.png$', '-meeting.png') }
    Press '詳細操作'
    Check '詳細に戻っても選択維持' ([bool](Until 'return' { (Used '画面試験 自席1（この端末）') -and -not (Used '別室 X1') }))

    # one camera at once
    Press '単一 画面試験 自席1（この端末）'
    Check '「単一」でその1台だけになる' ([bool](Until 'single' { (Used '画面試験 自席1（この端末）') -and -not (Used '別室 X1') }))
    Press '単一 別室 X1'
    $null = Until 'single back' { Used '別室 X1' }
    Use '画面試験 自席1（この端末）'
    $null = Until 'two' { Shown '別室 X1＋画面試験 自席1' }

    # number keys: by the place in the list
    $place = (FindLike '単一 *').Current.Name -replace '^単一 '
    Key $win 0x31
    Check '数字キーで、一覧のその場所の1台だけになる' ([bool](Until 'key 1' { (Used $place) -and @((Root).FindAll($tree, [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like '除外 *' }).Count -eq 1 })) $place
    Press '単一 別室 X1'
    $null = Until 'single back' { (Used '別室 X1') -and -not (Used '画面試験 自席1（この端末）') }
    Use '画面試験 自席1（この端末）'
    $null = Until 'two' { Shown '別室 X1＋画面試験 自席1' }

    # scenes
    Press 'シーンを保存'
    $null = Until 'saved' { Shown 'シーンの管理' }
    $scenes = Join-Path $data 'scenes.json'
    function Saved { @((Get-Content $scenes -Raw | ConvertFrom-Json).Scenes) }
    $old = (Saved)[0].Name
    Press '左右'; Press '上下'
    Press 'シーンの管理'
    Enter "シーンの名前 $old" '開始'
    Press "名前を変更 $old"
    Check 'シーンの名前を変えられる' ((Until 'renamed' { Find 'シーンの名前 開始' }) -and (Saved)[0].Name -eq '開始' -and (Until 'button' { Find '開始（Ctrl+1）' })) $old
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-scenes.png') }
    Press '今の配置で上書き 開始'
    $was = (Saved)[0].Layout
    Start-Sleep -Milliseconds 700
    Press 'もう一度押すと今の配置で上書き 開始'
    Check '2回目で今の配置に上書きし、名前と数は変わらない' ([bool](Until 'overwritten' { $s = Saved; $s.Count -eq 1 -and $s[0].Name -eq '開始' -and $s[0].Layout -eq 'SplitTopBottom' -and $was -ne 'SplitTopBottom' })) $was
    Press '削除 開始'
    $kept = @(Saved).Count
    Start-Sleep -Milliseconds 700
    Press 'もう一度押すと削除 開始'
    Check '1回目では削除せず、2回目で削除する' ($kept -eq 1 -and (Until 'deleted' { @(Saved).Count -eq 0 -and (Shown '保存したシーンはありません') }))
    Press '閉じる'
    Press '自動'

    # full screen
    Press '全画面'
    $full = Until 'full' { Second '全画面 - ' }
    $area = $full.Current.BoundingRectangle
    Check '全画面は映像だけで、画面いっぱいになる' ($full.Current.Name -match '^全画面 - LanCamera - v' -and $area.Width -ge 1000 -and @($full.FindAll($tree, [Windows.Automation.Condition]::TrueCondition)).Count -eq 1) "$($area.Width)×$($area.Height)"
    if ($KeepImage) { Start-Sleep -Milliseconds 800; Picture $full ($KeepImage -replace '\.png$', '-full.png') }
    Key ([IntPtr]$full.Current.NativeWindowHandle) 0x1B
    Check 'Esc で戻る' ([bool](Until 'closed' { -not (Second '全画面 - ') }))

    # name and start with Windows
    Press '設定'
    Enter '端末名' '受付'
    Press '端末名を変更'
    Check '端末名を変えると、つながっている相手にも伝わる' ([bool](Until 'name' { (Send 'status').Peers[0].Name -eq '受付' }))
    Enter '端末名' '画面試験'
    Press '端末名を変更'
    $null = Until 'name back' { (Send 'status').Peers[0].Name -eq '画面試験' }
    $auto = 'Windows の起動時に自動で開始する'
    $first = IsOn $auto
    Toggle $auto
    $entry = Until 'entry' { AtStart }
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-basic.png') }
    Toggle $auto
    Check '自動で開始を入れると登録され、切ると消える' (-not $first -and $entry -eq "`"$App`" --background" -and (Until 'no entry' { -not (AtStart) })) $entry
    Press '閉じる'

    # adjust window
    Press '調整 別室 X1'
    $adjust = Until 'adjust' { (Root).FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like 'カメラ調整*' } | Select-Object -First 1 }
    Check '「調整」で色・切り出しの画面を開く' ([bool]$adjust)
    $zoom = $adjust.FindAll($tree, [Windows.Automation.PropertyCondition]::new($A::ControlTypeProperty, [Windows.Automation.ControlType]::Slider))[5].GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    $zoom.SetValue(3)
    Start-Sleep -Milliseconds 700
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-main.png') }
    $zoom.SetValue(1)
    if ($adjust) { $adjust.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close() }

    # confirm mode
    Press '設定'
    Toggle 'スタジオモード（プレビュー画面で確認して「反映」を押したら配信に反映する）'
    Press '閉じる'
    Check 'スタジオモードでプレビューと「反映」を出す' ([bool](Until 'confirm' { (Shown 'プレビュー') -and (Shown '反映') }))
    Use '画面試験 自席1（この端末）'
    # Names over プレビュー and 本番: both show one camera only after the take.
    Check '反映するまで本番は変わらない' ([bool](Until 'kept' { (Shown '別室 X1') -and (Shown '別室 X1＋画面試験 自席1') }))
    Press '反映'
    Check '「反映」で変わる' ([bool](Until 'taken' { -not (Shown '別室 X1＋画面試験 自席1') }))

    # tray: only used cameras keep running
    $before = Until 'both' { (Capturing) -eq 2 }
    $h = $win
    $locked = if (!$UpgradeTo) { [IO.File]::Open((Join-Path $data 'window.json'), 'OpenOrCreate', 'ReadWrite', 'None') }
    try {
        $null = [T.W]::PostMessageW($h, 0x10, 0, 0)
        if ($locked) { Check '位置を保存できない場合もトレイに移る' ([bool](Until 'tray' { -not [T.W]::IsWindowVisible($h) })) }
    } finally { if ($locked) { $locked.Dispose() } }
    Check 'ウィンドウを閉じると使わないカメラの受信と撮影が止まる' ($before -and (Until 'released' { (Capturing) -eq 1 }) -and -not [T.W]::IsWindowVisible($h))
    $second = StartApp # asks the running one to show its window, then ends
    Check '二重に起動しない' ($second.WaitForExit(10000))
    Check '開き直すと再開する' ([bool](Until 'resumed' { (Capturing) -eq 2 }))

    # restart (the output is saved half a second after the last change)
    Press '端末向け配信を停止'
    Start-Sleep -Milliseconds 700
    $p.Kill(); $null = $p.WaitForExit(5000)
    if ($UpgradeTo) { $App = (Resolve-Path -LiteralPath $UpgradeTo).Path }
    $p = StartApp '--background'
    Start-Sleep -Seconds 4
    $p.Refresh()
    Check '自動で開始したときは画面を出さない' (-not $p.HasExited -and $p.MainWindowHandle -eq 0)
    Check '自動起動で表示前に待ち受けを再開する' ([bool](Until 'listening' { (Send 'status').Peers[0].Connected }))
    $null = (StartApp).WaitForExit(10000)
    $win = Window $p
    Check '停止したまま再起動しても再開しない' ([bool](Until 'still stopped' { (FindLike '*端末向け配信を停止中') -and (Shown '端末向け配信を再開') }))
    Press '端末向け配信を再開'
    Check '再起動後に使用と配信を復元' ([bool](Until 'restored' { (Used '別室 X1') -and -not (Used '別室 X2') -and (IsOn '配信 画面試験 自席2（この端末）') }))
    Check '確認の設定も残る' ([bool](Until 'confirm kept' { Shown '反映' }))

    # receiving switched off for one PC, a camera switched off
    Press '設定'
    Press '接続'
    if ($KeepImage) { Start-Sleep -Milliseconds 300; Picture (Root) ($KeepImage -replace '\.png$', '-connect.png') }
    Toggle '映像を受信 別室'
    Check '「映像を受信」を切ると使用から外れ、送る側の撮影も止まる' ((Until 'rest' { (Capturing) -eq 0 }) -and (Until 'tile' { Find '受信する 別室 X1' }) -and (Send 'status').Peers[0].Connected)
    Toggle '映像を受信 別室'
    Check '戻すと受信も戻る' ([bool](Until 'again' { (Capturing) -eq 2 }))
    Press 'カメラ'
    $null = Until 'cameras' { Shown '有効 自席2' }
    Toggle '有効 自席2'
    Check '無効にしたカメラは枠からも相手の一覧からも消え、設定には残る' ((Until 'gone' { -not (Tile '画面試験 自席2（この端末）') -and @((Send 'status').Peers[0].Inputs).Count -eq 0 }) -and (Shown '有効 自席2'))
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-camera.png') }
    Press '閉じる'
    Press '設定'
    Press '接続'
    Press 'デスクトップアプリへ接続する'
    Press 'カメラで QR コードを読み取る'
    Check '無効のカメラは QR の読み取りに出さない' ((Until 'scan at once' { Shown '相手の PC の QR コードを映す' }) -and -not (Shown '自席2'))
    Press '閉じる'
    $p.Kill(); $null = $p.WaitForExit(5000)
    $p = StartApp
    $win = Window $p
    $null = Until 'tiles' { Tile '画面試験 自席1（この端末）' }
    Press '設定'
    Press 'カメラ'
    $kept = (Until 'cameras' { Shown '有効 自席2' }) -and -not (IsOn '有効 自席2') -and -not (Tile '画面試験 自席2（この端末）')
    Toggle '有効 自席2'
    Press '閉じる'
    Check '再起動しても無効のままで、戻すと配信も元に戻る' ($kept -and (Until 'enabled' { (Shown '配信 画面試験 自席2（この端末）') -and (IsOn '配信 画面試験 自席2（この端末）') }) -and -not (Used '画面試験 自席2（この端末）'))

    # as a display PC: the program of the other PC, and nothing else
    function Pick($name) { Press '設定'; Press '詳細'; (Until $name { Choice $name }).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }
    function Changed($name) { $h = Window $script:p $script:win; if ($h) { $script:win = $h; $script:role = $name }; [bool]$h }
    $kept = $p.Id
    $null = Until 'receiving' { FindLike '*中*' -and (Capturing) -gt 0 }
    Pick '表示'
    Check '受信中に役割を変えると、切れるものを示して確認する' ((Until 'asked' { FindLike '*いったん切断されます：*別室*を受信中*' }) -and (Shown '切断して切り替える'))
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-role-ask.png') }
    Press 'やめる'
    Check '「やめる」で元の役割のまま続ける' ((Until 'kept' { -not (Shown '切断して切り替える') }) -and (Choice '送受信').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected -and (Capturing) -gt 0)
    Press '閉じる'
    Pick '表示'
    $began = Get-Date
    Press '切断して切り替える'
    $done = Changed '表示'
    Check '確認するとアプリを終了せずに画面が変わる' ($done -and -not $p.HasExited -and $p.Id -eq $kept -and (Until 'display' { Shown '受信機の本番' }) -and (Get-Content (Join-Path $data 'profile.json') -Raw | ConvertFrom-Json).Role -eq 'Display') ('{0:0.0}秒' -f ((Get-Date) - $began).TotalSeconds)
    Check '切り替えた後、登録した相手とつながり直す' ([bool](Until 'reconnected' { (Send 'status').Peers[0].Connected }))
    $null = Send 'select' @{ input = "$((Send 'status').DeviceId)/test-1" }
    $null = Until 'program' { $null = Send 'cut'; (Send 'status').Program }
    Check '表示機は許可されるまで、することを案内する' ((Until 'told' { Shown '受信機で「本番の映像を送る」をオンにしてください' }) -and (Shown '受信機の本番') -and -not (Shown 'カメラや端末を追加') -and -not (Shown '端末向け配信を停止') -and -not (Shown 'シーンを保存'))
    $null = Send 'program-to' @{ deviceId = $me; on = $true }
    Check '許可すると受信機の本番を映す' ((Until 'live' { FindLike '出力*遅延*' }) -and (Shown '接続先：別室') -and (Send 'status').Program.Count -eq 1)
    Start-Sleep -Milliseconds 800
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-display.png') }
    Press '全画面'
    $null = Until 'full' { Second '全画面 - ' }
    Start-Sleep -Milliseconds 300
    $p.Kill(); $null = $p.WaitForExit(5000)
    $p = StartApp '--background'
    $win = Window $p
    Check '表示機は自動で開始したときも画面を出し、全画面を続ける' ([bool](Until 'full again' { Second '全画面 - ' }))
    Key ([IntPtr](Second '全画面 - ').Current.NativeWindowHandle) 0x1B
    Check '表示機でも Esc で戻り、次からは全画面にしない' ((Until 'closed' { -not (Second '全画面 - ') }) -and -not (Get-Content (Join-Path $data 'profile.json') -Raw | ConvertFrom-Json).FullScreen)
    $null = Until 'live again' { FindLike '出力*遅延*' }
    Press '設定'
    Check '表示機の設定にカメラとブラウザーはない' ((Until 'basic' { Shown '会議アプリへの出力' }) -and -not (Find 'カメラ') -and (& { Press '接続'; Until 'peer' { Shown 'この受信機を映す 別室' } }) -and -not (Find 'ブラウザーからの接続を使う') -and -not (Find '映像を受信 別室'))
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-display-settings.png') }
    Press '閉じる'
    $null = Send 'program-to' @{ deviceId = $me; on = $false }
    Check '許可を取り消すと止まる' ([bool](Until 'ended' { Shown '受信機で「本番の映像を送る」をオンにしてください' }))
    Pick '送受信'
    Check '送受信がないときは、確認せずにすぐ変わる' ((Changed '送受信') -and (Until 'both' { Shown 'カメラや端末を追加' }))
    $null = Until 'tiles' { Tile '画面試験 自席1（この端末）' }

    # settings: four parts, 解除 in two steps, registration by address
    Press '設定'
    Check '設定は「基本」から' ((Until 'basic' { Shown 'スタジオモード（プレビュー画面で確認して「反映」を押したら配信に反映する）' }) -and -not (FindLike '端末ID*'))
    Press '詳細'
    Check '端末IDは「詳細」にある' ([bool](Until 'detail' { FindLike '端末ID*' }))
    Press '接続'
    Press '解除 別室'
    Check '1回目では解除しない' ((Until 'armed' { Find 'もう一度押すと解除 別室' }) -and @((Send 'status').Peers).Count -eq 1)
    Check '4秒で元に戻る' ([bool](Until 'disarmed' { Find '解除 別室' } 8))
    Press '解除 別室'
    Start-Sleep -Milliseconds 700
    Press 'もう一度押すと解除 別室'
    Check '2回目で解除する' ([bool](Until 'revoked' { -not (FindLike '*解除 別室') }))
    $null = Send 'revoke' @{ deviceId = (Send 'status').Peers[0].DeviceId }
    Check '仲介サーバーは「接続」になく「詳細」にあり、接続先とわかる' (-not (Shown '仲介サーバーへの接続（次回起動時）') -and (& { Press '詳細'; Until 'broker' { Shown '仲介サーバーへの接続（次回起動時）' } }) -and (Find '接続先のアドレス'))
    if ($KeepImage) { Picture (Root) ($KeepImage -replace '\.png$', '-detail.png') }
    Press '接続'
    Press 'デスクトップアプリへ接続する'
    Press '見つからないとき'
    Enter 'ポート' (($started.data ?? $started).Control -replace '.*:')
    Enter 'PIN' '12a'
    Press '登録する'
    Check '6桁でない PIN は送らずに案内' ([bool](Until 'format' { FindLike '*6桁の PIN を入力*' }))
    Enter 'PIN' '１２３ ４５６'
    Press '登録する'
    Check 'PIN の受付がないと日本語で案内' ([bool](Until 'closed' { FindLike '相手の PC で「別端末のカメラを追加する」*' }))
    Enter 'PIN' (Send 'pair-open').pin
    Press '登録する'
    Check 'アドレスと PIN で登録できる' ([bool](Until 'registered' { FindLike '* を登録しました' }))
    Press '戻る'
    Check '設定から開いた画面は「戻る」で設定の「接続」に戻る' ([bool](Until 'settings' { Shown '登録済みの相手' }))
    Press '閉じる'

    # a phone that tells its lenses (made here, loopback only): the adjust window offers them instead of the motor buttons
    Press 'カメラや端末を追加'
    $code = Until 'code' { Code }
    $url = [uri](Find 'ブラウザーで開くアドレス').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    $origin = $url.GetLeftPart('Authority')
    $r = Invoke-WebRequest "$origin/api/pair" -Method Post -ContentType 'application/json' -Headers @{ Origin = $origin } -Body (@{ code = $code; label = '試験スマホ' } | ConvertTo-Json)
    Check '登録に使われたら名前を出し、次のQRに替わる' ([bool](Until 'phone added' { (Shown '試験スマホ を登録しました') -and (Code) -and (Code) -ne $code -and (Shown '登録用の QR コード') }))
    Press '閉じる'
    $phone = [Net.WebSockets.ClientWebSocket]::new()
    $phone.Options.SetRequestHeader('Origin', $origin)
    $phone.Options.SetRequestHeader('Cookie', ("$($r.Headers['Set-Cookie'])" -split ';')[0])
    $phone.ConnectAsync([uri]($origin -replace '^http', 'ws' -replace '$', '/ws/camera'), [Threading.CancellationToken]::None).Wait(5000) | Out-Null
    function Tell($more) {
        $m = @{ lenses = @(@{ id = '1'; name = '背面カメラ' }, @{ id = '2'; name = '背面望遠カメラ' }) } + $more | ConvertTo-Json -Compress
        $phone.SendAsync([ArraySegment[byte]][Text.Encoding]::UTF8.GetBytes($m), 'Text', $true, [Threading.CancellationToken]::None).Wait(5000) | Out-Null
    }
    Tell @{ lens = '1' }
    $null = Until 'phone' { Find '調整 試験スマホ 背面カメラ（ブラウザー）' }
    Press '調整 試験スマホ 背面カメラ（ブラウザー）'
    function Status($name) { $e = Find $name; $e -and $e.Current.ItemStatus -eq '使用中' }
    Check 'スマホの「カメラ調整」はレンズを出し、首振りのボタンを出さない' ((Until 'lenses' { Status '背面カメラ' }) -and (Shown '背面望遠カメラ') -and -not (Find '望遠') -and -not (Find '左'))
    if ($KeepImage) { Picture ((Root).FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like 'カメラ調整*' } | Select-Object -First 1) $KeepImage }
    Press '背面望遠カメラ'
    $asked = ''
    $buffer = [byte[]]::new(64)
    foreach ($i in 1..5) {
        $got = $phone.ReceiveAsync([ArraySegment[byte]]$buffer, [Threading.CancellationToken]::None)
        if (-not $got.Wait(5000)) { break }
        $asked = [Text.Encoding]::UTF8.GetString($buffer, 0, $got.Result.Count)
        if ($asked -like 'lens:*') { break }
    }
    Check 'レンズを押すとスマホに伝わり、使用中の印が移る' ($asked -eq 'lens:2' -and (Until 'chosen' { Status '背面望遠カメラ' }) -and -not (Status '背面カメラ')) $asked
    Tell @{ lens = '1'; failed = '2' }
    Check 'スマホが開けなければ知らせて元の印に戻る' ((Until 'failed' { Shown 'レンズを切り替えられませんでした' }) -and (Status '背面カメラ'))
    $phone.Dispose()
    if ($script:logs) { Get-Content (Join-Path $data 'logs/*') | Select-Object -Last 30 }
} catch { $failed++; Write-Host "NG   $($_.Exception.Message) ($($_.ScriptStackTrace -split "`n" | Select-Object -First 3))" }
finally {
    if ($p -and $p.HasExited -and $p.ExitCode -notin 0, -1) { $failed++; Write-Host "NG   アプリが異常終了しました（$($p.ExitCode)）" }
    Remove-Item $testKey -Recurse -ErrorAction SilentlyContinue
    foreach ($x in @($p; Running; $node)) { if ($x -and -not $x.HasExited) { $x.Kill(); $null = $x.WaitForExit(5000) } }
    Start-Sleep -Milliseconds 300
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
$failed -eq 0 ? 'すべて合格' : "$failed 件が不合格"
exit $failed
