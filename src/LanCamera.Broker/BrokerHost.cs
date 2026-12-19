using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LanCamera.Broker.Client;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace LanCamera.Broker;

public sealed class BrokerHostOptions
{
    /// <summary>https URLs to listen on. Only IP literals or "localhost"; port 0 picks a free port.</summary>
    public IList<string> Urls { get; init; } = ["https://127.0.0.1:0"];

    /// <summary>Required to listen on anything other than loopback.</summary>
    public bool AllowRemote { get; init; }

    /// <summary>TLS certificate with private key. Null generates an ephemeral self-signed loopback certificate.</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>When a self-signed certificate is generated, its public part (.cer) is written here for pinning.</summary>
    public string? SelfSignedCertificateExportPath { get; init; }

    /// <summary>broker.json path (loaded and watched for changes). When null, <see cref="Config"/> is used.</summary>
    public string? ConfigPath { get; init; }

    public BrokerConfig? Config { get; init; }

    /// <summary>Where enrollments/revocations are persisted. Null keeps them in memory only.</summary>
    public string? StatePath { get; init; }

    public Action<ILoggingBuilder>? ConfigureLogging { get; init; }

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>Running broker instance.</summary>
public sealed class BrokerHostHandle : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly BrokerHub _hub;
    private readonly ITimer _sweeper;
    private readonly FileSystemWatcher? _watcher;
    private readonly bool _ownsCertificate;
    private int _disposed;

    internal BrokerHostHandle(WebApplication app, BrokerHub hub, ITimer sweeper, FileSystemWatcher? watcher,
        IReadOnlyList<Uri> urls, X509Certificate2 certificate, bool ownsCertificate)
    {
        _app = app;
        _hub = hub;
        _sweeper = sweeper;
        _watcher = watcher;
        Urls = urls;
        Certificate = certificate;
        _ownsCertificate = ownsCertificate;
    }

    public IReadOnlyList<Uri> Urls { get; }
    public Uri BaseUri => Urls[0];
    public X509Certificate2 Certificate { get; }

    public BrokerStats GetStats() => _hub.GetStats();

    internal BrokerHub Hub => _hub;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _watcher?.Dispose();
        await _sweeper.DisposeAsync().ConfigureAwait(false);
        _hub.CloseAll((int)WebSocketCloseStatus.EndpointUnavailable, BrokerReasons.ServerShutdown);
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            try
            {
                await _app.StopAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // forced shutdown
            }
        }
        await _app.DisposeAsync().ConfigureAwait(false);
        if (_ownsCertificate) Certificate.Dispose();
    }
}

public static class BrokerHost
{
    private const string AdminDevicesPrefix = "/admin/devices/";

