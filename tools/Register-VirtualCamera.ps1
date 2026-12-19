#requires -Version 7
<#
.SYNOPSIS
  LanCamera 仮想カメラの Media Source (LanCamera.VirtualCamera.dll) をコンピューター全体に登録 / 解除 / 状態確認する。
.DESCRIPTION
  Windows Camera Frame Server (LocalService) から見えるのは HKLM\SOFTWARE\Classes の登録だけなので、
  登録と解除には管理者権限が必要。-Status は一般ユーザーで実行できる。
.EXAMPLE
  pwsh tools/Register-VirtualCamera.ps1 -Status
  pwsh tools/Register-VirtualCamera.ps1 -DllPath 'C:\Program Files\LanCamera\LanCamera.VirtualCamera.dll'   # 管理者
  pwsh tools/Register-VirtualCamera.ps1 -Unregister                                                          # 管理者
#>
[CmdletBinding(DefaultParameterSetName = 'Register')]
param(
    [Parameter(ParameterSetName = 'Register')][string]$DllPath = '',
    [Parameter(ParameterSetName = 'Unregister', Mandatory)][switch]$Unregister,
    [Parameter(ParameterSetName = 'Status', Mandatory)][switch]$Status
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$clsid = '{24B627AD-423E-4969-9527-7B82393C219F}' # LCM_VCAM_SOURCE_CLSID_STRING (src/native/include/lancamera_vcam_ids.h)
$hklmKey = "Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\$clsid"
$hkcuKey = "Registry::HKEY_CURRENT_USER\Software\Classes\CLSID\$clsid"
$regsvr32 = Join-Path $env:SystemRoot 'System32\regsvr32.exe'

function Test-Elevated {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return ([Security.Principal.WindowsPrincipal]$id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-RegisteredPath([string]$key) {
    $inproc = Join-Path $key 'InprocServer32'
    if (-not (Test-Path -LiteralPath $inproc)) { return $null }
    $item = Get-Item -LiteralPath $inproc
    return [pscustomobject]@{
        Path           = [Environment]::ExpandEnvironmentVariables([string]$item.GetValue(''))
        ThreadingModel = [string]$item.GetValue('ThreadingModel')
    }
}

if ($Status) {
    $m = Get-RegisteredPath $hklmKey
    $u = Get-RegisteredPath $hkcuKey
    Write-Host "CLSID: $clsid"
    if ($m) {
        $exists = Test-Path -LiteralPath $m.Path -PathType Leaf
        Write-Host ("コンピューター全体 (HKLM): 登録済み  {0}  ThreadingModel={1}  ファイル={2}" -f $m.Path, $m.ThreadingModel, ($exists ? '存在' : '見つかりません'))
        if ($m.Path -like "$env:SystemDrive\Users\*") {
            Write-Warning 'DLL がユーザープロファイル配下にあります。Frame Server (LocalService) が読めない可能性があります。Program Files 等へ配置してください。'
        }
    } else {
        Write-Host 'コンピューター全体 (HKLM): 未登録  — Teams / Zoom に LanCamera は表示されません。'
    }
    if ($u) {
        Write-Warning ("ユーザー単位 (HKCU) にも登録があります: {0}。Frame Server からは見えないため、試験の残骸なら削除してください。" -f $u.Path)
    }
    $svc = Get-Service -Name FrameServer -ErrorAction SilentlyContinue
    if ($svc) { Write-Host ("Windows Camera Frame Server サービス: {0} (起動の種類 {1})" -f $svc.Status, $svc.StartType) }
    else { Write-Host 'Windows Camera Frame Server サービス: 見つかりません' }
    exit 0
}

if (-not (Test-Elevated)) {
    Write-Error '仮想カメラの登録・解除には管理者権限が必要です。管理者として PowerShell を起動して再実行してください（状態確認は -Status で一般ユーザーでも実行できます）。'
    exit 1
}

if ($Unregister) {
    $m = Get-RegisteredPath $hklmKey
    if (-not $m) { Write-Host '登録されていません。'; exit 0 }
    if (Test-Path -LiteralPath $m.Path -PathType Leaf) {
        & $regsvr32 /s /u $m.Path
        if ($LASTEXITCODE -ne 0) { Write-Error "regsvr32 /u に失敗しました (終了コード $LASTEXITCODE)"; exit 1 }
    } else {
        Remove-Item -LiteralPath $hklmKey -Recurse -Force
    }
    Write-Host '登録を解除しました。作成済みの永続仮想カメラは LanCamera の「仮想カメラを削除」で削除してください。'
    exit 0
}

if (-not $DllPath) {
    $DllPath = Join-Path $PSScriptRoot '..\.build\main\native\Release\LanCamera.VirtualCamera.dll'
}
$DllPath = [IO.Path]::GetFullPath($DllPath)
if (-not (Test-Path -LiteralPath $DllPath -PathType Leaf)) { Write-Error "DLL が見つかりません: $DllPath"; exit 1 }
if ($DllPath -like "$env:SystemDrive\Users\*") {
    Write-Warning 'DLL がユーザープロファイル配下にあります。Frame Server (LocalService) が読めない可能性があります。'
}
& $regsvr32 /s $DllPath
if ($LASTEXITCODE -ne 0) { Write-Error "regsvr32 に失敗しました (終了コード $LASTEXITCODE)"; exit 1 }
$m = Get-RegisteredPath $hklmKey
if (-not $m -or $m.Path -ne $DllPath) { Write-Error '登録を確認できませんでした。'; exit 1 }
Write-Host "登録しました: $DllPath"
