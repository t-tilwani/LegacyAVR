using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LegacyAVR.UI.Interop;
using LegacyAVR.UI.Services;
using LegacyAVR.UI.ViewModels;
using Xunit;

namespace LegacyAVR.UI.Tests;

// ============================================================================ v1.8.0

public class V18DefaultsTests
{
    [Fact]
    public void NewDefaults()
    {
        Assert.Equal(120.0, FactoryDefaults.LfeCrossoverHz);
        Assert.Equal(0.0, FactoryDefaults.SubBassDb);
        Assert.False(FactoryDefaults.SpeakerDelayEnabled);
        Assert.Equal(1.5, FactoryDefaults.UpmixHoldSeconds);
        Assert.Equal(0.0, FactoryDefaults.LayoutResetMs);
        Assert.Equal(0, FactoryDefaults.ChimeSound);
        Assert.Equal(-24.0, FactoryDefaults.ChimeLevelDb);
        Assert.Equal(-48.0, FactoryDefaults.ChimeLevelMinDb);
        Assert.Equal(-6.0, FactoryDefaults.ChimeLevelMaxDb);
    }

    [Fact]
    public void EngineDefaultsMatch()
    {
        var live = RepoFiles.Read("engine", "core", "LiveParams.h");
        Assert.Contains("lfeCrossoverHz{120.0f}", live);
        Assert.Contains("upmixHoldMs{1500}", live);
        Assert.Contains("layoutResetMs{0}", live);
        Assert.Contains("delayEnabled{false}", live);
        Assert.Contains("chimeLevelDb{-24.0f}", live);
        Assert.Contains("kChimeLevelMinDb = -48.0f", live);
        Assert.Contains("kChimeLevelMaxDb = -6.0f", live);
        Assert.Contains("kHoldMaxMs = 10000", live);
        Assert.Contains("float lfeCrossoverHz = 120.0f", RepoFiles.Read("engine", "core", "Upmixer.h"));
        var cfg = RepoFiles.Read("engine", "win", "ConfigStore.h");
        Assert.Contains("float lfeCrossoverHz = 120.0f;", cfg);
        Assert.Contains("uint32_t upmixHoldMs = 1500;", cfg);
        Assert.Contains("uint32_t layoutResetMs = 0;", cfg);
    }

    [Fact]
    public void ChimeChoicesMatchTheEngine()
    {
        // engine/core/Chime.h: ChimeSound has Count = 5; the dashboard lists the same five, in order.
        Assert.Matches(@"Count\s*=\s*5", RepoFiles.Read("engine", "core", "Chime.h"));
        var vm = RepoFiles.Read("ui", "LegacyAVR.UI", "ViewModels", "MainViewModel.cs");
        var block = vm[vm.IndexOf("ChimeSoundOptions", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("};", StringComparison.Ordinal)];
        var values = Regex.Matches(block, @"new\(""[^""]+"", (\d)\)").Select(m => int.Parse(m.Groups[1].Value)).ToArray();
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, values);
    }
}

public class V18ProfileTests
{
    [Fact]
    public void NewSettingsAreStoredAndApplied()
    {
        var p = Samples.Full() with { SubBassDb = 3, DelaysEnabled = true, UpmixHoldMs = 2500, LayoutResetMs = 400 };
        var cmds = ProfileStore.Commands(p, null);
        Assert.Contains("SET_SUBBASS 3", cmds);
        Assert.Contains("SET_DELAY_ENABLED 1", cmds);
        Assert.Contains("SET_UPMIX_HOLD 2500", cmds);
        Assert.Contains("SET_LAYOUT_RESET 400", cmds);
        Assert.DoesNotContain(cmds, c => c.StartsWith("SET_SUB ", StringComparison.Ordinal) && c.Contains('3'));
    }

