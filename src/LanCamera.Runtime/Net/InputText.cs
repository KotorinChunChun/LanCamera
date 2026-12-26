namespace LanCamera.Runtime.Net;

/// <summary>Why a picture or a connection is missing, in Japanese, shared by the desktop and the controller page.</summary>
public static class InputText
{
    private const string Off = "相手の配信がオフです";

    /// <summary>映像を受信 is off for the PC of this camera.</summary>
    public const string NotReceiving = "受信オフ";

    /// <summary>A used input that its owner does not offer now. <paramref name="camerasOff"/> is null for peers older than v0.1.2.</summary>
    public static string Away(bool connected, int? camerasOff) => (connected, camerasOff) switch
    {
        (false, _) => "接続していません",
        (_, > 0) => Off,
        (_, 0) => "相手のカメラが外れています",
        _ => "相手から届いていません",
    };

    /// <summary>State of an offered input. Reasons sent by the peer are protocol names and never shown as they are.</summary>
    public static string Received(string state) => state switch
    {
        "拒否: sending-stopped" or "相手側で未提供" => Off,
        "要求失敗" => "受信できません（再試行中）",
        _ when (state ?? "").StartsWith("拒否", StringComparison.Ordinal) => "相手が受信を許可していません",
        null => "",
        _ => state,
    };

    /// <summary>Last connection error of a registered PC.</summary>
    public static string Error(string? error) => error switch
    {
        null => "",
        "timeout" => "応答がありません",
        _ when error.StartsWith("auth", StringComparison.Ordinal) => "相手を確認できません。登録し直してください",
        _ => "接続できません（再試行中）",
    };
}