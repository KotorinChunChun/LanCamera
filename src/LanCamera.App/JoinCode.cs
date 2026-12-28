using LanCamera.Remote;
using LanCamera.Runtime;

namespace LanCamera.App;

/// <summary>
/// The text of the QR code below 「＋」: the SharePoint page, or the page of this PC on the LAN (v0.1.9). The one for the
/// LAN carries a code that registers one browser; it is replaced when used or old, and closed while nobody can see it.
/// </summary>
internal sealed class JoinCode(NodeHost host)
{
    private static readonly TimeSpan Life = TimeSpan.FromMinutes(10);
    private RemoteControlHost? _remote;
    private PairingCode? _code;

    public string? Current(bool seen)
    {
        if (host.Node.Profile.ShownJoinQr == JoinQr.SharePoint)
        {
            Close();
            return host.Node.JoinLink;
        }
        if (!seen || host.Node.Profile.ShownJoinQr is null || host.Remote is not { } remote || host.RemoteAddresses() is not { Count: > 0 } addresses)
        {
            Close();
            return null;
        }
        if (_remote != remote || _code is null || !remote.IsPairingOpen(_code)) (_remote, _code) = (remote, remote.OpenPairing(Life, scanOnly: true));
        return NodeHost.RegistrationLink(addresses[0], _code.Code);
    }

    public void Close()
    {
        if (_code is not null) _remote?.ClosePairing(_code);
        (_remote, _code) = (null, null);
    }
}
