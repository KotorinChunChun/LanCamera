using System.Buffers.Binary;
using System.Text.Json;

namespace LanCamera.Transport;

/// <summary>
/// A control-channel message. <see cref="Id"/> identifies a request; a response sets <see cref="ReplyTo"/> to it.
/// Types starting with "lc." are reserved for the transport.
/// </summary>
public sealed record ControlMessage(string Type, string? Id, string? ReplyTo, JsonElement Body)
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    internal static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public static ControlMessage Create<T>(string type, T body, string? id = null) =>
        new(type, id, null, JsonSerializer.SerializeToElement(body, SerializerOptions));

    public static ControlMessage Create(string type) => new(type, null, null, EmptyObject);

    /// <summary>Creates a response to <paramref name="request"/>.</summary>
    public static ControlMessage Reply<T>(ControlMessage request, string type, T body)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Id is null)
        {
            throw new ArgumentException("The request has no Id.", nameof(request));
        }
        return new(type, null, request.Id, JsonSerializer.SerializeToElement(body, SerializerOptions));
    }

    public T? GetBody<T>() => Body.Deserialize<T>(SerializerOptions);

    internal static bool IsReserved(string type) => type.StartsWith("lc.", StringComparison.Ordinal);

    internal static ControlMessage Internal(string type, object? body) =>
        new(type, null, null, body is null ? EmptyObject : JsonSerializer.SerializeToElement(body, body.GetType(), SerializerOptions));

    internal byte[] Serialize()
    {
        using var buffer = new MemoryStream();
        buffer.Write(stackalloc byte[4]);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", Type);
            if (Id is not null)
            {
                writer.WriteString("id", Id);
            }
            if (ReplyTo is not null)
            {
                writer.WriteString("replyTo", ReplyTo);
            }
            writer.WritePropertyName("body");
            if (Body.ValueKind == JsonValueKind.Undefined)
            {
                writer.WriteStartObject();
                writer.WriteEndObject();
            }
            else
            {
                Body.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        var bytes = buffer.ToArray();
        var length = bytes.Length - 4;
        if (length > ControlFraming.MaxMessageBytes)
        {
            throw new ArgumentException($"Control message exceeds {ControlFraming.MaxMessageBytes} bytes.");
        }
        BinaryPrimitives.WriteInt32BigEndian(bytes, length);
        return bytes;
    }

    internal static ControlMessage Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 64 });
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(type.GetString()))
            {
                throw new TransportProtocolException("Control message has no type.");
            }
            return new ControlMessage(
                type.GetString()!,
                OptionalString(root, "id"),
                OptionalString(root, "replyTo"),
                root.TryGetProperty("body", out var body) ? body.Clone() : EmptyObject);
        }
        catch (JsonException ex)
        {
            throw new TransportProtocolException("Control message is not valid JSON.", ex);
        }
    }

    private static string? OptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new TransportProtocolException($"Control message field '{name}' is not a string.");
    }
}

/// <summary>Wire format: 4-byte big-endian length followed by UTF-8 JSON.</summary>
internal static class ControlFraming
{
    public const int MaxMessageBytes = 256 * 1024;

    public static async Task WriteAsync(Stream stream, ControlMessage message, CancellationToken cancellationToken)
    {
        var bytes = message.Serialize();
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns null on clean end of stream before a frame starts.</summary>
    public static async Task<ControlMessage?> ReadAsync(Stream stream, byte[] header, CancellationToken cancellationToken)
    {
        if (!await ReadExactlyOrEndAsync(stream, header.AsMemory(0, 4), cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > MaxMessageBytes)
        {
            throw new TransportProtocolException($"Control frame length {length} is out of range.");
        }
        var payload = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
        try
        {
            await stream.ReadExactlyAsync(payload.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            return ControlMessage.Parse(payload.AsSpan(0, length));
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(payload);
        }
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0)
                {
                    return false;
                }
                throw new EndOfStreamException();
            }
            read += n;
        }
        return true;
    }
}
