namespace LanCamera.Transport;

/// <summary>The remote device could not be authenticated or is not trusted.</summary>
public class TransportAuthenticationException : Exception
{
    public TransportAuthenticationException() { }

    public TransportAuthenticationException(string message) : base(message) { }

    public TransportAuthenticationException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>The remote device violated the wire protocol.</summary>
public sealed class TransportProtocolException : Exception
{
    public TransportProtocolException() { }

    public TransportProtocolException(string message) : base(message) { }

    public TransportProtocolException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>The pairing exchange was refused (wrong PIN, window closed, channel binding mismatch).</summary>
public sealed class PairingFailedException : TransportAuthenticationException
{
    public PairingFailedException() { }

    public PairingFailedException(string message) : base(message) { }

    public PairingFailedException(string message, Exception innerException) : base(message, innerException) { }

    public PairingFailedException(string reason, int remainingAttempts)
        : base($"Pairing failed: {reason} ({remainingAttempts} attempts left)")
    {
        Reason = reason;
        RemainingAttempts = remainingAttempts;
    }

    /// <summary>"wrong-pin", "channel-binding", "pairing-closed".</summary>
    public string Reason { get; } = string.Empty;

    public int RemainingAttempts { get; }
}
