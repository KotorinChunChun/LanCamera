#requires -Version 7
# Nine separate browser registrations, synthetic JPEG on loopback. No physical or virtual camera.
param([string]$Cli = (Join-Path $PSScriptRoot '../src/LanCamera.Cli/bin/Release/net10.0-windows/lancam.exe'))
$ErrorActionPreference='Stop'
$dir=Join-Path ([IO.Path]::GetTempPath()) ("LanCameraSlotTest-"+[guid]::NewGuid().ToString('N'))
$si=[Diagnostics.ProcessStartInfo]::new($Cli)
$si.UseShellExecute=$false
$si.CreateNoWindow=$true
$si.RedirectStandardInput=$si.RedirectStandardOutput=$true
$si.StandardOutputEncoding=$si.StandardInputEncoding=[Text.UTF8Encoding]::new($false)
foreach ($v in 'node','--data',$dir,'--test','--name','SlotTest','--role','receiver','--output','none','--no-cameras','--remote','--remote-port','0','--remote-http'){$si.ArgumentList.Add($v)}
$seq=0
function Read-SlotTestEvent {
  $line=$receiver.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(8)).GetAwaiter().GetResult()
  if(!$line){throw 'no response'}; $line|ConvertFrom-Json
}
function Invoke-SlotTestCommand($command,$options=@{}) {
  $script:seq++
  $receiver.StandardInput.WriteLine((@{cmd=$command;id="$script:seq"}+$options | ConvertTo-Json -Compress))
  do{$r=Read-SlotTestEvent; if($r.event -eq 'error'){throw "failed $command"}}until($r.event -eq 'result' -and $r.Id -eq "$script:seq")
  return $r.Result
}
function Open-SlotTestSocket([string]$cookie) {
  $ws=[Net.WebSockets.ClientWebSocket]::new()
  $ws.Options.SetRequestHeader('Origin',$origin)
  $ws.Options.SetRequestHeader('Cookie',$cookie)
  $ws.ConnectAsync([uri]($origin.Replace('http://','ws://')+'/ws/camera'),$cancel.Token).GetAwaiter().GetResult()|Out-Null
  return $ws
}
function Send-SlotTestSample($ws,$expected=1){
  $ws.SendAsync([ArraySegment[byte]]$image,'Binary',$true,$cancel.Token).GetAwaiter().GetResult()|Out-Null
  foreach($j in 1..25){
    $s=Invoke-SlotTestCommand 'status'
    if(@($s.Browsers|Where-Object {$_.Receiving -and $_.Connected}).Count -eq $expected){return $s.Browsers.Count}
    Start-Sleep -Milliseconds 60
  }
  throw 'receiver did not decode synthetic JPEG'
}
function End-SlotTestClient($ws,$remaining=0) {
  $ws.CloseOutputAsync('NormalClosure','done',$cancel.Token).GetAwaiter().GetResult()|Out-Null
  $ws.Dispose()
  foreach($j in 1..25){
    $s=Invoke-SlotTestCommand 'status'
    if(@($s.Browsers|Where-Object Connected).Count -eq $remaining){return}
    Start-Sleep -Milliseconds 60
  }
  throw 'camera remained active'
}
$cancel=[Threading.CancellationTokenSource]::new(45000)
Add-Type -AssemblyName System.Drawing
$picture=[Drawing.Bitmap]::new(320,180)
$ms=[IO.MemoryStream]::new()
try {
  $ms.WriteByte(3)
  $picture.Save($ms,[Drawing.Imaging.ImageFormat]::Jpeg)
  $image=$ms.ToArray()
}finally{$picture.Dispose();$ms.Dispose()}
$receiver=[Diagnostics.Process]::Start($si)
try {
  $first=Read-SlotTestEvent
  $u=[uri]$first.Remote
  if($first.event -ne 'started' -or $u.Scheme -ne 'http' -or $u.Host -ne '127.0.0.1' -or !$u.IsLoopback -or $first.Sources.Count -ne 0){throw 'test isolation'}
  $origin=$u.GetLeftPart('Authority')
  $cookies=@()
  $opened=@()
  foreach ($i in 1..9){
    $pair=Invoke-SlotTestCommand 'remote-pair' @{seconds=60}
    $r=Invoke-WebRequest "$origin/api/pair" -Method Post -ContentType 'application/json' -Headers @{Origin=$origin} -Body (@{code=$pair.code;label="Trial$i"}|ConvertTo-Json) -TimeoutSec 6
    if($r.StatusCode -ne 200){throw 'registration'}
    $cookie=("$($r.Headers['Set-Cookie'])" -split ';')[0]
    $cookies+=$cookie
    if($i -eq 1){
      $firstId=(Invoke-SlotTestCommand 'remote-devices')[0].Id
      $null=Invoke-SlotTestCommand 'remote-roles' @{browser=$firstId;roles='Camera'}
    }
    $client=Open-SlotTestSocket $cookie
    $count=Send-SlotTestSample $client
    if($count -ne [Math]::Min(8,$i)){throw "unexpected slot count: $count"}
    End-SlotTestClient $client
  }
  $entries=@(Invoke-SlotTestCommand 'remote-devices')
  $saved=@($entries | Where-Object Id -eq $firstId)
  if($entries.Count -ne 9 -or $saved.Count -ne 1){throw 'registration lost'}
  $state=Invoke-WebRequest "$origin/api/state" -Headers @{Cookie=$cookies[0]} -TimeoutSec 6
  $caps=$state.Content|ConvertFrom-Json
  if(!$caps.canCamera -or $caps.canControl){throw 'camera-only role changed'}
  'OK sequential: 9 decoded, 9 registrations, 8 slots, first camera-only role preserved'
  foreach($i in 0..7){$opened+=Open-SlotTestSocket $cookies[$i]}
  foreach($j in 1..35){
    $before=Invoke-SlotTestCommand 'status'
    if(@($before.Browsers|Where-Object Connected).Count -eq 8){break}
    Start-Sleep -Milliseconds 50
  }
  if(@($before.Browsers|Where-Object Connected).Count -ne 8){throw 'cannot fill all 8 slots'}
  foreach($ws in $opened){$ws.SendAsync([ArraySegment[byte]]$image,'Binary',$true,$cancel.Token).GetAwaiter().GetResult()|Out-Null}
  $null=Send-SlotTestSample $opened[0] 8
  $client=Open-SlotTestSocket $cookies[8]
  $buf=[byte[]]::new(1800)
  $close=$client.ReceiveAsync([ArraySegment[byte]]$buf,$cancel.Token).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
  if([int]$close.CloseStatus -ne 4002){throw 'ninth admission must be rejected'}
  $client.Dispose()
  $after=Invoke-SlotTestCommand 'status'
  if(!$after.BrowserCameraLimitReached -or @($after.Browsers|Where-Object Connected).Count -ne 8){throw 'limit not shown'}
  if(Compare-Object $before.Browsers.Name $after.Browsers.Name){throw 'sender replaced'}
  'OK simultaneous: 8 active, ninth rejected (4002), receiver limit reported'
  End-SlotTestClient $opened[0] 7
  $client=Open-SlotTestSocket $cookies[8]
  foreach($ws in $opened[1..7]){$ws.SendAsync([ArraySegment[byte]]$image,'Binary',$true,$cancel.Token).GetAwaiter().GetResult()|Out-Null}
  $null=Send-SlotTestSample $client 8
  if((Invoke-SlotTestCommand 'status').BrowserCameraLimitReached){throw 'stale limit notice'}
  if(@(Invoke-SlotTestCommand 'remote-devices').Count -ne 9){throw 'registration lost after retry'}
  'OK retry: ninth decoded after one stop, notice cleared, no revocation'
}finally{
  if($client){$client.Dispose()}
  foreach($ws in $opened){$ws.Dispose()}
  $cancel.Dispose()
  if(!$receiver.HasExited){$receiver.StandardInput.WriteLine('{"id":"end","cmd":"quit"}');$receiver.StandardInput.Close();if(!$receiver.WaitForExit(5500)){throw 'check test receiver exit'}}
  $rc=$receiver.ExitCode
  $receiver.Dispose()
  if((Test-Path -LiteralPath $dir) -and (Split-Path $dir -Leaf) -match '^LanCameraSlotTest-[a-f0-9]{32}$' -and (Split-Path $dir -Parent) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and (Resolve-Path -LiteralPath $dir).Path -eq $dir){Remove-Item -LiteralPath $dir -Recurse -Force}
  if($rc){throw "receiver failed: $rc"}
}
