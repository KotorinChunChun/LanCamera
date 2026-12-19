using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using LanCamera.Broker.Client;
using Microsoft.Extensions.Logging;

namespace LanCamera.Broker.Tests;

/// <summary>A device identity (ECDSA P-256) as the Runtime layer would hold it.</summary>
internal sealed class TestDevice : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public TestDevice()
    {
        Spki = _key.ExportSubjectPublicKeyInfo();
        Id = BrokerProtocol.ComputeDeviceId(Spki);
    }

    public byte[] Spki { get; }
    public string Id { get; }
    public ConcurrentBag<byte[]> Signatures { get; } = [];

    public byte[] Sign(ReadOnlySpan<byte> data)
    {
        var sig = _key.SignData(data, HashAlgorithmName.SHA256);
        Signatures.Add(sig);
        return sig;
    }

    public bool Verify(ReadOnlySpan<byte> data, ReadOnlySpan<byte> sig) =>
        BrokerProtocol.VerifyEcdsaP256(Spki, data, sig);

    public void Dispose() => _key.Dispose();
}

internal sealed class CapturedLog
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public string All => string.Join("\n", Lines);
}

internal sealed class CapturingLoggerProvider(CapturedLog sink) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new L(sink, categoryName);

    public void Dispose()
    {
    }

    private sealed class L(CapturedLog sink, string cat) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var extra = state is IEnumerable<KeyValuePair<string, object?>> kvs ? string.Join(",", kvs.Select(kv => kv.Key + "=" + kv.Value)) : "";
            sink.Lines.Enqueue($"{logLevel} {cat} {formatter(state, exception)} [{extra}] {exception}");
        }
    }
}

internal sealed class BrokerTestHost : IAsyncDisposable
{
    private BrokerTestHost(BrokerHostHandle handle, CapturedLog log)
    {
        Handle = handle;
        Log = log;
    }

    public BrokerHostHandle Handle { get; private set; }
    public CapturedLog Log { get; }
    public Uri Uri => Handle.BaseUri;
    public X509Certificate2 Certificate => Handle.Certificate;

    public static async Task<BrokerTestHost> StartAsync(BrokerConfig? config = null, string? configPath = null,
        X509Certificate2? cert = null, string url = "https://127.0.0.1:0", string? statePath = null)
    {
        var log = new CapturedLog();
        var handle = await BrokerHost.StartAsync(new BrokerHostOptions
        {
            Urls = [url],
            Config = config,
            ConfigPath = configPath,
            Certificate = cert,
            StatePath = statePath,
            ConfigureLogging = b =>
            {
                b.SetMinimumLevel(LogLevel.Trace);
                b.AddFilter("Microsoft", LogLevel.Trace);
                b.AddFilter("System", LogLevel.Trace);
                b.AddProvider(new CapturingLoggerProvider(log));
            },
        });
        return new BrokerTestHost(handle, log);
    }

    public static BrokerConfig Allow(params TestDevice[] devices) => new()
    {
        AllowedDevices = [.. devices.Select(d => d.Id)],
        AdminTokenSha256 = BrokerConfig.HashToken(AdminToken),
    };

    public const string AdminToken = "admin-test-token-6f3a9c1e";

    public BrokerClient CreateClient(TestDevice device, string? enrollmentToken = null, Func<ReadOnlySpan<byte>, byte[]>? sign = null,
        Func<X509Certificate2, bool>? validator = null, bool osValidation = false)
    {
        return new BrokerClient(new BrokerClientOptions
        {
            ServerUri = Uri,
            DeviceId = device.Id,
            PublicKeySpki = device.Spki,
            Sign = sign ?? device.Sign,
            EnrollmentToken = enrollmentToken,
            ServerCertificateValidator = osValidation ? null : validator ?? BrokerClientOptions.PinCertificate(Certificate),
            ReconnectMin = TimeSpan.FromMilliseconds(100),
            ReconnectMax = TimeSpan.FromMilliseconds(400),
            AckTimeout = TimeSpan.FromSeconds(5),
            ConnectTimeout = TimeSpan.FromSeconds(5),
        });
    }

