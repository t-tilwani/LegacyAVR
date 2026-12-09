using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Linq;
using LegacyAVR.UI.Interop;
using LegacyAVR.UI.Services;
using LegacyAVR.UI.ViewModels;
using Xunit;

namespace LegacyAVR.UI.Tests;

// ============================================================================ v1.7.0

public class V17DefaultsTests
{
    [Fact]
    public void NewDefaults()
    {
        Assert.Equal(0.40, FactoryDefaults.CentreLevel);
        Assert.Equal(0.50, FactoryDefaults.DialogBoost);
        Assert.Equal(0.0, FactoryDefaults.SurroundDelayMs);
        Assert.Equal(0.0, FactoryDefaults.LfeLevelDb);
        Assert.Equal(120.0, FactoryDefaults.LfeCrossoverHz);   // v1.8.0 (was 80 in 1.7)
        Assert.True(FactoryDefaults.UpmixLfe);
        Assert.Equal(0.0, FactoryDefaults.MidDb);
        Assert.Equal(0.0, FactoryDefaults.TrebleDb);
        Assert.False(FactoryDefaults.GlobalHotkeys);
        Assert.False(FactoryDefaults.CheckUpdatesAtStartup);
        var ui = new UiSettings();
        Assert.False(ui.GlobalHotkeys);
        Assert.False(ui.CheckUpdatesAtStartup);
        Assert.Null(ui.Hotkeys);
    }

    [Fact]
    public void EngineDefaultsMatch()
    {
        // engine/core/LiveParams.h, engine/core/Upmixer.h, engine/win/ConfigStore.h
        var live = RepoFiles.Read("engine", "core", "LiveParams.h");
        Assert.Contains("centreLevel{0.40f}", live);
        Assert.Contains("dialogBoost{0.50f}", live);
        Assert.Contains("surroundDelayMs{0.0f}", live);
        Assert.Contains("lfeLevelDb{0.0f}", live);
        Assert.Contains("upmixLfe{true}", live);
        var cfg = RepoFiles.Read("engine", "win", "ConfigStore.h");
        Assert.Contains("float centreLevel = 0.40f;", cfg);
        Assert.Contains("float dialogBoost = 0.50f;", cfg);
        Assert.Contains("float surroundDelayMs = 0.0f;", cfg);
        Assert.Contains("float lfeLevelDb = 0.0f;", cfg);
    }

    [Fact]
    public void SettingsFromOlderVersionsKeepNewFeaturesOff()
    {
        var old = JsonSerializer.Deserialize<UiSettings>("{\"ActivationChime\": true}", SettingsService.Json)!;
        Assert.False(old.GlobalHotkeys);
        Assert.False(old.CheckUpdatesAtStartup);
        var on = new UiSettings { GlobalHotkeys = true, Hotkeys = new() { ["MuteAll"] = "Ctrl+Shift+F9" } };
        var back = JsonSerializer.Deserialize<UiSettings>(JsonSerializer.Serialize(on, SettingsService.Json), SettingsService.Json)!;
        Assert.True(back.GlobalHotkeys);
        Assert.Equal("Ctrl+Shift+F9", back.Hotkeys!["MuteAll"]);
    }
}

public class V17ProfileTests
{
    [Fact]
    public void NewSettingsAreStoredAndApplied()
    {
        var p = Samples.Full() with { UpmixLfe = false, MidDb = 2.5, TrebleDb = -3, DelaysMs = new[] { 0, 1.5, 0, 0, 12, 12 } };
        var cmds = ProfileStore.Commands(p, null);
        Assert.Contains("SET_UPMIX_LFE 0", cmds);
        Assert.Contains("SET_MID 2.5", cmds);
        Assert.Contains("SET_TREBLE -3", cmds);
        Assert.Contains("SET_DELAY 1 1.5", cmds);
        Assert.Contains("SET_DELAY 4 12", cmds);
        Assert.True(cmds.IndexOf("SET_UPMIX_LFE 0") > cmds.FindIndex(c => c.StartsWith("SET_UPMIX ", StringComparison.Ordinal)));
    }

    [Fact]
    public void ProfilesFromOlderVersionsLeaveTheNewSettingsAlone()
    {
        var old = Samples.Full();   // no UpmixLfe / MidDb / TrebleDb / DelaysMs
        Assert.True(old.IsComplete);
        var cmds = ProfileStore.Commands(old, null);
        Assert.DoesNotContain(cmds, c => c.StartsWith("SET_UPMIX_LFE", StringComparison.Ordinal) || c.StartsWith("SET_MID", StringComparison.Ordinal) ||
                                         c.StartsWith("SET_TREBLE", StringComparison.Ordinal) || c.StartsWith("SET_DELAY", StringComparison.Ordinal));
    }

