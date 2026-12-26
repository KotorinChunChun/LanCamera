using System.Text.Json.Serialization;

namespace LanCamera.Core;

[Flags]
public enum KeyModifiers
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4,
    Win = 8,
}

/// <summary>Key gesture using virtual-key codes (Windows VK_*), independent of UI framework.</summary>
public readonly record struct KeyGesture(KeyModifiers Modifiers, int VirtualKey)
{
    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(KeyModifiers.Ctrl)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(KeyModifiers.Win)) parts.Add("Win");
        parts.Add(VirtualKey switch
        {
            >= 0x30 and <= 0x39 => ((char)VirtualKey).ToString(),
            >= 0x41 and <= 0x5A => ((char)VirtualKey).ToString(),
            >= 0x70 and <= 0x87 => "F" + (VirtualKey - 0x6F),
            0x20 => "Space",
            0x0D => "Enter",
            _ => "VK" + VirtualKey.ToString("X2", System.Globalization.CultureInfo.InvariantCulture),
        });
        return string.Join('+', parts);
    }
}

public enum HotkeyActionKind
{
    RecallScene,  // to preview only
    Take,         // preview -> program with the scene's transition
    Cut,          // explicit immediate switch (only when bound explicitly)
    Fade,         // preview -> program with a crossfade
}

public sealed record HotkeyAction(HotkeyActionKind Kind, string? SceneId = null);

public sealed record HotkeyBinding(KeyGesture Gesture, HotkeyAction Action);

/// <summary>1 to 9, on either part of the keyboard: the camera at that place of the list.</summary>
public static class NumberKeys
{
    public static int? Place(int virtualKey) => virtualKey switch
    {
        >= 0x31 and <= 0x39 => virtualKey - 0x30,
        >= 0x61 and <= 0x69 => virtualKey - 0x60,
        _ => null,
    };
}

/// <summary>
/// Hotkey table. Recall and Take are independent bindings (design 2: 提案5). A gesture maps to at most one
/// action; conflicts are reported instead of silently overwritten. Repeats while a key is held, and
/// presses closer than the debounce interval, are ignored.
/// </summary>
public sealed class HotkeyMap
{
    private readonly Dictionary<KeyGesture, HotkeyAction> _map = [];
    private readonly Dictionary<KeyGesture, long> _lastFired = [];
    private readonly TimeProvider _time;

    public HotkeyMap(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    [JsonIgnore]
    public TimeSpan Debounce { get; set; } = TimeSpan.FromMilliseconds(150);

    public IReadOnlyList<HotkeyBinding> Bindings => _map.Select(kv => new HotkeyBinding(kv.Key, kv.Value)).ToList();

    /// <summary>Returns the conflicting existing action, or null when bound.</summary>
    public HotkeyAction? TryBind(KeyGesture gesture, HotkeyAction action)
    {
        if (gesture.VirtualKey <= 0) throw new ArgumentOutOfRangeException(nameof(gesture));
        if (_map.TryGetValue(gesture, out var existing) && existing != action) return existing;
        _map[gesture] = action;
        return null;
    }

    public void Unbind(KeyGesture gesture) => _map.Remove(gesture);

    /// <summary>Resolves a key press into an action, applying auto-repeat suppression and debounce.</summary>
    public HotkeyAction? Resolve(KeyGesture gesture, bool isRepeat)
    {
        if (isRepeat) return null;
        if (!_map.TryGetValue(gesture, out var action)) return null;
        var now = _time.GetTimestamp();
        if (_lastFired.TryGetValue(gesture, out var last) && _time.GetElapsedTime(last, now) < Debounce) return null;
        _lastFired[gesture] = now;
        return action;
    }

    public static HotkeyMap CreateDefault(IReadOnlyList<string> sceneIds, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(sceneIds);
        var m = new HotkeyMap(time);
        for (var i = 0; i < Math.Min(9, sceneIds.Count); i++)
            m.TryBind(new KeyGesture(KeyModifiers.Ctrl, 0x31 + i), new HotkeyAction(HotkeyActionKind.RecallScene, sceneIds[i]));
        m.TryBind(new KeyGesture(KeyModifiers.Ctrl, 0x0D), new HotkeyAction(HotkeyActionKind.Take));
        return m;
    }

    public static SwitcherCommand? ToCommand(HotkeyAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var id = "hk-" + Guid.NewGuid().ToString("N");
        return action.Kind switch
        {
            HotkeyActionKind.RecallScene when action.SceneId is not null => new RecallSceneCommand(id, CommandSource.Hotkey, action.SceneId),
            HotkeyActionKind.Take => new TakeCommand(id, CommandSource.Hotkey),
            HotkeyActionKind.Cut => new TakeCommand(id, CommandSource.Hotkey, Transition.Cut),
            HotkeyActionKind.Fade => new TakeCommand(id, CommandSource.Hotkey, Transition.DefaultFade),
            _ => null,
        };
    }
}
