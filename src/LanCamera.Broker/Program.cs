using System.Security.Cryptography.X509Certificates;
using LanCamera.Broker;

return await BrokerProgram.MainAsync(args).ConfigureAwait(false);

internal static class BrokerProgram
{
    private const string Usage = """
        LanCamera.Broker - optional connection broker (HTTPS/WSS only, loopback by default)

        Usage:
          LanCamera.Broker --urls https://127.0.0.1:<port> --config broker.json
                           (--cert <pfx> [--cert-password-file <file>] | --dev-self-signed <out.cer>)
                           [--state <broker.state.json>] [--allow-remote]
          LanCamera.Broker hash-token        (reads a token from stdin, prints its SHA-256 hex for broker.json)

        Options:
          --urls                 ';'-separated https URLs. Default https://127.0.0.1:0 (free port).
          --config               broker.json (AllowedDevices, EnrollmentTokens, AdminTokenSha256, Limits). Hot reloaded.
          --state                enrollment/revocation state file. Default: <config>.state.json
          --cert                 PKCS#12 server certificate.
          --cert-password-file   file containing the PKCS#12 password.
          --dev-self-signed      generate a loopback self-signed certificate and write its .cer for client pinning.
          --allow-remote         permit non-loopback listen addresses.
        """;

    public static async Task<int> MainAsync(string[] args)
    {
        if (args.Length > 0 && args[0] == "hash-token")
        {
            var token = (await Console.In.ReadLineAsync().ConfigureAwait(false))?.Trim();
            if (string.IsNullOrEmpty(token))
            {
                await Console.Error.WriteLineAsync("empty token").ConfigureAwait(false);
                return 2;
            }
            Console.WriteLine(BrokerConfig.HashToken(token));
            return 0;
        }

        string? urls = null, config = null, state = null, cert = null, certPw = null, devCer = null;
        var allowRemote = false;
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException("missing value for " + args[i]);
            switch (args[i])
            {
                case "--urls": urls = Next(); break;
                case "--config": config = Next(); break;
                case "--state": state = Next(); break;
                case "--cert": cert = Next(); break;
                case "--cert-password-file": certPw = Next(); break;
                case "--dev-self-signed": devCer = Next(); break;
                case "--allow-remote": allowRemote = true; break;
                case "-h" or "--help" or "/?":
                    Console.WriteLine(Usage);
                    return 0;
                default:
                    await Console.Error.WriteLineAsync("unknown option " + args[i] + Environment.NewLine + Usage).ConfigureAwait(false);
                    return 2;
            }
        }
        if ((cert is null) == (devCer is null))
        {
            await Console.Error.WriteLineAsync("specify exactly one of --cert or --dev-self-signed" + Environment.NewLine + Usage).ConfigureAwait(false);
            return 2;
        }

        X509Certificate2? certificate = null;
        if (cert is not null)
        {
            var pw = certPw is null ? null : (await File.ReadAllTextAsync(certPw).ConfigureAwait(false)).TrimEnd('\r', '\n');
            certificate = X509CertificateLoader.LoadPkcs12FromFile(cert, pw);
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        BrokerHostHandle host;
        try
        {
            host = await BrokerHost.StartAsync(new BrokerHostOptions
            {
                Urls = (urls ?? "https://127.0.0.1:0").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                AllowRemote = allowRemote,
                Certificate = certificate,
                SelfSignedCertificateExportPath = devCer,
                ConfigPath = config,
                StatePath = state ?? (config is null ? null : Path.ChangeExtension(config, ".state.json")),
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException or System.Text.Json.JsonException
                                       or System.Security.Cryptography.CryptographicException)
        {
            await Console.Error.WriteLineAsync("startup failed: " + ex.Message).ConfigureAwait(false);
            certificate?.Dispose();
            return 1;
        }

        await using (host.ConfigureAwait(false))
        {
            foreach (var u in host.Urls) Console.WriteLine("Listening: " + u);
            if (devCer is not null) Console.WriteLine("Pin certificate: " + Path.GetFullPath(devCer));
            try
            {
                await Task.Delay(Timeout.Infinite, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Ctrl+C
            }
        }
        certificate?.Dispose();
        return 0;
    }
}