    [Fact]
    public void ValuesAreBroughtIntoRange()
    {
        var p = ProfileStore.Normalise(Samples.Full() with
        {
            MidDb = 30, TrebleDb = double.NaN, DelaysMs = new[] { -1, 99, double.NaN, 5, 0, 30 }, BufferMs = 1,
        });
        Assert.Equal(12.0, p.MidDb);
        Assert.Null(p.TrebleDb);
        Assert.Equal(new[] { 0.0, 30.0, 0.0, 5.0, 0.0, 30.0 }, p.DelaysMs);
        Assert.Equal(1, p.BufferMs);                 // v1.7.0: 1 ms is a valid margin
        Assert.Null(ProfileStore.Normalise(Samples.Full() with { DelaysMs = new[] { 1.0 } }).DelaysMs);   // wrong shape
    }
}

public class V17MarginTests
{
    [Fact]
    public void OptionsGoDownToOneMillisecond()
    {
        var opts = MainViewModel.BuildBufferOptions(0);
        Assert.Equal(0, opts[0].Value);                                   // Automatic first
        Assert.Contains("recommended", opts[0].Label);
        Assert.Equal(new[] { 1, 2, 5, 10, 15, 20, 30, 50, 80 }, opts.Skip(1).Select(o => o.Value));
        Assert.All(opts.Where(o => o.Value is > 0 and < 15), o => Assert.Contains("may crackle", o.Label));
        Assert.All(opts.Where(o => o.Value >= 15), o => Assert.DoesNotContain("crackle", o.Label));
        Assert.Contains(MainViewModel.BuildBufferOptions(7), o => o.Value == 7 && o.Label.Contains("may crackle"));   // a saved odd value
    }

    [Fact]
    public void WarningOnlyBelowTheFloorWithAFixedMargin()
    {
        Assert.Contains("safe minimum", MainViewModel.MarginWarningText(false, 1.0, 15.75));
        Assert.Equal(string.Empty, MainViewModel.MarginWarningText(true, 15.75, 15.75));    // automatic
        Assert.Equal(string.Empty, MainViewModel.MarginWarningText(false, 20.0, 15.75));
        Assert.Equal(string.Empty, MainViewModel.MarginWarningText(false, 15.75, 15.75));
    }

    [Fact]
    public void EngineAcceptsOneToTwoHundred()
    {
        var host = RepoFiles.Read("engine", "win", "EngineHost.cpp");
        Assert.Contains("0 (automatic) or 1..200", host);
        Assert.Contains("std::clamp<uint32_t>(cfg.bufferMs, 1, 200)", RepoFiles.Read("engine", "win", "ConfigStore.cpp"));
    }
}

public class SpeakerDelayTests
{
    [Fact]
    public void RoundsClampsAndShowsDistance()
    {
        var sent = new List<double>();
        var d = new SpeakerDelayViewModel(4, "Surround Left", x => sent.Add(x.DelayMs));
        d.DelayMs = 3.04;
        Assert.Equal(3.0, d.DelayMs);
        Assert.Equal("3.0 ms", d.DelayText);
        Assert.Equal("\u2248 1.03 m", d.DistanceText);
        d.DelayMs = 99;
        Assert.Equal(30.0, d.DelayMs);
        d.DelayMs = -5;
        Assert.Equal(0.0, d.DelayMs);
        Assert.Equal("-", d.DistanceText);
        Assert.Equal(new[] { 3.0, 30.0, 0.0 }, sent);
        d.SetFromEngine(12.5);                       // from the engine: not sent back
        Assert.Equal(12.5, d.DelayMs);
        Assert.Equal(3, sent.Count);
        Assert.Equal("spkdelay4", d.ResetKey);
    }
}

public class HotkeyGestureTests
{
    [Theory]
    [InlineData("Ctrl+Alt+M", "Ctrl+Alt+M")]
    [InlineData("control+alt+m", "Ctrl+Alt+M")]
    [InlineData("Ctrl+Alt+PgUp", "Ctrl+Alt+PageUp")]
    [InlineData("Ctrl+Alt+PageDown", "Ctrl+Alt+PageDown")]
    [InlineData("Win+Shift+5", "Shift+Win+5")]
    [InlineData("Alt+F9", "Alt+F9")]
    [InlineData("F13", "F13")]
    [InlineData("Ctrl+Num7", "Ctrl+Num7")]
    public void ParsesAndFormats(string text, string expected)
    {
        var g = HotkeyGesture.Parse(text);
        Assert.NotNull(g);
        Assert.Equal(expected, g!.Value.ToString());
        Assert.Equal(g, HotkeyGesture.Parse(g.Value.ToString()));   // round trip
    }

