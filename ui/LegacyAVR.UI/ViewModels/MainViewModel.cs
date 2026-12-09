using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LegacyAVR.UI.Interop;
using LegacyAVR.UI.Services;
using Microsoft.Win32;

namespace LegacyAVR.UI.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private static readonly Brush GoodBrush = Frozen(0x22, 0xC5, 0x5E);
    private static readonly Brush IdleBrush = Frozen(0x8B, 0x93, 0xA1);
    private static readonly Brush WarnBrush = Frozen(0xF5, 0x9E, 0x0B);
    private static readonly Brush ErrorBrush = Frozen(0xEF, 0x44, 0x44);
    private static readonly Brush InfoBrush = Frozen(0x4F, 0x8C, 0xFF);
    // v1.7.0: the accent red of the sliders and tabs (Themes\Dark.xaml AccentColor) - LFE "on" states.
    internal static readonly Brush AccentBrush = Frozen(0xA3, 0x28, 0x2C);

    private static readonly string[] SpeakerNames =
        { "FL", "FR", "C", "LFE", "BL", "BR", "FLC", "FRC", "BC", "SL", "SR" };

    private readonly EngineClient _client;
    private readonly TelemetryReader _reader;
    private readonly SettingsService _settings;
    private readonly ProfileStore _profiles;
    private readonly SettingResets _resets = new();
    private readonly CommandThrottle _throttle;
    private readonly DispatcherTimer _timer;
    private readonly Queue<(float cpu, float lat)> _statHistory = new();
    private const int StatWindow = 300;   // 10 s at 30 Hz
    private double _cpuSum, _latSum;
    private bool _syncing;
    private bool _userShutdown;           // user shut the engine down: don't auto-relaunch
    private uint _lastConfigRevision;
    private uint _lastInMask = uint.MaxValue;
    private DateTime _nextReconnect = DateTime.MinValue;
    private bool _launching;
    private uint _lastEmitMask = uint.MaxValue, _lastEmitChannels = uint.MaxValue;
    private bool _lfeFoldedNow, _lastFoldedForNames;
    private readonly DispatcherTimer _gameTimer;
    private bool _gameReported;          // last GAME_DETECTED value sent to the engine
    private DateTime _lastGameBeat = DateTime.MinValue;
    private bool _gamingActive;                 // from telemetry
    private string _outputLayout = string.Empty;
    private bool _startupDone;                  // v1.4.0: default output / last profile handled once per session
    private List<DeviceItem> _rawDevices = new();
    private string? _engineOutputId;            // what the engine has configured (may be disconnected)
    private readonly ChimeScheduler _chime = new();   // v1.6.0 activation chime

    /// <summary>Asks the user a yes/no question (replaceable in tests).</summary>
    public Func<string, bool> Confirm { get; set; } = q =>
        MessageBox.Show(q, "LegacyAVR", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;

    /// <summary>v1.5.0: shows a problem the user must see (replaceable in tests). The text also
    /// goes to the footer's last-error line, like failed engine commands.</summary>
    public Action<string> ShowError { get; set; } = msg =>
        MessageBox.Show(msg, "LegacyAVR", MessageBoxButton.OK, MessageBoxImage.Warning);

    /// <summary>v1.5.0: asks for a profile name (null = cancelled). Replaceable in tests.</summary>
    public Func<string, string, string?> PromptForName { get; set; } = (title, suggestion) => NamePromptWindow.Ask(title, suggestion);

    /// <summary>v1.5.0 emergency reset: true = close + stop the engine + reopen, false = close + stop only.
    /// App handles it (it owns the process lifetime).</summary>
    public event EventHandler<bool>? EmergencyRequested;

    public MainViewModel(EngineClient client, TelemetryReader reader, SettingsService settings, ProfileStore profiles)
    {
        _client = client;
        _reader = reader;
        _settings = settings;
        _profiles = profiles;
        _throttle = new CommandThrottle(client);
        _throttle.Error += msg => Application.Current?.Dispatcher.BeginInvoke(() => LastCommandError = msg);

        string[] longNames = { "Front Left", "Front Right", "Centre", "Subwoofer (LFE)", "Surround Left", "Surround Right" };
        string[] shortNames = { "FL", "FR", "C", "LFE", "SL", "SR" };
        Channels = new ObservableCollection<ChannelStripViewModel>(Enumerable.Range(0, 6).Select(i =>
            new ChannelStripViewModel(i, shortNames[i], longNames[i],
                ch => _throttle.Post($"gain{ch.Index}", $"SET_GAIN {ch.Index} {Proto.F(ch.GainDb)}"),
                ch => _throttle.Post($"mute{ch.Index}", $"SET_MUTE {ch.Index} {(ch.IsMuted ? 1 : 0)}"))));
        InputMeters = new ObservableCollection<InputMeterViewModel>(
            new[] { "FL", "FR", "C", "LFE", "BL", "BR", "SL", "SR" }.Select(n => new InputMeterViewModel(n)));
        OutputMeters = new ObservableCollection<InputMeterViewModel>(
            new[] { "FL", "FR", "C", "LFE", "SL", "SR", "-", "-" }.Select(n => new InputMeterViewModel(n)));

        Diagnostics = new DiagnosticsViewModel(client);
        Profiles = new ObservableCollection<Profile>();
        _activeProfile = _settings.Settings.LastProfile;
        ProfileStatus = _profiles.MigrationNote;

        // v1.4.0 custom EQ, one per output channel
        EqChannels = new ObservableCollection<ChannelEqViewModel>(Enumerable.Range(0, 6).Select(i =>
            new ChannelEqViewModel(i, longNames[i],
                (ch, band) => _throttle.Post($"eq{ch.Index}_{band.Band}", EqModel.BandCommand(ch.Index, band.Band, band.ToModel())),
                ch => Send($"SET_EQ_CHANNEL {ch.Index} {(ch.Enabled ? 1 : 0)}"))));
        foreach (var ch in Channels) ch.Eq = EqChannels[ch.Index];

        // v1.7.0 global hotkeys (registered by App; off by default) and update check
        HotkeyBindings = new ObservableCollection<HotkeyBindingViewModel>(
            Enum.GetValues<HotkeyAction>().Select(a => new HotkeyBindingViewModel(a, SavedHotkey(a), OnHotkeyEdited)));
        HotkeyBindingViewModel.MarkDuplicates(HotkeyBindings);
        ResetHotkeysCommand = new RelayCommand(ResetHotkeys);
        CheckUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync);
        OpenUpdatePageCommand = new RelayCommand(() => Shell(_updateUrl ?? UpdateChecker.ReleasesPage));

        // v1.7.0 per-speaker delay (time alignment)
        SpeakerDelays = new ObservableCollection<SpeakerDelayViewModel>(Enumerable.Range(0, 6).Select(i =>
            new SpeakerDelayViewModel(i, longNames[i],
                d => _throttle.Post($"delay{d.Index}", $"SET_DELAY {d.Index} {Proto.F(d.DelayMs)}"))));

        RefreshDevicesCommand = new AsyncRelayCommand(LoadDevicesAsync);
        RestartEngineCommand = new AsyncRelayCommand(async () => { await _client.SendAsync("RESTART"); });
        ToggleAudioCommand = new AsyncRelayCommand(ToggleAudioAsync);
        ShutdownEngineCommand = new AsyncRelayCommand(ShutdownEngineAsync);
        StartEngineCommand = new AsyncRelayCommand(StartEngineAsync);

        ApplyProfileCommand = new AsyncRelayCommand(async p => { if ((p as Profile ?? SelectedProfile) is { } pr) await ApplyProfileInteractiveAsync(pr); });
        SaveProfileCommand = new RelayCommand(OverwriteSelectedProfile, () => SelectedProfile != null);
        SaveAsNewProfileCommand = new RelayCommand(SaveAsNewProfile, () => !string.IsNullOrWhiteSpace(NewProfileName));
        DeleteProfileCommand = new RelayCommand(DeleteSelectedProfile, () => SelectedProfile != null);
        RestoreDefaultProfilesCommand = new RelayCommand(RestoreDefaultProfiles);
        ImportProfilesCommand = new RelayCommand(ImportProfiles);
        ExportProfilesCommand = new RelayCommand(ExportProfiles);
        ResetCommand = new RelayCommand(p => { if (p is string key) _resets.Reset(key, Confirm); });
        OpenEqCommand = new RelayCommand(p =>
        {
            int ch = p switch { int n => n, string t when int.TryParse(t, out var n2) => n2, _ => -1 };
            if (ch >= 0 && ch < 6) OpenEqRequested?.Invoke(this, ch);
        });
        SetDefaultOutputCommand = new RelayCommand(SetDefaultOutput, () => ShowDefaultOutputButton);
        RegisterResets();

        OpenLogCommand = new RelayCommand(() => OpenLogFolder());
        QuickSaveProfileCommand = new RelayCommand(QuickSaveProfile);
        EmergencyRestartCommand = new RelayCommand(() => RequestEmergency(reopen: true));
        EmergencyStopCommand = new RelayCommand(() => RequestEmergency(reopen: false));
        OpenSoundSettingsCommand = new RelayCommand(() => Shell("ms-settings:sound"));
        OpenClassicSoundCommand = new RelayCommand(() => Shell("mmsys.cpl"));
        SetStatsModeCommand = new RelayCommand(p => { if (p is string s && Enum.TryParse<StatsDisplayMode>(s, out var m)) StatsMode = m; });

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => OnTick();
        _gameTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _gameTimer.Tick += (_, _) => OnGameTick();
        OpenStreamingExtensionCommand = new RelayCommand(() => Shell(StreamingExtensionUrl));
        OpenVbCableCommand = new RelayCommand(() => Shell(VbCableUrl));
        PlayChimeCommand = new RelayCommand(() => _ = PlayChimeAsync());
        _chime.Enabled = _settings.Settings.ActivationChime;
        RebuildUpmixOptions();
        RefreshProfiles(_activeProfile);
    }

    // ===================================================================== collections
    public ObservableCollection<ChannelStripViewModel> Channels { get; }
    /// <summary>v1.7.0: per-speaker delay (time alignment), FL FR C LFE SL SR.</summary>
    public ObservableCollection<SpeakerDelayViewModel> SpeakerDelays { get; }
    public ObservableCollection<InputMeterViewModel> InputMeters { get; }
    /// <summary>v1.2.0: the channels that actually leave the engine (output visualiser).</summary>
    public ObservableCollection<InputMeterViewModel> OutputMeters { get; }
    public ObservableCollection<DeviceItem> InputDevices { get; } = new();
    public ObservableCollection<DeviceItem> OutputDevices { get; } = new();
    public ObservableCollection<Profile> Profiles { get; }
    /// <summary>v1.4.0: custom EQ of FL FR C LFE SL SR.</summary>
    public ObservableCollection<ChannelEqViewModel> EqChannels { get; }
    public DiagnosticsViewModel Diagnostics { get; }
    public HelpViewModel Help { get; } = new();

    public IReadOnlyList<CodecChoice> CodecOptions { get; } = new[]
    {
        new CodecChoice("Dolby Digital Live (AC-3)", CodecKind.AC3),
        new CodecChoice("DTS Interactive", CodecKind.DTS),
        new CodecChoice("Dolby Digital Plus (E-AC-3)", CodecKind.EAC3),
        new CodecChoice("PCM (no encoding)", CodecKind.PCM),
    };
    public IReadOnlyList<Option<OutputModeKind>> OutputModeOptions { get; } = new[]
    {
        new Option<OutputModeKind>("WASAPI Exclusive - bitstream", OutputModeKind.Exclusive),
        new Option<OutputModeKind>("WASAPI Shared - compatibility (PCM)", OutputModeKind.Shared),
    };
    // v1.4.0: without a dedicated subwoofer the dynamic modes create no LFE, so they are
    // shown as 3.0 / 5.0. The list is rebuilt when the subwoofer switch changes.
    private IReadOnlyList<Option<UpmixKind>> _upmixOptions = BuildUpmixOptions(true);
    public IReadOnlyList<Option<UpmixKind>> UpmixOptions { get => _upmixOptions; private set => Set(ref _upmixOptions, value); }

    public static string UpmixLabel(UpmixKind k, bool dedicatedSub) => k switch
    {
        UpmixKind.Passthrough => "Keep stereo - encode in the chosen format",
        UpmixKind.Upmix31 => dedicatedSub ? "Dynamic 3.1 upmix" : "Dynamic 3.0 upmix",
        UpmixKind.Upmix51 => dedicatedSub ? "Dynamic 5.1 upmix" : "Dynamic 5.0 upmix",
        _ => "Lossless PCM 2.0 for stereo (auto-switch for surround)",
    };

    public static IReadOnlyList<Option<UpmixKind>> BuildUpmixOptions(bool dedicatedSub) =>
        new[] { UpmixKind.Passthrough, UpmixKind.Upmix31, UpmixKind.Upmix51, UpmixKind.PcmDirect }
            .Select(k => new Option<UpmixKind>(UpmixLabel(k, dedicatedSub), k)).ToArray();

    private void RebuildUpmixOptions()
    {
        var current = _upmix?.Value;
        var wasSyncing = _syncing;
        _syncing = true;   // re-selecting the same mode must not send anything
        UpmixOptions = BuildUpmixOptions(_dedicatedSub && _upmixLfe);   // v1.7.0: 3.0 / 5.0 when its LFE is off
        if (current is { } c) SelectedUpmix = UpmixOptions.First(o => o.Value == c);
        _syncing = wasSyncing;
    }
    // v1.2.0: the safety margin of the output queue. Automatic = the computed floor (capture
    // packet + half a render period + 2 ms). v1.7.0: fixed values are used as chosen, also below
    // the floor (they were raised to it before), and the dashboard warns when that happens.
    private IReadOnlyList<Option<int>> _bufferOptions = BuildBufferOptions(0);
    public IReadOnlyList<Option<int>> BufferOptions { get => _bufferOptions; private set => Set(ref _bufferOptions, value); }
    /// <summary>v1.7.0: fixed margins down to 1 ms. Anything below the devices' safe floor (shown under the
    /// list while audio runs) is used as chosen: lower latency, but it may crackle.</summary>
    public static readonly int[] BufferChoicesMs = { 1, 2, 5, 10, 15, 20, 30, 50, 80 };
    public static string BufferLabel(int ms) => ms < 15
        ? $"{ms} ms safety margin - low latency, may crackle"
        : $"{ms} ms safety margin";
    internal static IReadOnlyList<Option<int>> BuildBufferOptions(int current)
    {
        var list = new List<Option<int>> { new("Automatic - lowest safe margin (recommended)", 0) };
        foreach (var ms in BufferChoicesMs) list.Add(new(BufferLabel(ms), ms));
        if (current != 0 && list.All(o => o.Value != current)) list.Add(new(BufferLabel(current), current));
        return list;
    }
    /// <summary>LFE generation (dedicated subwoofer active): creates an LFE channel for sources without one.</summary>
    public IReadOnlyList<Option<LfeGenKind>> LfeGenOptions { get; } = BuildLfeGenOptions();

    public static IReadOnlyList<Option<LfeGenKind>> BuildLfeGenOptions() => new[]
    {
        new Option<LfeGenKind>("Auto - only for 5.0 / 7.0 sources without an LFE", LfeGenKind.Auto),
        new Option<LfeGenKind>("Always - also stereo kept as stereo (2.0 -> 2.1)", LfeGenKind.Always),
        new Option<LfeGenKind>("Off", LfeGenKind.Off),
    };

    /// <summary>v1.5.0: the LFE switch without a subwoofer. v1.6.0: experimental (shown only when
    /// Engine Settings > Experimental > LFE fold is on) and the discard option is gone - a source
    /// LFE is either folded into the fronts or passed through in the LFE channel, never dropped.
    /// The saved value keeps its meaning: true = fold, false = keep (formerly "discard").</summary>
    public IReadOnlyList<Option<bool>> LfeFoldOptions { get; } = BuildLfeFoldOptions();

    public static IReadOnlyList<Option<bool>> BuildLfeFoldOptions() => new[]
    {
        new Option<bool>("Fold the source's LFE into front L/R", true),
        new Option<bool>("Keep it in the LFE channel (pass through to the AVR)", false),
    };
    public IReadOnlyList<Option<GamingKind>> GamingOptions { get; } = new[]
    {
        new Option<GamingKind>("Auto-detect full-screen games", GamingKind.Auto),
        new Option<GamingKind>("Always on (game mode)", GamingKind.On),
        new Option<GamingKind>("Off", GamingKind.Off),
    };

    private IReadOnlyList<Option<uint>> _bitrateOptions = Array.Empty<Option<uint>>();
    public IReadOnlyList<Option<uint>> BitrateOptions { get => _bitrateOptions; private set => Set(ref _bitrateOptions, value); }

    private static IReadOnlyList<Option<uint>> BitratesFor(CodecKind c) => c switch
    {
        CodecKind.AC3 => new[] { 640, 576, 512, 448, 384 }.Select(k => new Option<uint>($"{k} kbps", (uint)k * 1000)).ToArray(),
        CodecKind.DTS => new[] { new Option<uint>("1509.75 kbps (full rate)", 1509750), new Option<uint>("754.5 kbps (half rate)", 754500) },
        CodecKind.EAC3 => new[] { 1024, 768, 640, 512, 384, 256 }.Select(k => new Option<uint>($"{k} kbps", (uint)k * 1000)).ToArray(),
        _ => Array.Empty<Option<uint>>(),
    };

    // ===================================================================== commands
    public ICommand RefreshDevicesCommand { get; }
    public ICommand RestartEngineCommand { get; }
    public ICommand ToggleAudioCommand { get; }
    public ICommand ShutdownEngineCommand { get; }
    public ICommand StartEngineCommand { get; }
    public ICommand ApplyProfileCommand { get; }
    public ICommand SaveProfileCommand { get; }
    public ICommand SaveAsNewProfileCommand { get; }
    public ICommand DeleteProfileCommand { get; }
    public ICommand RestoreDefaultProfilesCommand { get; }
    public ICommand ImportProfilesCommand { get; }
    public ICommand ExportProfilesCommand { get; }
    /// <summary>v1.4.0: resets one setting to its factory default (parameter = key, see RegisterResets).</summary>
    public ICommand ResetCommand { get; }
    /// <summary>v1.4.0: opens the EQ dialog of a channel (parameter = channel index).</summary>
    public ICommand OpenEqCommand { get; }
    /// <summary>v1.4.0: makes the selected output LegacyAVR's default output.</summary>
    public ICommand SetDefaultOutputCommand { get; }
    public event EventHandler<int>? OpenEqRequested;
    public ICommand OpenLogCommand { get; }
    /// <summary>v1.5.0: footer save icon - overwrites the active profile, or asks for a name.</summary>
    public ICommand QuickSaveProfileCommand { get; }
    /// <summary>v1.5.0: closes LegacyAVR, stops every engine process and starts LegacyAVR again.</summary>
    public ICommand EmergencyRestartCommand { get; }
    /// <summary>v1.5.0: closes LegacyAVR and stops every engine process (no restart).</summary>
    public ICommand EmergencyStopCommand { get; }
    public ICommand OpenSoundSettingsCommand { get; }
    public ICommand OpenClassicSoundCommand { get; }
    public ICommand SetStatsModeCommand { get; }
    public ICommand OpenStreamingExtensionCommand { get; }
    /// <summary>v1.6.0: Setup Guide - the VB-CABLE download page in the default browser.</summary>
    public ICommand OpenVbCableCommand { get; }
    /// <summary>v1.6.0: Engine Settings - play the activation chime once (test / preview).</summary>
    public ICommand PlayChimeCommand { get; }
    public const string VbCableUrl = "https://vb-audio.com/Cable/";

    /// <summary>Optional third-party Edge add-on mentioned in the Setup Guide (not made or endorsed by LegacyAVR).</summary>
    public const string StreamingExtensionUrl =
        "https://microsoftedge.microsoft.com/addons/detail/51-surround-for-netflix/binkliomfaficonojepgobcoekpfapnj";

    // ===================================================================== settings (-> engine)
    private DeviceItem? _selectedInput, _selectedOutput;
    public DeviceItem? SelectedInputDevice
    {
        get => _selectedInput;
        set { if (Set(ref _selectedInput, value) && !_syncing && value != null) _ = ApplyInputDeviceAsync(value); }
    }
    public DeviceItem? SelectedOutputDevice
    {
        get => _selectedOutput;
        set
        {
            // A WPF ComboBox writes null back while its list is being rebuilt: ignore that, the
            // selection is restored right after (this left the box blank before 1.4).
            if (value is null && _syncing) return;
            if (!Set(ref _selectedOutput, value)) return;
            UpdateCodecSupport();
            OnPropertyChanged(nameof(ShowDefaultOutputButton));
            OnPropertyChanged(nameof(ProfilesTitle));
            if (_onlyThisOutput) RefreshProfiles(_selectedProfile?.Name);
            if (value is null || value.IsMissing) return;     // a disconnected device cannot be selected
            if (!string.Equals(_settings.Settings.LastOutputDeviceId, value.Id, StringComparison.OrdinalIgnoreCase) ||
                _settings.Settings.LastOutputDeviceName != value.Name)
            {
                _settings.Settings.LastOutputDeviceId = value.Id;
                _settings.Settings.LastOutputDeviceName = value.Name;
                _settings.Save();
            }
            if (!_syncing)
            {
                _engineOutputId = value.Id;
                _startupOutputNotice = string.Empty;
                OutputNotice = string.Empty;
                Send($"SET_OUTPUT_DEVICE {Proto.Quote(value.Id)}");
            }
        }
    }

    // ----- v1.4.0: LegacyAVR's own default output ("Default" button). Windows' default is never touched.
    private string _outputNotice = string.Empty;
    private string _startupOutputNotice = string.Empty;   // e.g. "Default output ... is not connected" (until the user picks one)
    /// <summary>Why the output box shows what it shows (not connected, nothing selected...).</summary>
    public string OutputNotice
    {
        get => _outputNotice;
        private set { if (Set(ref _outputNotice, value)) OnPropertyChanged(nameof(HasOutputNotice)); }
    }
    public bool HasOutputNotice => !string.IsNullOrEmpty(_outputNotice);
    public bool ShowDefaultOutputButton =>
        StartupPolicy.ShowDefaultButton(_selectedOutput?.Id, _selectedOutput is { IsMissing: false }, _settings.Settings.DefaultOutputDeviceId);
    public string DefaultOutputText => string.IsNullOrEmpty(_settings.Settings.DefaultOutputDeviceId)
        ? "No default output yet: select your AVR / TV output and press Default to have it chosen every time LegacyAVR starts."
        : $"Default output: {_settings.Settings.DefaultOutputDeviceName ?? _settings.Settings.DefaultOutputDeviceId} - chosen every time LegacyAVR starts (Windows' own default device is not changed).";

    private void SetDefaultOutput()
    {
        if (_selectedOutput is not { IsMissing: false } d) return;
        _settings.Settings.DefaultOutputDeviceId = d.Id;
        _settings.Settings.DefaultOutputDeviceName = d.Name;
        _settings.Save();
        RebuildDeviceLists();
        OnPropertyChanged(nameof(DefaultOutputText));
    }

    private void UpdateCodecSupport()
    {
        var caps = _selectedOutput?.IecCaps ?? 0u;
        foreach (var c in CodecOptions) c.Update(caps);
        OnPropertyChanged(nameof(FormatSupportText));
        OnPropertyChanged(nameof(IsSelectedFormatUnsupported));
    }

    /// <summary>Line under the Format drop-down.</summary>
    public string FormatSupportText
    {
        get
        {
            var caps = _selectedOutput?.IecCaps ?? 0u;
            if (_selectedOutput is null) return "Pick the output device first.";
            if (_selectedOutput.IsMissing) return "This output is not connected, so its formats are unknown.";
            if ((caps & CodecChoice.CapsKnown) == 0)
                return "This output could not be asked which formats it accepts (it was busy). Formats are not marked.";
            var ok = CodecOptions.Where(c => c.Value != CodecKind.PCM && c.Supported).Select(c => c.Value switch
            {
                CodecKind.AC3 => "Dolby Digital",
                CodecKind.DTS => "DTS",
                _ => "Dolby Digital Plus",
            }).ToList();
            return ok.Count == 0
                ? "This output accepts no bitstream format (PCM only) - check the TV/AVR connection and Windows Supported Formats."
                : "This output accepts: " + string.Join(", ", ok) + ". Others are marked and would fall back to PCM.";
        }
    }
    public bool IsSelectedFormatUnsupported => _codec is { Supported: false };

    private CodecChoice? _codec;
    public CodecChoice? SelectedCodec
    {
        get => _codec;
        set
        {
            if (!Set(ref _codec, value) || value is null) return;
            BitrateOptions = BitratesFor(value.Value);
            OnPropertyChanged(nameof(IsBitrateEnabled));
            OnPropertyChanged(nameof(IsSelectedFormatUnsupported));
            if (_syncing) return;
            Send($"SET_CODEC {value.Value}");
            _bitrate = BitrateOptions.FirstOrDefault();   // engine resets to the codec default
            OnPropertyChanged(nameof(SelectedBitrate));
        }
    }
    public bool IsBitrateEnabled => _codec?.Value != CodecKind.PCM;

    private Option<uint>? _bitrate;
    public Option<uint>? SelectedBitrate
    {
        get => _bitrate;
        set { if (Set(ref _bitrate, value) && !_syncing && value != null) Send($"SET_BITRATE {value.Value}"); }
    }

    private Option<OutputModeKind>? _outputMode;
    public Option<OutputModeKind>? SelectedOutputMode
    {
        get => _outputMode;
        set { if (Set(ref _outputMode, value) && !_syncing && value != null) Send($"SET_OUTPUT_MODE {(value.Value == OutputModeKind.Shared ? "SHARED" : "EXCLUSIVE")}"); }
    }

    private Option<UpmixKind>? _upmix;
    public Option<UpmixKind>? SelectedUpmix
    {
        get => _upmix;
        set
        {
            // Only the mode changes: every upmix slider keeps its value, so switching to
            // Lossless PCM and back restores the previous dynamic upmix exactly.
            if (!Set(ref _upmix, value) || value is null) return;
            OnPropertyChanged(nameof(IsKeepStereoMode));
            OnPropertyChanged(nameof(IsUpmixMode));
            if (!_syncing) Send($"SET_UPMIX {ProfileStore.UpmixToken(value.Value)}");
        }
    }
    public bool IsKeepStereoMode => _upmix?.Value == UpmixKind.Passthrough;
    public bool IsUpmixMode => _upmix?.Value is UpmixKind.Upmix31 or UpmixKind.Upmix51;

    private int _bufferMs;
    public int SelectedBufferMs
    {
        get => _bufferMs;
        set
        {
            if (!Set(ref _bufferMs, value)) return;
            if (_bufferOptions.All(o => o.Value != value)) BufferOptions = BuildBufferOptions(value);
            OnPropertyChanged(nameof(SelectedBufferOption));
            if (!_syncing) Send($"SET_BUFFER_MS {value}");
        }
    }
    public Option<int>? SelectedBufferOption
    {
        get => _bufferOptions.FirstOrDefault(o => o.Value == _bufferMs);
        set { if (value != null) SelectedBufferMs = value.Value; }
    }

    // ----- v1.2.0: bass, subwoofer, LFE generation, game mode
    private double _bassDb;
    public double BassDb
    {
        get => _bassDb;
        set
        {
            if (!Set(ref _bassDb, Math.Round(Math.Clamp(value, -12, 12) * 2) / 2)) return;
            OnPropertyChanged(nameof(BassText));
            if (!_syncing) _throttle.Post("bass", $"SET_BASS {Proto.F(_bassDb)}");
        }
    }
    public string BassText => _bassDb.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " dB";

    // ----- v1.7.0: mid and treble next to bass (EQ card). Custom EQ replaces all three.
    private double _midDb, _trebleDb;
    public double MidDb
    {
        get => _midDb;
        set
        {
            if (!Set(ref _midDb, Math.Round(Math.Clamp(value, -12, 12) * 2) / 2)) return;
            OnPropertyChanged(nameof(MidText));
            if (!_syncing) _throttle.Post("mid", $"SET_MID {Proto.F(_midDb)}");
        }
    }
    public string MidText => _midDb.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " dB";
    public double TrebleDb
    {
        get => _trebleDb;
        set
        {
            if (!Set(ref _trebleDb, Math.Round(Math.Clamp(value, -12, 12) * 2) / 2)) return;
            OnPropertyChanged(nameof(TrebleText));
            if (!_syncing) _throttle.Post("treble", $"SET_TREBLE {Proto.F(_trebleDb)}");
        }
    }
    public string TrebleText => _trebleDb.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " dB";

    // ----- v1.8.0: sub bass (bell at 40 Hz, about 20-60 Hz). Custom EQ replaces it like the others.
    private double _subBassDb = FactoryDefaults.SubBassDb;
    public double SubBassDb
    {
        get => _subBassDb;
        set
        {
            if (!Set(ref _subBassDb, Math.Round(Math.Clamp(value, -12, 12) * 2) / 2)) return;
            OnPropertyChanged(nameof(SubBassText));
            if (!_syncing) _throttle.Post("subbass", $"SET_SUBBASS {Proto.F(_subBassDb)}");
        }
    }
    public string SubBassText => _subBassDb.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " dB";

    // ----- v1.8.0: Speaker delay on / off (default off). Off: no delay on any channel, values kept,
    // and the card hides the sliders.
    private bool _speakerDelayEnabled = FactoryDefaults.SpeakerDelayEnabled;
    public bool SpeakerDelayEnabled
    {
        get => _speakerDelayEnabled;
        set
        {
            if (!Set(ref _speakerDelayEnabled, value)) return;
            if (!_syncing) Send($"SET_DELAY_ENABLED {(value ? 1 : 0)}");
        }
    }

    // ----- v1.8.0: content detection timers.
    // Upmix delay (Upmixing card): how long after the last surround sound a source still counts as
    // multichannel, i.e. before stereo is upmixed again. Was a fixed 1.5 s. 0 - 10 s in 0.1 s steps.
    private double _upmixHoldSeconds = FactoryDefaults.UpmixHoldSeconds;
    public double UpmixHoldSeconds
    {
        get => _upmixHoldSeconds;
        set
        {
            var v = double.IsFinite(value) ? Math.Round(Math.Clamp(value, 0, FactoryDefaults.UpmixHoldMaxSeconds) * 10) / 10 : FactoryDefaults.UpmixHoldSeconds;
            if (!Set(ref _upmixHoldSeconds, v)) return;
            OnPropertyChanged(nameof(UpmixHoldText));
            if (!_syncing) _throttle.Post("upmixhold", $"SET_UPMIX_HOLD {(int)Math.Round(v * 1000)}");
        }
    }
    public string UpmixHoldText => SecondsText(_upmixHoldSeconds);
    // Layout reset (Channel detection card): the reported layout keeps every channel heard until all
    // channels were silent this long. 0 - 10000 ms in 100 ms steps, default 0.
    private double _layoutResetMs = FactoryDefaults.LayoutResetMs;
    public double LayoutResetMs
    {
        get => _layoutResetMs;
        set
        {
            var v = double.IsFinite(value) ? Math.Round(Math.Clamp(value, 0, FactoryDefaults.LayoutResetMaxMs) / 100) * 100 : FactoryDefaults.LayoutResetMs;
            if (!Set(ref _layoutResetMs, v)) return;
            OnPropertyChanged(nameof(LayoutResetText));
            if (!_syncing) _throttle.Post("layoutreset", $"SET_LAYOUT_RESET {(int)v}");
        }
    }
    public string LayoutResetText => _layoutResetMs < 1000
        ? $"{_layoutResetMs.ToString("0", CultureInfo.InvariantCulture)} ms"
        : SecondsText(_layoutResetMs / 1000);
    internal static string SecondsText(double s) => s.ToString("0.0", CultureInfo.InvariantCulture) + " s";

    // ----- v1.8.0: activation sound - which sound and how loud (Engine Settings). Machine settings
    // kept by the engine, not part of profiles.
    public IReadOnlyList<Option<int>> ChimeSoundOptions { get; } = new Option<int>[]
    {
        new("Two-note chime (default)", 0), new("Soft bell", 1), new("Rising three notes", 2),
        new("Short beep", 3), new("Low two-note chime", 4),
    };
    private int _chimeSound = FactoryDefaults.ChimeSound;
    public Option<int>? SelectedChimeSound
    {
        get => ChimeSoundOptions.FirstOrDefault(o => o.Value == _chimeSound) ?? ChimeSoundOptions[0];
        set
        {
            if (value == null || value.Value == _chimeSound) return;
            _chimeSound = value.Value;
            OnPropertyChanged();
            if (!_syncing) Send($"SET_CHIME_SOUND {value.Value}");
        }
    }
    private double _chimeLevelDb = FactoryDefaults.ChimeLevelDb;
    public double ChimeLevelDb
    {
        get => _chimeLevelDb;
        set
        {
            var v = double.IsFinite(value) ? Math.Round(Math.Clamp(value, FactoryDefaults.ChimeLevelMinDb, FactoryDefaults.ChimeLevelMaxDb)) : FactoryDefaults.ChimeLevelDb;
            if (!Set(ref _chimeLevelDb, v)) return;
            OnPropertyChanged(nameof(ChimeLevelText));
            if (!_syncing) _throttle.Post("chimelevel", $"SET_CHIME_LEVEL {Proto.F(v)}");
        }
    }
    public string ChimeLevelText => _chimeLevelDb.ToString("0", CultureInfo.InvariantCulture) + " dB";
    public double ChimeLevelMin => FactoryDefaults.ChimeLevelMinDb;
    public double ChimeLevelMax => FactoryDefaults.ChimeLevelMaxDb;

    // ----- v1.4.0: custom per-channel EQ (master switch). It replaces the single bass control.
    private bool _eqEnabled;
    public bool EqEnabled
    {
        get => _eqEnabled;
        set
        {
            if (!Set(ref _eqEnabled, value)) return;
            OnPropertyChanged(nameof(IsBassEnabled));
            OnPropertyChanged(nameof(BassDisabledText));
            OnPropertyChanged(nameof(EqStatusText));
            OnPropertyChanged(nameof(CustomEqBadgeText));
            if (!_syncing) Send($"SET_EQ {(value ? 1 : 0)}");
        }
    }
    /// <summary>The Bass, Mid and Treble sliders are unavailable while Custom EQ is on (the EQ replaces them).</summary>
    public bool IsBassEnabled => !_eqEnabled;
    public string BassDisabledText => _eqEnabled
        ? "Custom EQ is on and replaces Sub bass, Bass, Mid and Treble (their settings are kept and return when Custom EQ is off). Use the bands of each channel's EQ instead."
        : string.Empty;
    private float _eqHeadroomDb;
    private int _auditionChannel = -1;
    public string EqStatusText => !_eqEnabled
        ? "Custom EQ is off (bypassed): every channel is flat, your EQ settings are kept."
        : _eqHeadroomDb < -0.05f
            ? $"Custom EQ is on. {-_eqHeadroomDb:0.0} dB is taken off every channel so the boosts cannot clip (the safety limiter stays active)."
            : "Custom EQ is on.";
    public int AuditionChannel => _auditionChannel;
    /// <summary>v1.5.0: Custom EQ indicator in the live output card ("" = hidden).</summary>
    public string CustomEqBadgeText => !_eqEnabled ? string.Empty
        : _outputIsPassthrough ? "CUSTOM EQ (bypassed - passthrough)" : "CUSTOM EQ";
    public string EqHeadroomText => _eqHeadroomDb < -0.05f
        ? $"Headroom: {-_eqHeadroomDb:0.0} dB is taken off every channel so the boosts cannot clip."
        : "Headroom: no reduction needed (no band boosts the signal).";

    /// <summary>Solo one channel while tuning its EQ (-1 = off). Temporary: never saved, saved mutes untouched.</summary>
    public void SetAudition(int channel)
    {
        _auditionChannel = channel;
        Send(channel >= 0 ? $"SET_AUDITION {channel}" : "SET_AUDITION OFF");
    }

    /// <summary>Restores one channel's EQ to flat (keeps its enable switch).</summary>
    public void ResetEqChannel(int channel)
    {
        if (channel < 0 || channel >= EqChannels.Count) return;
        foreach (var b in EqChannels[channel].Bands) b.SetFromModel(EqModel.DefaultBand(channel, b.Band));
        Send($"RESET_EQ_CHANNEL {channel}");
    }

    public bool ConfirmAndResetEqChannel(int channel)
    {
        if (channel < 0 || channel >= EqChannels.Count || EqChannels[channel].IsFlat) return false;
        if (!Confirm($"Reset the EQ of {EqChannels[channel].Name} to flat?")) return false;
        ResetEqChannel(channel);
        return true;
    }

    private bool _dedicatedSub = true;
    private DateTime _subChangedUtc = DateTime.MinValue;
    /// <summary>Dedicated subwoofer active/inactive switch (Bass &amp; Subwoofer card). Off = no subwoofer: no LFE is
    /// generated and the upmix creates none (3.0 / 5.0); v1.6.0: a source LFE is still passed through when the output
    /// can carry it, so the AVR's own bass management handles it (the fold is experimental, see <see cref="ExpLfeFold"/>).</summary>
    public bool DedicatedSub
    {
        get => _dedicatedSub;
        set
        {
            if (!Set(ref _dedicatedSub, value)) return;
            OnPropertyChanged(nameof(IsNoSub));
            OnPropertyChanged(nameof(SubToggleText));
            OnPropertyChanged(nameof(LfeControlsNote));
            OnPropertyChanged(nameof(IsLfeSliderEnabled));
            OnPropertyChanged(nameof(ShowLfeSliders));
            OnPropertyChanged(nameof(UpmixLfeShown));
            NotifyLfeTexts();
            ApplySubLayout();
            RebuildUpmixOptions();
            if (_syncing) return;
            _subChangedUtc = DateTime.UtcNow;
            Send($"SET_SUB {(value ? 1 : 0)}");
        }
    }
    public bool IsNoSub => !_dedicatedSub;
    /// <summary>Without a subwoofer nothing creates an LFE, so the LFE crossover / level sliders have
    /// no effect (they are disabled and keep their values).</summary>
    public string LfeControlsNote => !_dedicatedSub
        ? "No subwoofer: the upmix creates no LFE, so this is off and LFE crossover / LFE level are hidden (your choices come back when the subwoofer is active)."
        : _upmixLfe
            ? "LFE crossover and LFE level set the subwoofer channel of the Dynamic 3.1 / 5.1 upmix (and of experimental LFE generation, when enabled). A source's own LFE is never filtered."
            : _expLfeGen
                ? "The upmix's LFE is off (3.0 / 5.0). LFE crossover and LFE level are shown because experimental LFE generation uses them."
                : "The upmix's LFE is off: the Dynamic modes are sent as 3.0 / 5.0. LFE crossover and LFE level are hidden until it is on (their values are kept).";

    // ----- v1.7.0: the Dynamic upmix's own LFE on / off (Upmixing card). Live, no re-sync.
    private bool _upmixLfe = FactoryDefaults.UpmixLfe;
    public bool UpmixLfe
    {
        get => _upmixLfe;
        set
        {
            if (!Set(ref _upmixLfe, value)) return;
            OnPropertyChanged(nameof(LfeControlsNote));
            OnPropertyChanged(nameof(IsLfeSliderEnabled));
            OnPropertyChanged(nameof(ShowLfeSliders));
            OnPropertyChanged(nameof(UpmixLfeShown));
            RebuildUpmixOptions();
            if (!_syncing) Send($"SET_UPMIX_LFE {(value ? 1 : 0)}");
        }
    }
    /// <summary>LFE crossover / level do something: a subwoofer, and the upmix's LFE or experimental generation on.
    /// v1.8.0: the two sliders are only shown then (hidden otherwise; their values are kept).</summary>
    public bool IsLfeSliderEnabled => _dedicatedSub && (_upmixLfe || _expLfeGen);
    public bool ShowLfeSliders => IsLfeSliderEnabled;
    /// <summary>v1.8.0: the "LFE from the upmix" switch as shown - always off without a subwoofer (the
    /// upmix creates no LFE then). The saved choice is kept and shows again when the subwoofer is active.</summary>
    public bool UpmixLfeShown
    {
        get => _dedicatedSub && _upmixLfe;
        set
        {
            if (_dedicatedSub) UpmixLfe = value;
            OnPropertyChanged();   // without a subwoofer the switch snaps back to off
        }
    }

    // ----- v1.6.0: experimental LFE gates (Engine Settings). Both off by default and after upgrades.
    private bool _expLfeGen, _expLfeFold;
    /// <summary>Experimental LFE generation. While off, the saved mode and Game Mode's LFE toggle are kept but ignored.</summary>
    public bool ExpLfeGen
    {
        get => _expLfeGen;
        set
        {
            if (!Set(ref _expLfeGen, value)) return;
            NotifyLfeTexts();
            if (!_syncing) Send($"SET_EXP_LFE_GEN {(value ? 1 : 0)}");
        }
    }
    /// <summary>Experimental optional fold of a source LFE into the fronts (no subwoofer only).</summary>
    public bool ExpLfeFold
    {
        get => _expLfeFold;
        set
        {
            if (!Set(ref _expLfeFold, value)) return;
            NotifyLfeTexts();
            ApplySubLayout();
            if (!_syncing) Send($"SET_EXP_LFE_FOLD {(value ? 1 : 0)}");
        }
    }
    /// <summary>The experimental fold is in effect (gate on, fold chosen, no subwoofer).</summary>
    public bool IsOptionalFoldActive => _expLfeFold && LfeFold && !_dedicatedSub;
    /// <summary>The LFE card in Upmixing &amp; Audio Settings only appears once an experimental gate is on.</summary>
    public bool ShowLfeCard => _expLfeGen || _expLfeFold;

    private void NotifyLfeTexts()
    {
        OnPropertyChanged(nameof(LfeControlsNote));
        OnPropertyChanged(nameof(LfeGenNote));
        OnPropertyChanged(nameof(LfeFoldNote));
        OnPropertyChanged(nameof(GameLfeText));
        OnPropertyChanged(nameof(ShowLfeCard));
        OnPropertyChanged(nameof(IsOptionalFoldActive));
        OnPropertyChanged(nameof(IsGeneralLfeGenEnabled));
        OnPropertyChanged(nameof(LfeOverrideText));
        OnPropertyChanged(nameof(LfeHandlingText));
        OnPropertyChanged(nameof(IsLfeSliderEnabled));
        OnPropertyChanged(nameof(ShowLfeSliders));
    }

    public string LfeGenNote => _dedicatedSub
        ? "Experimental. Creates an LFE channel for sources that have none (5.0 \u2192 5.1, and with Always stereo \u2192 2.1). Sources with their own LFE are never changed."
        : "Experimental, and only with a dedicated subwoofer: with \"Dedicated subwoofer\" inactive nothing is generated (your setting is kept).";
    public string LfeFoldNote => !_dedicatedSub
        ? (LfeFold
            ? "Experimental and in effect: a source LFE (5.1 / 7.1 films and games) is low-passed at 120 Hz and added to the front left and right speakers at -3 dB each; Dolby / DTS are then sent as 5.0 (PCM keeps a silent LFE slot). The safety limiter prevents clipping and the LFE trim on the Mixer sets the level."
            : "Experimental, set to keep: a source LFE stays in the LFE channel, as without the experimental option.")
        : "Only applies with \"Dedicated subwoofer\" inactive. With a subwoofer the source LFE always goes to the LFE channel.";
    /// <summary>One line under the subwoofer switch: what happens to a source LFE with the current settings.</summary>
    public string LfeHandlingText => _dedicatedSub
        ? "A source LFE goes to the subwoofer channel."
        : IsOptionalFoldActive
            ? "No subwoofer: a source LFE is folded into the front speakers (experimental fold is on)."
            : "No subwoofer: a source LFE is still sent in the LFE channel (5.1), so your AVR's bass management can play it. Outputs without an LFE channel (PCM 2.0) fold it into the fronts.";
    /// <summary>"Dedicated subwoofer active (5.1)" / "Dedicated subwoofer inactive (5.0)" - the
    /// layout in brackets is what is actually being output right now.</summary>
    public string SubToggleText => SubLabel(_dedicatedSub, _outputLayout);

    public static string SubLabel(bool sub, string layout) =>
        (sub ? "Dedicated subwoofer active" : "Dedicated subwoofer inactive") +
        (string.IsNullOrEmpty(layout) ? string.Empty : $" ({layout})");

    /// <summary>"5.1", "5.0", "3.0", "2.0" for the channels leaving the engine ("" = unknown).
    /// <paramref name="lfeOut"/> false: the LFE slot of the format is silent (no subwoofer / PCM 2.0),
    /// so it is not counted. The bus is 5.1, so a 7.1 PCM device carries 5.x with a silent back pair.</summary>
    public static string OutputLayout(uint emitMask, uint emitChannels, bool lfeOut)
    {
        if (emitChannels == 0) return string.Empty;
        uint full = emitMask & ~0x8u;
        int n = 0;
        while (full != 0) { full &= full - 1; n++; }
        bool lfe = (emitMask & 0x8u) != 0 && lfeOut;
        if (n > 5) return $"5.{(lfe ? 1 : 0)} in 7.1";   // back pair silent
        return $"{n}.{(lfe ? 1 : 0)}";
    }

    private void ApplySubLayout()
    {
        if (Channels.Count > 3)
        {
            if (_dedicatedSub) Channels[3].Relabel("LFE", "Subwoofer (LFE)");
            else if (IsOptionalFoldActive) Channels[3].Relabel("LFE \u2192 FL/FR", "Source LFE (folded into the fronts - experimental)");
            else Channels[3].Relabel("LFE", "Source LFE (passed to the AVR - no subwoofer)");
            if (EqChannels is { Count: > 3 })
                EqChannels[3].Name = _dedicatedSub ? "Subwoofer (LFE)" : IsOptionalFoldActive ? "LFE \u2192 FL/FR (experimental fold)" : "LFE (no subwoofer, passed to the AVR)";
        }
        Diagnostics.SetNoSubwoofer(!_dedicatedSub);
        _lastEmitMask = uint.MaxValue;   // meter names / dimmed LFE follow the switch on the next tick
    }

    private Option<LfeGenKind>? _lfeGen;
    public Option<LfeGenKind>? SelectedLfeGen
    {
        get => _lfeGen;
        set
        {
            if (!Set(ref _lfeGen, value) || value is null) return;
            if (!_syncing) Send($"SET_LFE_GEN {ProfileStore.LfeGenToken(value.Value)}");
        }
    }

    private Option<bool>? _lfeFold;
    /// <summary>v1.5.0: the LFE switch in no-subwoofer mode (see <see cref="LfeFoldOptions"/>).</summary>
    public Option<bool>? SelectedLfeFold
    {
        get => _lfeFold;
        set
        {
            if (!Set(ref _lfeFold, value) || value is null) return;
            OnPropertyChanged(nameof(LfeFold));
            NotifyLfeTexts();
            ApplySubLayout();
            if (!_syncing) Send($"SET_LFE_FOLD {(value.Value ? 1 : 0)}");
        }
    }
    public bool LfeFold
    {
        get => _lfeFold?.Value ?? FactoryDefaults.LfeFold;
        set => SelectedLfeFold = LfeFoldOptions.First(o => o.Value == value);
    }

    /// <summary>The general LFE-generation control is disabled while Game Mode's own LFE toggle
    /// is on AND a game is active, because that toggle overrides it (only while generation is enabled).</summary>
    public bool IsGeneralLfeGenEnabled => !(_expLfeGen && _gameLfeGen && _gamingActive);
    /// <summary>Game Mode's LFE generation: experimental, and only with a dedicated subwoofer.</summary>
    public string GameLfeText => _dedicatedSub
        ? "Experimental. On: while a game is active, every source without its own LFE gets one (5.0 to 5.1, stereo to 2.1). Games that use their own LFE pause it, exactly like Auto."
        : "Experimental, and needs a dedicated subwoofer - without one no LFE is generated, in games or otherwise (the setting is kept).";
    public string LfeOverrideText => IsGeneralLfeGenEnabled
        ? string.Empty
        : "Overridden by Game Mode: LFE generation is on while this game is running.";

    private bool _gameLfeGen;
    /// <summary>Game Mode's own LFE generation toggle (v1.3.0).</summary>
    public bool GameLfeGen
    {
        get => _gameLfeGen;
        set
        {
            if (!Set(ref _gameLfeGen, value)) return;
            OnPropertyChanged(nameof(IsGeneralLfeGenEnabled));
            OnPropertyChanged(nameof(LfeOverrideText));
            if (!_syncing) Send($"SET_GAME_LFE {(value ? 1 : 0)}");
        }
    }

    private double _lfeResetSeconds = 10;
    /// <summary>Silence needed before Auto LFE generation may resume after the source used its own LFE.</summary>
    public double LfeResetSeconds
    {
        get => _lfeResetSeconds;
        set
        {
            if (!Set(ref _lfeResetSeconds, FactoryDefaults.ClampLfeReset(value))) return;   // whole seconds 1..300
            OnPropertyChanged(nameof(LfeResetText));
            if (!_syncing) _throttle.Post("lfereset", $"SET_LFE_RESET {Proto.F(_lfeResetSeconds)}");
        }
    }
    public string LfeResetText => $"{_lfeResetSeconds:0} s";
    public double LfeResetMin => FactoryDefaults.LfeResetMinSeconds;
    public double LfeResetMax => FactoryDefaults.LfeResetMaxSeconds;

    private string _lfeStatusText = "-";
    private Brush _lfeStatusBrush = IdleBrush;
    /// <summary>LFE status indicator: source / generated / folded into the fronts / inhibited.</summary>
    public string LfeStatusText { get => _lfeStatusText; private set => Set(ref _lfeStatusText, value); }
    public Brush LfeStatusBrush { get => _lfeStatusBrush; private set => Set(ref _lfeStatusBrush, value); }

    private Option<GamingKind>? _gaming;
    public Option<GamingKind>? SelectedGaming
    {
        get => _gaming;
        set
        {
            if (!Set(ref _gaming, value) || value is null) return;
            if (!_syncing) Send($"SET_GAMING {ProfileStore.GamingToken(value.Value)}");
            if (value.Value != GamingKind.Auto && _gameReported) ReportGame(false, string.Empty);
        }
    }

    private bool _nightMode, _stereoAs20 = true, _muteAll;
    public bool NightMode { get => _nightMode; set { if (Set(ref _nightMode, value) && !_syncing) Send($"SET_NIGHT_MODE {(value ? 1 : 0)}"); } }
    public bool StereoAs20 { get => _stereoAs20; set { if (Set(ref _stereoAs20, value) && !_syncing) Send($"SET_STEREO_AS_20 {(value ? 1 : 0)}"); } }
    public bool MuteAll
    {
        get => _muteAll;
        set
        {
            if (!Set(ref _muteAll, value)) return;
            OnPropertyChanged(nameof(TrayTooltip));
            if (!_syncing) Send($"SET_MUTE_ALL {(value ? 1 : 0)}");
        }
    }

    private double _masterDb;
    public double MasterDb
    {
        get => _masterDb;
        set
        {
            if (!Set(ref _masterDb, Math.Round(value * 2) / 2)) return;
            OnPropertyChanged(nameof(MasterText));
            if (!_syncing) _throttle.Post("master", $"SET_MASTER {Proto.F(_masterDb)}");
        }
    }
    public string MasterText => _masterDb.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " dB";

    private double _centre = FactoryDefaults.CentreLevel, _centreFloor = FactoryDefaults.CentreFloor, _dialog = FactoryDefaults.DialogBoost,
                   _surround = FactoryDefaults.SurroundLevel, _delay = FactoryDefaults.SurroundDelayMs,
                   _lfeXover = FactoryDefaults.LfeCrossoverHz, _lfeLevel = FactoryDefaults.LfeLevelDb;
    public double CentreLevel { get => _centre; set { if (Set(ref _centre, value) && !_syncing) Param("CENTRE", value); } }
    public double CentreFloor { get => _centreFloor; set { if (Set(ref _centreFloor, value) && !_syncing) Param("CENTRE_FLOOR", value); } }
    public double DialogBoost { get => _dialog; set { if (Set(ref _dialog, value) && !_syncing) Param("DIALOG", value); } }
    public double SurroundLevel { get => _surround; set { if (Set(ref _surround, value) && !_syncing) Param("SURROUND", value); } }
    public double SurroundDelayMs { get => _delay; set { if (Set(ref _delay, value) && !_syncing) Param("DELAY", value); } }
    public double LfeCrossoverHz { get => _lfeXover; set { if (Set(ref _lfeXover, value) && !_syncing) Param("LFE_XOVER", value); } }
    public double LfeLevelDb { get => _lfeLevel; set { if (Set(ref _lfeLevel, value) && !_syncing) Param("LFE_LEVEL", value); } }

    private void Param(string name, double v) => _throttle.Post("p_" + name, $"SET_UPMIX_PARAM {name} {Proto.F(v)}");

    // ----- v1.4.0: individual "reset to default" buttons (one setting each, confirmed, no reset-all)
    private void RegisterResets()
    {
        static string Db(double v) => v.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " dB";
        static string Pct(double v) => $"{v * 100:0}%";
        static bool Eq(double a, double b) => Math.Abs(a - b) < 1e-9;

        _resets.Add("master", "the Master level", () => Db(FactoryDefaults.MasterDb), () => Eq(MasterDb, FactoryDefaults.MasterDb),
                    () => MasterDb = FactoryDefaults.MasterDb);
        foreach (var ch in Channels)
        {
            var c = ch;
            _resets.Add(c.ResetKey, $"the {c.LongName} trim", () => Db(FactoryDefaults.GainDb), () => Eq(c.GainDb, FactoryDefaults.GainDb),
                        () => c.GainDb = FactoryDefaults.GainDb);
        }
        _resets.Add("bass", "Bass", () => Db(FactoryDefaults.BassDb), () => Eq(BassDb, FactoryDefaults.BassDb), () => BassDb = FactoryDefaults.BassDb);
        _resets.Add("mid", "Mid", () => Db(FactoryDefaults.MidDb), () => Eq(MidDb, FactoryDefaults.MidDb), () => MidDb = FactoryDefaults.MidDb);
        _resets.Add("treble", "Treble", () => Db(FactoryDefaults.TrebleDb), () => Eq(TrebleDb, FactoryDefaults.TrebleDb), () => TrebleDb = FactoryDefaults.TrebleDb);
        _resets.Add("subBass", "Sub bass", () => Db(FactoryDefaults.SubBassDb), () => Eq(SubBassDb, FactoryDefaults.SubBassDb), () => SubBassDb = FactoryDefaults.SubBassDb);
        _resets.Add("upmixHold", "Upmix delay", () => SecondsText(FactoryDefaults.UpmixHoldSeconds), () => Eq(UpmixHoldSeconds, FactoryDefaults.UpmixHoldSeconds),
                    () => UpmixHoldSeconds = FactoryDefaults.UpmixHoldSeconds);
        _resets.Add("layoutReset", "Layout reset after silence", () => $"{FactoryDefaults.LayoutResetMs:0} ms", () => Eq(LayoutResetMs, FactoryDefaults.LayoutResetMs),
                    () => LayoutResetMs = FactoryDefaults.LayoutResetMs);
        _resets.Add("chimeLevel", "the activation sound volume", () => $"{FactoryDefaults.ChimeLevelDb:0} dB", () => Eq(ChimeLevelDb, FactoryDefaults.ChimeLevelDb),
                    () => ChimeLevelDb = FactoryDefaults.ChimeLevelDb);
        foreach (var sd in SpeakerDelays)
        {
            var d = sd;
            _resets.Add(d.ResetKey, $"the {d.Name} delay", () => $"{FactoryDefaults.SpeakerDelayMs:0.0} ms",
                        () => Eq(d.DelayMs, FactoryDefaults.SpeakerDelayMs), () => d.DelayMs = FactoryDefaults.SpeakerDelayMs);
        }
        _resets.Add("centre", "Centre steering", () => Pct(FactoryDefaults.CentreLevel), () => Eq(CentreLevel, FactoryDefaults.CentreLevel),
                    () => CentreLevel = FactoryDefaults.CentreLevel);
        _resets.Add("centreFloor", "Centre floor", () => Pct(FactoryDefaults.CentreFloor), () => Eq(CentreFloor, FactoryDefaults.CentreFloor),
                    () => CentreFloor = FactoryDefaults.CentreFloor);
        _resets.Add("dialog", "Dialogue boost", () => Pct(FactoryDefaults.DialogBoost), () => Eq(DialogBoost, FactoryDefaults.DialogBoost),
                    () => DialogBoost = FactoryDefaults.DialogBoost);
        _resets.Add("surround", "Surround level", () => Pct(FactoryDefaults.SurroundLevel), () => Eq(SurroundLevel, FactoryDefaults.SurroundLevel),
                    () => SurroundLevel = FactoryDefaults.SurroundLevel);
        _resets.Add("delay", "Surround delay", () => $"{FactoryDefaults.SurroundDelayMs:0} ms", () => Eq(SurroundDelayMs, FactoryDefaults.SurroundDelayMs),
                    () => SurroundDelayMs = FactoryDefaults.SurroundDelayMs);
        _resets.Add("lfeXover", "LFE crossover", () => $"{FactoryDefaults.LfeCrossoverHz:0} Hz", () => Eq(LfeCrossoverHz, FactoryDefaults.LfeCrossoverHz),
                    () => LfeCrossoverHz = FactoryDefaults.LfeCrossoverHz);
        _resets.Add("lfeLevel", "LFE level", () => $"{FactoryDefaults.LfeLevelDb:0.0} dB", () => Eq(LfeLevelDb, FactoryDefaults.LfeLevelDb),
                    () => LfeLevelDb = FactoryDefaults.LfeLevelDb);
        _resets.Add("lfeReset", "Resume after silence", () => $"{FactoryDefaults.LfeResetSeconds:0} s", () => Eq(LfeResetSeconds, FactoryDefaults.LfeResetSeconds),
                    () => LfeResetSeconds = FactoryDefaults.LfeResetSeconds);
        foreach (var eq in EqChannels)
        {
            foreach (var band in eq.Bands)
            {
                var b = band;
                var def = EqModel.DefaultBand(b.Channel, b.Band);
                var who = $"the {b.Name} of the {eq.Name} EQ";
                _resets.Add(b.FreqResetKey, $"the frequency of {who}", () => def.FreqHz >= 1000 ? $"{def.FreqHz / 1000:0.##} kHz" : $"{def.FreqHz:0} Hz",
                            () => Eq(b.FreqHz, def.FreqHz), () => b.FreqHz = def.FreqHz);
                _resets.Add(b.GainResetKey, $"the gain of {who}", () => Db(def.GainDb), () => Eq(b.GainDb, def.GainDb), () => b.GainDb = def.GainDb);
                _resets.Add(b.QResetKey, $"the Q of {who}", () => $"{def.Q:0.00}", () => Eq(b.Q, def.Q), () => b.Q = def.Q);
            }
        }
    }

    /// <summary>The reset registry (tests, and the EQ dialog's per-channel reset).</summary>
    internal SettingResets Resets => _resets;

    // ----- UI-only settings
    public bool StopEngineOnExit
    {
        get => _settings.Settings.StopEngineOnExit;
        set { _settings.Settings.StopEngineOnExit = value; _settings.Save(); OnPropertyChanged(); }
    }
    /// <summary>v1.6.0: short chime when audio starts with LegacyAVR and after a successful input change.</summary>
    public bool ActivationChime
    {
        get => _settings.Settings.ActivationChime;
        set
        {
            _settings.Settings.ActivationChime = value;
            _settings.Save();
            _chime.Enabled = value;
            OnPropertyChanged();
        }
    }
    public bool StartWithWindows
    {
        get => _settings.Settings.StartWithWindows;
        set
        {
            _settings.Settings.StartWithWindows = value;
            _settings.Save();
            SetAutostart(value);
            OnPropertyChanged();
        }
    }

    // ----- CPU / latency display (Average / Live / Off)
    public StatsDisplayMode StatsMode
    {
        get => _settings.Settings.StatsMode;
        set
        {
            if (_settings.Settings.StatsMode == value) return;
            _settings.Settings.StatsMode = value;
            _settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowStats));
            OnPropertyChanged(nameof(StatsAverage));
            OnPropertyChanged(nameof(StatsLive));
            OnPropertyChanged(nameof(StatsOff));
        }
    }
    public bool ShowStats => StatsMode != StatsDisplayMode.Off;
    public bool StatsAverage { get => StatsMode == StatsDisplayMode.Average; set { if (value) StatsMode = StatsDisplayMode.Average; } }
    public bool StatsLive { get => StatsMode == StatsDisplayMode.Live; set { if (value) StatsMode = StatsDisplayMode.Live; } }
    public bool StatsOff { get => StatsMode == StatsDisplayMode.Off; set { if (value) StatsMode = StatsDisplayMode.Off; } }

    // ===================================================================== live telemetry (read-only)
    private string _engineState = "Connecting...", _inputFormat = "-", _inputDetail = "", _outputFormat = "-", _outputDetail = "";
    private string _errorText = "", _cpuText = "-", _dspText = "-", _latencyText = "-", _bufferText = "-", _driftText = "-";
    private string _countersText = "-", _analysisText = "-", _lastCommandError = "";
    private string _requestedText = "-", _effectiveStatusText = "", _effectiveReason = "";
    private Brush _statusBrush = IdleBrush, _effectiveBrush = IdleBrush;
    private bool _isPassthrough, _isBitstreamBlocked, _isConnected, _isServiceMode, _speechAvailable, _isInputActive;
    private bool _isAudioStopped, _isEngineDown;

    public string EngineStateText { get => _engineState; private set => Set(ref _engineState, value); }
    public Brush StatusBrush { get => _statusBrush; private set => Set(ref _statusBrush, value); }
    public string InputFormat { get => _inputFormat; private set { if (Set(ref _inputFormat, value)) OnPropertyChanged(nameof(TrayTooltip)); } }
    public string InputDetail { get => _inputDetail; private set => Set(ref _inputDetail, value); }
    public string OutputFormat { get => _outputFormat; private set { if (Set(ref _outputFormat, value)) OnPropertyChanged(nameof(TrayTooltip)); } }
    public string OutputDetail { get => _outputDetail; private set => Set(ref _outputDetail, value); }
    public bool IsPassthrough { get => _isPassthrough; private set => Set(ref _isPassthrough, value); }
    public bool IsBitstreamBlocked { get => _isBitstreamBlocked; private set => Set(ref _isBitstreamBlocked, value); }
    public bool IsInputActive { get => _isInputActive; private set => Set(ref _isInputActive, value); }
    public bool IsConnected { get => _isConnected; private set => Set(ref _isConnected, value); }
    public bool IsServiceMode
    {
        get => _isServiceMode;
        private set { if (Set(ref _isServiceMode, value)) OnPropertyChanged(nameof(CanShutdownEngine)); }
    }
    public bool SpeechAvailable { get => _speechAvailable; private set => Set(ref _speechAvailable, value); }
    public string ErrorText { get => _errorText; private set { if (Set(ref _errorText, value)) OnPropertyChanged(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(_errorText);
    public string LastCommandError { get => _lastCommandError; private set => Set(ref _lastCommandError, value); }
    public string CpuText { get => _cpuText; private set => Set(ref _cpuText, value); }
    public string DspText { get => _dspText; private set => Set(ref _dspText, value); }
    public string LatencyText { get => _latencyText; private set => Set(ref _latencyText, value); }
    public string BufferText { get => _bufferText; private set => Set(ref _bufferText, value); }
    public string DriftText { get => _driftText; private set => Set(ref _driftText, value); }
    public string CountersText { get => _countersText; private set => Set(ref _countersText, value); }
    public string AnalysisText { get => _analysisText; private set => Set(ref _analysisText, value); }

    // ----- effective output indicator
    public string RequestedText { get => _requestedText; private set => Set(ref _requestedText, value); }
    public string EffectiveStatusText { get => _effectiveStatusText; private set => Set(ref _effectiveStatusText, value); }
    public Brush EffectiveBrush { get => _effectiveBrush; private set => Set(ref _effectiveBrush, value); }
    public string EffectiveReason
    {
        get => _effectiveReason;
        private set { if (Set(ref _effectiveReason, value)) OnPropertyChanged(nameof(HasEffectiveReason)); }
    }
    public bool HasEffectiveReason => !string.IsNullOrEmpty(_effectiveReason);

    // ----- engine control state
    public bool IsAudioStopped
    {
        get => _isAudioStopped;
        private set { if (Set(ref _isAudioStopped, value)) OnPropertyChanged(nameof(AudioButtonText)); }
    }
    public string AudioButtonText => _isAudioStopped ? "Start audio pipeline" : "Stop audio pipeline";
    /// <summary>The engine process is not running (shut down by the user, crashed, or never started).</summary>
    public bool IsEngineDown
    {
        get => _isEngineDown;
        private set { if (Set(ref _isEngineDown, value)) OnPropertyChanged(nameof(IsEngineUp)); }
    }
    public bool IsEngineUp => !_isEngineDown;
    public bool CanShutdownEngine => !_isServiceMode;

    public string TrayTooltip => _muteAll ? "LegacyAVR - MUTED" : $"LegacyAVR\nIn:  {_inputFormat}\nOut: {_outputFormat}";

    // ----- v1.2.0 live readouts (all from engine telemetry, never inferred from settings)
    private string _processingText = "-", _pcmSwitchText = "", _freqRangeText = "", _gameStatusText = "";
    private string _latencyBreakdown = "", _marginText = "";
    public string ProcessingText { get => _processingText; private set => Set(ref _processingText, value); }
    public string PcmSwitchText
    {
        get => _pcmSwitchText;
        private set { if (Set(ref _pcmSwitchText, value)) OnPropertyChanged(nameof(HasPcmSwitchText)); }
    }
    public bool HasPcmSwitchText => !string.IsNullOrEmpty(_pcmSwitchText);
    /// <summary>Lowest - highest frequency in the input over the last ~7 s.</summary>
    public string FreqRangeText { get => _freqRangeText; private set => Set(ref _freqRangeText, value); }
    public string GameStatusText { get => _gameStatusText; private set => Set(ref _gameStatusText, value); }
    /// <summary>Per-stage latency (multi-line) for the tooltip and the Output tab.</summary>
    public string LatencyBreakdown { get => _latencyBreakdown; private set => Set(ref _latencyBreakdown, value); }
    public string MarginText { get => _marginText; private set => Set(ref _marginText, value); }
    private string _marginWarning = string.Empty;
    /// <summary>v1.7.0: shown (amber) when a fixed margin is below what the devices safely need.</summary>
    public string MarginWarning
    {
        get => _marginWarning;
        private set { if (Set(ref _marginWarning, value)) OnPropertyChanged(nameof(HasMarginWarning)); }
    }
    public bool HasMarginWarning => _marginWarning.Length > 0;
    public static string MarginWarningText(bool automatic, double marginMs, double floorMs) =>
        !automatic && marginMs + 0.05 < floorMs
            ? $"Below the safe minimum for these devices ({floorMs:0.0} ms): lower latency, but expect crackles or dropouts. " +
              "Choose Automatic (or a larger margin) if you hear them."
            : string.Empty;
    private bool _outputIsPassthrough;
    public bool OutputIsPassthrough
    {
        get => _outputIsPassthrough;
        private set { if (Set(ref _outputIsPassthrough, value)) OnPropertyChanged(nameof(CustomEqBadgeText)); }
    }

    private static string Hz(float f) => f >= 1000 ? $"{f / 1000:0.0#} kHz" : $"{f:0} Hz";

    // ===================================================================== lifecycle
    public async Task InitialiseAsync()
    {
        _timer.Start();
        _gameTimer.Start();
        await ConnectAndSyncAsync();
        // v1.7.0: optional update check at start-up (off by default).
        if (CheckUpdatesAtStartup)
        {
            await CheckForUpdatesAsync();
            if (UpdateAvailable) UpdateFound?.Invoke(this, UpdateStatus);
        }
    }

    // ===================================================================== v1.7.0 hotkeys, updates, tray
    public ObservableCollection<HotkeyBindingViewModel> HotkeyBindings { get; }
    public ICommand ResetHotkeysCommand { get; }
    /// <summary>The shortcuts or the on / off switch changed: App re-registers them.</summary>
    public event EventHandler? HotkeysChanged;

    private string? SavedHotkey(HotkeyAction a) =>
        _settings.Settings.Hotkeys is { } map && map.TryGetValue(a.ToString(), out var t) ? t : HotkeyGesture.Defaults[a];

    public bool GlobalHotkeysEnabled
    {
        get => _settings.Settings.GlobalHotkeys;
        set
        {
            if (_settings.Settings.GlobalHotkeys == value) return;
            _settings.Settings.GlobalHotkeys = value;
            _settings.Save();
            OnPropertyChanged();
            HotkeysChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnHotkeyEdited(HotkeyBindingViewModel b)
    {
        HotkeyBindingViewModel.MarkDuplicates(HotkeyBindings);
        _settings.Settings.Hotkeys ??= new Dictionary<string, string>();
        _settings.Settings.Hotkeys[b.Action.ToString()] = b.Text;
        _settings.Save();
        HotkeysChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ResetHotkeys()
    {
        if (!Confirm("Put every global shortcut back to its default?")) return;
        foreach (var b in HotkeyBindings) b.Text = HotkeyGesture.Defaults[b.Action];
    }

    /// <summary>What App registers (empty while global hotkeys are off).</summary>
    public IReadOnlyDictionary<HotkeyAction, HotkeyGesture> ActiveHotkeys() =>
        HotkeyBindingViewModel.Active(GlobalHotkeysEnabled, HotkeyBindings);

    private string _hotkeyStatus = "Global hotkeys are off.";
    public string HotkeyStatus { get => _hotkeyStatus; private set => Set(ref _hotkeyStatus, value); }

    /// <summary>App reports the result of registering the shortcuts.</summary>
    public void SetHotkeyProblems(IReadOnlyList<string> problems)
    {
        int n = ActiveHotkeys().Count;
        HotkeyStatus = !GlobalHotkeysEnabled ? "Global hotkeys are off."
            : problems.Count > 0 ? string.Join("\n", problems)
            : n == 0 ? "On, but no shortcut is set."
            : $"On: {n} shortcut{(n == 1 ? "" : "s")} active everywhere in Windows.";
    }

    /// <summary>Hotkey / tray: master volume up or down (dB), within the slider range.</summary>
    public void StepMaster(double deltaDb) => MasterDb = Math.Clamp(MasterDb + deltaDb, -60, 12);

    /// <summary>Tray: choose an upmixing mode.</summary>
    public void SelectUpmixKind(UpmixKind kind)
    {
        if (UpmixOptions.FirstOrDefault(o => o.Value == kind) is { } o) SelectedUpmix = o;
    }

    /// <summary>The profiles a hotkey cycles through: those for any output or for the output in use,
    /// in list order - applying them never needs a question.</summary>
    public IReadOnlyList<Profile> CyclableProfiles()
    {
        var current = _selectedOutput is { IsMissing: false } o ? o.Id : null;
        var avail = OutputDevices.Where(d => !d.IsMissing).Select(d => d.Id).ToList();
        return _profiles.Profiles.Where(p => ProfileStore.TargetOf(p, current, avail) is ProfileTarget.AnyOutput or ProfileTarget.SameOutput)
                                 .ToList();
    }

    /// <summary>The next / previous profile after <paramref name="active"/> (wraps around; null if none).</summary>
    public static Profile? NextProfile(IReadOnlyList<Profile> list, string? active, int step)
    {
        if (list.Count == 0) return null;
        int i = -1;
        for (int k = 0; k < list.Count; k++)
            if (string.Equals(list[k].Name, active, StringComparison.OrdinalIgnoreCase)) { i = k; break; }
        if (i < 0) return step >= 0 ? list[0] : list[^1];
        if (list.Count == 1) return null;   // already the only one
        int n = ((i + step) % list.Count + list.Count) % list.Count;
        return list[n];
    }

    /// <summary>Hotkey: apply the next / previous profile. Returns a line for the tray balloon.</summary>
    public async Task<string> CycleProfileAsync(int step)
    {
        if (!IsConnected) return "The engine is not running.";
        var next = NextProfile(CyclableProfiles(), _activeProfile, step);
        if (next is null) return "There is no other profile for this output.";
        return await ApplyProfileAsync(next, null) ? $"Profile: {next.Name}" : $"\"{next.Name}\" could not be applied.";
    }

    // ----- update check
    public ICommand CheckUpdatesCommand { get; }
    public ICommand OpenUpdatePageCommand { get; }
    /// <summary>A newer release was found by the start-up check (App shows a tray balloon).</summary>
    public event EventHandler<string>? UpdateFound;
    private string? _updateUrl;
    private string _updateStatus = $"This is LegacyAVR {UpdateChecker.CurrentVersion.ToString(3)}.";
    public string UpdateStatus { get => _updateStatus; private set => Set(ref _updateStatus, value); }
    private bool _updateAvailable;
    public bool UpdateAvailable { get => _updateAvailable; private set => Set(ref _updateAvailable, value); }
    public bool CheckUpdatesAtStartup
    {
        get => _settings.Settings.CheckUpdatesAtStartup;
        set
        {
            if (_settings.Settings.CheckUpdatesAtStartup == value) return;
            _settings.Settings.CheckUpdatesAtStartup = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    public async Task CheckForUpdatesAsync()
    {
        UpdateStatus = "Checking GitHub for a newer release...";
        var r = await UpdateChecker.CheckAsync();
        _updateUrl = r.Url;
        UpdateAvailable = r.UpdateAvailable;
        UpdateStatus = r.Message;
    }

    private async Task ConnectAndSyncAsync()
    {
        if (_launching) return;
        _launching = true;
        try
        {
            EngineStateText = "Starting engine...";
            var err = await EngineLauncher.EnsureRunningAsync(_client);
            if (err != null)
            {
                ErrorText = err;
                EngineStateText = "Engine not running";
                StatusBrush = ErrorBrush;
                return;
            }
            await LoadDevicesAsync();
            await LoadStateAsync();
            await RunStartupPolicyAsync();   // v1.4.0: default output + last profile, once per session
        }
        finally
        {
            _launching = false;
        }
    }

    // ----- engine controls
    private async Task ToggleAudioAsync()
    {
        var r = await _client.SendAsync(_isAudioStopped ? "START_AUDIO" : "STOP_AUDIO");
        if (!r.Ok) LastCommandError = r.Message;
    }

    private async Task ShutdownEngineAsync()
    {
        if (_isServiceMode)
        {
            MessageBox.Show("LegacyAVR is running as a Windows service, so the dashboard can't shut it down.\n\n" +
                            "Use \"Stop audio pipeline\" to release the output, or stop the \"LegacyAVR Encoder Engine\" service " +
                            "in Services (or run scripts\\install-service.ps1 -Uninstall).",
                            "LegacyAVR", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show("Shut down the AVREngine process?\n\nAudio stops until you press \"Start engine\". " +
                            "(To just pause audio and keep the engine ready, use \"Stop audio pipeline\" instead.)",
                            "LegacyAVR", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        _userShutdown = true;
        await _client.SendAsync("SHUTDOWN");
    }

    private async Task StartEngineAsync()
    {
        _userShutdown = false;
        _nextReconnect = DateTime.MinValue;
        await ConnectAndSyncAsync();
    }

    public async Task LoadDevicesAsync()
    {
        var r = await _client.SendAsync("LIST_DEVICES");
        if (!r.Ok) { LastCommandError = r.Message; return; }
        var all = new List<DeviceItem>();
        foreach (var line in r.Lines)
        {
            var f = line.Split('\t');
            if (f.Length < 8 || f[0] != "DEV") continue;
            all.Add(new DeviceItem
            {
                IsRender = f[1] == "render",
                Id = f[2],
                Name = f[3],
                IsDefault = f[4] == "1",
                Channels = int.TryParse(f[5], out var ch) ? ch : 0,
                SampleRate = int.TryParse(f[6], out var sr) ? sr : 0,
                IecCaps = uint.TryParse(f[7], out var caps) ? caps : 0,
            });
        }
        _rawDevices = all;
        RebuildDeviceLists();
    }

    /// <summary>
    /// Rebuilds both device lists from the last LIST_DEVICES answer. The output list marks
    /// LegacyAVR's default with "(Default)" and keeps a "(not connected)" entry for a saved
    /// output that is missing, so the box is never silently blank.
    /// </summary>
    private void RebuildDeviceLists()
    {
        var defId = _settings.Settings.DefaultOutputDeviceId;
        var inId = _selectedInput?.Id;
        // The engine's configured output wins (it is kept up to date by user selections, the
        // startup policy and GET_STATE); the current selection only fills in before the first state.
        var outId = !string.IsNullOrEmpty(_engineOutputId) ? _engineOutputId : _selectedOutput is { IsMissing: false } so ? so.Id : null;
        _syncing = true;
        try
        {
            InputDevices.Clear();
            OutputDevices.Clear();
            foreach (var d in _rawDevices.OrderBy(d => d.IsRender ? 0 : 1).ThenBy(d => d.Name)) InputDevices.Add(d);
            foreach (var d in _rawDevices.Where(d => d.IsRender).OrderBy(d => d.Name))
                OutputDevices.Add(d.With(string.Equals(d.Id, defId, StringComparison.OrdinalIgnoreCase)));

            var avail = OutputDevices.Select(d => new OutputInfo(d.Id, d.Name)).ToList();
            var od = StartupPolicy.ResolveOutput(outId, avail, null, null,
                                                 _settings.Settings.LastOutputDeviceId, _settings.Settings.LastOutputDeviceName);
            if (od.MissingId != null)
                OutputDevices.Insert(0, new DeviceItem
                {
                    Id = od.MissingId, Name = od.MissingName ?? "Saved output device", IsRender = true, IsMissing = true,
                    IsAppDefault = string.Equals(od.MissingId, defId, StringComparison.OrdinalIgnoreCase),
                });
            SetSelected(ref _selectedInput, InputDevices.FirstOrDefault(d => d.Id == inId), nameof(SelectedInputDevice));
            SetSelected(ref _selectedOutput, OutputDevices.FirstOrDefault(d => string.Equals(d.Id, outId, StringComparison.OrdinalIgnoreCase)),
                        nameof(SelectedOutputDevice));
            OutputNotice = !string.IsNullOrEmpty(od.Message) ? od.Message : _startupOutputNotice;
        }
        finally
        {
            _syncing = false;
        }
        UpdateCodecSupport();
        OnPropertyChanged(nameof(ShowDefaultOutputButton));
        OnPropertyChanged(nameof(DefaultOutputText));
        OnPropertyChanged(nameof(ProfilesTitle));
        if (_onlyThisOutput) RefreshProfiles(_selectedProfile?.Name);
    }

    /// <summary>Sets a selection without sending anything (the engine already has it).</summary>
    private void SetSelected(ref DeviceItem? field, DeviceItem? value, string name)
    {
        field = value;
        OnPropertyChanged(name);
    }

    public async Task LoadStateAsync()
    {
        var r = await _client.SendAsync("GET_STATE");
        if (!r.Ok) return;
        var kv = r.KeyValues();
        string S(string k, string def = "") => kv.TryGetValue(k, out var v) ? v : def;
        double D(string k, double def) => double.TryParse(S(k), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
        bool B(string k) => S(k) == "1";

        _syncing = true;
        try
        {
            var inId = S("input_device");
            SelectedInputDevice = inId == "default"
                ? InputDevices.FirstOrDefault(d => d.IsRender && d.IsDefault)
                : InputDevices.FirstOrDefault(d => d.Id == inId);
            _engineOutputId = S("output_device");   // shown by RebuildDeviceLists below, even if not connected

            var codec = Enum.TryParse<CodecKind>(S("codec"), true, out var c) ? c : CodecKind.AC3;
            SelectedCodec = CodecOptions.First(o => o.Value == codec);
            uint br = uint.TryParse(S("bitrate"), out var b) ? b : 0;
            SelectedBitrate = BitrateOptions.FirstOrDefault(o => o.Value == br) ?? BitrateOptions.FirstOrDefault();
            SelectedOutputMode = OutputModeOptions.First(o => o.Value == (S("output_mode") == "SHARED" ? OutputModeKind.Shared : OutputModeKind.Exclusive));
            SelectedUpmix = UpmixOptions.FirstOrDefault(o => ProfileStore.UpmixToken(o.Value) == S("upmix")) ?? UpmixOptions[2];
            SelectedBufferMs = (int)D("buffer_ms", 0);
            BassDb = D("bass_db", 0);
            MidDb = D("mid_db", FactoryDefaults.MidDb);
            TrebleDb = D("treble_db", FactoryDefaults.TrebleDb);
            UpmixLfe = S("upmix_lfe", FactoryDefaults.UpmixLfe ? "1" : "0") != "0";
            foreach (var d in SpeakerDelays) d.SetFromEngine(D($"delay{d.Index}_ms", FactoryDefaults.SpeakerDelayMs));
            // v1.8.0
            SubBassDb = D("sub_bass_db", FactoryDefaults.SubBassDb);
            SpeakerDelayEnabled = S("delay_enabled", FactoryDefaults.SpeakerDelayEnabled ? "1" : "0") == "1";
            UpmixHoldSeconds = D("upmix_hold_ms", FactoryDefaults.UpmixHoldSeconds * 1000) / 1000;
            LayoutResetMs = D("layout_reset_ms", FactoryDefaults.LayoutResetMs);
            SelectedChimeSound = ChimeSoundOptions.FirstOrDefault(o => o.Value == (int)D("chime_sound", FactoryDefaults.ChimeSound)) ?? ChimeSoundOptions[0];
            ChimeLevelDb = D("chime_level_db", FactoryDefaults.ChimeLevelDb);
            DedicatedSub = S("dedicated_sub", "1") != "0";
            SelectedLfeGen = LfeGenOptions.FirstOrDefault(o => ProfileStore.LfeGenToken(o.Value) == S("lfe_gen", "AUTO")) ?? LfeGenOptions[0];
            var gamingToken = S("gaming", ProfileStore.GamingToken(FactoryDefaults.Gaming));
            SelectedGaming = GamingOptions.FirstOrDefault(o => ProfileStore.GamingToken(o.Value) == gamingToken)
                             ?? GamingOptions.First(o => o.Value == FactoryDefaults.Gaming);
            GameLfeGen = S("game_lfe_gen", FactoryDefaults.GameLfeGen ? "1" : "0") == "1";
            LfeFold = S("lfe_fold", FactoryDefaults.LfeFold ? "1" : "0") == "1";
            ExpLfeGen = S("exp_lfe_gen", FactoryDefaults.ExpLfeGen ? "1" : "0") == "1";
            ExpLfeFold = S("exp_lfe_fold", FactoryDefaults.ExpLfeFold ? "1" : "0") == "1";
            LfeResetSeconds = D("lfe_reset_s", 10);
            NightMode = B("night_mode");
            StereoAs20 = B("stereo_as_20");
            MuteAll = B("mute_all");
            MasterDb = D("master_db", 0);
            CentreLevel = D("centre_level", FactoryDefaults.CentreLevel);
            CentreFloor = D("centre_floor", FactoryDefaults.CentreFloor);
            DialogBoost = D("dialog_boost", FactoryDefaults.DialogBoost);
            SurroundLevel = D("surround_level", FactoryDefaults.SurroundLevel);
            SurroundDelayMs = D("surround_delay_ms", FactoryDefaults.SurroundDelayMs);
            LfeCrossoverHz = D("lfe_crossover_hz", FactoryDefaults.LfeCrossoverHz);
            LfeLevelDb = D("lfe_level_db", FactoryDefaults.LfeLevelDb);
            foreach (var ch in Channels)
                ch.SetFromEngine(D($"gain{ch.Index}", 0), B($"mute{ch.Index}"));
            // v1.4.0 custom EQ
            EqEnabled = B("eq_enabled");
            foreach (var eq in EqChannels)
            {
                eq.SetEnabledFromEngine(S($"eq{eq.Index}_on", "1") != "0");
                foreach (var band in eq.Bands)
                    band.SetFromModel(EqModel.ParseBand(S($"eq{eq.Index}_b{band.Band}")) ?? EqModel.DefaultBand(eq.Index, band.Band));
            }
            IsServiceMode = B("service_mode");
            IsAudioStopped = S("audio_enabled", "1") == "0";
        }
        finally
        {
            _syncing = false;
        }
        RebuildDeviceLists();
    }

    /// <summary>v1.6.0: applies the input; the chime is armed only when the engine accepted it.</summary>
    private async Task ApplyInputDeviceAsync(DeviceItem device)
    {
        var r = await _client.SendAsync($"SET_INPUT_DEVICE {Proto.Quote(device.Id)}");
        if (r.Ok) _chime.InputChangeAccepted(DateTime.UtcNow);
        else
        {
            _chime.InputChangeFailed();
            LastCommandError = r.Message;
        }
    }

    /// <summary>v1.6.0: asks the engine for the chime; it says why when it cannot play it.</summary>
    private async Task PlayChimeAsync()
    {
        var r = await _client.SendAsync("PLAY_CHIME");
        if (!r.Ok) LastCommandError = "Chime not played: " + r.Message;
    }

    private void Send(string command)
    {
        _ = Task.Run(async () =>
        {
            var r = await _client.SendAsync(command);
            if (!r.Ok) Application.Current?.Dispatcher.BeginInvoke(() => LastCommandError = r.Message);
        });
    }

    // ===================================================================== profiles (v1.4.0)
    // One list replaces the presets and the device profiles of 1.0-1.3. A profile stores
    // everything (output device, encoder, processing, speakers, trims, mutes, bass, LFE, EQ);
    // profiles converted from old presets only store what the preset had.
    public event EventHandler? ProfilesChanged;
    public IReadOnlyList<Profile> AllProfiles => _profiles.Profiles;

    private string _newProfileName = string.Empty;
    public string NewProfileName { get => _newProfileName; set => Set(ref _newProfileName, value); }
    private string? _activeProfile;
    public string? ActiveProfileName { get => _activeProfile; private set => Set(ref _activeProfile, value); }
    private Profile? _selectedProfile;
    public Profile? SelectedProfile
    {
        get => _selectedProfile;
        set { if (Set(ref _selectedProfile, value)) OnPropertyChanged(nameof(SelectedProfileDetails)); }
    }
    private string _profileStatus = string.Empty;
    public string ProfileStatus { get => _profileStatus; private set => Set(ref _profileStatus, value); }

    private bool _onlyThisOutput;
    /// <summary>List only profiles made for the selected output (plus the "any output" ones).</summary>
    public bool OnlyThisOutputProfiles
    {
        get => _onlyThisOutput;
        set { if (Set(ref _onlyThisOutput, value)) RefreshProfiles(_selectedProfile?.Name); }
    }
    public string ProfilesTitle => _selectedOutput is { IsMissing: false } o
        ? $"New profiles are saved for {o.Name}."
        : "Pick the output device first - new profiles remember it.";

    public bool ApplyLastProfileAtStartup
    {
        get => _settings.Settings.ApplyLastProfileAtStartup;
        set { _settings.Settings.ApplyLastProfileAtStartup = value; _settings.Save(); OnPropertyChanged(); }
    }

    /// <summary>Description, device and what the profile stores - shown under the list.</summary>
    public string SelectedProfileDetails
    {
        get
        {
            if (_selectedProfile is not { } p) return string.Empty;
            var device = p.HasDevice ? $"Made for {p.DeviceName ?? p.DeviceId}." : "Works on any output.";
            var scope = p.IsComplete
                ? "Stores every setting, including speakers, trims, mutes and EQ."
                : "Partial (converted from an older preset): settings it does not store, such as speaker levels or EQ, are left as they are.";
            return string.Join(" ", new[] { p.Description, device, scope }.Where(s => !string.IsNullOrWhiteSpace(s)));
        }
    }

    private void RefreshProfiles(string? select = null)
    {
        var outId = _selectedOutput is { IsMissing: false } o ? o.Id : null;
        var list = _profiles.Profiles.Where(p => !_onlyThisOutput || !p.HasDevice ||
                                                 string.Equals(p.DeviceId, outId, StringComparison.OrdinalIgnoreCase));
        Profiles.Clear();
        foreach (var p in list) Profiles.Add(p);
        SelectedProfile = select is null ? null : Profiles.FirstOrDefault(p => string.Equals(p.Name, select, StringComparison.OrdinalIgnoreCase));
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A complete profile of the current settings (for the selected output).</summary>
    public Profile CaptureCurrent(string name, string? description = null)
    {
        var dev = _selectedOutput is { IsMissing: false } o ? o : null;
        return new Profile
        {
            Name = name, Description = description, DeviceId = dev?.Id, DeviceName = dev?.Name,
            Codec = _codec?.Value ?? CodecKind.AC3, Bitrate = _bitrate?.Value ?? 0, OutputMode = _outputMode?.Value ?? OutputModeKind.Exclusive,
            BufferMs = _bufferMs, Upmix = _upmix?.Value ?? UpmixKind.Upmix51, StereoAs20 = _stereoAs20, NightMode = _nightMode,
            LfeGen = _lfeGen?.Value ?? LfeGenKind.Auto, Gaming = _gaming?.Value ?? FactoryDefaults.Gaming, GameLfeGen = _gameLfeGen,
            LfeFold = this.LfeFold,
            LfeResetSeconds = _lfeResetSeconds, BassDb = _bassDb, CentreLevel = _centre, CentreFloor = _centreFloor,
            DialogBoost = _dialog, SurroundLevel = _surround, SurroundDelayMs = _delay, DedicatedSub = _dedicatedSub,
            LfeCrossoverHz = _lfeXover, LfeLevelDb = _lfeLevel, MasterDb = _masterDb,
            GainsDb = Channels.Select(c => c.GainDb).ToArray(), Mutes = Channels.Select(c => c.IsMuted).ToArray(),
            Eq = CurrentEq(),
            UpmixLfe = _upmixLfe, MidDb = _midDb, TrebleDb = _trebleDb,
            DelaysMs = SpeakerDelays.Select(d => d.DelayMs).ToArray(),
            SubBassDb = _subBassDb, DelaysEnabled = _speakerDelayEnabled,
            UpmixHoldMs = (int)Math.Round(_upmixHoldSeconds * 1000), LayoutResetMs = (int)_layoutResetMs,
        };
    }

    public EqSettings CurrentEq() => new(_eqEnabled, EqChannels.Select(c => c.ToModel()).ToArray());

    /// <summary>
    /// Applies a profile, asking what to do when it was made for another output:
    /// switch to that output (if connected), or apply it to the output selected now.
    /// </summary>
    private async Task ApplyProfileInteractiveAsync(Profile p)
    {
        var avail = OutputDevices.Where(d => !d.IsMissing).Select(d => d.Id).ToList();
        var current = _selectedOutput is { IsMissing: false } o ? o : null;
        string? switchTo = null;
        switch (ProfileStore.TargetOf(p, current?.Id, avail))
        {
            case ProfileTarget.OtherOutput:
            {
                var r = MessageBox.Show(
                    $"\"{p.Name}\" was made for {p.DeviceName}.\n\nYes: switch the output to {p.DeviceName} and apply it.\n" +
                    $"No: apply it to the current output ({current?.Name ?? "none selected"}).",
                    "LegacyAVR", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (r == MessageBoxResult.Cancel) return;
                if (r == MessageBoxResult.Yes) switchTo = p.DeviceId;
                break;
            }
            case ProfileTarget.OutputMissing:
                if (current is null)
                {
                    ProfileStatus = $"\"{p.Name}\" was made for {p.DeviceName}, which is not connected. Select an output first.";
                    return;
                }
                if (MessageBox.Show($"\"{p.Name}\" was made for {p.DeviceName}, which is not connected.\n\n" +
                                    $"Apply it to the current output ({current.Name}) instead?",
                                    "LegacyAVR", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                break;
        }
        await ApplyProfileAsync(p, switchTo);
    }

    /// <summary>Applies a profile without asking. Only settings that differ are sent, so the
    /// output is re-opened only when something that needs it actually changes.</summary>
    public async Task<bool> ApplyProfileAsync(Profile p, string? switchToDeviceId)
    {
        _applyingProfile = true;   // the footer save icon waits until the new state is loaded
        try { return await ApplyProfileCoreAsync(p, switchToDeviceId); }
        finally
        {
            _applyingProfile = false;
            UpdateProfileDirty();
        }
    }

    private async Task<bool> ApplyProfileCoreAsync(Profile p, string? switchToDeviceId)
    {
        var cmds = ProfileStore.ChangedCommands(p, CaptureCurrent("current"), switchToDeviceId);
        var err = await ProfileStore.SendAsync(_client, cmds);
        if (err != null)
        {
            LastCommandError = err;
            ProfileStatus = $"\"{p.Name}\" was not fully applied: {err}";
            return false;
        }
        ActiveProfileName = p.Name;
        _settings.Settings.LastProfile = p.Name;
        _settings.Save();
        _profileBaseline = null;   // re-taken after the state below is loaded
        var where = switchToDeviceId != null ? $" and switched the output to {p.DeviceName}"
                  : p.HasDevice && !string.Equals(p.DeviceId, _selectedOutput?.Id, StringComparison.OrdinalIgnoreCase)
                      ? $" to {_selectedOutput?.Name ?? "the current output"}" : string.Empty;
        ProfileStatus = cmds.Count == 0 ? $"\"{p.Name}\" is already in use - nothing changed." : $"Applied \"{p.Name}\"{where}.";
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
        if (switchToDeviceId != null) await LoadDevicesAsync();
        await LoadStateAsync();
        ResetProfileBaseline();
        return true;
    }

    /// <summary>Tray menu: apply by name, asking only when unavoidable.</summary>
    public Task ApplyProfileFromTrayAsync(Profile p) => ApplyProfileInteractiveAsync(p);

    private void OverwriteSelectedProfile()
    {
        if (SelectedProfile is not { } sel) return;
        var dev = _selectedOutput is { IsMissing: false } o ? o.Name : "no output";
        if (!Confirm($"Overwrite \"{sel.Name}\" with the current settings (output: {dev})?")) return;
        var updated = CaptureCurrent(sel.Name, sel.Description);
        _profiles.Upsert(updated);
        RefreshProfiles(updated.Name);
        ProfileStatus = $"Saved \"{updated.Name}\"";
        if (string.Equals(updated.Name, _activeProfile, StringComparison.OrdinalIgnoreCase)) ResetProfileBaseline();
        else UpdateProfileDirty();
    }

    private void SaveAsNewProfile()
    {
        var name = NewProfileName.Trim();
        if (name.Length == 0) return;
        if (_profiles.Find(name) is not null && !Confirm($"A profile called \"{name}\" already exists. Overwrite it?")) return;
        var p = CaptureCurrent(name);
        _profiles.Upsert(p);
        RefreshProfiles(p.Name);
        NewProfileName = string.Empty;
        ProfileStatus = p.HasDevice ? $"Saved \"{p.Name}\" for {p.DeviceName}" : $"Saved \"{p.Name}\"";
        AfterProfileSaved(p.Name);   // v1.5.0: the new profile becomes the active one
    }

    private void DeleteSelectedProfile()
    {
        if (SelectedProfile is not { } sel) return;
        if (!Confirm($"Delete profile \"{sel.Name}\"?\n\n(The five starting profiles can be brought back with \"Restore defaults\".)")) return;
        _profiles.Delete(sel.Name);
        if (string.Equals(_settings.Settings.LastProfile, sel.Name, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Settings.LastProfile = null;
            _settings.Save();
            ActiveProfileName = null;
            ResetProfileBaseline();
        }
        RefreshProfiles(null);
        ProfileStatus = $"Deleted \"{sel.Name}\"";
    }

    private void RestoreDefaultProfiles()
    {
        _profiles.RestoreDefaults();
        RefreshProfiles(SelectedProfile?.Name);
        ProfileStatus = "Starting profiles restored (your own profiles are kept).";
    }

    private void ImportProfiles()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "LegacyAVR profiles and presets (*.json)|*.json|All files (*.*)|*.*",
            Title = "Import profiles (also reads presets and device profiles from older versions)",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var r = _profiles.Import(dlg.FileName);
            RefreshProfiles(r.Names.FirstOrDefault());
            ProfileStatus = (r.Added == 1 ? "Imported 1 profile" : $"Imported {r.Added} profiles") +
                            (r.Renamed > 0 ? $" ({r.Renamed} renamed because the name was already used)." : ".") +
                            " A profile made on another PC can be applied to your current output.";
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not import profiles:\n" + ex.Message, "LegacyAVR", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportProfiles()
    {
        // The selected profile, or all of them when none is selected.
        var items = SelectedProfile is { } sel ? new List<Profile> { sel } : _profiles.Profiles.ToList();
        var file = SelectedProfile is { } s1 ? $"LegacyAVR-{string.Concat(s1.Name.Split(System.IO.Path.GetInvalidFileNameChars()))}.json" : "LegacyAVR-profiles.json";
        var dlg = new SaveFileDialog { Filter = "LegacyAVR profiles (*.json)|*.json", FileName = file, Title = "Export profiles" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            ProfileStore.Export(dlg.FileName, items);
            ProfileStatus = items.Count == 1 ? $"Exported \"{items[0].Name}\"" : $"Exported {items.Count} profiles";
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not export profiles:\n" + ex.Message, "LegacyAVR", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ===================================================================== startup (v1.4.0)
    /// <summary>
    /// Once per dashboard session, after the first successful connection: select LegacyAVR's
    /// default output, then re-apply the last profile when that is enabled and possible.
    /// Problems (device not connected...) are reported, never solved by picking another device.
    /// </summary>
    private async Task RunStartupPolicyAsync()
    {
        if (_startupDone) return;
        _startupDone = true;
        var notes = new List<string>();
        if (!string.IsNullOrEmpty(ProfileStatus)) notes.Add(ProfileStatus);   // migration note

        var avail = _rawDevices.Where(d => d.IsRender).Select(d => new OutputInfo(d.Id, d.Name)).ToList();
        var od = StartupPolicy.ResolveOutput(_engineOutputId, avail, _settings.Settings.DefaultOutputDeviceId,
                                             _settings.Settings.DefaultOutputDeviceName,
                                             _settings.Settings.LastOutputDeviceId, _settings.Settings.LastOutputDeviceName);
        _startupOutputNotice = od.Message;
        if (!string.IsNullOrEmpty(od.Message)) OutputNotice = od.Message;
        if (od.SwitchToId != null)
        {
            var r = await _client.SendAsync($"SET_OUTPUT_DEVICE {Proto.Quote(od.SwitchToId)}");
            if (r.Ok) { _engineOutputId = od.SwitchToId; RebuildDeviceLists(); }
            else notes.Add("Could not select the default output: " + r.Message);
        }

        var pd = StartupPolicy.ResolveLastProfile(_settings.Settings.ApplyLastProfileAtStartup, _settings.Settings.LastProfile,
                                                  _profiles, _engineOutputId, avail.Select(a => a.Id));
        if (pd.Action == StartupPolicy.ProfileAction.Apply && pd.Profile != null)
        {
            if (await ApplyProfileAsync(pd.Profile, pd.SwitchToId)) notes.Clear();   // ApplyProfileAsync wrote its own status
        }
        else if (pd.Action == StartupPolicy.ProfileAction.Report)
        {
            notes.Add(pd.Message);
        }
        if (notes.Count > 0) ProfileStatus = string.Join(" ", notes);
        _profileBaseline ??= ProfileStore.Commands(CaptureCurrent("current"), null);
    }

    // ===================================================================== telemetry tick (UI thread, 30 Hz)
    private void OnTick()
    {
        if (!_reader.IsOpen && !_reader.TryOpen())
        {
            ShowDisconnected();
            return;
        }
        if (!_reader.TryRead(out var t) || _reader.IsStale)
        {
            if (_reader.IsStale) _reader.Close();
            ShowDisconnected();
            return;
        }

        IsConnected = true;
        IsEngineDown = false;
        var flags = (TelemetryFlags)t.Flags;
        var state = (EngineState)t.EngineState;
        IsAudioStopped = flags.HasFlag(TelemetryFlags.AudioStopped);
        EngineStateText = IsAudioStopped ? "Stopped (audio off)" : state switch
        {
            EngineState.Running => "Running",
            EngineState.Idle => "Idle - waiting for audio",
            EngineState.Starting => "Starting...",
            EngineState.Reconfiguring => "Reconfiguring...",
            EngineState.Error => "Error",
            _ => "Stopped",
        };
        StatusBrush = IsAudioStopped ? WarnBrush : state switch
        {
            EngineState.Running => GoodBrush,
            EngineState.Idle => IdleBrush,
            EngineState.Error => ErrorBrush,
            _ => WarnBrush,
        };

        InputFormat = t.InputDescriptionText;
        InputDetail = t.InSampleRate == 0 ? "" :
            $"{t.InputDeviceText}  |  endpoint {t.InChannels}ch {t.InBitsPerSample}-bit {t.InSampleRate / 1000.0:0.#} kHz";
        OutputFormat = t.OutputDescriptionText;
        OutputDetail = IsAudioStopped ? "Output device released" :
            t.OutputDeviceText + ((OutputModeKind)t.OutMode == OutputModeKind.Exclusive ? "  |  WASAPI Exclusive" : "  |  WASAPI Shared");
        IsPassthrough = flags.HasFlag(TelemetryFlags.Passthrough);
        IsBitstreamBlocked = flags.HasFlag(TelemetryFlags.BitstreamBlocked);
        IsInputActive = flags.HasFlag(TelemetryFlags.InputActive);
        IsServiceMode = flags.HasFlag(TelemetryFlags.ServiceMode);
        SpeechAvailable = flags.HasFlag(TelemetryFlags.SpeechAvailable);
        ErrorText = t.LastErrorText;

        UpdateEffective(t);
        UpdateStats(t.CpuPercent, t.LatencyMs, state is EngineState.Running or EngineState.Idle && !IsAudioStopped);

        DspText = $"{t.DspLoadPercent:0.0} % of block";
        BufferText = $"in {t.CaptureBufferMs:0} ms / out {t.OutputBufferMs:0} ms";
        DriftText = $"{t.DriftPpm:+0;-0;0} ppm";
        CountersText = $"{t.Underruns} underruns  |  {t.Overruns} overruns  |  {t.InputDrops} drops";
        AnalysisText = $"L/R corr {t.Correlation:+0.00;-0.00}  |  dialogue {t.DialogActivity * 100:0}%  |  " +
                       $"night GR {t.NightGainReductionDb:0.0} dB  |  limiter {t.LimiterReductionDb:0.0} dB";

        if (_muteAll != flags.HasFlag(TelemetryFlags.MuteAll))
        {
            _syncing = true;
            MuteAll = flags.HasFlag(TelemetryFlags.MuteAll);
            _syncing = false;
        }

        UpdateV12(t, flags);

        // v1.6.0 activation chime (startup / successful input change), at most one at a time.
        bool healthy = !IsAudioStopped && state is EngineState.Running or EngineState.Idle;
        bool chimeReady = _startupDone && !_launching && !_applyingProfile;
        if (_chime.Tick(healthy, chimeReady, state == EngineState.Error, DateTime.UtcNow)) _ = PlayChimeAsync();

        unsafe
        {
            UpdateInputMeterNames(t.InChannelMask, t.InChannels);
            for (int i = 0; i < 8; i++)
            {
                InputMeters[i].PeakDb = t.InPeakDb[i];
                InputMeters[i].RmsDb = t.InRmsDb[i];
            }
            UpdateOutputMeterNames(t.EmitMask, t.EmitChannels);
            for (int i = 0; i < 8; i++)
            {
                OutputMeters[i].PeakDb = t.EmitPeakDb[i];
                OutputMeters[i].RmsDb = t.EmitRmsDb[i];
            }
            bool folded = t.HasFlag2(TelemetryFlags2.LfeFolded);
            for (int i = 0; i < 6; i++)
            {
                var ch = Channels[i];
                bool foldedLfe = folded && i == 3;   // folded into the fronts: show the source LFE level
                ch.PeakDb = foldedLfe ? t.LfeFoldPeakDb : t.OutPeakDb[i];
                ch.RmsDb = foldedLfe ? t.LfeFoldRmsDb : t.OutRmsDb[i];
                ch.IsActive = t.OutChannels != 2 || i < 2 || (TestSignalKind)t.TestSignal != TestSignalKind.Off;
                ch.IsTestTarget = t.TestChannel == i;
            }
        }
        Diagnostics.UpdateFromTelemetry(t);

        if (t.ConfigRevision != _lastConfigRevision)
        {
            _lastConfigRevision = t.ConfigRevision;
            if ((DateTime.UtcNow - _throttle.LastLocalChangeUtc).TotalSeconds > 1.5) _ = LoadStateAsync();
        }
    }

    private void UpdateEffective(in TelemetryBlock t)
    {
        var reqCodec = (CodecKind)t.RequestedCodec;
        var reqMode = (OutputModeKind)t.RequestedMode;
        string codecTxt = reqCodec switch
        {
            CodecKind.AC3 => "Dolby Digital",
            CodecKind.DTS => "DTS",
            CodecKind.EAC3 => "Dolby Digital Plus",
            _ => "PCM",
        };
        string rate = t.RequestedBitrate == 0 ? "" :
            t.RequestedBitrate % 1000 == 0 ? $" {t.RequestedBitrate / 1000} kbps" : $" {t.RequestedBitrate / 1000.0:0.##} kbps";
        RequestedText = $"{codecTxt}{rate}  |  {(reqMode == OutputModeKind.Exclusive ? "Exclusive" : "Shared")}";

        var status = (OutputStatusKind)t.OutputStatus;
        (EffectiveStatusText, EffectiveBrush) = status switch
        {
            OutputStatusKind.Match => ("AS REQUESTED", GoodBrush),
            OutputStatusKind.FallbackShared => ("FALLBACK", WarnBrush),
            OutputStatusKind.BitstreamPassthrough => ("PASSTHROUGH", InfoBrush),
            OutputStatusKind.StereoPcmDirect => ("LOSSLESS STEREO", InfoBrush),
            OutputStatusKind.StoppedByUser => ("STOPPED", IdleBrush),
            _ => ("ERROR", ErrorBrush),
        };
        EffectiveReason = t.EffectiveReasonText;
    }

    private void UpdateStats(float cpu, float latency, bool running)
    {
        if (running)
        {
            _statHistory.Enqueue((cpu, latency));
            _cpuSum += cpu;
            _latSum += latency;
            while (_statHistory.Count > StatWindow)
            {
                var (c, l) = _statHistory.Dequeue();
                _cpuSum -= c;
                _latSum -= l;
            }
        }
        if (_statHistory.Count == 0 || StatsMode == StatsDisplayMode.Off)
        {
            CpuText = "-";
            LatencyText = "-";
            return;
        }
        if (StatsMode == StatsDisplayMode.Live)
        {
            CpuText = $"{cpu:0.00} %";
            LatencyText = $"{latency:0} ms";
        }
        else
        {
            CpuText = $"{_cpuSum / _statHistory.Count:0.0} %";
            LatencyText = $"{_latSum / _statHistory.Count:0} ms";
        }
    }

    // ===================================================================== v1.2.0 telemetry
    private void UpdateV12(in TelemetryBlock t, TelemetryFlags flags)
    {
        bool running = !IsAudioStopped && (EngineState)t.EngineState is EngineState.Running or EngineState.Idle;
        // v1.6.0: the LFE counts only when the block had an LFE channel and did not fold it.
        bool lfeOut = !t.HasFlag2(TelemetryFlags2.NoLfeOutput) && !t.HasFlag2(TelemetryFlags2.LfeFolded);
        _lfeFoldedNow = t.HasFlag2(TelemetryFlags2.LfeFolded);
        ProcessingText = !running ? (IsAudioStopped ? "Audio pipeline stopped" : "-") : t.ProcessingTextValue;
        PcmSwitchText = running ? t.PcmSwitchTextValue : string.Empty;
        OutputIsPassthrough = running && t.EmitChannels == 0 && flags.HasFlag(TelemetryFlags.Passthrough);

        FreqRangeText = !running || !flags.HasFlag(TelemetryFlags.InputActive) || t.FreqLowHz <= 0 || t.FreqHighHz <= 0
            ? "Frequency range: -"
            : $"Frequency range (last ~7 s): {Hz(t.FreqLowHz)} - {Hz(t.FreqHighHz)}";

        bool gaming = t.HasFlag2(TelemetryFlags2.GamingActive);
        if (_gamingActive != gaming)
        {
            _gamingActive = gaming;
            OnPropertyChanged(nameof(IsGeneralLfeGenEnabled));
            OnPropertyChanged(nameof(LfeOverrideText));
        }
        var game = t.GameNameText;

        // LFE status indicator + output layout in the subwoofer switch label
        var lfe = (LfeStatusKind)t.LfeStatus;
        LfeStatusText = running ? t.LfeStatusTextValue : "-";
        LfeStatusBrush = !running ? IdleBrush : lfe switch
        {
            LfeStatusKind.Source => GoodBrush,
            // v1.7.0: LFE "on" states in the accent red of the sliders and tabs (was blue).
            LfeStatusKind.Generated or LfeStatusKind.Upmixed or LfeStatusKind.Folded => AccentBrush,
            LfeStatusKind.Inhibited or LfeStatusKind.Dropped => WarnBrush,
            _ => IdleBrush,
        };
        var layout = running ? OutputLayout(t.EmitMask, t.EmitChannels, lfeOut) : string.Empty;
        if (running && t.EmitChannels == 0 && flags.HasFlag(TelemetryFlags.Passthrough)) layout = "passthrough";
        if (layout != _outputLayout)
        {
            _outputLayout = layout;
            OnPropertyChanged(nameof(SubToggleText));
        }
        GameStatusText = (GamingKind)t.GamingMode switch
        {
            GamingKind.Off => "Game mode off: stereo games are upmixed / switched like any other source.",
            GamingKind.On => "Game mode always on: stereo is never upmixed and the output format is kept.",
            _ => gaming
                ? $"Game detected{(string.IsNullOrEmpty(game) ? "" : ": " + game)} - stereo is kept as is, no format switching."
                : "No full-screen game in the foreground.",
        };

        if (running)
        {
            LatencyBreakdown =
                $"Windows mixer + loopback   {t.LatCaptureMs,5:0.0} ms\n" +
                $"Capture queue              {t.LatCaptureQueueMs,5:0.0} ms\n" +
                $"Resampler                  {t.LatResamplerMs,5:0.0} ms\n" +
                $"1536-sample frame (avg)    {t.LatAssemblyMs,5:0.0} ms\n" +
                $"Output queue (avg)         {t.LatOutputQueueMs,5:0.0} ms\n" +
                $"Encoder look-ahead         {t.LatEncoderMs,5:0.0} ms\n" +
                $"WASAPI buffer              {t.LatDeviceBufferMs,5:0.0} ms\n" +
                $"Driver / stream            {t.LatDeviceStreamMs,5:0.0} ms\n" +
                $"Total (before the AVR)     {t.LatencyMs,5:0.0} ms";
            bool auto = t.HasFlag2(TelemetryFlags2.BufferAuto);
            MarginText = $"In use: {t.LatMarginMs:0.0} ms margin ({(auto ? "automatic" : "your setting")}; lowest safe here " +
                         $"{t.LatFloorMs:0.0} ms = {t.LatCapturePacketMs:0} ms capture packet + half the {t.LatRenderPeriodMs:0.#} ms " +
                         $"output period + 2 ms).  Expected total now: about {t.LatencyMs:0} ms before the AVR.";
            MarginWarning = MarginWarningText(auto, t.LatMarginMs, t.LatFloorMs);
        }
        else
        {
            LatencyBreakdown = "Latency details appear while audio is running.";
            MarginText = string.Empty;
            MarginWarning = string.Empty;
        }

        // v1.4.0 custom EQ headroom (shown in the EQ dialog and the Bass card)
        float headroom = running ? t.EqHeadroomDb : 0f;
        if (Math.Abs(headroom - _eqHeadroomDb) > 0.05f)
        {
            _eqHeadroomDb = headroom;
            OnPropertyChanged(nameof(EqStatusText));
            OnPropertyChanged(nameof(EqHeadroomText));
        }

        if (_dedicatedSub != t.HasFlag2(TelemetryFlags2.DedicatedSub) && (DateTime.UtcNow - _subChangedUtc).TotalSeconds > 1.5)
        {
            _syncing = true;
            DedicatedSub = t.HasFlag2(TelemetryFlags2.DedicatedSub);
            _syncing = false;
        }
    }

    private static readonly string[] OutNames71 = { "FL", "FR", "C", "LFE", "BL", "BR", "SL", "SR" };

    private void UpdateOutputMeterNames(uint mask, uint channels)
    {
        if (mask == _lastEmitMask && channels == _lastEmitChannels && _lfeFoldedNow == _lastFoldedForNames) return;
        _lastFoldedForNames = _lfeFoldedNow;
        _lastEmitMask = mask;
        _lastEmitChannels = channels;
        var names = new List<string>();
        for (int bit = 0; bit < SpeakerNames.Length && names.Count < (int)channels; bit++)
            if ((mask & (1u << bit)) != 0) names.Add(SpeakerNames[bit]);
        OutputMeters.Clear();
        for (int i = 0; i < 8; i++)
        {
            // Silent slots: the LFE without a subwoofer, and the back pair of a 7.1 device (the bus is 5.1).
            var n = i < names.Count ? names[i] : i < channels ? OutNames71[i] : "-";
            bool silent = (_lfeFoldedNow && n == "LFE") || (channels == 8 && n is "BL" or "BR");
            OutputMeters.Add(new InputMeterViewModel(n) { IsPresent = i < channels && !silent });
        }
    }

    // ===================================================================== game detection (Auto)
    private void OnGameTick()
    {
        UpdateProfileDirty();   // v1.5.0: footer save icon (once a second is plenty)
        if (!IsConnected || _gaming?.Value != GamingKind.Auto)
        {
            if (_gameReported && IsConnected) ReportGame(false, string.Empty);
            return;
        }
        var (isGame, name) = GameDetector.Probe();
        // Heartbeat while a game is in front (the engine forgets it after 6 s), one "0" when it leaves.
        if (isGame && (!_gameReported || (DateTime.UtcNow - _lastGameBeat).TotalSeconds >= 2)) ReportGame(true, name);
        else if (!isGame && _gameReported) ReportGame(false, string.Empty);
    }

    private void ReportGame(bool on, string name)
    {
        _gameReported = on;
        _lastGameBeat = DateTime.UtcNow;
        Send(on ? $"GAME_DETECTED 1 {Proto.Quote(name)}" : "GAME_DETECTED 0");
    }

    private void UpdateInputMeterNames(uint mask, int channels)
    {
        if (mask == _lastInMask) return;
        _lastInMask = mask;
        var names = new List<string>();
        for (int bit = 0; bit < SpeakerNames.Length && names.Count < channels; bit++)
            if ((mask & (1u << bit)) != 0) names.Add(SpeakerNames[bit]);
        InputMeters.Clear();
        for (int i = 0; i < 8; i++)
            InputMeters.Add(new InputMeterViewModel(i < names.Count ? names[i] : i < channels ? $"Ch{i + 1}" : "-")
            { IsPresent = i < channels });
    }

    private void ShowDisconnected()
    {
        IsConnected = false;
        IsEngineDown = true;
        EngineStateText = _userShutdown ? "Engine shut down" : "Engine not running";
        StatusBrush = _userShutdown ? IdleBrush : ErrorBrush;
        InputFormat = "-";
        OutputFormat = _userShutdown ? "Engine shut down - press Start engine" : "-";
        RequestedText = "-";
        EffectiveStatusText = "OFF";
        EffectiveBrush = IdleBrush;
        EffectiveReason = string.Empty;
        CpuText = "-";
        LatencyText = "-";
        _statHistory.Clear();
        _cpuSum = _latSum = 0;
        foreach (var c in Channels) { c.PeakDb = -96; c.RmsDb = -96; }
        if (!_userShutdown && DateTime.UtcNow > _nextReconnect)
        {
            _nextReconnect = DateTime.UtcNow.AddSeconds(5);
            _ = ConnectAndSyncAsync();
        }
    }

    // ===================================================================== helpers
    private static Brush Frozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    // ===================================================================== log folder (v1.5.0)
    /// <summary>Folder of AVREngine.log: %ProgramData%\LegacyAVR for the service, else %LOCALAPPDATA%\LegacyAVR.</summary>
    public string LogFolder => Environment.ExpandEnvironmentVariables(
        _reader.IsServiceMapping || _isServiceMode ? @"%ProgramData%\LegacyAVR" : @"%LOCALAPPDATA%\LegacyAVR");
    public string LogFilePath => Path.Combine(LogFolder, "AVREngine.log");

    /// <summary>Opens the log folder with AVREngine.log selected. A missing folder or a failure to
    /// open Explorer is reported (message box + footer), never swallowed.</summary>
    public bool OpenLogFolder()
    {
        var folder = LogFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            ReportError($"The log folder does not exist yet:\n{folder}\n\nIt is created when AVREngine starts for the first time. " +
                        "Start the engine (or check that it is installed next to LegacyAVR.UI.exe) and try again.");
            return false;
        }
        try
        {
            var log = Path.Combine(folder, "AVREngine.log");
            var psi = File.Exists(log)
                ? new ProcessStartInfo("explorer.exe", $"/select,\"{log}\"") { UseShellExecute = false }
                : new ProcessStartInfo(folder) { UseShellExecute = true };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            ReportError($"Could not open the log folder ({folder}):\n{ex.Message}");
            return false;
        }
    }

    private void ReportError(string message)
    {
        LastCommandError = message.Replace('\n', ' ').Replace("  ", " ");
        ShowError(message);
    }

    // ===================================================================== emergency reset (v1.5.0)
    private void RequestEmergency(bool reopen)
    {
        var q = reopen
            ? "Emergency reset: close LegacyAVR, force-stop every LegacyAVR engine process (AVREngine) and start LegacyAVR again?\n\n" +
              "Use this when the engine or the dashboard stops responding. Audio stops for a few seconds. Your settings are kept."
            : "Close LegacyAVR and force-stop every LegacyAVR engine process (AVREngine), without restarting?\n\n" +
              "Audio stops until you start LegacyAVR again. Your settings are kept.";
        if (_isServiceMode)
            q += "\n\nThe engine runs as a Windows service: stopping it needs administrator rights. If it cannot be stopped " +
                 "you are told, and it keeps running.";
        if (!Confirm(q)) return;
        _userShutdown = true;   // no auto-relaunch from this instance while it closes
        EmergencyRequested?.Invoke(this, reopen);
    }

    // ===================================================================== profile quick save (v1.5.0)
    private List<string>? _profileBaseline;   // settings when the last profile was applied / saved (no profile active)
    private bool _applyingProfile;
    private bool _isProfileDirty;
    /// <summary>The settings differ from the active profile (or, with none, from when they were last applied or saved).</summary>
    public bool IsProfileDirty { get => _isProfileDirty; private set { if (Set(ref _isProfileDirty, value)) OnPropertyChanged(nameof(QuickSaveTooltip)); } }

    /// <summary>The active profile, if it belongs to the output selected now (or to any output).</summary>
    public Profile? ActiveProfileForOutput
    {
        get
        {
            if (string.IsNullOrEmpty(_activeProfile) || _profiles.Find(_activeProfile) is not { } p) return null;
            var outId = _selectedOutput is { IsMissing: false } o ? o.Id : null;
            return !p.HasDevice || string.Equals(p.DeviceId, outId, StringComparison.OrdinalIgnoreCase) ? p : null;
        }
    }

    public string QuickSaveTooltip => ActiveProfileForOutput is { } p
        ? $"Save the changes to \"{p.Name}\" (overwrites it)"
        : "Save the current settings as a new profile for this output";

    private void ResetProfileBaseline()
    {
        _profileBaseline = ProfileStore.Commands(CaptureCurrent("current"), null);
        UpdateProfileDirty();
    }

    /// <summary>Re-evaluated every second (cheap) and after profile operations.</summary>
    public void UpdateProfileDirty()
    {
        if (!_isConnected || !_startupDone || _launching || _applyingProfile) { IsProfileDirty = false; return; }
        var current = CaptureCurrent("current");
        IsProfileDirty = ActiveProfileForOutput is { } p
            ? ProfileStore.ChangedCommands(p, current, null).Count > 0
            : _profileBaseline is { } b && !ProfileStore.Commands(current, null).SequenceEqual(b);
        OnPropertyChanged(nameof(QuickSaveTooltip));
    }

    private void QuickSaveProfile()
    {
        if (ActiveProfileForOutput is { } active)
        {
            var updated = CaptureCurrent(active.Name, active.Description);
            _profiles.Upsert(updated);
            ProfileStatus = $"Saved \"{updated.Name}\"";
            AfterProfileSaved(updated.Name);
            return;
        }
        var outName = _selectedOutput is { IsMissing: false } o ? o.Name : null;
        var name = PromptForName(outName is null ? "Save as a new profile" : $"Save as a new profile for {outName}",
                                 outName is null ? "My profile" : $"{outName} - my settings")?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        if (_profiles.Find(name) is not null && !Confirm($"A profile called \"{name}\" already exists. Overwrite it?")) return;
        var p = CaptureCurrent(name);
        _profiles.Upsert(p);
        ProfileStatus = p.HasDevice ? $"Saved \"{p.Name}\" for {p.DeviceName}" : $"Saved \"{p.Name}\"";
        AfterProfileSaved(p.Name);
    }

    private void AfterProfileSaved(string name)
    {
        ActiveProfileName = name;
        _settings.Settings.LastProfile = name;
        _settings.Save();
        RefreshProfiles(name);
        ResetProfileBaseline();
    }

    private void Shell(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { LastCommandError = $"Could not open {target}: {ex.Message}"; }
    }

    private void SetAutostart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null) { LastCommandError = "Could not change \"Start with Windows\": the Run key is not accessible."; return; }
            if (enable) key.SetValue("LegacyAVR", $"\"{Environment.ProcessPath}\" --minimized");
            else key.DeleteValue("LegacyAVR", throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            LastCommandError = $"Could not change \"Start with Windows\": {ex.Message}";
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _gameTimer.Stop();
    }
}
