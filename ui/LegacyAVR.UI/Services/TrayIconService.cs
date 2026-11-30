using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using LegacyAVR.UI.Interop;

namespace LegacyAVR.UI.Services;

/// <summary>
/// Notification-area icon. Double-click restores the dashboard. Context menu:
/// Show Dashboard, Mute All, master volume (v1.7.0), Upmixing mode (v1.7.0), Quick Switch Profile,
/// Exit. Uses a dark menu renderer. The volume items keep the menu open so they can be clicked
/// repeatedly; the label shows the current master level.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _muteItem;
    private readonly ToolStripMenuItem _presetMenu;
    // v1.6.0: the notification area shows small icons - use the image drawn for that size
    // (16 px at 100 % scaling, larger at higher system DPI) rather than shrinking a 32 px one.
    private static int TrayIconSize => Math.Max(16, SystemInformation.SmallIconSize.Width);
    private readonly Icon _normal = IconFactory.CreateIcon(TrayIconSize, false);
    private readonly Icon _muted = IconFactory.CreateIcon(TrayIconSize, true);

    public event EventHandler? ShowRequested;
    public event EventHandler<bool>? MuteAllToggled;
    public event EventHandler<Profile>? ProfileSelected;
    public event EventHandler? ExitRequested;
    /// <summary>v1.7.0: master volume step in dB (+1 / -1).</summary>
    public event EventHandler<double>? MasterStepRequested;
    /// <summary>v1.7.0: an upmixing mode was picked.</summary>
    public event EventHandler<UpmixKind>? UpmixSelected;

    /// <summary>Step of the tray volume items.</summary>
    public const double MasterStepDb = 1.0;
    private readonly ToolStripMenuItem _masterLabel;
    private readonly ToolStripMenuItem _volUp, _volDown;
    private readonly ToolStripMenuItem _upmixMenu;
    private bool _keepOpen;
    private static readonly Color MenuText = Color.FromArgb(0xE8, 0xE6, 0xE6);

    public TrayIconService()
    {
        var menu = new ContextMenuStrip
        {
            Renderer = new ToolStripProfessionalRenderer(new DarkColors()),
            ShowImageMargin = false,
            ShowCheckMargin = true,   // keeps the "Mute All" / active-preset check marks
        };
        menu.ForeColor = Color.FromArgb(0xE8, 0xE6, 0xE6);
        menu.Font = new Font("Segoe UI", 9.5f);

        var show = new ToolStripMenuItem("Show Dashboard") { Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        show.Click += (_, _) => ShowRequested?.Invoke(this, EventArgs.Empty);
        _muteItem = new ToolStripMenuItem("Mute All") { CheckOnClick = true };
        _muteItem.CheckedChanged += (_, _) => MuteAllToggled?.Invoke(this, _muteItem.Checked);
        _presetMenu = new ToolStripMenuItem("Quick Switch Profile");
        var exit = new ToolStripMenuItem("Exit");
        exit.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        // v1.7.0 quick controls: master volume (the menu stays open) and the upmixing mode.
        _masterLabel = new ToolStripMenuItem(MasterLabel(0)) { Enabled = false };
        _volUp = new ToolStripMenuItem($"Volume up (+{MasterStepDb:0} dB)");
        _volUp.Click += (_, _) => MasterStepRequested?.Invoke(this, MasterStepDb);
        _volDown = new ToolStripMenuItem($"Volume down (-{MasterStepDb:0} dB)");
        _volDown.Click += (_, _) => MasterStepRequested?.Invoke(this, -MasterStepDb);
        _upmixMenu = new ToolStripMenuItem("Upmixing (stereo sources)");
        StyleDropDown(_upmixMenu, menu);
        StyleDropDown(_presetMenu, menu);
        menu.ItemClicked += (_, e) => _keepOpen = ReferenceEquals(e.ClickedItem, _volUp) || ReferenceEquals(e.ClickedItem, _volDown);
        menu.Closing += (_, e) =>
        {
            if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked && _keepOpen) e.Cancel = true;
            _keepOpen = false;
        };

        menu.Items.AddRange(new ToolStripItem[]
        {
            show, _muteItem, new ToolStripSeparator(), _masterLabel, _volUp, _volDown, new ToolStripSeparator(),
            _upmixMenu, _presetMenu, new ToolStripSeparator(), exit,
        });
        foreach (ToolStripItem i in menu.Items) i.ForeColor = menu.ForeColor;

        _icon = new NotifyIcon
        {
            Icon = _normal,
            Text = "LegacyAVR",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ShowRequested?.Invoke(this, EventArgs.Empty);
    }

    private static void StyleDropDown(ToolStripMenuItem item, ContextMenuStrip menu)
    {
        item.DropDown.Renderer = menu.Renderer;
        if (item.DropDown is ToolStripDropDownMenu dd)
        {
            dd.ShowImageMargin = false;
            dd.ShowCheckMargin = true;
            dd.Font = menu.Font;
        }
    }

    /// <summary>"Master volume: -6.0 dB" (also used by the tests).</summary>
    public static string MasterLabel(double db) =>
        "Master volume: " + db.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " dB";

    /// <summary>v1.7.0: shows the master level; the volume items are disabled while the engine is not running.</summary>
    public void UpdateMaster(double db, bool canChange)
    {
        if (_disposed) return;
        var text = MasterLabel(db);
        if (_masterLabel.Text != text) _masterLabel.Text = text;
        _volUp.Enabled = canChange;
        _volDown.Enabled = canChange;
    }

    /// <summary>v1.7.0: the upmixing modes with their current labels (3.1 / 3.0 etc.) and the selected one.</summary>
    public void SetUpmixOptions(IEnumerable<(UpmixKind Kind, string Label)> options, UpmixKind? selected)
    {
        if (_disposed) return;
        _upmixMenu.DropDownItems.Clear();
        foreach (var (kind, label) in options)
        {
            var item = new ToolStripMenuItem(label) { Checked = kind == selected, ForeColor = MenuText };
            var k = kind;
            item.Click += (_, _) => UpmixSelected?.Invoke(this, k);
            _upmixMenu.DropDownItems.Add(item);
        }
    }

    public void SetProfiles(IEnumerable<Profile> profiles, string? active)
    {
        _presetMenu.DropDownItems.Clear();
        foreach (var p in profiles)
        {
            var item = new ToolStripMenuItem(p.Name)
            {
                Checked = string.Equals(p.Name, active, StringComparison.OrdinalIgnoreCase),
                ForeColor = Color.FromArgb(0xE8, 0xE6, 0xE6),
                ToolTipText = p.Display,
            };
            var captured = p;
            item.Click += (_, _) => ProfileSelected?.Invoke(this, captured);
            _presetMenu.DropDownItems.Add(item);
        }
    }

    /// <summary>Updates icon, tooltip (max 127 chars) and the Mute All check without re-raising.</summary>
    public void UpdateStatus(string tooltip, bool muteAll)
    {
        if (_disposed) return;
        var text = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        if (_icon.Text != text) _icon.Text = text;
        var icon = muteAll ? _muted : _normal;
        if (!ReferenceEquals(_icon.Icon, icon)) _icon.Icon = icon;
        if (_muteItem.Checked != muteAll)
        {
            _muteItem.CheckOnClick = false;
            _muteItem.Checked = muteAll;
            _muteItem.CheckOnClick = true;
        }
    }

    public void ShowBalloon(string title, string text) =>
        _icon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info);

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
        _normal.Dispose();
        _muted.Dispose();
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        private static readonly Color Bg = Color.FromArgb(0x1F, 0x1F, 0x23);
        private static readonly Color Hover = Color.FromArgb(0x29, 0x29, 0x2E);
        private static readonly Color Line = Color.FromArgb(0x2E, 0x2E, 0x34);
        public override Color ToolStripDropDownBackground => Bg;
        public override Color MenuBorder => Line;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Hover;
        public override Color MenuItemPressedGradientEnd => Hover;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Bg;
        // v1.6.0: brand colours (Themes\Dark.xaml): check mark tile in the accent red.
        public override Color CheckBackground => Color.FromArgb(0xA3, 0x28, 0x2C);
        public override Color CheckSelectedBackground => Color.FromArgb(0xA3, 0x28, 0x2C);
        public override Color CheckPressedBackground => Color.FromArgb(0x73, 0x10, 0x12);
    }
}