    [Theory]
    [InlineData("")]
    [InlineData("M")]               // no modifier
    [InlineData("Shift+A")]         // Shift alone would take over typing
    [InlineData("Ctrl+Alt")]        // no key
    [InlineData("Ctrl+Hyper+M")]    // unknown modifier
    [InlineData("Ctrl+NotAKey")]
    [InlineData("Ctrl+77")]
    public void RefusesUnusableShortcuts(string text) => Assert.Null(HotkeyGesture.Parse(text));

    [Fact]
    public void DefaultsAreValidAndDistinct()
    {
        var all = Enum.GetValues<HotkeyAction>();
        Assert.Equal(all.Length, HotkeyGesture.Defaults.Count);
        var parsed = all.Select(a => HotkeyGesture.Parse(HotkeyGesture.Defaults[a])).ToList();
        Assert.All(parsed, g => Assert.NotNull(g));
        Assert.Equal(parsed.Count, parsed.Distinct().Count());
    }

    [Fact]
    public void Win32Flags()
    {
        var g = HotkeyGesture.Parse("Ctrl+Alt+M")!.Value;
        Assert.Equal(HotkeyGesture.ModControl | HotkeyGesture.ModAlt | HotkeyGesture.ModNoRepeat, g.Win32Modifiers(allowRepeat: false));
        Assert.Equal(HotkeyGesture.ModControl | HotkeyGesture.ModAlt, g.Win32Modifiers(allowRepeat: true));
        Assert.Equal(0x4Du, g.VirtualKey);           // 'M'
    }

    [Fact]
    public void CapturesKeyPresses()
    {
        Assert.Null(HotkeyGesture.FromKeyPress(Key.LeftCtrl, Key.None, ModifierKeys.Control));   // only a modifier so far
        Assert.Equal("Ctrl+Alt+M", HotkeyGesture.FromKeyPress(Key.System, Key.M, ModifierKeys.Control | ModifierKeys.Alt)!.Value.ToString());
        Assert.Equal("Ctrl+B", HotkeyGesture.FromKeyPress(Key.B, Key.None, ModifierKeys.Control)!.Value.ToString());
    }
}

public class HotkeyBindingTests
{
    private static List<HotkeyBindingViewModel> Bindings(Dictionary<HotkeyAction, string>? texts = null)
    {
        var list = new List<HotkeyBindingViewModel>();
        foreach (var a in Enum.GetValues<HotkeyAction>())
            list.Add(new HotkeyBindingViewModel(a, texts != null && texts.TryGetValue(a, out var t) ? t : HotkeyGesture.Defaults[a],
                                                _ => HotkeyBindingViewModel.MarkDuplicates(list)));
        HotkeyBindingViewModel.MarkDuplicates(list);
        return list;
    }

    [Fact]
    public void OffMeansNothingIsRegistered()
    {
        var b = Bindings();
        Assert.Empty(HotkeyBindingViewModel.Active(false, b));
        Assert.Equal(5, HotkeyBindingViewModel.Active(true, b).Count);
    }

    [Fact]
    public void InvalidAndDuplicateShortcutsAreNotRegistered()
    {
        var b = Bindings();
        b[1].Text = "Shift+A";                          // invalid
        Assert.True(b[1].HasError);
        b[2].Text = "ctrl+alt+m";                       // same as Mute All, normalised spelling
        Assert.Equal("Ctrl+Alt+M", b[2].Text);
        Assert.Contains("Same shortcut", b[2].Error);
        Assert.False(b[0].HasError);                    // the first one keeps it
        var active = HotkeyBindingViewModel.Active(true, b);
        Assert.Equal(3, active.Count);
        Assert.DoesNotContain(b[1].Action, active.Keys);
        Assert.DoesNotContain(b[2].Action, active.Keys);
        b[2].Text = string.Empty;                       // cleared = not used, no error
        Assert.False(b[2].HasError);
    }
}

public class ProfileCycleTests
{
    private static Profile P(string n) => new() { Name = n };

