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

    public IBrowserCamera? OpenBrowserCamera(string browserId, string label, Action requestKeyframe) => _node.OpenBrowserCamera(browserId, label, requestKeyframe);

    public void ForgetBrowser(string browserId) => _node.RemoveBrowser(browserId);

    private void OnChanged() => Changed?.Invoke();

    public IReadOnlyList<RemoteInputInfo> Inputs()
    {
        var snap = Switcher.Snapshot();
        var used = snap.Preview.Inputs.ToHashSet();
        var onAir = snap.Program.Inputs.ToHashSet();
        return [.. _node.Inputs().Select(i => new RemoteInputInfo(i.Input.ToString(),
            // "この端末" would mean the phone on its own screen.
            i.Kind == InputKind.Own ? i.Name.Replace("（この端末）", $"（{NodeName}）", StringComparison.Ordinal) : i.Name, i.State, _node.Composition?.IsReady(i.Input) ?? false,
            used.Contains(i.Input), onAir.Contains(i.Input), Switcher.LookOf(i.Input).Source))];
    }

    public IReadOnlyList<RemoteSceneInfo> Scenes() => [.. _node.Scenes.Scenes.Select(s => new RemoteSceneInfo(s.Id, s.Name))];

    public void Dispose()
    {
        _node.Changed -= OnChanged;
        _node.Scenes.Changed -= OnChanged;
    }
}
