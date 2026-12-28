using LanCamera.Core;
using LanCamera.Remote;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime;

/// <summary>Exposes a receiving node to the phone control page. All switching goes through the node's Switcher.</summary>
public sealed class RemoteBridge : IRemoteControlTarget, IDisposable
{
    private readonly LanCameraNode _node;

    public RemoteBridge(LanCameraNode node)
    {
        _node = node;
        Switcher = node.Switcher ?? throw new InvalidOperationException("remote control needs a receiving node");
        if (node.Composition is { } composition) Video = new RemotePictures(node, composition);
        _node.Changed += OnChanged;
        _node.Scenes.Changed += OnChanged;
    }

    public string NodeName => _node.Profile.Name;
    public string DeviceId => _node.Identity.DeviceId;
    public Switcher Switcher { get; }
    public IRemoteVideoSource? Video { get; }
    public event Action? Changed;

    public string BrowserInputRef(string browserId) => LanCameraNode.BrowserInputRef(browserId).ToString();

    public IBrowserCamera? OpenBrowserCamera(string browserId, string label, Action requestKeyframe, bool mayGoOnAir) => _node.OpenBrowserCamera(browserId, label, requestKeyframe, mayGoOnAir);

    public bool? ProgramQr => _node.JoinLink is null ? null : _node.Profile.ShowProgramQr;

    public void ShowProgramQr(bool show) => _node.SetProgramQr(show);

    public string? NewSceneName => _node.NewSceneName();

    public bool MoveInput(string input, string? before)
    {
        InputRef next = default!;
        return InputRef.TryParse(input, out var moved) && (before is null || InputRef.TryParse(before, out next)) && _node.MoveInput(moved, before is null ? null : next);
    }

    public void ForgetBrowser(string browserId) => _node.RemoveBrowser(browserId);

    private void OnChanged() => Changed?.Invoke();

    public IReadOnlyList<RemoteInputInfo> Inputs()
    {
        var snap = Switcher.Snapshot();
        var used = snap.Preview.Inputs.ToHashSet();
        var onAir = snap.Shown.Inputs.ToHashSet();
        return [.. _node.Inputs().Select(i => new RemoteInputInfo(i.Input.ToString(),
            // "この端末" would mean the phone on its own screen.
            i.Kind == InputKind.Own ? i.ShortName : i.Name, snap.Recovering.Contains(i.Input) ? "復帰確認中" : i.State, _node.Composition?.IsReady(i.Input) ?? false,
            used.Contains(i.Input), onAir.Contains(i.Input), Switcher.LookOf(i.Input).Source, PcNotReceiving: i.State == InputText.NotReceiving))];
    }

    public IReadOnlyList<RemoteSceneInfo> Scenes() => [.. _node.Scenes.Scenes.Select(s => new RemoteSceneInfo(s.Id, s.Name))];

    public void Dispose()
    {
        _node.Changed -= OnChanged;
        _node.Scenes.Changed -= OnChanged;
    }
}
