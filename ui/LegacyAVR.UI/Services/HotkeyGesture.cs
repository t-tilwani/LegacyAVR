using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

namespace LegacyAVR.UI.Services;

/// <summary>v1.7.0: what a global hotkey does.</summary>
public enum HotkeyAction { MuteAll, VolumeUp, VolumeDown, NextProfile, PreviousProfile }

/// <summary>
/// v1.7.0: one keyboard shortcut, e.g. "Ctrl+Alt+M". Stored as text in ui-settings.json.
/// A global shortcut must use Ctrl, Alt or Win (Shift alone is not enough), so typing in other
/// programs is never taken over - F13 to F24 are the only keys allowed on their own.
/// Pure logic (no Win32) so it is unit-tested.
/// </summary>
public readonly record struct HotkeyGesture(ModifierKeys Modifiers, Key Key)
{
    // Win32 RegisterHotKey modifier flags.
    public const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8, ModNoRepeat = 0x4000;

    public static readonly IReadOnlyDictionary<HotkeyAction, string> Defaults = new Dictionary<HotkeyAction, string>
    {
        [HotkeyAction.MuteAll] = "Ctrl+Alt+M",
        [HotkeyAction.VolumeUp] = "Ctrl+Alt+PageUp",
        [HotkeyAction.VolumeDown] = "Ctrl+Alt+PageDown",
        [HotkeyAction.NextProfile] = "Ctrl+Alt+N",
        [HotkeyAction.PreviousProfile] = "Ctrl+Alt+B",
    };

    public static string Describe(HotkeyAction a) => a switch
    {
        HotkeyAction.MuteAll => "Mute All (on / off)",
        HotkeyAction.VolumeUp => "Master volume up (+1 dB)",
        HotkeyAction.VolumeDown => "Master volume down (-1 dB)",
        HotkeyAction.NextProfile => "Next profile",
        _ => "Previous profile",
    };

    private static bool IsModifierKey(Key k) => k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.None;

    /// <summary>A usable global shortcut (see the class remarks).</summary>
    public bool IsValid =>
        !IsModifierKey(Key) &&
        ((Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0 || Key is >= Key.F13 and <= Key.F24);

    /// <summary>"Ctrl+Alt+PageUp".</summary>
    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(Key));
        return string.Join("+", parts);
    }

    /// <summary>Readable key names (several Key values share a number, e.g. Prior / PageUp).</summary>
    public static string KeyName(Key k) => k switch
    {
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Enter => "Enter",
        Key.CapsLock => "CapsLock",
        Key.Back => "Backspace",
        Key.OemPlus => "Plus",
        Key.OemMinus => "Minus",
        Key.OemComma => "Comma",
        Key.OemPeriod => "Period",
        >= Key.D0 and <= Key.D9 => ((char)('0' + (k - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num" + (k - Key.NumPad0),
        _ => k.ToString(),
    };

    private static readonly Dictionary<string, Key> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PageUp"] = Key.PageUp, ["PgUp"] = Key.PageUp, ["PageDown"] = Key.PageDown, ["PgDn"] = Key.PageDown,
        ["Enter"] = Key.Enter, ["Return"] = Key.Enter, ["Backspace"] = Key.Back, ["Plus"] = Key.OemPlus,
        ["Minus"] = Key.OemMinus, ["Comma"] = Key.OemComma, ["Period"] = Key.OemPeriod, ["Esc"] = Key.Escape,
        ["Del"] = Key.Delete, ["Ins"] = Key.Insert, ["CapsLock"] = Key.CapsLock,
    };

    /// <summary>Parses "Ctrl+Alt+M" (case-insensitive, "Control" accepted). Null when empty or not valid.</summary>
    public static HotkeyGesture? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var mods = ModifierKeys.None;
        foreach (var p in parts.Take(parts.Length - 1))
        {
            switch (p.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= ModifierKeys.Control; break;
                case "alt": mods |= ModifierKeys.Alt; break;
                case "shift": mods |= ModifierKeys.Shift; break;
                case "win": case "windows": mods |= ModifierKeys.Windows; break;
                default: return null;
            }
        }
        var last = parts[^1];
        Key key;
        if (Aliases.TryGetValue(last, out var alias)) key = alias;
        else if (last.Length == 1 && char.IsDigit(last[0])) key = Key.D0 + (last[0] - '0');
        else if (last.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && last.Length == 4 && char.IsDigit(last[3]))
            key = Key.NumPad0 + (last[3] - '0');
        else if (!Enum.TryParse(last, true, out key) || int.TryParse(last, out _)) return null;
        var g = new HotkeyGesture(mods, key);
        return g.IsValid ? g : null;
    }

    /// <summary>The gesture for a key press in the capture box (null while only modifiers are held).</summary>
    public static HotkeyGesture? FromKeyPress(Key key, Key systemKey, ModifierKeys modifiers)
    {
        var k = key == Key.System ? systemKey : key;   // Alt combinations arrive as Key.System
        if (IsModifierKey(k)) return null;
        return new HotkeyGesture(modifiers, k);
    }

    /// <summary>Win32 modifier flags. Volume steps repeat while held; the others fire once per press.</summary>
    public uint Win32Modifiers(bool allowRepeat)
    {
        uint m = allowRepeat ? 0 : ModNoRepeat;
        if (Modifiers.HasFlag(ModifierKeys.Alt)) m |= ModAlt;
        if (Modifiers.HasFlag(ModifierKeys.Control)) m |= ModControl;
        if (Modifiers.HasFlag(ModifierKeys.Shift)) m |= ModShift;
        if (Modifiers.HasFlag(ModifierKeys.Windows)) m |= ModWin;
        return m;
    }

    /// <summary>Win32 virtual-key code.</summary>
    public uint VirtualKey => (uint)KeyInterop.VirtualKeyFromKey(Key);
}
