using System.Text.Json;
using System.Text.Json.Serialization;
using LanCamera.Core;

namespace LanCamera.Runtime;

/// <summary>What the output looked like last time, plus the received cameras already seen (v0.1.0 design 6).</summary>
public sealed record SavedOutput(OutputState State, IReadOnlyList<InputRef> Known)
{
    /// <summary>How the cameras were called when they were last there (v0.1.12).</summary>
    public IReadOnlyList<SavedName> Names { get; init; } = [];
}

public sealed record SavedName(InputRef Input, string Device, string Camera);

public static class OutputStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static string Serialize(SavedOutput saved) => JsonSerializer.Serialize(saved, Json);

    /// <summary>Null when there is nothing usable: the app then starts as if used for the first time.</summary>
    public static SavedOutput? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var saved = JsonSerializer.Deserialize<SavedOutput>(File.ReadAllText(path), Json);
            if (saved?.State?.Preview?.Layers is null || !Enum.IsDefined(saved.State.Preview.Layout)) return null;
            return saved with { State = saved.State with { Preview = SceneStore.Sanitize(saved.State.Preview), Looks = saved.State.Looks ?? [] }, Known = saved.Known ?? [], Names = [.. (saved.Names ?? []).Where(n => n is { Device: not null, Camera: not null })] };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            RuntimeLog.Warn($"output state unreadable, starting empty: {ex.GetType().Name}");
            return null;
        }
    }
}
