// Copyright (c) 2026 KotorinChunChun. MIT License.
using System.Net.Sockets;

namespace LanCamera.Runtime.Net;

/// <summary>
/// A fixed LanCamera port could not be bound. Carries a Japanese message that names the port and the likely
/// cause, because the raw socket error ("通常、各ソケット アドレスに…") does not tell the user what to do.
/// Derives from InvalidOperationException so existing "start failed" handlers keep catching it.
/// </summary>
public sealed class PortUnavailableException : InvalidOperationException
{
    public string Protocol { get; }
    public int Port { get; }
    public string Purpose { get; }
    public SocketError Error { get; }

    public PortUnavailableException(string protocol, int port, string purpose, SocketException inner)
        : base(Describe(protocol, port, purpose, inner?.SocketErrorCode ?? SocketError.SocketError), inner)
    {
        Protocol = protocol;
        Port = port;
        Purpose = purpose;
        Error = inner?.SocketErrorCode ?? SocketError.SocketError;
    }

    public PortUnavailableException() : this("", 0, "", null!) { }

    public PortUnavailableException(string message) : base(message) { Protocol = ""; Purpose = ""; }

    public PortUnavailableException(string message, Exception innerException) : base(message, innerException) { Protocol = ""; Purpose = ""; }

    /// <summary>True for the bind failures this type reports (in use, or reserved/forbidden by Windows).</summary>
    public static bool IsBindFailure(SocketException ex) =>
        ex is not null && ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied;

    /// <summary>The bind failure inside a wrapped exception (Kestrel: IOException → AddressInUseException → SocketException).</summary>
    public static SocketException? FindBindFailure(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is SocketException se && IsBindFailure(se)) return se;
        return null;
    }

    public static string Describe(string protocol, int port, string purpose, SocketError error) => error switch
    {
        SocketError.AccessDenied =>
            $"{purpose}の {protocol} {port} 番ポートを使えません（Windows が予約しているか、使用が禁止されています）。" +
            "設定ファイル profile.json でポート番号を変えるか、管理者に予約範囲を確認してください。",
        _ =>
            $"{purpose}の {protocol} {port} 番ポートを別のプログラムが使用中です。" +
            "LanCamera がすでに起動していないか、タスク トレイを確認してください。",
    };
}
