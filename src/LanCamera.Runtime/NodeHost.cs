using System.Text.Json.Nodes;
using LanCamera.Core;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime;

/// <summary>
/// Command façade over a node shared by the CLI (JSON lines), the desktop app and tests. All switching goes
/// through the same <see cref="Switcher"/> commands regardless of the caller (design 3.3).
/// </summary>
public sealed class NodeHost : IAsyncDisposable
{
    private readonly LanCameraNode _node;
    private LanCamera.Remote.RemoteControlHost? _remote;
    private RemoteBridge? _bridge;
    private readonly SemaphoreSlim _remoteGate = new(1, 1);
    private IDisposable? _view;
    private string _remoteBuiltFor = "";

    public NodeHost(LanCameraNode node)
    {
        _node = node;
        if (ReceivesPhones) SharePoint = new SharePointLink(this);
    }

    /// <summary>A PC that only sends or only shows takes no phones.</summary>
    public bool ReceivesPhones => _node.Switcher is not null && !_node.IsDisplay;

    /// <summary>Phones that come through the SharePoint page. Null on a PC that only sends.</summary>
    public SharePointLink? SharePoint { get; }

    /// <summary>The browser server was replaced or ended: connections through the older one are over.</summary>
    public event Action? RemoteChanged;

    public LanCameraNode Node => _node;
    public string? RemoteUrl => _remote?.Url?.ToString();
    public LanCamera.Remote.RemoteControlHost? Remote => _remote;

    /// <summary>Starts the browser page when it was enabled before.</summary>
    public Task StartAsync() => _node.Profile.RemoteControlEnabled || SharePoint?.Page is not null ? ApplyRemoteAsync() : Task.CompletedTask;

    /// <summary>Waits at this SharePoint page from now on, or no longer. The server for the browsers then runs at least inside this PC.</summary>
    public bool Rename(string name)
    {
        if (!_node.Rename(name)) return false;
        SharePoint?.Introduce();
        return true;
    }

    public async Task SetSharePointAsync(bool enabled, string? url)
    {
        _node.UpdateProfile(p => p with { SharePointEnabled = enabled, SharePointUrl = url });
        await ApplyRemoteAsync().ConfigureAwait(false);
    }


    /// <summary>
    /// Turns the browser page on now and for the next starts. Test profiles bind loopback only (HTTP allowed there
    /// for the in-app browser check); normal profiles bind the configured address with HTTPS only.
    /// </summary>
    public async Task<bool> EnableRemoteAsync()
    {
        if (ReceivesPhones && !_node.Profile.RemoteControlEnabled) _node.UpdateProfile(p => p with { RemoteControlEnabled = true });
        return await ApplyRemoteAsync().ConfigureAwait(false) && _remoteBuiltFor != InsideOnly;
    }

    private const string InsideOnly = "loopback";

