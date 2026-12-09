using LegacyAVR.UI.Interop;

namespace LegacyAVR.UI.Services;

/// <summary>
/// v1.4.0: factory defaults of every adjustable value, in one place. They match the
/// engine's own defaults (engine/core/LiveParams.h, engine/win/ConfigStore.h); the slider
/// reset buttons and new profiles use them.
/// </summary>
public static class FactoryDefaults
{
    public const double MasterDb = 0.0;
    public const double GainDb = 0.0;
    public const double BassDb = 0.0;
    // v1.7.0 new-install / reset defaults: centre steering 40 % (was 85 %), dialogue boost 50 %
    // (60 %), surround delay 0 ms (12 ms), LFE level 0 dB (-10 dB). An existing engine.cfg keeps its values.
    public const double CentreLevel = 0.40;
    public const double CentreFloor = 0.30;
    public const double DialogBoost = 0.50;
    public const double SurroundLevel = 0.8;
    public const double SurroundDelayMs = 0.0;
    public const double LfeCrossoverHz = 120.0;  // v1.8.0 (was 80): the range a regular LFE channel carries
    public const double LfeLevelDb = 0.0;
    // v1.7.0
    public const bool UpmixLfe = true;          // the Dynamic upmix creates an LFE (with a subwoofer)
    public const double MidDb = 0.0;
    public const double TrebleDb = 0.0;
    public const double SpeakerDelayMs = 0.0;
    public const double SpeakerDelayMaxMs = 30.0;
    public const bool GlobalHotkeys = false;    // off unless the user switches them on
    public const bool CheckUpdatesAtStartup = false;
    // v1.8.0
    public const double SubBassDb = 0.0;
    public const bool SpeakerDelayEnabled = false;   // Speaker delay switch (a 1.7 setup with delays set keeps it on)
    public const double UpmixHoldSeconds = 1.5;      // upmix delay after the last surround sound (was fixed)
    public const double UpmixHoldMaxSeconds = 10.0;
    public const double LayoutResetMs = 0.0;         // reported layout resets once all channels are silent
    public const double LayoutResetMaxMs = 10000.0;
    public const int ChimeSound = 0;                 // engine/core/Chime.h ChimeSound
    public const double ChimeLevelDb = -24.0;        // peak per speaker (the 1.6 / 1.7 level)
    public const double ChimeLevelMinDb = -48.0;
    public const double ChimeLevelMaxDb = -6.0;

    // v1.5.0 defaults for new installs and resets (an existing engine.cfg keeps its own values):
    // Game Mode off, "LFE generation while gaming" on, and - without a subwoofer - the source's
    // LFE folded into the front speakers so nothing is lost.
    public const GamingKind Gaming = GamingKind.Off;
    public const bool GameLfeGen = true;
    public const bool LfeFold = true;
    // v1.6.0: LFE generation and the optional LFE fold are experimental - their gates are off for
    // new installs and after every upgrade (the saved settings they guard are kept, not honoured).
    public const bool ExpLfeGen = false;
    public const bool ExpLfeFold = false;
    /// <summary>v1.6.0: activation chime on by default.</summary>
    public const bool ActivationChime = true;

    // Native-LFE "resume after silence": whole seconds from 1 to 300, 10 recommended.
    public const double LfeResetSeconds = 10.0;
    public const double LfeResetMinSeconds = 1.0;
    public const double LfeResetMaxSeconds = 300.0;

    /// <summary>Whole seconds in 1..300 (non-finite values give the default).</summary>
    public static double ClampLfeReset(double s) =>
        double.IsFinite(s) ? System.Math.Clamp(System.Math.Round(s), LfeResetMinSeconds, LfeResetMaxSeconds) : LfeResetSeconds;
}