    [Fact]
    public void OlderProfilesLeaveTheNewSettingsAlone()
    {
        var cmds = ProfileStore.Commands(Samples.Full(), null);
        Assert.DoesNotContain(cmds, c => c.StartsWith("SET_SUBBASS", StringComparison.Ordinal) ||
                                         c.StartsWith("SET_DELAY_ENABLED", StringComparison.Ordinal) ||
                                         c.StartsWith("SET_UPMIX_HOLD", StringComparison.Ordinal) ||
                                         c.StartsWith("SET_LAYOUT_RESET", StringComparison.Ordinal));
    }

    [Fact]
    public void ValuesAreBroughtIntoRange()
    {
        var p = ProfileStore.Normalise(Samples.Full() with { SubBassDb = -40, UpmixHoldMs = 99999, LayoutResetMs = -3 });
        Assert.Equal(-12.0, p.SubBassDb);
        Assert.Equal(10000, p.UpmixHoldMs);
        Assert.Equal(0, p.LayoutResetMs);
        Assert.Null(ProfileStore.Normalise(Samples.Full() with { SubBassDb = double.NaN }).SubBassDb);
    }
}

public class V18UiTests
{
    private static string Xaml => RepoFiles.Read("ui", "LegacyAVR.UI", "MainWindow.xaml");

    private static int After(string text, string what, int from = 0)
    {
        int i = text.IndexOf(what, from, StringComparison.Ordinal);
        Assert.True(i >= 0, $"not found: {what}");
        return i;
    }

    [Fact]
    public void EqSlidersNameTheirFrequencyRange()
    {
        var x = Xaml;
        int eq = After(x, "<TextBlock Text=\"EQ\" Style=\"{StaticResource Caption}\" />");
        int sub = After(x, "Text=\"Sub bass (20&#x2013;60 Hz)\"", eq);
        int bass = After(x, "Text=\"Bass (up to 120 Hz)\"", eq);
        int mid = After(x, "Text=\"Mid (500 Hz&#x2013;2 kHz)\"", eq);
        int treble = After(x, "Text=\"Treble (8&#x2013;20 kHz)\"", eq);
        Assert.True(sub < bass && bass < mid && mid < treble);
        Assert.Matches(new Regex("SubBassDb, Mode=TwoWay}\"\\s+VerticalAlignment=\"Center\" IsEnabled=\"\\{Binding IsBassEnabled\\}\""), x);
        Assert.DoesNotContain("Bass (all channels)", x);
    }

    [Fact]
    public void UpmixLfeIsOffWithoutASubwooferAndSlidersHideWithIt()
    {
        var x = Xaml;
        int card = After(x, "UPMIXING  (stereo sources only)");
        int hold = After(x, "Value=\"{Binding UpmixHoldSeconds, Mode=TwoWay}\"", card);
        int toggle = After(x, "IsChecked=\"{Binding UpmixLfeShown, Mode=TwoWay}\"", card);
        int sliders = After(x, "<Grid Visibility=\"{Binding ShowLfeSliders, Converter={StaticResource BoolToVis}}\">", toggle);
        int crossover = After(x, "Text=\"LFE crossover\"", sliders);
        int dynamics = After(x, "Text=\"DYNAMICS\"", card);
        int detection = After(x, "Text=\"CHANNEL DETECTION\"", card);
        Assert.True(hold < toggle && crossover < detection && detection < dynamics);   // upmix delay inside the Upmixing card
        Assert.Contains("Value=\"{Binding LayoutResetMs, Mode=TwoWay}\"", x[detection..dynamics]);
        var vm = RepoFiles.Read("ui", "LegacyAVR.UI", "ViewModels", "MainViewModel.cs");
        Assert.Contains("get => _dedicatedSub && _upmixLfe;", vm);
        Assert.Contains("public bool ShowLfeSliders => IsLfeSliderEnabled;", vm);
        Assert.Contains("public bool IsLfeSliderEnabled => _dedicatedSub && (_upmixLfe || _expLfeGen);", vm);
    }

