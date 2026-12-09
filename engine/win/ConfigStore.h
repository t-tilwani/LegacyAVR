// LegacyAVR - persistent engine configuration (simple key=value file).
//   per-user engine : %LOCALAPPDATA%\LegacyAVR\engine.cfg
//   service         : %ProgramData%\LegacyAVR\engine.cfg
#pragma once

#include "../core/ChannelEq.h"
#include "../core/Types.h"

#include <array>
#include <filesystem>
#include <string>

namespace avr::win {

struct EngineConfig {
    std::wstring inputDeviceId;    // empty = default render endpoint (loopback)
    std::wstring outputDeviceId;   // empty = default render endpoint
    Codec codec = Codec::AC3;
    uint32_t bitrate = 640000;
    OutputMode outputMode = OutputMode::Exclusive;
    uint32_t bufferMs = 0;          // output safety margin, 0 = automatic (lowest safe) - v1.2.0
                                    // v1.7.0: 1..200 ms; below the safe floor is honoured (may crackle)
    UpmixMode upmix = UpmixMode::Upmix51;
    bool stereoAs20 = true;
    bool nightMode = false;
    float masterDb = 0.0f;
    std::array<float, kBusChannels> gainDb{};
    std::array<bool, kBusChannels> mute{};
    // v1.7.0 new-install defaults (a saved file keeps its own values - every key is written):
    // centre 0.40 (was 0.85), dialogue 0.50 (0.6), surround delay 0 ms (12), LFE level 0 dB (-10).
    float centreLevel = 0.40f;
    float centreFloor = 0.30f;
    float dialogBoost = 0.50f;
    float surroundLevel = 0.8f;
    float surroundDelayMs = 0.0f;
    float lfeCrossoverHz = 120.0f;  // v1.8.0 new-install default (was 80); a saved file keeps its value
    float lfeLevelDb = 0.0f;
    // v1.2.0
    float bassDb = 0.0f;
    bool dedicatedSub = true;       // "Dedicated subwoofer": false = no subwoofer
    LfeGenMode lfeGen = LfeGenMode::Auto;
    GamingMode gaming = GamingMode::Off;   // v1.5.0 default for new installs (was Auto); saved files keep theirs
    // v1.3.0
    bool gameLfeGen = true;         // Game Mode's own LFE generation toggle (v1.5.0 default on; was off)
    float lfeResetSeconds = 10.0f;  // native-LFE latch: silence needed before Auto generation may resume
                                    // (v1.4.0: whole seconds 1..300, default 10)
    // v1.4.0
    EqConfig eq = eqDefaultConfig();   // custom per-channel EQ (master off, every band flat)
    // v1.5.0: no subwoofer - fold the source's own LFE into the front speakers (true) or not.
    // v1.6.0: only honoured while expLfeFold is on; false now passes the LFE through (1.5
    // discarded it). An output without an LFE channel (PCM 2.0) always folds.
    bool lfeFold = true;
    // v1.6.0 experimental gates: off for new installs AND after every upgrade - the file stamps
    // them with the version that saved them (exp_gates_version) and any other version loads them
    // as off. The settings they guard (lfeGen, gameLfeGen, lfeFold) are loaded and saved
    // unchanged but not honoured while off.
    bool expLfeGen = false;
    bool expLfeFold = false;
    // v1.7.0
    bool upmixLfe = true;           // the Dynamic 3.1 / 5.1 upmix creates an LFE (with a subwoofer)
    float midDb = 0.0f;             // tone controls next to bassDb (replaced by Custom EQ)
    float trebleDb = 0.0f;
    std::array<float, kBusChannels> delayMs{};   // per-speaker delay, 0..30 ms
    // v1.8.0
    float subBassDb = 0.0f;         // sub bass bell (40 Hz), replaced by Custom EQ like bassDb
    bool delayEnabled = false;      // Speaker delay switch. A 1.7 file (no key) with a delay set loads as on.
    uint32_t upmixHoldMs = 1500;    // upmix delay after the last surround sound, 0..10000 (was fixed 1.5 s)
    uint32_t layoutResetMs = 0;     // reported layout resets after this much silence, 0..10000
    uint32_t chimeSound = 0;        // ChimeSound index
    float chimeLevelDb = -24.0f;    // chime peak per speaker, -48..-6 dBFS
    // v1.8.0 groundwork for 7.1 Dolby Digital Plus (not available yet - see docs/DD71-PLAN.md).
    // Nothing reads or writes it from the dashboard; it is always loaded as off.
    bool expDd71 = false;
};

// Defaults a file written by an older version implies for keys it does not contain (v1.5.0
// changed these defaults for new installs only; an existing configuration keeps behaving as before).
inline constexpr GamingMode kLegacyGamingDefault = GamingMode::Auto;
inline constexpr bool kLegacyGameLfeGenDefault = false;

std::filesystem::path defaultDataDir(bool serviceMode);
bool loadConfig(const std::filesystem::path& file, EngineConfig& cfg);
bool saveConfig(const std::filesystem::path& file, const EngineConfig& cfg);

} // namespace avr::win
