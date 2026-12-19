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
        _node.Changed += OnChanged;
        _node.Scenes.Changed += OnChanged;
    }

    public string NodeName => _node.Profile.Name;
    public string DeviceId => _node.Identity.DeviceId;
    public Switcher Switcher { get; }
    public event Action? Changed;

    private void OnChanged() => Changed?.Invoke();

    public IReadOnlyList<RemoteInputInfo> Inputs()
    {
        var list = new List<RemoteInputInfo>();
        foreach (var s in _node.Sources.Sources.Where(s => s.Present))
        {
            var r = _node.LocalInput(s.Key);
            list.Add(new RemoteInputInfo(r.ToString(), s.DisplayName + "（この端末）", Media.LocalSourceStatusText.Ja(s.Status), _node.Composition?.IsReady(r) ?? false));
        }
        var remote = _node.RemoteInputs().ToDictionary(v => v.Input);
        foreach (var p in _node.Peers())
            foreach (var a in p.Inputs)
            {
                var r = new InputRef(p.DeviceId, a.Key);
                var state = remote.TryGetValue(r, out var v) ? v.State : p.Connected ? "未使用" : "接続待ち";
                list.Add(new RemoteInputInfo(r.ToString(), $"{a.Name}（{p.Name}）", state, _node.Composition?.IsReady(r) ?? false));
            }
        return list;
    }

    public IReadOnlyList<RemoteSceneInfo> Scenes() => [.. _node.Scenes.Scenes.Select(s => new RemoteSceneInfo(s.Id, s.Name))];

    public void Dispose()
    {
        _node.Changed -= OnChanged;
        _node.Scenes.Changed -= OnChanged;
    }
}
