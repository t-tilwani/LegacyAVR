using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LegacyAVR.UI.Services;

namespace LegacyAVR.UI.Controls;

/// <summary>
/// v1.7.0: turns a (read-only) TextBox into a shortcut recorder for the global hotkeys: pressing a
/// key combination writes it ("Ctrl+Alt+M") and updates the binding; Backspace or Delete on their
/// own clear it (= not used). Tab still moves the focus.
/// </summary>
public static class HotkeyCapture
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(HotkeyCapture), new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject d) => (bool)d.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject d, bool value) => d.SetValue(EnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox tb) return;
        tb.PreviewKeyDown -= OnPreviewKeyDown;
        if (e.NewValue is true) tb.PreviewKeyDown += OnPreviewKeyDown;
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb) return;
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.Tab && (mods & ~ModifierKeys.Shift) == ModifierKeys.None) return;   // focus navigation
        e.Handled = true;
        if (mods == ModifierKeys.None && e.Key is Key.Back or Key.Delete)
        {
            Commit(tb, string.Empty);
            return;
        }
        if (HotkeyGesture.FromKeyPress(e.Key, e.SystemKey, mods) is { } g) Commit(tb, g.ToString());
    }

    private static void Commit(TextBox tb, string text)
    {
        tb.Text = text;
        tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }
}
