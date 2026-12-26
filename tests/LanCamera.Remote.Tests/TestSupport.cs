using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LanCamera.Core;

namespace LanCamera.Remote.Tests;

internal sealed class TestTarget : IRemoteControlTarget
{
    public static readonly InputRef A = new("pc-a", "cam1");
    public static readonly InputRef B = new("pc-a", "cam2");
    public static readonly InputRef C = new("pc-b", "cam1");

    private readonly SceneStore _store;

    public TestTarget(string dir, string deviceId = "node-1")
    {
        DeviceId = deviceId;
        _store = new SceneStore(Path.Combine(dir, "scenes.json"));
        _store.Upsert(new Scene("s1", "発表者", LayoutKind.Single, Layouts.Build(LayoutKind.Single, [A]), Transition.Cut));
        _store.Upsert(new Scene("s2", "ボード", LayoutKind.PictureInPicture, Layouts.Build(LayoutKind.PictureInPicture, [B, C]), Transition.Cut));
        _store.Upsert(new Scene("s3", "分割", LayoutKind.SplitLeftRight, Layouts.Build(LayoutKind.SplitLeftRight, [A, C]), Transition.Cut));
        // Every input is ready so Take is decided only by the remote checks under test.
        Switcher = new Switcher(_store.Find("s1")!, _store, _ => true);
    }

    public string NodeName => "試験PC";
    public IRemoteVideoSource? Video { get; init; }
    public List<FakeCamera> Cameras { get; } = [];
    public List<string> Forgotten { get; } = [];
    public List<bool> OnAirAllowed { get; } = [];
    public string? NewSceneName { get; set; }
    public bool? ProgramQr { get; set; }
    public void ShowProgramQr(bool show) => ProgramQr = show;
    public List<(string Input, string? Before)> Moves { get; } = [];
    public bool MoveInput(string input, string? before)
    {
        if (Inputs().All(i => i.InputRef != input)) return false;
        Moves.Add((input, before));
        return true;
    }

    public bool CamerasFull { get; set; }

    public IBrowserCamera? OpenBrowserCamera(string browserId, string label, Action requestKeyframe, bool mayGoOnAir)
    {
        OnAirAllowed.Add(mayGoOnAir);
        if (CamerasFull) return null;
        var camera = new FakeCamera(requestKeyframe);
        Cameras.Add(camera);
        return camera;
    }

    public void ForgetBrowser(string browserId) => Forgotten.Add(browserId);
    public string DeviceId { get; }
    public Switcher Switcher { get; }
    public event Action? Changed;

    /// <summary>A browser camera shown in the list, as the real node does.</summary>
    public string? BrowserInput { get; set; }
    public string BrowserInputRef(string browserId) => "browser-" + browserId + "/camera";

    public IReadOnlyList<RemoteInputInfo> Inputs() =>
    [
        new(A.ToString(), "発表者カメラ", "受信中", true),
        new(B.ToString(), "ボード", "受信中", true),
        new(C.ToString(), "全体", "受信中", true),
        .. BrowserInput is { } b ? new[] { new RemoteInputInfo(b, "スマホ", "受信中", true) } : [],
    ];

    public IReadOnlyList<RemoteSceneInfo> Scenes() => [.. _store.Scenes.Select(s => new RemoteSceneInfo(s.Id, s.Name))];

    public void RaiseChanged() => Changed?.Invoke();
}

internal sealed class TempDir : IDisposable
{
    public TempDir() => Directory.CreateDirectory(Path);

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lancamera-remote-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Phone-like client: pins the server certificate, manages the cookie by hand and sends Origin like a browser.</summary>
internal sealed class Phone : IDisposable
{
    private readonly HttpClient _http;

    public Phone(RemoteControlHost host, string? expectedFingerprint = null)
    {
        Base = host.Url!;
        var pin = expectedFingerprint ?? host.CertificateFingerprint;
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            UseProxy = false,
            // Check the actual endpoint, independent of a deliberately malformed HTTP Host in the rebinding test.
            ServerCertificateCustomValidationCallback = (request, cert, _, _) =>
                cert is not null && request.RequestUri?.Authority == Base.Authority && cert.MatchesHostname(Base.Host)
                && DateTime.Now >= cert.NotBefore && DateTime.Now <= cert.NotAfter
                && string.Equals(cert.GetCertHashString(HashAlgorithmName.SHA256), pin, StringComparison.OrdinalIgnoreCase),
        };
        _http = new HttpClient(handler) { BaseAddress = Base, Timeout = TimeSpan.FromSeconds(20) };
        Origin = Base.GetLeftPart(UriPartial.Authority);
    }

    public Uri Base { get; }
    public string? Cookie { get; set; }
    public string Origin { get; set; }
    public string? Csrf { get; set; }
    public string? LastSetCookie { get; private set; }

    public HttpClient Http => _http;

    public HttpRequestMessage Request(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, path);
        if (Cookie is not null) req.Headers.Add("Cookie", Cookie);
        return req;
    }

    public async Task<HttpResponseMessage> PairAsync(string code, string label = "試験端末")
    {
        using var req = Request(HttpMethod.Post, "/api/pair");
        req.Headers.Add("Origin", Origin);
        req.Content = JsonContent.Create(new { code, label });
        var res = await _http.SendAsync(req);
        if (res.Headers.TryGetValues("Set-Cookie", out var values))
        {
            LastSetCookie = values.First();
            Cookie = LastSetCookie.Split(';')[0];
        }
        return res;
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> GetStateAsync()
    {
        using var req = Request(HttpMethod.Get, "/api/state");
        using var res = await _http.SendAsync(req);
        var body = await ReadJson(res);
        if (res.IsSuccessStatusCode) Csrf = body.GetProperty("csrf").GetString();
        return (res.StatusCode, body);
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string path, object body, bool csrf = true, string? origin = null, Action<HttpRequestMessage>? tweak = null)
    {
        using var req = Request(HttpMethod.Post, path);
        req.Headers.Add("Origin", origin ?? Origin);
        if (csrf && Csrf is not null) req.Headers.Add("X-LanCamera-CSRF", Csrf);
        req.Content = JsonContent.Create(body);
        tweak?.Invoke(req);
        using var res = await _http.SendAsync(req);
        return (res.StatusCode, await ReadJson(res));
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        if (string.IsNullOrEmpty(text)) return default;
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public void Dispose() => _http.Dispose();
}

internal static class Harness
{
    public static async Task<RemoteControlHost> StartAsync(TestTarget target, string dir, TimeSpan? lifetime = null)
    {
        var host = new RemoteControlHost(target, new RemoteServerOptions
        {
            DataDirectory = dir,
            BindAddress = IPAddress.Loopback,
            DeviceLifetime = lifetime ?? TimeSpan.FromDays(30),
        });
        await host.StartAsync();
        return host;
    }

    public static async Task<Phone> PairedPhoneAsync(RemoteControlHost host)
    {
        var phone = new Phone(host);
        var code = host.OpenPairing(TimeSpan.FromMinutes(1));
        using (var res = await phone.PairAsync(code.Code)) Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var (status, _) = await phone.GetStateAsync();
        Assert.Equal(HttpStatusCode.OK, status);
        return phone;
    }

    public static string NewId() => Guid.NewGuid().ToString();

    public static string Status(this JsonElement e) => e.GetProperty("status").GetString()!;

    public static string Utf8(byte[] b) => Encoding.UTF8.GetString(b);

    public static void AddTextHeaders(HttpRequestMessage req, string contentType) =>
        req.Content!.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
}
