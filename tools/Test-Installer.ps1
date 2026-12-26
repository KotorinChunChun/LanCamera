#requires -Version 7
<#
.SYNOPSIS
  LanCamera の MSI をインストールせずに検査する (Windows Installer の DB を読み取り専用で開く)。
.DESCRIPTION
  検査項目: perMachine (ALLUSERS=1), 版と UpgradeCode, Program Files への配置, 仮想カメラの COM 登録
  (HKLM, InprocServer32 = [#VirtualCamera.dll], ThreadingModel=Both, 自己登録なし), スタート メニューの
  ショートカット, MajorUpgrade (ダウングレード禁止), .NET 10 共有フレームワークの起動条件 (ステージの
  *.runtimeconfig.json が要求する全フレームワークに検査と日本語の中止メッセージがあること),
  ファイアウォール規則 (LanCamera.exe 単位・Private のみ・受信 TCP/UDP の 2 件), サービス登録なし, 署名 (任意)。
  1 件でも NG なら終了コード 1。
  -Stage を省略すると MSI と同じフォルダーの stage を使う。
.EXAMPLE
  pwsh tools/Test-Installer.ps1 .artifacts/v0.1.13/release/LanCamera-0.1.13-x64.msi
  pwsh tools/Test-Installer.ps1 .artifacts/installer-test/out/LanCamera-0.1.13-x64.msi -Stage .artifacts/stage
  pwsh tools/Test-Installer.ps1 <msi> -Thumbprint 0123...   # 署名者の拇印も確認
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)][string]$MsiPath,
    [string]$Thumbprint = '',
    [string]$Stage = ''   # staging folder the MSI was built from (default: <MSI folder>\stage)
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$expectedUpgradeCode = '{5FBF8417-51A0-4CC8-A4DF-1A58C86A1D6F}'
$expectedVersion = '0.1.13'
$clsid = '{24B627AD-423E-4969-9527-7B82393C219F}' # LCM_VCAM_SOURCE_CLSID_STRING
$NET_FW_PROFILE2_PRIVATE = 2
$NET_FW_IP_PROTOCOL_TCP = 6
$NET_FW_IP_PROTOCOL_UDP = 17

$MsiPath = [IO.Path]::GetFullPath($MsiPath)
if (-not (Test-Path -LiteralPath $MsiPath -PathType Leaf)) { throw "MSI が見つかりません: $MsiPath" }
$Stage = [IO.Path]::GetFullPath($(if ($Stage) { $Stage } else { Join-Path (Split-Path -Parent $MsiPath) 'stage' }))

$script:failures = 0
$script:passes = 0
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { $script:passes++; Write-Host "[OK] $name$(if ($detail) { "  ($detail)" })" }
    else { $script:failures++; Write-Host "[NG] $name$(if ($detail) { "  ($detail)" })" -ForegroundColor Red }
}

function Invoke-Com($obj, [string]$member, [Reflection.BindingFlags]$kind, [object[]]$argList = @()) {
    return $obj.GetType().InvokeMember($member, $kind, $null, $obj, $argList)
}
$M = [Reflection.BindingFlags]::InvokeMethod
$P = [Reflection.BindingFlags]::GetProperty

$installer = New-Object -ComObject WindowsInstaller.Installer
$db = Invoke-Com $installer 'OpenDatabase' $M @($MsiPath, 0)   # 0 = msiOpenDatabaseModeReadOnly

function Get-Rows([string]$sql, [string[]]$columns) {
    $view = Invoke-Com $db 'OpenView' $M @($sql)
    [void](Invoke-Com $view 'Execute' $M)
    $rows = [Collections.Generic.List[object]]::new()
    while ($true) {
        $rec = Invoke-Com $view 'Fetch' $M
        if ($null -eq $rec) { break }
        $o = [ordered]@{}
        for ($i = 0; $i -lt $columns.Count; $i++) { $o[$columns[$i]] = [string](Invoke-Com $rec 'StringData' $P @($i + 1)) }
        $rows.Add([pscustomobject]$o)
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($rec)
    }
    [void](Invoke-Com $view 'Close' $M)
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    return , $rows
}
function Get-Tables { (Get-Rows 'SELECT `Name` FROM `_Tables`' @('Name')) | ForEach-Object Name }