    private async Task<bool> ApplyRemoteAsync()
    {
        if (!ReceivesPhones)
        {
            RemoteError = _node.IsDisplay ? null : "この端末は送信だけのため、ブラウザーを追加できません。";
            return false;
        }
        await _remoteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var open = _node.Profile.RemoteControlEnabled;
            if (!open && SharePoint?.Page is null)
            {
                RemoteError = null;
                await StopRemoteAsync().ConfigureAwait(false);
                return false;
            }
            var addresses = !open ? InsideOnly : string.Join(",", LanAddresses(_node.Profile).Order(Comparer<System.Net.IPAddress>.Create((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()))));
            if (_remote is not null && addresses == _remoteBuiltFor) return true;
            await StopRemoteAsync().ConfigureAwait(false); // the PC moved to another network: names and certificate are per address
            RemoteError = null;
            if (!open || !await StartRemoteAsync(addresses, inside: false).ConfigureAwait(false))
            {
                // Phones of the SharePoint page do not need the port: they are served inside this PC.
                if (SharePoint?.Page is null || !await StartRemoteAsync(InsideOnly, inside: true).ConfigureAwait(false)) return false;
            }
            RemoteChanged?.Invoke();
            return true;
        }
        finally
        {
            _remoteGate.Release();
        }
    }

    private async Task<bool> StartRemoteAsync(string builtFor, bool inside)
    {
        var bridge = new RemoteBridge(_node);
        var test = _node.Profile.TestProfile;
        var remote = new LanCamera.Remote.RemoteControlHost(bridge, new LanCamera.Remote.RemoteServerOptions
        {
            DataDirectory = Path.Combine(_node.DataDirectory, "remote"),
            BindAddress = test || inside ? System.Net.IPAddress.Loopback : _node.Profile.BindAddress,
            Port = inside ? 0 : _node.Profile.RemotePort,
            AllowInsecureLoopbackHttp = test && _node.Profile.RemoteInsecureLoopbackHttp,
        });
        try
        {
            await remote.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (PortUnavailableException.FindBindFailure(ex) is { } se)
        {
            // The page is optional: a busy port disables it, video and the main window keep working.
            RuntimeLog.Warn($"browser page port {_node.Profile.RemotePort}/tcp unavailable: {se.SocketErrorCode}");
            RemoteError = PortUnavailableException.Describe("TCP", _node.Profile.RemotePort, "ブラウザー用のページ", se.SocketErrorCode);
            await remote.DisposeAsync().ConfigureAwait(false);
            bridge.Dispose();
            return false;
        }
        (_remote, _bridge, _remoteBuiltFor) = (remote, bridge, builtFor);
        RuntimeLog.Info($"browser page {remote.Url}");
        return true;
    }

    /// <summary>Turns the page off; registered browsers stay registered.</summary>
    public async Task DisableRemoteAsync()
    {
        _node.UpdateProfile(p => p with { RemoteControlEnabled = false });
        await ApplyRemoteAsync().ConfigureAwait(false);
    }

    private async Task StopRemoteAsync()
    {
        var (remote, bridge) = (_remote, _bridge);
        (_remote, _bridge) = (null, null);
        if (remote is not null) await remote.DisposeAsync().ConfigureAwait(false);
        bridge?.Dispose();
        if (remote is not null) RemoteChanged?.Invoke();
    }

    /// <summary>Addresses of this PC for other devices, the most likely one first (real adapters, default route first).</summary>
    public static IReadOnlyList<System.Net.IPAddress> LanAddresses(NodeProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.TestProfile) return [System.Net.IPAddress.Loopback];
        return [.. NetworkInventory.Enumerate()
            .Where(i => i.IsUp && i.Type is not (LocalLinkType.Loopback or LocalLinkType.Virtual))
            .OrderByDescending(i => i.CarriesDefaultRoute)
            .SelectMany(i => i.Addresses.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal)))
            .Distinct()];
    }

    /// <summary>The page's address for each of this PC's addresses.</summary>
    public IReadOnlyList<Uri> RemoteAddresses() => _remote?.Url is { } url && _remoteBuiltFor != InsideOnly
        ? [.. LanAddresses(_node.Profile).Select(a => new UriBuilder(url) { Host = a.ToString() }.Uri)] : [];

    /// <summary>Text of the QR code: the one-time code is in the fragment, which browsers never send or log on the way.</summary>
    public static string RegistrationLink(Uri address, string code)
    {
        ArgumentNullException.ThrowIfNull(address);
        return $"{address.GetLeftPart(UriPartial.Path)}#c={code}";
    }

    /// <summary>Why the phone page is not running although it is enabled (null when running or disabled).</summary>
    public string? RemoteError { get; private set; }



    public async Task<object?> ExecuteAsync(JsonObject cmd)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        var name = cmd["cmd"]?.GetValue<string>() ?? throw new ArgumentException("cmd missing");
        var reqId = cmd["requestId"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N");
        string S(string k) => cmd[k]?.GetValue<string>() ?? throw new ArgumentException($"{k} missing");
        switch (name)
        {
            case "status":
                return Status();
            case "pair-open":
                {
                    var w = _node.OpenPairing(TimeSpan.FromSeconds(cmd["seconds"]?.GetValue<int>() ?? 120));
                    // The PIN goes only to the operator (stdout of this process / UI), never to the log.
                    return new { pin = w.Pin, expiresAt = w.ExpiresAt };
                }
            case "pair":
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    var p = await _node.PairWithAsync(S("host"), cmd["port"]!.GetValue<int>(), S("pin"), cts.Token).ConfigureAwait(false);
                    return new { p.DeviceId, p.DisplayName };
                }
            case "revoke":
                return _node.RevokePeer(S("deviceId"));
            case "allow":
                _node.SetCameraAllowed(S("key"), cmd["allowed"]?.GetValue<bool>() ?? true);
                return "ok";
            case "enable":
                _node.SetCameraEnabled(S("key"), cmd["on"]?.GetValue<bool>() ?? true);
                return "ok";
            case "receive":
                _node.SetReceiving(S("deviceId"), cmd["on"]?.GetValue<bool>() ?? true);
                return "ok";
            case "program-to":
                _node.SetProgramPeer(S("deviceId"), cmd["on"]?.GetValue<bool>() ?? true);
                return "ok";
            case "want":
                {
                    var list = cmd["inputs"]!.AsArray().Select(n => InputRef.TryParse(n!.GetValue<string>(), out var r) ? r : throw new FormatException("bad input ref")).ToList();
                    _node.SetWanted(list);
                    return list.Count;
                }
            case "stop-sending":
                _node.StopAllSending();
                return "ok";
            case "resume-sending":
                _node.ResumeSending();
                return "ok";
            case "preview":
                {
                    var layout = Enum.Parse<LayoutKind>(S("layout"), true);
                    var inputs = cmd["inputs"]!.AsArray().Select(n => InputRef.TryParse(n!.GetValue<string>(), out var r) ? r : throw new FormatException("bad input ref")).ToList();
                    var fade = cmd["fadeMs"]?.GetValue<int>() ?? 0;
                    var scene = new Scene(cmd["sceneId"]?.GetValue<string>() ?? "preview", cmd["name"]?.GetValue<string>() ?? layout.ToString(), layout,
                        Layouts.Build(layout, inputs), fade > 0 ? new Transition(TransitionKind.Fade, fade) : Transition.Cut);
                    return Switch(new SetPreviewCommand(reqId, CommandSource.Api, scene), inputs);
                }
            case "ptz":
                if (!InputRef.TryParse(S("input"), out var target)) throw new FormatException("bad input ref");
                return await _node.MoveCameraAsync(target, S("axis"), cmd["step"]!.GetValue<int>()).ConfigureAwait(false);
            case "adjust":
                {
                    var sw = RequireSwitcher();
                    var input = InputRef.TryParse(S("input"), out var r) ? r : throw new FormatException("bad input ref");
                    var adj = new ColorAdjust(F("brightness", 0), F("contrast", 1), F("saturation", 1), F("hue", 0), F("gamma", 1));
                    var p = sw.Snapshot().Preview;
                    return Switch(new SetPreviewCommand(reqId, CommandSource.Api, p.WithLayers(p.Layers.Select(l => l.Input == input ? l with { Adjust = adj } : l).ToList())));
                }
            case "recall":
                {
                    var id = S("sceneId");
                    var sc = _node.Scenes.Scenes.FirstOrDefault(x => x.Id == id);
                    return Switch(new RecallSceneCommand(reqId, CommandSource.Api, id), sc?.Inputs);
                }
            case "select":
                {
                    var sel = InputRef.TryParse(S("input"), out var r) ? r : throw new FormatException("bad input ref");
                    return Switch(new SelectCameraCommand(reqId, CommandSource.Api, sel), [sel]);
                }
            case "use":
                return Switch(new UseInputCommand(reqId, CommandSource.Api, Ref("input"), cmd["on"]?.GetValue<bool>() ?? true));
            case "layout":
                return Switch(new SetLayoutCommand(reqId, CommandSource.Api, S("layout") == "auto" ? null : Enum.Parse<LayoutKind>(S("layout"), true)));
            case "move":
                return _node.MoveInput(Ref("input"), cmd["before"] is null ? null : Ref("before"));
            case "crop":
                return Switch(new AdjustInputCommand(reqId, CommandSource.Api, Ref("input"), new RectF(F("x", 0), F("y", 0), F("w", 1), F("h", 1)), null));
            case "confirm":
                _node.SetConfirmBeforeProgram(cmd["on"]?.GetValue<bool>() ?? true);
                return "ok";
            case "view":
                // Like opening (on) or closing (off) the main window.
                _view?.Dispose();
                _view = cmd["on"]?.GetValue<bool>() ?? true ? _node.BeginViewing() : null;
                return "ok";
            case "inputs":
                return _node.Inputs().Select(i => new { input = i.Input.ToString(), kind = i.Kind.ToString(), i.Name, i.State });
            case "save":
                return Switch(new SavePreviewCommand(reqId, CommandSource.Api, cmd["sceneId"]?.GetValue<string>(), cmd["name"]?.GetValue<string>()));
            case "take":
                return Switch(new TakeCommand(reqId, CommandSource.Api) { ExpectedStateVersion = cmd["expectedVersion"]?.GetValue<long>() });
            case "cut":
                return Switch(new TakeCommand(reqId, CommandSource.Api, Transition.Cut));
            case "fade":
                return Switch(new TakeCommand(reqId, CommandSource.Api, new Transition(TransitionKind.Fade, cmd["ms"]?.GetValue<int>() ?? 500)));
            case "impair":
                {
                    var off = cmd["off"]?.GetValue<bool>() == true;
                    _node.SetSendImpairment(off ? null : new LanCamera.Transport.ImpairmentOptions
                    {
                        LossRate = cmd["loss"]?.GetValue<double>() ?? 0,
                        Delay = TimeSpan.FromMilliseconds(cmd["delayMs"]?.GetValue<double>() ?? 0),
                        Jitter = TimeSpan.FromMilliseconds(cmd["jitterMs"]?.GetValue<double>() ?? 0),
                        BandwidthKbps = cmd["kbps"]?.GetValue<int>() ?? 0,
                        Blackout = cmd["blackout"]?.GetValue<bool>() == true,
                    });
                    return "ok";
                }
            case "process":
                {
                    using var p = System.Diagnostics.Process.GetCurrentProcess();
                    return new { workingSetMb = p.WorkingSet64 / 1048576.0, privateMb = p.PrivateMemorySize64 / 1048576.0, handles = p.HandleCount, threads = p.Threads.Count, cpuSeconds = p.TotalProcessorTime.TotalSeconds, gcHeapMb = GC.GetTotalMemory(false) / 1048576.0 };
                }
            case "remote-pair":
                {
                    var c = _remote?.OpenPairing(TimeSpan.FromSeconds(cmd["seconds"]?.GetValue<int>() ?? 120)) ?? throw new InvalidOperationException("remote control disabled");
                    return new { code = c.Code, expiresAt = c.ExpiresAt, url = RemoteUrl, link = RegistrationLink(_remote.Url!, c.Code), fingerprint = _remote.CertificateFingerprint };
                }
            case "remote-devices":
                return _remote?.Devices;
            case "remote-roles":
                return _remote?.SetRoles(S("browser"), Enum.Parse<LanCamera.Remote.BrowserRoles>(S("roles"), true));
            case "remote-revoke":
                return _remote?.Revoke(S("browser"));
            case "quit":
                return "quit";
            default:
                throw new ArgumentException("unknown cmd " + name);
        }

        InputRef Ref(string k) => InputRef.TryParse(S(k), out var r) ? r : throw new FormatException("bad input ref");
        float F(string k, float d) => cmd[k]?.GetValue<float>() ?? d;
    }

    /// <summary>Inputs placed in the preview start receiving immediately so a later Take is ready.</summary>
    public void EnsureWanted(IEnumerable<InputRef> inputs)
    {
        var set = _node.Wanted.ToHashSet();
        var before = set.Count;
        foreach (var i in inputs) set.Add(i);
        if (set.Count != before) _node.SetWanted(set);
    }

    private Switcher RequireSwitcher() => _node.Switcher ?? throw new InvalidOperationException("this node has no switcher (sender role)");

    private object Switch(SwitcherCommand c, IEnumerable<InputRef>? selected = null)
    {
        var r = RequireSwitcher().Execute(c);
        // Activate the preview before persisting explicit selection. Otherwise an input is
        // briefly planned as a thumbnail and a second encoder is created during startup.
        if (r.Status == CommandStatus.Done && selected != null) EnsureWanted(selected);
        return new { status = r.Status.ToString(), r.StateVersion, r.Message, missing = r.MissingInputs.Select(m => m.ToString()) };
    }

    public object Status()
    {
        var snap = _node.Switcher?.Snapshot();
        var comp = _node.Composition?.Stats();
        return new
        {
            _node.Identity.DeviceId,
            _node.Profile.Name,
            Role = _node.Profile.Role.ToString(),
            _node.SendingStopped,
            Display = _node.Display(),
            Broker = _node.BrokerState.ToString(),
            Peers = _node.Peers(),
            Sources = _node.Sources.Sources.Select(s => new { s.Key, s.DisplayName, Status = s.Status.ToString(), s.Present, s.Enabled, s.Users, s.FrameCount, Allowed = s.Descriptor.ExplicitlyAllowed, Capture = s.CaptureStats }),
            Publications = _node.Publications(),
            Subscriptions = _node.Subscriptions.Count,
            Wanted = _node.Wanted.Select(i => i.ToString()),
            ActiveInputs = _node.ActiveInputs.Select(i => i.ToString()),
            Remote = _node.RemoteInputs(),
            Browsers = _node.BrowserInputs(),
            _node.BrowserCameraLimitReached,
            snap?.Instant,
            snap?.Pending,
            Layout = snap?.Program.Layout.ToString(),
            Program = snap?.Program.Inputs.Select(i => i.ToString()),
            Shown = snap?.Shown.Inputs.Select(i => i.ToString()),
            Scenes = _node.Scenes.Scenes.Select(s => s.Name),
            Preview = snap?.Preview.Inputs.Select(i => i.ToString()),
            ProgramScene = snap?.Program.Name,
            PreviewScene = snap?.Preview.Name,
            Transition = snap?.TransitionTarget is null ? null : new { mix = snap.TransitionMix },
            StateVersion = snap?.StateVersion,
            Composition = comp,
            CompositionError = _node.Composition?.LastError,
        };
    }

    public async ValueTask DisposeAsync()
    {
        _view?.Dispose();
        if (SharePoint is not null) await SharePoint.DisposeAsync().ConfigureAwait(false);
        await StopRemoteAsync().ConfigureAwait(false);
        _remoteGate.Dispose();
    }
}
