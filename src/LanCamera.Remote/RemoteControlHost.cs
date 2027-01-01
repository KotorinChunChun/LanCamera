using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using LanCamera.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LanCamera.Remote;

/// <summary>
/// HTTPS server for the browser page: controller and camera (v0.1.0 design 5; v0.0.1 security 4 / S09).
/// Every state change goes through <see cref="Switcher.Execute"/>; the host keeps no preview/program state.
/// </summary>
public sealed partial class RemoteControlHost : IAsyncDisposable
{
    internal const string CsrfHeader = "X-LanCamera-CSRF";
    internal const string SecureCookieName = "__Host-lancamera";
    internal const string InsecureCookieName = "lancamera-dev";
    private const int MaxEventStreams = 32;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly IRemoteControlTarget _target;
    private readonly RemoteServerOptions _options;
    private readonly ILogger? _log;
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly BrowserRegistry _browsers;
    private readonly PairingGate _pairing;
    private readonly byte[] _csrfKey = RandomNumberGenerator.GetBytes(32);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Notifier _notifier = new();
    private readonly object _startGate = new();
    private X509Certificate2? _certificate;
    private WebApplication? _app;
    private HashSet<string> _allowedHosts = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _allowedOrigins = new(StringComparer.OrdinalIgnoreCase);
    private string _cookieName = SecureCookieName;
    private long _listVersion;
    private int _eventStreams;
    private bool _started;
    private bool _disposed;

