using System;
using System.Collections.Generic;
using System.Linq;
using LegacyAVR.UI.Services;

namespace LegacyAVR.UI.ViewModels;

/// <summary>
/// v1.7.0: one global shortcut in Engine Settings. The box records the keys pressed (see
/// Controls\HotkeyCapture.cs); Backspace / Delete clear it (= not used). Invalid or duplicate
/// shortcuts are shown with a reason and are not registered.
/// </summary>
public sealed class HotkeyBindingViewModel : ObservableObject
{
    private readonly Action<HotkeyBindingViewModel> _changed;
    private string _text = string.Empty;
    private string _error = string.Empty;

    public HotkeyBindingViewModel(HotkeyAction action, string? text, Action<HotkeyBindingViewModel> changed)
    {
        Action = action;
        _changed = changed;
        SetText(text ?? string.Empty);
    }

    public HotkeyAction Action { get; }
    public string Label => HotkeyGesture.Describe(Action);
    /// <summary>The parsed shortcut (null: empty or invalid).</summary>
    public HotkeyGesture? Gesture { get; private set; }

    public string Text
    {
        get => _text;
        set
        {
            if (!SetText(value ?? string.Empty)) return;
            _changed(this);
        }
    }

    public string Error
    {
        get => _error;
        internal set { if (Set(ref _error, value)) OnPropertyChanged(nameof(HasError)); }
    }
    public bool HasError => _error.Length > 0;
    /// <summary>A shortcut that can be registered (set, valid and not a duplicate).</summary>
    public bool IsUsable => Gesture is not null && !HasError;

    private bool SetText(string value)
    {
        var t = value.Trim();
        var g = HotkeyGesture.Parse(t);
        Gesture = g;
        var shown = g?.ToString() ?? t;   // normalised spelling ("ctrl+alt+m" -> "Ctrl+Alt+M")
        Error = t.Length > 0 && g is null
            ? "Use Ctrl, Alt or Win together with a key (F13 - F24 also work on their own)."
            : string.Empty;
        return Set(ref _text, shown, nameof(Text));
    }

    /// <summary>Marks every binding that repeats an earlier one's shortcut (only the first is kept).</summary>
    public static void MarkDuplicates(IReadOnlyList<HotkeyBindingViewModel> bindings)
    {
        var seen = new Dictionary<HotkeyGesture, HotkeyBindingViewModel>();
        foreach (var b in bindings)
        {
            if (b.Gesture is not { } g)
            {
                if (b.Text.Length == 0) b.Error = string.Empty;
                continue;
            }
            if (seen.TryGetValue(g, out var first)) b.Error = $"Same shortcut as \"{first.Label}\".";
            else
            {
                seen[g] = b;
                b.Error = string.Empty;
            }
        }
    }

    /// <summary>The shortcuts to register (none while global hotkeys are off).</summary>
    public static IReadOnlyDictionary<HotkeyAction, HotkeyGesture> Active(bool enabled, IEnumerable<HotkeyBindingViewModel> bindings) =>
        !enabled
            ? new Dictionary<HotkeyAction, HotkeyGesture>()
            : bindings.Where(b => b.IsUsable).ToDictionary(b => b.Action, b => b.Gesture!.Value);
}
