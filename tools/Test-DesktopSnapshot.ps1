#requires -Version 7
# Application-owned WPF renders. No desktop capture, clipboard access, physical camera or virtual output.
param(
    [string]$Exe = (Join-Path $PSScriptRoot '../src/LanCamera.App/bin/Release/net10.0-windows10.0.19041.0/LanCamera.exe'),
    [string]$Out = (Join-Path $PSScriptRoot ("../.artifacts/snapshot-" + [guid]::NewGuid().ToString('N')))
)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
if (Test-Path -LiteralPath $Out) { throw '新しい出力先を指定してください' }
$dir = (New-Item -ItemType Directory -Path $Out).FullName
$null = New-Item -ItemType Directory -Path "$dir/profile"
$sources = 1..2 | ForEach-Object { @{Index=$_;Width=1280;Height=720;Fps=30;Label="自席$_"} }
@{
    Name='画面試験';Role='Both';TestProfile=$true;ControlPort=0;MediaPort=0;RemotePort=0
    DiscoveryEnabled=$false;RemoteControlEnabled=$true;RemoteInsecureLoopbackHttp=$false
    PhysicalCamerasEnabled=$false;RegisterVirtualCamera=$false;OutputChannel=$null
    TestSourcesAllowed=$false;TestSources=@($sources);AutoUseReceived=$false;JoinQrOff=$true
} | ConvertTo-Json -Depth 5 | Set-Content "$dir/profile/profile.json" -Encoding utf8NoBOM

# Trust only this one test connection with the displayed SHA-256 and a matching host name.
Add-Type -TypeDefinition @'
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
public static class LanCameraSnapshotCertificate {
    public static bool Matches(int port, string fingerprint) {
        using var client = new TcpClient("127.0.0.1", port);
        client.ReceiveTimeout = client.SendTimeout = 5000;
        using var tls = new SslStream(client.GetStream(), false, (sender, cert, chain, errors) =>
            cert != null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
            cert.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
        tls.AuthenticateAsClient("127.0.0.1");
        return tls.IsAuthenticated && tls.IsEncrypted;
    }
}
'@
$arguments = @('--test','--data',('"' + $dir + '/profile"'),'--ui-snapshot',('"' + $dir + '/shots"'))
$process = Start-Process -FilePath $Exe -ArgumentList $arguments -WindowStyle Hidden -PassThru
try {
    $check = "$dir/shots/pairing-checks.json"
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (!$process.HasExited -and $timer.Elapsed.TotalSeconds -lt 75 -and !(Test-Path -LiteralPath $check)) {
        Start-Sleep -Milliseconds 200
    }
    $data = Get-Content -LiteralPath $check -Raw | ConvertFrom-Json
    if ($data.Width -ne 900 -or $data.Height -ne 600) { throw 'window size' }
    foreach ($name in 'helpVisible','backVisible','sameCode','emptyDisabled','editUpdates','addressEnabled','grouped','matches') {
        if ($data.$name -ne $true) { throw "pairing: $name" }
    }
    if ($data.hash -cnotmatch '^[A-F0-9]{64}$' -or ![LanCameraSnapshotCertificate]::Matches($data.port, $data.hash)) {
        throw 'TLS certificate mismatch'
    }
    if (!$process.WaitForExit(45000) -or $process.ExitCode) { throw 'snapshot exit' }
    foreach ($name in 'add-all','certificate-example','meeting-planned','meeting-cancel','meeting-taken','meeting-stop','settings-基本') {
        if (!(Test-Path -LiteralPath "$dir/shots/$name.png")) { throw "missing $name" }
    }
    "PASS 900x600, back bottom $($data.bottom), unchanged code, Copy, SHA-256 and TLS"
    "Review synthetic images in $dir/shots"
}
finally {
    if (!$process.HasExited -and !$process.WaitForExit(2000)) { $process.Kill(); $process.WaitForExit() }
    $process.Dispose()
}