    public RemoteControlHost(IRemoteControlTarget target, RemoteServerOptions options)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.DataDirectory);
        if (options.DeviceLifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "DeviceLifetime must be positive.");
        _log = options.Logger;
        _browsers = new BrowserRegistry(options.DataDirectory, _time, m => _log?.LogWarning("remote: {Message}", m));
        _pairing = new PairingGate(_time);
        CertificateFingerprint = "";
    }

    public Uri? Url { get; private set; }

    /// <summary>SHA-256 of the server certificate (upper-case hex). Empty in the insecure test profile.</summary>
    public string CertificateFingerprint { get; private set; }

    public IReadOnlyList<RegisteredBrowser> Devices => _browsers.List();

    /// <summary>Opens a new one-time code (replaces any previous one). Show it on the PC only.</summary>
    public PairingCode OpenPairing(TimeSpan validFor, bool scanOnly = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var code = _pairing.Open(validFor, scanOnly);
        _log?.LogInformation("remote: pairing opened until {Expires:O}", code.ExpiresAt);
        return code;
    }

    /// <summary>False once the code was used, ran out or was replaced.</summary>
    public bool IsPairingOpen(PairingCode code) => _pairing.IsOpen((code ?? throw new ArgumentNullException(nameof(code))).Code);

    public void ClosePairing(PairingCode code) => _pairing.Close((code ?? throw new ArgumentNullException(nameof(code))).Code);

    /// <summary>Revokes a browser immediately: its cookie stops working and its event streams are closed.</summary>
    public bool Revoke(string browserId)
    {
        if (string.IsNullOrEmpty(browserId)) return false;
        var ok = _browsers.Revoke(browserId);
        if (ok) _target.ForgetBrowser(browserId);
        _log?.LogInformation("remote: revoke device={Device} result={Result}", Short(browserId), ok ? "Done" : "NotFound");
        return ok;
    }

    /// <summary>Limits a browser to camera or controller. Takes effect at once: open video connections end.</summary>
    public bool SetRoles(string browserId, BrowserRoles roles)
    {
        if (string.IsNullOrEmpty(browserId) || !_browsers.SetRoles(browserId, roles)) return false;
        if (!roles.HasFlag(BrowserRoles.Camera)) foreach (var id in _browsers.SamePerson(browserId)) _target.ForgetBrowser(id);
        _log?.LogInformation("remote: roles device={Device} roles={Roles}", Short(browserId), roles);
        OnTargetChanged(); // the page reloads its state
        return true;
    }

    /// <summary>
    /// Connects a device of the SharePoint page. A person seen for the first time may only send a camera; the person
    /// at this PC may also control it. Null when the list of browsers is full.
    /// </summary>
    public RemoteTunnel? OpenTunnel(PageVisitor visitor, Func<string, bool> connected, Action<int, byte[]> send, Action<int> closed, Action<int> ended)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Url is not { } url) throw new InvalidOperationException("Not started.");
        var label = SanitizeLabel($"{(visitor.PersonName is { Length: > 20 } n ? n[..20] : visitor.PersonName)} {visitor.DeviceName}");
        if (_browsers.RegisterVisitor(visitor.PersonId, visitor.DeviceId, label, _options.DeviceLifetime, visitor.Own ? BrowserRoles.Both : BrowserRoles.Camera, connected) is not { } r) return null;
        _log?.LogInformation("remote: page visitor device={Device}", Short(r.Entry.Id));
        OnTargetChanged();
        return new RemoteTunnel(url, CertificateFingerprint, _cookieName + "=" + r.Token, r.Entry, send, closed, ended);
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        lock (_startGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) throw new InvalidOperationException("Already started.");
            _started = true;
        }
        var bind = _options.BindAddress ?? throw new InvalidOperationException("BindAddress is required.");
        var insecure = _options.AllowInsecureLoopbackHttp;
        if (insecure && !bind.Equals(IPAddress.Loopback))
            throw new InvalidOperationException("AllowInsecureLoopbackHttp is only allowed with BindAddress 127.0.0.1.");
        if (_options.Port is < 0 or > 65535) throw new InvalidOperationException("Port is out of range.");

        Directory.CreateDirectory(_options.DataDirectory);
        if (!insecure)
        {
            _certificate = ServerCertificate.LoadOrCreate(_options.DataDirectory, bind, m => _log?.LogWarning("remote: {Message}", m));
            CertificateFingerprint = ServerCertificate.Fingerprint(_certificate);
        }
        _cookieName = insecure ? InsecureCookieName : SecureCookieName;
        _browsers.Load();

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseKestrelCore();
        builder.Services.AddLogging();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 8 * 1024;
            k.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            k.Limits.MaxConcurrentConnections = 128;
            k.Limits.MaxConcurrentUpgradedConnections = 64;
            k.Listen(bind, _options.Port, lo =>
            {
                if (!insecure) lo.UseHttps(_certificate!);
            });
        });
        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(5), KeepAliveTimeout = TimeSpan.FromSeconds(10) });
        app.Run(HandleAsync);
        _app = app;

        _target.Switcher.StateChanged += OnSwitcherChanged;
        _target.Changed += OnTargetChanged;
        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            _target.Switcher.StateChanged -= OnSwitcherChanged;
            _target.Changed -= OnTargetChanged;
            throw;
        }

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault()
            ?? throw new InvalidOperationException("Server address is unknown.");
        var port = new Uri(address.Replace("[::]", "[::1]", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal)).Port;
        var scheme = insecure ? "http" : "https";
        var urlHost = ServerCertificate.IsWildcard(bind) ? "127.0.0.1" : HostLiteral(bind);
        Url = new Uri($"{scheme}://{urlHost}:{port}/");
        BuildAllowList(bind, scheme, port);
        _log?.LogInformation("remote: listening {Url}", Url);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_startGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _pairing.Close();
        _target.Switcher.StateChanged -= OnSwitcherChanged;
        _target.Changed -= OnTargetChanged;
        await _shutdown.CancelAsync().ConfigureAwait(false);
        if (_app is not null)
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await _app.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            await _app.DisposeAsync().ConfigureAwait(false);
        }
        if (_started) _browsers.Flush();
        _certificate?.Dispose();
        _shutdown.Dispose();
    }

    // ---- change notification (never blocks the caller: Switcher may raise this on the UI / render thread) ----

    private void OnSwitcherChanged(SwitcherSnapshot _) => _notifier.Signal();

    private void OnTargetChanged()
    {
        Interlocked.Increment(ref _listVersion);
        _notifier.Signal();
    }

    private sealed class Notifier
    {
        private TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitAsync() => Volatile.Read(ref _tcs).Task;

        public void Signal() => Interlocked.Exchange(ref _tcs, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    // ---- request pipeline ----

    private async Task HandleAsync(HttpContext ctx)
    {
        var res = ctx.Response;
        res.Headers["X-Content-Type-Options"] = "nosniff";
        res.Headers["Referrer-Policy"] = "no-referrer";
        res.Headers["X-Frame-Options"] = "DENY";
        res.Headers["Cache-Control"] = "no-store";
        res.Headers["Permissions-Policy"] = "camera=(self), display-capture=(self), microphone=(), geolocation=()";
        res.Headers["Content-Security-Policy"] =
            "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

        // Host allow-list (DNS rebinding protection).
        if (!_allowedHosts.Contains(ctx.Request.Host.Value ?? ""))
        {
            res.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var path = ctx.Request.Path.Value ?? "/";
        var method = ctx.Request.Method;
        switch (path)
        {
            case "/" or "/index.html":
                if (!RequireGet(ctx)) return;
                await ServeResourceAsync(ctx, "index.html", "text/html; charset=utf-8").ConfigureAwait(false);
                return;
            case "/publish":
                if (!RequireGet(ctx)) return;
                res.Headers["Permissions-Policy"] = "camera=(), display-capture=(), microphone=(), geolocation=()";
                await ServeResourceAsync(ctx, "publish.html", "text/html; charset=utf-8").ConfigureAwait(false);
                return;
            case "/delivery.js":
                if (!RequireGet(ctx)) return;
                await ServeResourceAsync(ctx, "delivery.js", "text/javascript; charset=utf-8").ConfigureAwait(false);
                return;
            case "/publish.js":
                if (!RequireGet(ctx)) return;
                await ServeResourceAsync(ctx, "publish.js", "text/javascript; charset=utf-8").ConfigureAwait(false);
                return;
            case "/app.js":
                if (!RequireGet(ctx)) return;
                await ServeResourceAsync(ctx, "app.js", "text/javascript; charset=utf-8").ConfigureAwait(false);
                return;
            case "/app.css":
                if (!RequireGet(ctx)) return;
                await ServeResourceAsync(ctx, "app.css", "text/css; charset=utf-8").ConfigureAwait(false);
                return;
            case "/favicon.ico": // browsers ask for it by themselves
                res.StatusCode = StatusCodes.Status204NoContent;
                return;
            case "/api/state":
                if (!RequireGet(ctx)) return;
                await StateAsync(ctx).ConfigureAwait(false);
                return;
            case "/api/events":
                if (!RequireGet(ctx)) return;
                await EventsAsync(ctx).ConfigureAwait(false);
                return;
            case "/api/pair":
                if (!HttpMethods.IsPost(method)) { MethodNotAllowed(ctx, "POST"); return; }
                await PairAsync(ctx).ConfigureAwait(false);
                return;
            case "/ws/view":
                await ViewAsync(ctx).ConfigureAwait(false);
                return;
            case "/ws/camera":
                await CameraAsync(ctx).ConfigureAwait(false);
                return;
            case "/api/select" or "/api/use" or "/api/crop" or "/api/lens" or "/api/recall" or "/api/take" or "/api/cut" or "/api/cancel" or "/api/qr" or "/api/layout" or "/api/move" or "/api/save" or "/api/logout":
                if (!HttpMethods.IsPost(method)) { MethodNotAllowed(ctx, "POST"); return; }
                await CommandAsync(ctx, path[5..]).ConfigureAwait(false);
                return;
            default:
                res.StatusCode = StatusCodes.Status404NotFound;
                return;
        }
    }

    private static bool RequireGet(HttpContext ctx)
    {
        if (HttpMethods.IsGet(ctx.Request.Method)) return true;
        MethodNotAllowed(ctx, "GET");
        return false;
    }

    private static void MethodNotAllowed(HttpContext ctx, string allow)
    {
        ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        ctx.Response.Headers.Allow = allow;
    }

    private static async Task ServeResourceAsync(HttpContext ctx, string name, string contentType)
    {
        using var stream = typeof(RemoteControlHost).Assembly.GetManifestResourceStream("LanCamera.Remote." + name);
        if (stream is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        ctx.Response.ContentType = contentType;
        await stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted).ConfigureAwait(false);
    }

    private BrowserRegistry.Entry? Authenticate(HttpContext ctx) =>
        _browsers.Authenticate(ctx.Request.Cookies.TryGetValue(_cookieName, out var v) ? v : null);

    /// <summary>Origin (and Fetch Metadata when sent) must be this server; JSON body only.</summary>
    private bool SameOriginPost(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin) || !_allowedOrigins.Contains(origin)) return false;
        // The Origin must also be the host this request was sent to (not just any of our names).
        if (!string.Equals(origin, ctx.Request.Scheme + "://" + ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase)) return false;
        var site = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0 && site != "same-origin") return false;
        return true;
    }

    private string CsrfFor(BrowserRegistry.Entry e) =>
        BrowserRegistry.Base64Url(HMACSHA256.HashData(_csrfKey, Encoding.UTF8.GetBytes(e.TokenHash)));

    private bool CsrfOk(HttpContext ctx, BrowserRegistry.Entry e)
    {
        var given = ctx.Request.Headers[CsrfHeader].ToString();
        if (given.Length == 0) return false;
        var a = Encoding.ASCII.GetBytes(CsrfFor(e));
        var b = Encoding.ASCII.GetBytes(given);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static Task WriteJsonAsync(HttpContext ctx, int status, object body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(body, Json), ctx.RequestAborted);
    }

    private Task Reject(HttpContext ctx, int status, string kind, string message) =>
        WriteJsonAsync(ctx, status, new ResultDto(kind, _target.Switcher.Snapshot().StateVersion, message, []));

    private static async Task<RequestDto?> ReadBodyAsync(HttpContext ctx)
    {
        if (ctx.Request.ContentType is not { } ct || !ct.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            return await JsonSerializer.DeserializeAsync<RequestDto>(ctx.Request.Body, Json, ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (BadHttpRequestException)
        {
            return null;
        }
    }

    // ---- endpoints ----

    private async Task StateAsync(HttpContext ctx)
    {
        var e = Authenticate(ctx);
        if (e is null)
        {
            await Reject(ctx, StatusCodes.Status401Unauthorized, "Unauthorized", "この端末は登録されていません").ConfigureAwait(false);
            return;
        }
        var snap = _target.Switcher.Snapshot();
        var roles = _browsers.RolesOf(e).Roles;
        var control = roles.HasFlag(BrowserRoles.Control);
        var inputs = control ? WithLenses(_target.Inputs()) : [];
        var names = inputs.ToDictionary(i => i.InputRef, i => i.Name, StringComparer.Ordinal);
        SceneDto Describe(Scene s) => new(
            s.Id,
            s.Id.StartsWith("camera:", StringComparison.Ordinal) ? "カメラ選択" : s.Name,
            !control ? [] : [.. s.Inputs.Select(i => new InputNameDto(i.ToString(), names.GetValueOrDefault(i.ToString(), i.ToString())))]);
        var dto = new StateDto(
            _target.NodeName,
            _target.DeviceId,
            snap.StateVersion,
            Interlocked.Read(ref _listVersion),
            Describe(snap.Preview),
            Describe(snap.Shown),
            snap.ActiveTransition is not null,
            snap.ShownTarget is null ? null : Describe(snap.ShownTarget),
            inputs,
            control ? _target.Scenes() : [],
            CsrfFor(e),
            e.Label,
            roles.HasFlag(BrowserRoles.Camera),
            control,
            control && _target.Video is not null,
            snap.Instant,
            control && _target.Video is not null && !snap.Instant,
            _target.BrowserInputRef(e.Id),
            control ? _target.ProgramQr : null,
            snap.AutoLayout ? Layouts.IdOf(null) : Layouts.IdOf(snap.Preview.Layout),
            LayoutChoices,
            control && _target.NewSceneName is not null,
            _target.BrowserInputRef(e.Id) is { Length: > 0 } self && snap.Shown.Inputs.Any(i => i.ToString() == self));
        await WriteJsonAsync(ctx, StatusCodes.Status200OK, dto).ConfigureAwait(false);
    }

    private async Task EventsAsync(HttpContext ctx)
    {
        var e = Authenticate(ctx);
        if (e is null)
        {
            await Reject(ctx, StatusCodes.Status401Unauthorized, "Unauthorized", "この端末は登録されていません").ConfigureAwait(false);
            return;
        }
        if (Interlocked.Increment(ref _eventStreams) > MaxEventStreams)
        {
            Interlocked.Decrement(ref _eventStreams);
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, e.Revoked.Token, _shutdown.Token);
            var token = linked.Token;
            var res = ctx.Response;
            res.ContentType = "text/event-stream; charset=utf-8";
            res.Headers["X-Accel-Buffering"] = "no";
            await res.Body.FlushAsync(token).ConfigureAwait(false);
            long lastState = -1, lastList = -1;
            var nextKeepAlive = _time.GetUtcNow() + KeepAliveInterval;
            while (!token.IsCancellationRequested && _browsers.IsActive(e))
            {
                var wait = _notifier.WaitAsync();
                var state = _target.Switcher.Snapshot().StateVersion;
                var list = Interlocked.Read(ref _listVersion);
                if (state != lastState || list != lastList)
                {
                    lastState = state;
                    lastList = list;
                    await res.WriteAsync($"event: state\ndata: {{\"stateVersion\":{state},\"listVersion\":{list}}}\n\n", token).ConfigureAwait(false);
                    await res.Body.FlushAsync(token).ConfigureAwait(false);
                    nextKeepAlive = _time.GetUtcNow() + KeepAliveInterval;
                }
                else if (_time.GetUtcNow() >= nextKeepAlive)
                {
                    await res.WriteAsync(": keep-alive\n\n", token).ConfigureAwait(false);
                    await res.Body.FlushAsync(token).ConfigureAwait(false);
                    nextKeepAlive = _time.GetUtcNow() + KeepAliveInterval;
                }
                // Poll as well: transitions finishing inside Snapshot() raise no event.
                await Task.WhenAny(wait, Task.Delay(PollInterval, token)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            Interlocked.Decrement(ref _eventStreams);
        }
    }

    internal static TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(15);

    private async Task PairAsync(HttpContext ctx)
    {
        if (!SameOriginPost(ctx))
        {
            await Reject(ctx, StatusCodes.Status403Forbidden, "Forbidden", "操作が拒否されました").ConfigureAwait(false);
            return;
        }
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        if (body is null)
        {
            await Reject(ctx, StatusCodes.Status400BadRequest, "Invalid", "要求の形式が正しくありません").ConfigureAwait(false);
            return;
        }
        if (!_pairing.TryConsume(body.Code))
        {
            _log?.LogInformation("remote: pair result={Result}", "Rejected");
            await Reject(ctx, StatusCodes.Status403Forbidden, "PairingFailed", "コードが正しくないか、期限が切れています").ConfigureAwait(false);
            return;
        }
        var label = SanitizeLabel(body.Label);
        var reg = _browsers.Register(label, _options.DeviceLifetime);
        if (reg is not { } r)
        {
            _log?.LogInformation("remote: pair result={Result}", "Full");
            await Reject(ctx, StatusCodes.Status409Conflict, "Full", "登録できる端末数の上限です").ConfigureAwait(false);
            return;
        }
        ctx.Response.Cookies.Append(_cookieName, r.Token, CookieOptionsFor(r.Entry.ExpiresAt));
        _log?.LogInformation("remote: pair device={Device} result={Result}", Short(r.Entry.Id), "Done");
        await WriteJsonAsync(ctx, StatusCodes.Status200OK, new ResultDto("Done", _target.Switcher.Snapshot().StateVersion, "登録しました", [])).ConfigureAwait(false);
    }

    private CookieOptions CookieOptionsFor(DateTimeOffset expires) => new()
    {
        HttpOnly = true,
        Secure = !_options.AllowInsecureLoopbackHttp,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        Expires = expires,
        IsEssential = true,
    };

    private static string SanitizeLabel(string? label)
    {
        var s = new string((label ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (s.Length == 0) s = "スマホ";
        return s.Length > 32 ? s[..32] : s;
    }

    private async Task CommandAsync(HttpContext ctx, string op)
    {
        if (!SameOriginPost(ctx))
        {
            _log?.LogInformation("remote: {Op} result={Result}", op, "BadOrigin");
            await Reject(ctx, StatusCodes.Status403Forbidden, "Forbidden", "操作が拒否されました").ConfigureAwait(false);
            return;
        }
        var e = Authenticate(ctx);
        if (e is null)
        {
            _log?.LogInformation("remote: {Op} result={Result}", op, "Unauthorized");
            await Reject(ctx, StatusCodes.Status401Unauthorized, "Unauthorized", "この端末は登録されていません").ConfigureAwait(false);
            return;
        }
        if (!CsrfOk(ctx, e))
        {
            _log?.LogInformation("remote: {Op} device={Device} result={Result}", op, Short(e.Id), "BadCsrf");
            await Reject(ctx, StatusCodes.Status403Forbidden, "Forbidden", "操作が拒否されました。画面を更新してください").ConfigureAwait(false);
            return;
        }
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        if (body is null)
        {
            await Reject(ctx, StatusCodes.Status400BadRequest, "Invalid", "要求の形式が正しくありません").ConfigureAwait(false);
            return;
        }
        if (!string.Equals(body.DeviceId, _target.DeviceId, StringComparison.Ordinal))
        {
            _log?.LogInformation("remote: {Op} device={Device} result={Result}", op, Short(e.Id), "WrongTarget");
            await Reject(ctx, StatusCodes.Status409Conflict, "WrongTarget", "接続先のPCが違います。画面を再読み込みしてください").ConfigureAwait(false);
            return;
        }

        if (op == "logout")
        {
            _browsers.Revoke(e.Id);
            _target.ForgetBrowser(e.Id);
            ctx.Response.Cookies.Delete(_cookieName, CookieOptionsFor(DateTimeOffset.UnixEpoch));
            _log?.LogInformation("remote: logout device={Device} result={Result}", Short(e.Id), "Done");
            await WriteJsonAsync(ctx, StatusCodes.Status200OK, new ResultDto("Done", _target.Switcher.Snapshot().StateVersion, "登録を解除しました", [])).ConfigureAwait(false);
            return;
        }

        if (!_browsers.RolesOf(e).Roles.HasFlag(BrowserRoles.Control))
        {
            await Reject(ctx, StatusCodes.Status403Forbidden, "NoRole", "この端末からの操作は許可されていません").ConfigureAwait(false);
            return;
        }

        if (!Guid.TryParse(body.RequestId, out var requestGuid))
        {
            await Reject(ctx, StatusCodes.Status400BadRequest, "Invalid", "requestId が正しくありません").ConfigureAwait(false);
            return;
        }
        if (op == "lens")
        {
            var asked = AskLens(body.Input, body.Lens);
            _log?.LogInformation("remote: {Op} device={Device} result={Result}", op, Short(e.Id), asked ? "Done" : "Invalid");
            if (asked) await WriteJsonAsync(ctx, StatusCodes.Status200OK, new ResultDto("Done", _target.Switcher.Snapshot().StateVersion, "", [])).ConfigureAwait(false);
            else await Reject(ctx, StatusCodes.Status400BadRequest, "Invalid", "レンズが見つかりません").ConfigureAwait(false);
            return;
        }
        if (op == "qr")
        {
            var done = body.Show is not null && _target.ProgramQr is not null;
            if (done) _target.ShowProgramQr(body.Show!.Value);
            _log?.LogInformation("remote: {Op} device={Device} result={Result}", op, Short(e.Id), done ? "Done" : "Invalid");
            if (done) await WriteJsonAsync(ctx, StatusCodes.Status200OK, new ResultDto("Done", _target.Switcher.Snapshot().StateVersion, "", [])).ConfigureAwait(false);
            else await Reject(ctx, StatusCodes.Status400BadRequest, "Invalid", "QRコードを表示できません").ConfigureAwait(false);
            return;
        }
        if (op == "move")
        {
            var moved = body.Input is not null && _target.MoveInput(body.Input, body.Before);
            _log?.LogInformation("remote: {Op} device={Device} result={Result}", op, Short(e.Id), moved ? "Done" : "Invalid");
            if (moved) await WriteJsonAsync(ctx, StatusCodes.Status200OK, new ResultDto("Done", _target.Switcher.Snapshot().StateVersion, "", [])).ConfigureAwait(false);
            else await Reject(ctx, StatusCodes.Status400BadRequest, "Invalid", "入力が見つかりません").ConfigureAwait(false);
            return;
        }
        // Namespaced per browser so another browser cannot replay or shadow this one's request ids.
        var requestId = "remote:" + e.Id + ":" + requestGuid.ToString("N");
        SwitcherCommand? command;
        string? invalid = null;
        switch (op)
        {
            case "select":
                command = InputRef.TryParse(body.Input, out var input) && _target.Inputs().Any(i => i.InputRef == body.Input)
                    ? new SelectCameraCommand(requestId, CommandSource.Remote, input)
                    : null;
                invalid = "入力が見つかりません";
                break;
            case "use":
                command = InputRef.TryParse(body.Input, out var used) && body.Use is { } on && _target.Inputs().Any(i => i.InputRef == body.Input)
                    ? new UseInputCommand(requestId, CommandSource.Remote, used, on)
                    : null;
                invalid = "入力が見つかりません";
                break;
            case "layout":
                command = LayoutChoices.Any(c => c.Id == body.Layout)
                    ? new SetLayoutCommand(requestId, CommandSource.Remote, Layouts.Choices.First(c => Layouts.IdOf(c.Kind) == body.Layout).Kind)
                    : null;
                invalid = "不明な並びです";
                break;
            case "crop":
                command = InputRef.TryParse(body.Input, out var cropped) && ValidCrop(body.Crop) && _target.Inputs().Any(i => i.InputRef == body.Input)
                    ? new AdjustInputCommand(requestId, CommandSource.Remote, cropped, body.Crop, null)
                    : null;
                invalid = "切り出しの範囲が正しくありません";
                break;
            case "recall":
                command = body.SceneId is { } sid && _target.Scenes().Any(s => s.Id == sid)
                    ? new RecallSceneCommand(requestId, CommandSource.Remote, sid)
                    : null;
                invalid = "シーンが見つかりません";
                break;
            case "save":
                command = _target.NewSceneName is { } sceneName ? new SavePreviewCommand(requestId, CommandSource.Remote, null, sceneName) : null;
                invalid = "保存する配置がありません";
                break;
            case "cancel":
                command = new CancelPreviewCommand(requestId, CommandSource.Remote);
                break;
            case "take" or "cut":
                command = body.ExpectedStateVersion is { } v
                    ? new TakeCommand(requestId, CommandSource.Remote, op == "cut" ? Transition.Cut : null) { ExpectedStateVersion = v }
                    : null;
                invalid = "expectedStateVersion が必要です";
                break;
            default:
                command = null;
                break;
        }
        if (command is null)
        {
            _log?.LogInformation("remote: {Op} device={Device} result={Result}", op, Short(e.Id), "Invalid");
            await Reject(ctx, StatusCodes.Status400BadRequest, "Invalid", invalid ?? "不明な操作です").ConfigureAwait(false);
            return;
        }

        // Absolute operations need no version: a crop names its input, and in instant mode there is no preview that
        // could differ from what the page showed. With 本番前に確認する the page must have seen the current preview.
        var versionFree = op == "crop" || (op is "select" or "use" or "recall" or "layout" or "save" && _target.Switcher.Instant);
        if (body.ExpectedStateVersion is null && !versionFree)
        {
            await Reject(ctx, StatusCodes.Status400BadRequest, "Invalid", "画面の版が必要です").ConfigureAwait(false);
            return;
        }
        var result = _target.Switcher.Execute(command with { ExpectedStateVersion = versionFree ? null : body.ExpectedStateVersion });
        _log?.LogInformation("remote: {Op} device={Device} result={Result}", op, Short(e.Id), result.Status);
        var names = _target.Inputs().ToDictionary(i => i.InputRef, i => i.Name, StringComparer.Ordinal);
        var dto = new ResultDto(
            result.Status.ToString(),
            result.StateVersion,
            result.Message,
            [.. result.MissingInputs.Select(i => new InputNameDto(i.ToString(), names.GetValueOrDefault(i.ToString(), i.ToString())))]);
        var status = result.Status switch
        {
            CommandStatus.Done or CommandStatus.Duplicate => StatusCodes.Status200OK,
            CommandStatus.StaleVersion or CommandStatus.Busy or CommandStatus.NotReady => StatusCodes.Status409Conflict,
            CommandStatus.UnknownScene => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status400BadRequest,
        };
        await WriteJsonAsync(ctx, status, dto).ConfigureAwait(false);
    }

    private const float MinCrop = 1f / 8;

    internal static bool ValidCrop(RectF? crop) => crop is { } c
        && float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.W) && float.IsFinite(c.H)
        && c.W >= MinCrop - 0.001f && c.H >= MinCrop - 0.001f && c.X >= -0.001f && c.Y >= -0.001f
        && c.X + c.W <= 1.001f && c.Y + c.H <= 1.001f;

    // ---- helpers ----

    private void BuildAllowList(IPAddress bind, string scheme, int port)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string h) => hosts.Add(h + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (ServerCertificate.IsWildcard(bind))
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var ua in ni.GetIPProperties().UnicastAddresses) Add(HostLiteral(ua.Address));
            }
            Add("localhost");
            Add(Environment.MachineName);
        }
        else
        {
            Add(HostLiteral(bind));
            if (IPAddress.IsLoopback(bind)) Add("localhost");
        }
        _allowedHosts = hosts;
        _allowedOrigins = new HashSet<string>(hosts.Select(h => scheme + "://" + h), StringComparer.OrdinalIgnoreCase);
    }

    private static string HostLiteral(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        return a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + new IPAddress(a.GetAddressBytes()) + "]" : a.ToString();
    }

    private static string Short(string id) => id.Length > 8 ? id[..8] : id;

    // ---- DTOs ----

    internal sealed record RequestDto(string? RequestId, string? DeviceId, string? Input, string? SceneId, long? ExpectedStateVersion, string? Code, string? Label, bool? Use = null, RectF? Crop = null, string? Lens = null, bool? Show = null, string? Layout = null, string? Before = null);

    internal sealed record LayoutDto(string Id, string Name);

    private static readonly IReadOnlyList<LayoutDto> LayoutChoices = [.. Layouts.Choices.Select(c => new LayoutDto(Layouts.IdOf(c.Kind), c.Label))];

    internal sealed record InputNameDto(string InputRef, string Name);

    internal sealed record SceneDto(string Id, string Name, IReadOnlyList<InputNameDto> Inputs);

    internal sealed record ResultDto(string Status, long StateVersion, string Message, IReadOnlyList<InputNameDto> Missing);

    internal sealed record StateDto(
        string NodeName,
        string DeviceId,
        long StateVersion,
        long ListVersion,
        SceneDto Preview,
        SceneDto Program,
        bool Transitioning,
        SceneDto? TransitionTarget,
        IReadOnlyList<RemoteInputInfo> Inputs,
        IReadOnlyList<RemoteSceneInfo> Scenes,
        string Csrf,
        string BrowserLabel,
        bool CanCamera,
        bool CanControl,
        bool HasVideo,
        bool Instant,
        bool CanPreview,
        string SelfInput,
        bool? ProgramQr,
        string Layout,
        IReadOnlyList<LayoutDto> Layouts,
        bool CanSaveScene,
        bool SelfOnAir);
}