    public async Task<BrokerClient> ConnectAsync(TestDevice device)
    {
        var c = CreateClient(device);
        await c.StartAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await c.WaitUntilOnlineAsync(cts.Token);
        return c;
    }

    public HttpClient CreateHttpClient()
    {
        var pin = BrokerClientOptions.PinCertificate(Certificate);
#pragma warning disable CA2000 // handler is owned by HttpClient
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, c, _, _) => c is not null && pin(c),
        };
#pragma warning restore CA2000
        return new HttpClient(handler) { BaseAddress = Uri };
    }

    public async ValueTask DisposeAsync() => await Handle.DisposeAsync();
}

/// <summary>Raw protocol client for malformed/hostile inputs.</summary>
internal sealed class RawConnection : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly byte[] _buf = new byte[64 * 1024];

    public byte[]? Nonce { get; private set; }
    public WebSocket Socket => _ws;

    public static async Task<RawConnection> OpenAsync(BrokerTestHost host)
    {
        var c = new RawConnection();
        var pin = BrokerClientOptions.PinCertificate(host.Certificate);
        c._ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => cert is X509Certificate2 x && pin(x);
        await c._ws.ConnectAsync(BrokerClient.BuildConnectUri(host.Uri), CancellationToken.None);
        var ch = await c.ReceiveAsync();
        Assert.Equal("challenge", ch!.Type);
        c.Nonce = ch.Nonce;
        return c;
    }

    public static async Task<RawConnection> OpenAuthenticatedAsync(BrokerTestHost host, TestDevice d)
    {
        var c = await OpenAsync(host);
        await c.SendAsync(new BrokerWireMessage
        {
            Type = "hello",
            DeviceId = d.Id,
            PublicKey = d.Spki,
            Signature = d.Sign(BrokerProtocol.BuildHelloSigningInput(c.Nonce, d.Id)),
        });
        var w = await c.ReceiveAsync();
        Assert.Equal("welcome", w?.Type);
        return c;
    }

    public Task SendAsync(BrokerWireMessage msg) =>
        SendRawAsync(JsonSerializer.SerializeToUtf8Bytes(msg, BrokerJsonContext.Default.BrokerWireMessage));

    public async Task SendRawAsync(byte[] bytes) =>
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>Returns the next message, or null when the server closed the connection.</summary>
    public async Task<BrokerWireMessage?> ReceiveAsync(int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var count = 0;
        while (true)
        {
            var r = await _ws.ReceiveAsync(_buf.AsMemory(count), cts.Token);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            count += r.Count;
            if (r.EndOfMessage) break;
        }
        return JsonSerializer.Deserialize(_buf.AsSpan(0, count), BrokerJsonContext.Default.BrokerWireMessage);
    }

    /// <summary>Reads until the server closes; returns the close code.</summary>
    public async Task<int?> WaitCloseAsync(int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            while (await ReceiveAsync(Math.Max(1, timeoutMs - (int)sw.ElapsedMilliseconds)) is not null)
            {
            }
        }
        catch (WebSocketException)
        {
            return -1;
        }
        return (int?)_ws.CloseStatus;
    }

    public ValueTask DisposeAsync()
    {
        _ws.Abort();
        _ws.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal static class Wait
{
    public static async Task UntilAsync(Func<bool> cond, int timeoutMs = 5000, string? what = null)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("timed out waiting for " + (what ?? "condition"));
            await Task.Delay(10);
        }
    }

    public static async Task<BrokerState> ForStateAsync(BrokerClient c, Func<BrokerState, bool> pred, int timeoutMs = 5000)
    {
        await UntilAsync(() => pred(c.State), timeoutMs, "state");
        return c.State;
    }
}

/// <summary>Collects Delivered events.</summary>
internal sealed class Inbox
{
    public ConcurrentQueue<(string From, string RequestId, byte[] Payload)> Items { get; } = new();

    public Inbox(BrokerClient c) => c.Delivered += (f, r, p) => Items.Enqueue((f, r, p));

    public Task<(string From, string RequestId, byte[] Payload)> NextAsync(int timeoutMs = 5000) => Task.Run(async () =>
    {
        await Wait.UntilAsync(() => !Items.IsEmpty, timeoutMs, "delivery");
        Items.TryDequeue(out var x);
        return x;
    });
}