    [Fact]
    public void WrapsAroundInBothDirections()
    {
        var list = new[] { P("A"), P("B"), P("C") };
        Assert.Equal("B", MainViewModel.NextProfile(list, "A", 1)!.Name);
        Assert.Equal("A", MainViewModel.NextProfile(list, "C", 1)!.Name);
        Assert.Equal("C", MainViewModel.NextProfile(list, "a", -1)!.Name);   // names compare case-insensitively
        Assert.Equal("A", MainViewModel.NextProfile(list, "unknown", 1)!.Name);
        Assert.Equal("C", MainViewModel.NextProfile(list, null, -1)!.Name);
        Assert.Null(MainViewModel.NextProfile(new[] { P("Only") }, "Only", 1));
        Assert.Null(MainViewModel.NextProfile(Array.Empty<Profile>(), null, 1));
    }
}

public class UpdateCheckerTests
{
    [Theory]
    [InlineData("v1.7.0", 1, 7, 0)]
    [InlineData("1.10.2", 1, 10, 2)]
    [InlineData("LegacyAVR v2.0", 2, 0, 0)]
    [InlineData("v1.6.1-beta", 1, 6, 1)]
    public void ParsesTags(string tag, int major, int minor, int build) =>
        Assert.Equal(new Version(major, minor, build), UpdateChecker.ParseVersion(tag));

    [Fact]
    public void ParsesTheLatestRelease()
    {
        var r = UpdateChecker.ParseLatest("{\"tag_name\":\"v1.8.0\",\"html_url\":\"https://github.com/T-Tilwani/LegacyAVR/releases/tag/v1.8.0\",\"draft\":false,\"prerelease\":false}");
        Assert.NotNull(r);
        Assert.Equal(new Version(1, 8, 0), r!.Value.Version);
        Assert.EndsWith("/v1.8.0", r.Value.Url);
        Assert.Null(UpdateChecker.ParseLatest("{\"tag_name\":\"v9.0.0\",\"draft\":true}"));
        Assert.Null(UpdateChecker.ParseLatest("{\"tag_name\":\"v9.0.0\",\"prerelease\":true}"));
        Assert.Null(UpdateChecker.ParseLatest("not json"));
        // A link that is not on GitHub is never opened: the releases page is used instead.
        var odd = UpdateChecker.ParseLatest("{\"tag_name\":\"v1.8.0\",\"html_url\":\"https://example.com/x\"}");
        Assert.Equal(UpdateChecker.ReleasesPage, odd!.Value.Url);
    }

    [Fact]
    public void ComparesWithThisVersion()
    {
        var current = new Version(1, 7, 0);
        var newer = UpdateChecker.Evaluate((new Version(1, 8, 0), "https://github.com/x", "v1.8.0"), current);
        Assert.True(newer.Ok && newer.UpdateAvailable);
        Assert.Contains("1.8.0 is available", newer.Message);
        var same = UpdateChecker.Evaluate((new Version(1, 7, 0), "https://github.com/x", "v1.7.0"), current);
        Assert.False(same.UpdateAvailable);
        Assert.Contains("latest version", same.Message);
        Assert.False(UpdateChecker.Evaluate(null, current).Ok);
        Assert.True(UpdateChecker.CurrentVersion >= new Version(1, 7, 0));   // the csproj <Version> (pinned in V18Tests)
    }
}

public class V17UiTests
{
    private static string Xaml => RepoFiles.Read("ui", "LegacyAVR.UI", "MainWindow.xaml");

    [Fact]
    public void EqCardIsCalledEqAndHasMidAndTreble()
    {
        var x = Xaml;
        Assert.Contains("<TextBlock Text=\"EQ\" Style=\"{StaticResource Caption}\" />", x);
        Assert.DoesNotContain("BASS, SUBWOOFER", x);
        Assert.Contains("Value=\"{Binding MidDb, Mode=TwoWay}\"", x);
        Assert.Contains("Value=\"{Binding TrebleDb, Mode=TwoWay}\"", x);
        // Mid and Treble switch off with Custom EQ, like Bass.
        Assert.Matches(new Regex("MidDb, Mode=TwoWay}\"\\s+VerticalAlignment=\"Center\" IsEnabled=\"\\{Binding IsBassEnabled\\}\""), x);
        Assert.Matches(new Regex("TrebleDb, Mode=TwoWay}\"\\s+VerticalAlignment=\"Center\" IsEnabled=\"\\{Binding IsBassEnabled\\}\""), x);
    }