    [Fact]
    public void SpeakerDelaySlidersOnlyShowWhenSwitchedOn()
    {
        var x = Xaml;
        int card = After(x, "SPEAKER DELAY  (time alignment)");
        int sw = After(x, "IsChecked=\"{Binding SpeakerDelayEnabled, Mode=TwoWay}\"", card);
        int panel = After(x, "<StackPanel Visibility=\"{Binding SpeakerDelayEnabled, Converter={StaticResource BoolToVis}}\">", sw);
        int items = After(x, "<ItemsControl ItemsSource=\"{Binding SpeakerDelays}\">", panel);
        Assert.True(sw < panel && panel < items);
    }

    [Fact]
    public void TestSoundButtonSitsLeftOfTheSubwooferSwitch()
    {
        var doc = XDocument.Parse(Xaml);
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var subSwitch = doc.Descendants(p + "CheckBox").Single(c =>
            (string?)c.Attribute("Content") == "{Binding SubToggleText}" && c.Parent?.Name.LocalName == "Border" &&
            c.Parent.Parent?.Parent?.Name.LocalName == "Border" && (string?)c.Parent.Attribute("Grid.Column") != null);
        var footer = subSwitch.Parent!.Parent!;
        var test = footer.Elements(p + "Button").Single(b => (string?)b.Attribute("AutomationProperties.Name") == "Test sound");
        Assert.Equal("{Binding PlayChimeCommand}", (string?)test.Attribute("Command"));
        int testCol = int.Parse((string)test.Attribute("Grid.Column")!);
        int subCol = int.Parse((string)subSwitch.Parent.Attribute("Grid.Column")!);
        Assert.Equal(subCol - 1, testCol);
        Assert.Equal(subCol + 1, footer.Element(p + "Grid.ColumnDefinitions")!.Elements().Count());
    }

    [Fact]
    public void ChimeVolumeAndSoundAreInEngineSettings()
    {
        var x = Xaml;
        int card = After(x, "Text=\"ACTIVATION SOUND\"");
        int hotkeys = After(x, "GLOBAL HOTKEYS", card);
        var part = x[card..hotkeys];
        Assert.Contains("SelectedItem=\"{Binding SelectedChimeSound, Mode=TwoWay}\"", part);
        Assert.Contains("Value=\"{Binding ChimeLevelDb, Mode=TwoWay}\"", part);
        Assert.Contains("CommandParameter=\"chimeLevel\"", part);
        Assert.Contains("Command=\"{Binding PlayChimeCommand}\"", part);
    }

    [Fact]
    public void EveryInteractiveStyleLooksDisabledWhenDisabled()
    {
        var doc = XDocument.Parse(RepoFiles.Read("ui", "LegacyAVR.UI", "Themes", "Dark.xaml"));
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        bool HasDisabledTrigger(XElement style) => style.Descendants(p + "Trigger").Any(t =>
            (string?)t.Attribute("Property") == "IsEnabled" && (string?)t.Attribute("Value") == "False");
        var styles = doc.Root!.Elements(p + "Style").ToList();
        foreach (var target in new[] { "Button", "CheckBox", "Slider", "ComboBox", "TextBox" })
            Assert.True(HasDisabledTrigger(styles.First(s => (string?)s.Attribute("TargetType") == target && s.Attribute(x + "Key") is null)),
                        $"{target} has no disabled look");
        foreach (var key in new[] { "MuteToggle", "Chip", "Segment" })
            Assert.True(HasDisabledTrigger(styles.Single(s => (string?)s.Attribute(x + "Key") == key)), $"{key} has no disabled look");
        // A disabled switch is grey even when it is on (the IsEnabled trigger comes after IsChecked, so it wins).
        var check = styles.First(s => (string?)s.Attribute("TargetType") == "CheckBox");
        var triggers = check.Descendants(p + "ControlTemplate").Single().Descendants(p + "Trigger").ToList();
        Assert.True(triggers.FindIndex(t => (string?)t.Attribute("Property") == "IsEnabled") >
                    triggers.FindIndex(t => (string?)t.Attribute("Property") == "IsChecked"));
    }