try {
    Write-Host "MSI: $MsiPath"
    $tables = @(Get-Tables)

    # --- Property / Summary ---------------------------------------------------------------
    $props = @{}
    foreach ($r in (Get-Rows 'SELECT `Property`,`Value` FROM `Property`' @('Property', 'Value'))) { $props[$r.Property] = $r.Value }
    Check 'ALLUSERS=1 (perMachine)' ($props['ALLUSERS'] -eq '1') "ALLUSERS=$($props['ALLUSERS'])"
    Check 'MSIINSTALLPERUSER なし' (-not $props.ContainsKey('MSIINSTALLPERUSER'))
    Check "ProductVersion=$expectedVersion" ($props['ProductVersion'] -eq $expectedVersion) $props['ProductVersion']
    Check 'UpgradeCode 固定値' ($props['UpgradeCode'] -eq $expectedUpgradeCode) $props['UpgradeCode']
    Check 'ProductCode あり (GUID)' ($props['ProductCode'] -match '^\{[0-9A-F-]{36}\}$') $props['ProductCode']
    Check 'ProductName=LanCamera' ($props['ProductName'] -eq 'LanCamera')

    $summary = Invoke-Com $db 'SummaryInformation' $P @(0)
    $template = [string](Invoke-Com $summary 'Property' $P @(7))
    $wordCount = [int](Invoke-Com $summary 'Property' $P @(15))
    Check 'Summary Template が x64' ($template -like 'x64;*') $template
    Check 'Summary WordCount: 昇格要求あり (bit3=0)' (($wordCount -band 8) -eq 0) "WordCount=$wordCount"

    # --- Directory / File -----------------------------------------------------------------
    $dirs = @{}
    foreach ($r in (Get-Rows 'SELECT `Directory`,`Directory_Parent`,`DefaultDir` FROM `Directory`' @('Directory', 'Parent', 'DefaultDir'))) { $dirs[$r.Directory] = $r }
    $inst = $dirs['INSTALLFOLDER']
    Check 'INSTALLFOLDER = ProgramFiles64Folder\LanCamera' ($inst -and $inst.Parent -eq 'ProgramFiles64Folder' -and ($inst.DefaultDir -split '\|')[-1] -eq 'LanCamera') "$($inst.Parent)\$($inst.DefaultDir)"

    $components = @{}
    foreach ($r in (Get-Rows 'SELECT `Component`,`Directory_`,`Attributes`,`KeyPath` FROM `Component`' @('Component', 'Directory', 'Attributes', 'KeyPath'))) { $components[$r.Component] = $r }
    $files = Get-Rows 'SELECT `File`,`Component_`,`FileName` FROM `File`' @('File', 'Component', 'FileName')
    function Get-LongName([string]$n) { ($n -split '\|')[-1] }
    function Get-DirPath([string]$d) {
        $parts = @()
        while ($d -and $d -ne 'INSTALLFOLDER' -and $dirs.ContainsKey($d)) { $parts = @((Get-LongName (($dirs[$d].DefaultDir -split ':')[-1]))) + $parts; $d = $dirs[$d].Parent }
        if ($d -ne 'INSTALLFOLDER') { return $null }
        return ($parts -join '\')
    }
    $fileMap = @{}
    foreach ($f in $files) {
        $rel = Get-DirPath $components[$f.Component].Directory
        $key = if ($rel) { "$rel\$(Get-LongName $f.FileName)" } elseif ($null -ne $rel) { Get-LongName $f.FileName } else { $null }
        if ($key) { $fileMap[$key.ToLowerInvariant()] = $f }
    }
    foreach ($need in 'LanCamera.exe', 'lancam.exe', 'LanCamera.VirtualCamera.dll', 'LanCamera.Media.dll', 'broker\LanCamera.Broker.exe') {
        Check "ファイル $need が INSTALLFOLDER 配下" ($fileMap.ContainsKey($need.ToLowerInvariant()))
    }
    if ($fileMap.ContainsKey('bouncycastle.cryptography.dll')) {
        Check 'BouncyCastle のライセンスを同梱' ($fileMap.ContainsKey('bouncycastle-license.md'))
    }
    if ($fileMap.ContainsKey('zxing.dll')) {
        Check 'ZXing.Net のライセンスを同梱' ($fileMap.ContainsKey('zxing.net-license.txt'))
    }
    if ($fileMap.ContainsKey('microsoft.web.webview2.core.dll')) {
        Check 'WebView2 のライセンスを同梱' ($fileMap.ContainsKey('webview2-license.txt'))
    }
    Check '*.pdb を含まない' (-not ($files | Where-Object { (Get-LongName $_.FileName) -like '*.pdb' }))
    Write-Host ("     ファイル数 {0}" -f $files.Count)

    $vcam = $fileMap['lancamera.virtualcamera.dll']
    $exe = $fileMap['lancamera.exe']

    # --- COM registration -----------------------------------------------------------------
    $reg = Get-Rows 'SELECT `Registry`,`Root`,`Key`,`Name`,`Value`,`Component_` FROM `Registry`' @('Registry', 'Root', 'Key', 'Name', 'Value', 'Component')
    $inprocKey = "SOFTWARE\Classes\CLSID\$clsid\InprocServer32"
    $default = @($reg | Where-Object { $_.Root -eq '2' -and $_.Key -ieq $inprocKey -and $_.Name -eq '' })
    $tm = @($reg | Where-Object { $_.Root -eq '2' -and $_.Key -ieq $inprocKey -and $_.Name -eq 'ThreadingModel' })
    Check 'COM: HKLM InprocServer32 (既定値) = [#LanCamera.VirtualCamera.dll]' ($default.Count -eq 1 -and $vcam -and $default[0].Value -eq "[#$($vcam.File)]") ($default | ForEach-Object Value)
    Check 'COM: ThreadingModel=Both' ($tm.Count -eq 1 -and $tm[0].Value -eq 'Both') ($tm | ForEach-Object Value)
    Check 'COM: 登録は DLL と同じコンポーネント' ($default.Count -eq 1 -and $vcam -and $default[0].Component -eq $vcam.Component)
    Check 'COM: HKCU (Root=1) / HKCR (Root=0) への書込なし' (-not ($reg | Where-Object { $_.Root -in '0', '1' -and $_.Key -like "*$clsid*" }))
    $selfReg = @(if ($tables -contains 'SelfReg') { (Get-Rows 'SELECT `File_` FROM `SelfReg`' @('File')) | ForEach-Object { $_ } })
    Check 'SelfReg (DllRegisterServer) を使わない' ($selfReg.Count -eq 0)

    # --- Shortcut -------------------------------------------------------------------------
    $sc = Get-Rows 'SELECT `Shortcut`,`Directory_`,`Name`,`Target`,`Icon_`,`IconIndex` FROM `Shortcut`' @('Shortcut', 'Directory', 'Name', 'Target', 'Icon', 'IconIndex')
    $menu = @($sc | Where-Object { $_.Directory -eq 'ProgramMenuFolder' -and (Get-LongName $_.Name) -eq 'LanCamera' })
    Check 'スタート メニューのショートカット LanCamera → LanCamera.exe' ($menu.Count -eq 1 -and $exe -and $menu[0].Target -eq "[#$($exe.File)]") ($menu | ForEach-Object Target)

    $icons = (Get-Rows 'SELECT `Name` FROM `Icon`' @('Name'))
    Check '共通アイコンをMSIに格納' ([bool]($icons | Where-Object Name -eq 'LanCamera.ico'))
    Check 'スタートのアイコン' ($menu.Count -eq 1 -and $menu[0].Icon -eq 'LanCamera.ico' -and $menu[0].IconIndex -eq '0')
    Check 'インストール済みアプリのアイコン' ($props['ARPPRODUCTICON'] -eq 'LanCamera.ico')

    # --- Upgrade --------------------------------------------------------------------------
    $up = Get-Rows 'SELECT `UpgradeCode`,`VersionMin`,`VersionMax`,`Attributes`,`ActionProperty` FROM `Upgrade`' @('UpgradeCode', 'Min', 'Max', 'Attributes', 'ActionProperty')
    Check 'Upgrade: 旧版の検出と削除 (WIX_UPGRADE_DETECTED)' ([bool]($up | Where-Object { $_.UpgradeCode -eq $expectedUpgradeCode -and $_.ActionProperty -eq 'WIX_UPGRADE_DETECTED' }))
    Check 'Upgrade: 同じ版の修正ビルドも更新できる' ([bool]($up | Where-Object { $_.UpgradeCode -eq $expectedUpgradeCode -and $_.ActionProperty -eq 'WIX_UPGRADE_DETECTED' -and $_.Max -eq $expectedVersion -and (([int]$_.Attributes) -band 512) }))
    Check 'Upgrade: 新版の検出のみ (WIX_DOWNGRADE_DETECTED, OnlyDetect)' ([bool]($up | Where-Object { $_.UpgradeCode -eq $expectedUpgradeCode -and $_.ActionProperty -eq 'WIX_DOWNGRADE_DETECTED' -and (([int]$_.Attributes) -band 2) }))
    $seq = Get-Rows 'SELECT `Action`,`Condition`,`Sequence` FROM `InstallExecuteSequence`' @('Action', 'Condition', 'Sequence')
    $steps = @{}
    foreach ($step in $seq) { $steps[$step.Action] = [int]$step.Sequence }
    Check '旧版の削除は更新処理の開始後、新ファイルの配置前' ($steps.InstallInitialize -gt 0 -and $steps.InstallInitialize -lt $steps.RemoveExistingProducts -and $steps.RemoveExistingProducts -lt $steps.InstallFiles)
    Check '削除時にスタート・登録・ファイルを処理' ($steps.RemoveShortcuts -gt 0 -and $steps.RemoveRegistryValues -gt 0 -and $steps.RemoveFiles -gt 0)
    Check 'ユーザーの設定と秘密情報を同梱しない' (-not ($fileMap.Keys | Where-Object { $_ -match '(^|\\)(profile\.json|output\.json|trust\.dat|remote-browsers\.bin|identity|logs)(\\|$)|\.(log|pfx|key|pem)$' }))
    Check '全ファイルが製品フォルダー配下' ($files.Count -eq $fileMap.Count)
    Check '永続化するインストール部品なし' (-not ($components.Values | Where-Object { [int]$_.Attributes -band 16 }))
    Check '操作マニュアル同梱' ($fileMap.ContainsKey('guide.html'))

    $lc = Get-Rows 'SELECT `Condition`,`Description` FROM `LaunchCondition`' @('Condition', 'Description')
    $down = @($lc | Where-Object Condition -eq 'NOT WIX_DOWNGRADE_DETECTED')
    Check 'ダウングレード禁止メッセージ (日本語)' ($down.Count -eq 1 -and $down[0].Description -match '[\u3040-\u30FF]') ($down | ForEach-Object Description)

    # --- .NET 10 shared frameworks ---------------------------------------------------------
    # Required frameworks come from the stage's *.runtimeconfig.json (every exe, broker\ included), so a framework
    # added to any project fails this check until the MSI gets a matching check + launch condition.
    # Japanese name expected in each refusal message, per framework.
    $fwMessage = @{
        'Microsoft.NETCore.App'        = '\.NET ランタイム 10'
        'Microsoft.WindowsDesktop.App' = '\.NET 10 デスクトップ ランタイム'
        'Microsoft.AspNetCore.App'     = 'ASP\.NET Core ランタイム 10'
    }
    $required = [ordered]@{}   # framework name -> list of "file(version)"
    if (Test-Path -LiteralPath $Stage -PathType Container) {
        foreach ($exeName in 'LanCamera.exe','lancam.exe','broker/LanCamera.Broker.exe') {
            $version = (Get-Item -LiteralPath (Join-Path $Stage $exeName)).VersionInfo.FileVersion
            Check "$exeName の版とMSIの一致" ($version -eq "$expectedVersion.0") $version
        }
        # Compare rendered icons, including the small size used by the taskbar.
        function Get-IconPixels([string]$path, [int]$size) {
            $icon = [Drawing.Icon]::ExtractIcon($path, 0, $size)
            if (!$icon) { throw "アイコンなし $path" }
            $image = $icon.ToBitmap()
            $stream = [IO.MemoryStream]::new()
            try {
                $image.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
                return [Convert]::ToBase64String($stream.ToArray())
            } finally {
                $stream.Dispose()
                $image.Dispose()
                $icon.Dispose()
            }
        }
        foreach ($size in 16,32,48,256) {
            $expected = Get-IconPixels (Join-Path $PSScriptRoot '../src/Icons/LanCamera.ico') $size
            foreach ($binary in 'LanCamera.exe','lancam.exe','broker/LanCamera.Broker.exe') {
                $actual = Get-IconPixels (Join-Path $Stage $binary) $size
                Check "$binary 共通アイコン ${size}px" ($actual -ceq $expected)
            }
        }
        $rcFiles = @(Get-ChildItem -LiteralPath $Stage -Recurse -File -Filter '*.runtimeconfig.json')
        Check "ステージの runtimeconfig.json あり" ($rcFiles.Count -gt 0) "$($rcFiles.Count) 件: $Stage"
        foreach ($rc in $rcFiles) {
            $relRc = [IO.Path]::GetRelativePath($Stage, $rc.FullName)
            $opt = (Get-Content -LiteralPath $rc.FullName -Raw | ConvertFrom-Json).runtimeOptions
            $list = @()
            if ($opt.PSObject.Properties['frameworks']) { $list += @($opt.frameworks) }
            if ($opt.PSObject.Properties['framework']) { $list += @($opt.framework) }
            Check "${relRc}: 共有フレームワーク指定あり (framework-dependent)" ($list.Count -gt 0) (($list | ForEach-Object { "$($_.name) $($_.version)" }) -join ', ')
            foreach ($f in $list) {
                if (-not $required.Contains($f.name)) { $required[$f.name] = [Collections.Generic.List[string]]::new() }
                $required[$f.name].Add("$relRc($($f.version))")
            }
        }
    } else { Check "ステージ フォルダーあり (-Stage で指定)" $false $Stage }

    $netTable = $tables | Where-Object { $_ -like '*NetFxDotNetCheck*' } | Select-Object -First 1
    $nc = @(if ($netTable) { (Get-Rows "SELECT ``RuntimeType``,``Platform``,``Version``,``RollForward``,``Property`` FROM ``$netTable``" @('RuntimeType', 'Platform', 'Version', 'RollForward', 'Property')) | ForEach-Object { $_ } })
    Check '.NET 検査テーブルあり' ([bool]$netTable) (($nc | ForEach-Object { "$($_.Property)=$($_.RuntimeType) $($_.Platform) $($_.Version) $($_.RollForward)" }) -join '; ')
    foreach ($name in $required.Keys) {
        $versions = @($required[$name] | ForEach-Object { [version]($_ -replace '^.*\(([^)]+)\)$', '$1') })
        $maxVer = ($versions | Measure-Object -Maximum).Maximum
        $needMajor = $maxVer.Major
        # A check for this framework: x64, same major, not newer than what the exes ask for, roll forward within major.
        $chk = @($nc | Where-Object {
                $_.RuntimeType -eq $name -and $_.Platform -eq 'x64' -and $_.RollForward -eq 'minor' -and
                ([version]$_.Version).Major -eq $needMajor -and [version]$_.Version -le ($versions | Measure-Object -Minimum).Minimum })
        Check ".NET 検査: $name x64 $needMajor.x (RollForward=minor)" ($chk.Count -ge 1) ("必要: " + ($required[$name] -join ', '))
        # A launch condition that refuses the install when that check did not succeed, with a Japanese message naming it.
        $cond = @($lc | Where-Object { $c = $_; $chk | Where-Object { $c.Condition -eq "Installed OR $($_.Property) = `"0`"" } })
        $pattern = $fwMessage[$name]
        Check "起動条件: $name が無ければ中止 (日本語で名指し)" ($cond.Count -ge 1 -and $pattern -and ($cond | Where-Object { $_.Description -match $pattern -and $_.Description -match '[\u3040-\u30FF]' -and $_.Description -match 'x64' })) (($cond | ForEach-Object Condition) -join '; ')
    }
    foreach ($s in 'InstallUISequence', 'InstallExecuteSequence') {
        $rows = Get-Rows "SELECT ``Action``,``Sequence`` FROM ``$s``" @('Action', 'Sequence')
        $cas = @($rows | Where-Object Action -like '*DotNetCompatibilityCheck*')
        $lcRow = $rows | Where-Object Action -eq 'LaunchConditions' | Select-Object -First 1
        Check "${s}: .NET 検査が LaunchConditions より前" ($cas.Count -ge 1 -and $lcRow -and -not ($cas | Where-Object { [int]$_.Sequence -ge [int]$lcRow.Sequence })) "$(($cas | ForEach-Object Sequence) -join ',') < $($lcRow.Sequence)"
    }

    # --- Firewall -------------------------------------------------------------------------
    $fwTable = $tables | Where-Object { $_ -match '^Wix\d*FirewallException$' } | Select-Object -First 1
    if ($fwTable) {
        $fw = Get-Rows "SELECT ``Name``,``RemoteAddresses``,``Port``,``Protocol``,``Program``,``Profile``,``Direction``,``Action``,``EdgeTraversal``,``ServiceName``,``Component_`` FROM ``$fwTable``" @('Name', 'Remote', 'Port', 'Protocol', 'Program', 'Profile', 'Direction', 'Action', 'Edge', 'Service', 'Component')
        foreach ($r in $fw) { Write-Host ("     規則: {0} protocol={1} profile={2} program={3} remote={4} port={5} direction={6} edge={7}" -f $r.Name, $r.Protocol, $r.Profile, $r.Program, $r.Remote, $r.Port, $r.Direction, $r.Edge) }
        Check 'ファイアウォール規則は 2 件' ($fw.Count -eq 2) "$($fw.Count) 件"
        Check '全規則が Private プロファイルのみ' ($fw.Count -gt 0 -and -not ($fw | Where-Object { [int]$_.Profile -ne $NET_FW_PROFILE2_PRIVATE }))
        Check '全規則が LanCamera.exe 単位' ($fw.Count -gt 0 -and $exe -and -not ($fw | Where-Object { $_.Program -ne "[#$($exe.File)]" }))
        Check '全規則が受信 (Direction 未指定=受信 または 1)' (-not ($fw | Where-Object { $_.Direction -notin '', '1' }))
        # -2147483648 = MSI_NULL_INTEGER (column not set)
        Check 'ポートは LanCamera の既定値だけ (TCP 47600,47602 / UDP 47599,47601)' ((@($fw | Where-Object { [int]$_.Protocol -eq $NET_FW_IP_PROTOCOL_TCP -and $_.Port -eq '47600,47602' }).Count -eq 1) -and (@($fw | Where-Object { [int]$_.Protocol -eq $NET_FW_IP_PROTOCOL_UDP -and $_.Port -eq '47599,47601' }).Count -eq 1))
        Check 'サービス・エッジ トラバーサル指定なし' (-not ($fw | Where-Object { $_.Service -or ($_.Edge -notin '', '0', '-2147483648') }))
        Check 'TCP と UDP が各 1 件' ((@($fw | Where-Object { [int]$_.Protocol -eq $NET_FW_IP_PROTOCOL_TCP }).Count -eq 1) -and (@($fw | Where-Object { [int]$_.Protocol -eq $NET_FW_IP_PROTOCOL_UDP }).Count -eq 1))
        Check '接続元はローカル サブネットに限定' (-not ($fw | Where-Object { $_.Remote -ne 'LocalSubnet' })) (($fw | ForEach-Object Remote) -join ',')
        $broker = $fileMap['broker\lancamera.broker.exe']
        Check 'ブローカー用の規則なし' (-not ($broker -and ($fw | Where-Object { $_.Program -eq "[#$($broker.File)]" -or $_.Component -eq $broker.Component })))
    } else { Check 'ファイアウォール規則テーブルあり' $false }

    # --- No services ----------------------------------------------------------------------
    $svc = @(if ($tables -contains 'ServiceInstall') { (Get-Rows 'SELECT `Name` FROM `ServiceInstall`' @('Name')) | ForEach-Object { $_ } })
    Check 'サービス登録なし (ServiceInstall 空)' ($svc.Count -eq 0)
} finally {
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($db)
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
}

# --- Signature (optional) -------------------------------------------------------------------
$sig = Get-AuthenticodeSignature -LiteralPath $MsiPath
if ($Thumbprint) {
    $t = ($Thumbprint -replace '\s', '').ToUpperInvariant()
    Check 'MSI の署名がこのPCで有効' ($sig.Status -eq 'Valid') "Status=$($sig.Status)"
    Check 'MSI の署名者拇印が一致' ($sig.SignerCertificate -and $sig.SignerCertificate.Thumbprint -eq $t) "Status=$($sig.Status)"
} else {
    Write-Host ("[--] 署名: {0} {1}" -f $sig.Status, ($sig.SignerCertificate ? $sig.SignerCertificate.Subject : '(未署名)'))
}

Write-Host ''
Write-Host ("結果: OK {0} / NG {1}" -f $script:passes, $script:failures)
if ($script:failures -gt 0) { exit 1 }