    [Fact]
    public void UpmixLfeToggleSitsAboveTheLfeSliders()
    {
        var x = Xaml;
        // v1.8.0: the switch binds UpmixLfeShown (shown off without a subwoofer)
        int toggle = x.IndexOf("IsChecked=\"{Binding UpmixLfeShown, Mode=TwoWay}\"", x.IndexOf("UPMIXING  (stereo sources only)", StringComparison.Ordinal), StringComparison.Ordinal);
        int crossover = x.IndexOf("Text=\"LFE crossover\"", toggle, StringComparison.Ordinal);
        int level = x.IndexOf("Text=\"LFE level\"", toggle, StringComparison.Ordinal);
        Assert.True(toggle > 0 && crossover > toggle && level > crossover);
    }

    [Fact]
    public void HeaderLogoIsAPlainWhiteBlock()
    {
        var doc = XDocument.Parse(Xaml);
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var logo = doc.Descendants(p + "Image").Single(i => ((string?)i.Attribute("Source"))?.Contains("BrandLogo.LogoImage") == true);
        var plate = logo.Parent!;
        Assert.Equal("Border", plate.Name.LocalName);
        Assert.Equal("White", (string?)plate.Attribute("Background"));
        Assert.Null(plate.Attribute("BorderBrush"));
        Assert.Null(plate.Attribute("BorderThickness"));
    }

    [Fact]
    public void LfeOnStatesUseTheAccentRed()
    {
        var c = ((SolidColorBrush)MainViewModel.AccentBrush).Color;
        Assert.Equal(Color.FromRgb(0xA3, 0x28, 0x2C), c);
        Assert.Contains("<Color x:Key=\"AccentColor\">#A3282C</Color>", RepoFiles.Read("ui", "LegacyAVR.UI", "Themes", "Dark.xaml"));
        var vm = RepoFiles.Read("ui", "LegacyAVR.UI", "ViewModels", "MainViewModel.cs");
        Assert.Contains("LfeStatusKind.Generated or LfeStatusKind.Upmixed or LfeStatusKind.Folded => AccentBrush", vm);
        Assert.Equal(8u, (uint)LfeStatusKind.UpmixOff);
        Assert.Matches(@"UpmixOff\s*=\s*8", RepoFiles.Read("engine", "core", "Types.h"));
    }

    [Fact]
    public void NewControlsAreInTheSettingsGuide()
    {
        var titles = HelpContent.Entries.Select(e => e.Title).ToArray();
        foreach (var t in new[] { "Mid and treble", "LFE from the upmix (on / off)", "Speaker delay (time alignment)", "Global hotkeys",
                                  "Update check", "Tray menu quick controls", "EQ card (Sub bass, Bass, Mid, Treble, Custom EQ)" })
            Assert.Contains(t, titles);
        Assert.DoesNotContain(HelpContent.Entries, e => (e.WhatItDoes + e.Tradeoffs).Contains("Bass & Subwoofer card", StringComparison.Ordinal));
        var margin = HelpContent.Entries.Single(e => e.Title == "Output safety margin (latency)");
        Assert.DoesNotContain("raised automatically, so every choice is safe", margin.WhatItDoes);
    }

    [Fact]
    public void TrayVolumeLabel()
    {
        Assert.Equal("Master volume: -6.0 dB", TrayIconService.MasterLabel(-6));
        Assert.Equal("Master volume: 0.0 dB", TrayIconService.MasterLabel(0));
        Assert.Equal(1.0, TrayIconService.MasterStepDb);
    }

    [Fact]
    public void EngineKnowsTheNewCommands()
    {
        var proto = RepoFiles.Read("engine", "ipc", "ControlProtocol.cpp");
        foreach (var verb in new[] { "SET_MID", "SET_TREBLE", "SET_UPMIX_LFE", "SET_DELAY" })
            Assert.Contains($"{{\"{verb}\", Cmd::", proto);
    }

    [Fact]
    public void DocsDescribeThisVersion()
    {
        var readme = RepoFiles.Read("README.md");
        Assert.Contains("Global hotkeys", readme);
        Assert.Contains("Mid", readme);
        Assert.Contains("1 ms", readme);
        Assert.Contains("Speaker delay", readme);
        Assert.Equal(readme, RepoFiles.Read("Github Releases", "README.md"));
        var notes = RepoFiles.Read("Github Releases", "RELEASE_NOTES.md");
        Assert.Contains("What's new in 1.7.0", notes);
    }
}
