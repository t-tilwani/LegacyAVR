using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using LegacyAVR.UI.Interop;

namespace LegacyAVR.UI.Services;

/// <summary>
/// v1.7.0: system-wide keyboard shortcuts (RegisterHotKey). They work while games are in the
/// foreground, also with the dashboard closed to the tray, because they belong to a hidden
/// message-only window rather than to the main window. Off by default (Engine Settings).
/// A shortcut that another program already uses cannot be registered; that is reported, never
/// taken over.
/// </summary>
public sealed class GlobalHotkeys : IDisposable
{
    private static readonly IntPtr HwndMessage = new(-3);   // HWND_MESSAGE
    private readonly HwndSource _source;
    private readonly Dictionary<int, HotkeyAction> _registered = new();
    private bool _disposed;

    public event EventHandler<HotkeyAction>? Pressed;

    public GlobalHotkeys()
    {
        var p = new HwndSourceParameters("LegacyAVR.Hotkeys") { ParentWindow = HwndMessage, Width = 0, Height = 0, WindowStyle = 0 };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
    }

    /// <summary>Replaces every registration. Returns one line per shortcut that could not be
    /// registered (empty = all fine). An empty map (hotkeys switched off) just unregisters.</summary>
    public IReadOnlyList<string> Apply(IReadOnlyDictionary<HotkeyAction, HotkeyGesture> map)
    {
        var problems = new List<string>();
        if (_disposed) return problems;
        UnregisterAll();
        int id = 1;
        foreach (var (action, gesture) in map)
        {
            bool repeat = action is HotkeyAction.VolumeUp or HotkeyAction.VolumeDown;
            if (NativeMethods.RegisterHotKey(_source.Handle, id, gesture.Win32Modifiers(repeat), gesture.VirtualKey))
            {
                _registered[id] = action;
            }
            else
            {
                int err = Marshal.GetLastPInvokeError();
                problems.Add(err == 1409   // ERROR_HOTKEY_ALREADY_REGISTERED
                    ? $"{gesture} ({HotkeyGesture.Describe(action)}) is already used by another program - choose another shortcut."
                    : $"{gesture} ({HotkeyGesture.Describe(action)}) could not be registered (error {err}).");
            }
            id++;
        }
        return problems;
    }

    private void UnregisterAll()
    {
        foreach (var id in _registered.Keys) NativeMethods.UnregisterHotKey(_source.Handle, id);
        _registered.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && _registered.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            Pressed?.Invoke(this, action);
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