    [Fact]
    public void NewControlsAreInTheSettingsGuide()
    {
        var titles = HelpContent.Entries.Select(e => e.Title).ToArray();
        foreach (var t in new[] { "Sub bass", "Upmix delay", "Channel detection: reset after silence", "Test sound button",
                                  "Greyed-out controls", "EQ card (Sub bass, Bass, Mid, Treble, Custom EQ)" })
            Assert.Contains(t, titles);
        var xo = HelpContent.Entries.Single(e => e.Title == "LFE crossover");
        Assert.Contains("120 Hz", xo.StartingPoint);
        Assert.Contains("never filtered", xo.WhatItDoes);
        foreach (var key in new[] { "UpmixHold", "LayoutReset" })
            Assert.Contains($"x:Key=\"HelpCtl.{key}\"", Xaml);
    }

    [Fact]
    public void EngineKnowsTheNewCommands()
    {
        var proto = RepoFiles.Read("engine", "ipc", "ControlProtocol.cpp");
        foreach (var verb in new[] { "SET_SUBBASS", "SET_DELAY_ENABLED", "SET_UPMIX_HOLD", "SET_LAYOUT_RESET",
                                     "SET_CHIME_SOUND", "SET_CHIME_LEVEL", "SET_EXP_DD71" })
            Assert.Contains($"{{\"{verb}\", Cmd::", proto);
    }

    [Fact]
    public void ThisVersionIsDocumented()
    {
        Assert.Equal(new Version(1, 8, 0), UpdateChecker.CurrentVersion);
        var notes = RepoFiles.Read("Github Releases", "RELEASE_NOTES.md");
        Assert.Contains("What's new in 1.8.0", notes);
        Assert.Contains("LegacyAVR_v1.8.0_Setup.exe", notes);
        var readme = RepoFiles.Read("README.md");
        Assert.Contains("Sub bass", readme);
        Assert.Contains("Test sound", readme);
        Assert.Equal(readme, RepoFiles.Read("Github Releases", "README.md"));
    }
}

// v1.8.0 groundwork for 7.1 Dolby Digital Plus: prepared, documented, and invisible.
public class Dd71GroundworkTests
{
    [Fact]
    public void ReservedFlagMatchesTheEngine()
    {
        Assert.Equal(1u << 15, (uint)TelemetryFlags2.Dd71Active);
        Assert.Matches(@"TF2_Dd71Active\s*=\s*1u\s*<<\s*15", RepoFiles.Read("engine", "ipc", "TelemetryLayout.h"));
    }

    [Fact]
    public void NothingIsVisibleYet()
    {
        // No dashboard code sends the reserved command and no control mentions 7.1 DD+ as a choice.
        var ui = Directory.GetFiles(Path.Combine(RepoFiles.Root, "ui", "LegacyAVR.UI"), "*.cs", SearchOption.AllDirectories)
            .Select(f => File.ReadAllText(f));
        Assert.DoesNotContain(ui, t => t.Contains("SET_EXP_DD71", StringComparison.Ordinal));
        Assert.DoesNotContain("Dd71", Xaml);
        var host = RepoFiles.Read("engine", "win", "EngineHost.cpp");
        Assert.Contains("return bad(\"7.1 Dolby Digital Plus is not available in this build\");", host);
        Assert.Contains("cfg.expDd71 = false;", RepoFiles.Read("engine", "win", "ConfigStore.cpp"));
    }

    [Fact]
    public void PlanAndBuildFilesAreInPlace()
    {
        var plan = RepoFiles.Read("docs", "DD71-PLAN.md");
        Assert.Contains("Eac3Frame", plan);
        Assert.Contains("iecPackEac3Frames", plan);
        Assert.Contains("experimental", plan, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("engine/core/Eac3Frame.cpp", RepoFiles.Read("CMakeLists.txt"));
        Assert.Contains("core\\Eac3Frame.cpp", RepoFiles.Read("engine", "LegacyAVR.Core.vcxproj"));
    }

    private static string Xaml => RepoFiles.Read("ui", "LegacyAVR.UI", "MainWindow.xaml");
}