    public static async Task<BrokerHostHandle> StartAsync(BrokerHostOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var endpoints = options.Urls.Select(u => ParseListenUrl(u, options.AllowRemote)).ToList();
        if (endpoints.Count == 0) throw new ArgumentException("at least one URL is required", nameof(options));

        var config = options.ConfigPath is not null ? BrokerConfig.Load(options.ConfigPath) : options.Config ?? new BrokerConfig();
        config.Validate();
        var statePath = options.StatePath;

        var ownsCert = options.Certificate is null;
        var cert = options.Certificate ?? DevCertificate.Create(TimeSpan.FromDays(30));
        if (ownsCert && options.SelfSignedCertificateExportPath is not null)
        {
            await File.WriteAllBytesAsync(options.SelfSignedCertificateExportPath, cert.Export(X509ContentType.Cert), cancellationToken).ConfigureAwait(false);
        }
        if (!cert.HasPrivateKey) throw new ArgumentException("certificate has no private key", nameof(options));

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter("System", LogLevel.Warning);
        if (options.ConfigureLogging is not null) options.ConfigureLogging(builder.Logging);
        else builder.Logging.AddSimpleConsole(o => o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffK ");
        // request-line logs carry URL paths (e.g. admin device ids); keep them out regardless of caller settings
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Http.Result", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Routing", LogLevel.Warning);

        var limits = config.Limits;
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxConcurrentConnections = limits.MaxConnections + 16;
            k.Limits.MaxConcurrentUpgradedConnections = limits.MaxConnections;
            k.Limits.MaxRequestBodySize = 4096;
            k.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            foreach (var ep in endpoints)
            {
                k.Listen(ep, lo =>
                {
                    lo.Protocols = HttpProtocols.Http1;
                    lo.UseHttps(cert);
                });
            }
        });

        var app = builder.Build();
        var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
        var log = loggerFactory.CreateLogger("LanCamera.Broker");
        var registry = new DeviceRegistry(config, statePath);
        var hub = new BrokerHub(registry, limits, options.TimeProvider, log);
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();

        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            await next(ctx).ConfigureAwait(false);
        });

        app.MapGet(BrokerProtocol.HealthPath, () => Results.Text("ok"));

        app.Map(BrokerProtocol.ConnectPath, async ctx =>
        {
            if (!ctx.Request.IsHttps || !ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            // native clients send no Origin; refuse browser pages (cross-site WebSocket hijacking)
            if (ctx.Request.Headers.Origin.Count > 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!hub.TryAcquireConnection())
            {
                log.LogWarning("connection refused: {Reason}", BrokerReasons.TooManyConnections);
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            try
            {
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
                {
                    KeepAliveInterval = TimeSpan.FromSeconds(15),
                    KeepAliveTimeout = TimeSpan.FromSeconds(15),
                    DangerousEnableCompression = false,
                }).ConfigureAwait(false);
                var session = new BrokerSession(ws, hub, log, limits.OutboundQueuePerConnection);
                log.LogInformation("conn {Conn} opened", session.ConnectionId);
                await session.RunAsync(lifetime.ApplicationStopping).ConfigureAwait(false);
            }
            finally
            {
                hub.ReleaseConnection();
            }
        });

        app.MapDelete(AdminDevicesPrefix + "{id}", (HttpContext ctx, string id) =>
        {
            var status = CheckAdmin(ctx, registry.AdminTokenHash);
            if (status != StatusCodes.Status200OK)
            {
                log.LogWarning("admin request refused status {Status}", status);
                return Results.StatusCode(status);
            }
            if (!BrokerProtocol.IsValidDeviceId(id)) return Results.BadRequest();
            var was = registry.Revoke(id);
            var (closed, dropped) = hub.Evict(id);
            log.LogInformation("admin revoked device {Dev} (was allowed: {Was})", id[..8], was);
            return Results.Json(new AdminRevokeResult(was, closed, dropped), BrokerAdminJsonContext.Default.AdminRevokeResult);
        });

        var sweeper = options.TimeProvider.CreateTimer(_ =>
        {
            try
            {
                hub.Sweep();
            }
            catch (Exception ex)
            {
                log.LogWarning("sweep failed {ErrorType}", ex.GetType().Name);
            }
        }, null, options.SweepInterval, options.SweepInterval);

        FileSystemWatcher? watcher = null;
        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
            if (options.ConfigPath is not null)
            {
                watcher = WatchConfig(options.ConfigPath, registry, hub, log);
            }
        }
        catch
        {
            await sweeper.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
            if (ownsCert) cert.Dispose();
            throw;
        }

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        var urls = addresses.Select(a => new Uri(a.Replace("://[::]", "://[::1]", StringComparison.Ordinal)
            .Replace("://0.0.0.0", "://127.0.0.1", StringComparison.Ordinal) + "/")).ToList();
        log.LogInformation("broker listening on {Count} endpoint(s)", urls.Count);
        return new BrokerHostHandle(app, hub, sweeper, watcher, urls, cert, ownsCert);
    }

    /// <summary>Parses an https listen URL. Throws for http, host names, paths, or non-loopback without allowRemote.</summary>
    public static IPEndPoint ParseListenUrl(string url, bool allowRemote)
    {
        ArgumentNullException.ThrowIfNull(url);
        var normalized = url.Replace("://*", "://0.0.0.0", StringComparison.Ordinal).Replace("://+", "://0.0.0.0", StringComparison.Ordinal);
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)) throw new ArgumentException("invalid URL: " + url, nameof(url));
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("only https URLs are supported", nameof(url));
        }
        if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query)) throw new ArgumentException("URL must not contain a path", nameof(url));
        IPAddress ip;
        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)) ip = IPAddress.Loopback;
        else if (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out ip!)) throw new ArgumentException("host must be an IP address or localhost", nameof(url));
        if (!IPAddress.IsLoopback(ip) && !allowRemote)
        {
            throw new ArgumentException("non-loopback listen address requires --allow-remote", nameof(url));
        }
        return new IPEndPoint(ip, uri.Port);
    }

    /// <summary>Admin requests must come from loopback and carry the bearer token whose hash is configured.</summary>
    internal static int CheckAdmin(HttpContext ctx, string? adminTokenHash)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip is null) return StatusCodes.Status403Forbidden;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (!IPAddress.IsLoopback(ip)) return StatusCodes.Status403Forbidden;
        if (adminTokenHash is null) return StatusCodes.Status403Forbidden;
        var auth = ctx.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        if (!auth.StartsWith(prefix, StringComparison.Ordinal) || auth.Length - prefix.Length is < 1 or > 256)
        {
            return StatusCodes.Status401Unauthorized;
        }
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(auth[prefix.Length..]));
        var expected = Convert.FromHexString(adminTokenHash);
        return CryptographicOperations.FixedTimeEquals(presented, expected) ? StatusCodes.Status200OK : StatusCodes.Status401Unauthorized;
    }

    private static FileSystemWatcher WatchConfig(string configPath, DeviceRegistry registry, BrokerHub hub, ILogger log)
    {
        var full = Path.GetFullPath(configPath);
        var watcher = new FileSystemWatcher(Path.GetDirectoryName(full)!, Path.GetFileName(full))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
        };
        var gate = new Lock();
        Timer? debounce = null;
        void Reload()
        {
            BrokerConfig cfg;
            try
            {
                cfg = BrokerConfig.Load(full);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                log.LogWarning("config reload failed ({ErrorType}); keeping previous config", ex.GetType().Name);
                return;
            }
            var lost = registry.ApplyConfig(cfg);
            foreach (var d in lost) hub.Evict(d);
            log.LogInformation("config reloaded; {Count} device(s) lost admission", lost.Count);
        }
        void OnChange(object? s, FileSystemEventArgs e)
        {
            lock (gate)
            {
                debounce?.Dispose();
                debounce = new Timer(_ => Reload(), null, TimeSpan.FromMilliseconds(150), Timeout.InfiniteTimeSpan);
            }
        }
        watcher.Changed += OnChange;
        watcher.Created += OnChange;
        watcher.Renamed += (s, e) => OnChange(s, e);
        watcher.EnableRaisingEvents = true;
        return watcher;
    }
}

public sealed record AdminRevokeResult(bool WasAllowed, int ClosedSessions, int DroppedPending);

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(AdminRevokeResult))]
internal sealed partial class BrokerAdminJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}

/// <summary>Self-signed ECDSA P-256 certificate for loopback testing (localhost, 127.0.0.1, ::1).</summary>
public static class DevCertificate
{
    public static X509Certificate2 Create(TimeSpan validity)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=LanCamera Broker dev loopback", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = req.CreateSelfSigned(now.AddMinutes(-5), now + validity);
        // SChannel cannot use ephemeral keys for a TLS server: round-trip through PKCS#12
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }
}
