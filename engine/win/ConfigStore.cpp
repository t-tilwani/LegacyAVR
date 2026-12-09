#include "ConfigStore.h"

#include "WinUtil.h"

#include "../core/Chime.h"
#include "../core/LiveParams.h"
#include "../core/Version.h"
#include "../ipc/ControlProtocol.h"

#include <shlobj.h>

#include <algorithm>
#include <format>
#include <fstream>
#include <map>

#pragma comment(lib, "shell32.lib")

namespace avr::win {

std::filesystem::path defaultDataDir(bool serviceMode) {
    PWSTR p = nullptr;
    std::filesystem::path dir;
    if (SUCCEEDED(SHGetKnownFolderPath(serviceMode ? FOLDERID_ProgramData : FOLDERID_LocalAppData, 0, nullptr, &p)))
        dir = std::filesystem::path(p) / L"LegacyAVR";
    CoTaskMemFree(p);
    if (dir.empty()) dir = std::filesystem::temp_directory_path() / L"LegacyAVR";
    std::error_code ec;
    std::filesystem::create_directories(dir, ec);
    return dir;
}

bool loadConfig(const std::filesystem::path& file, EngineConfig& cfg) {
    std::ifstream in(file);
    if (!in) return false;
    std::map<std::string, std::string> kv;
    std::string line;
    while (std::getline(in, line)) {
        if (line.empty() || line[0] == '#') continue;
        const auto eq = line.find('=');
        if (eq == std::string::npos) continue;
        kv[line.substr(0, eq)] = line.substr(eq + 1);
    }
    auto f = [&](const char* k, float& v) { if (auto it = kv.find(k); it != kv.end()) if (auto x = ipc::parseFloat(it->second)) v = *x; };
    auto b = [&](const char* k, bool& v) { if (auto it = kv.find(k); it != kv.end()) if (auto x = ipc::parseBool(it->second)) v = *x; };

    if (auto it = kv.find("input_device"); it != kv.end()) cfg.inputDeviceId = toWide(it->second);
    if (auto it = kv.find("output_device"); it != kv.end()) cfg.outputDeviceId = toWide(it->second);
    if (auto it = kv.find("codec"); it != kv.end()) if (auto c = ipc::parseCodec(it->second)) cfg.codec = *c;
    if (auto it = kv.find("bitrate"); it != kv.end()) if (auto v = ipc::parseInt(it->second)) cfg.bitrate = uint32_t(*v);
    if (auto it = kv.find("output_mode"); it != kv.end()) if (auto m = ipc::parseOutputMode(it->second)) cfg.outputMode = *m;
    if (auto it = kv.find("buffer_ms"); it != kv.end()) if (auto v = ipc::parseInt(it->second)) cfg.bufferMs = uint32_t(*v);
    if (auto it = kv.find("upmix"); it != kv.end()) if (auto m = ipc::parseUpmixMode(it->second)) cfg.upmix = *m;
    b("stereo_as_20", cfg.stereoAs20);
    b("night_mode", cfg.nightMode);
    f("master_db", cfg.masterDb);
    for (size_t c = 0; c < kBusChannels; ++c) {
        f(std::format("gain{}", c).c_str(), cfg.gainDb[c]);
        bool m = cfg.mute[c];
        b(std::format("mute{}", c).c_str(), m);
        cfg.mute[c] = m;
    }
    f("centre_level", cfg.centreLevel);
    f("centre_floor", cfg.centreFloor);
    f("dialog_boost", cfg.dialogBoost);
    f("surround_level", cfg.surroundLevel);
    f("surround_delay_ms", cfg.surroundDelayMs);
    f("lfe_crossover_hz", cfg.lfeCrossoverHz);
    f("lfe_level_db", cfg.lfeLevelDb);
    f("bass_db", cfg.bassDb);
    f("mid_db", cfg.midDb);          // v1.7.0 (absent in older files = 0 dB)
    f("treble_db", cfg.trebleDb);
    b("upmix_lfe", cfg.upmixLfe);    // v1.7.0 (absent = on, the earlier behaviour)
    for (size_t c = 0; c < kBusChannels; ++c) {
        f(std::format("delay{}_ms", c).c_str(), cfg.delayMs[c]);
        cfg.delayMs[c] = std::clamp(cfg.delayMs[c], 0.0f, kDelayMaxMs);
    }
    // v1.8.0
    f("sub_bass_db", cfg.subBassDb);
    cfg.subBassDb = std::clamp(cfg.subBassDb, kBassMinDb, kBassMaxDb);
    if (kv.contains("delay_enabled")) {
        b("delay_enabled", cfg.delayEnabled);
    } else {
        // A 1.7 file has no switch: keep delays the user already set working.
        cfg.delayEnabled = std::any_of(cfg.delayMs.begin(), cfg.delayMs.end(), [](float v) { return v > 0.0f; });
    }
    auto ms = [&](const char* k, uint32_t& v) {
        if (auto it = kv.find(k); it != kv.end())
            if (auto x = ipc::parseInt(it->second); x && *x >= 0) v = uint32_t(std::min<long long>(*x, kHoldMaxMs));
    };
    ms("upmix_hold_ms", cfg.upmixHoldMs);
    ms("layout_reset_ms", cfg.layoutResetMs);
    if (auto it = kv.find("chime_sound"); it != kv.end())
        if (auto x = ipc::parseInt(it->second); x && *x >= 0) cfg.chimeSound = uint32_t(clampChimeSound(uint32_t(std::min<long long>(*x, 255))));
    f("chime_level_db", cfg.chimeLevelDb);
    cfg.chimeLevelDb = (cfg.chimeLevelDb == cfg.chimeLevelDb) ? std::clamp(cfg.chimeLevelDb, kChimeLevelMinDb, kChimeLevelMaxDb)
                                                              : kChimeLevelDefaultDb;
    cfg.expDd71 = false;   // groundwork only: never loaded as on
    cfg.midDb = std::clamp(cfg.midDb, kBassMinDb, kBassMaxDb);
    cfg.trebleDb = std::clamp(cfg.trebleDb, kBassMinDb, kBassMaxDb);
    b("dedicated_sub", cfg.dedicatedSub);
    if (auto it = kv.find("lfe_gen"); it != kv.end()) if (auto m = ipc::parseLfeGenMode(it->second)) cfg.lfeGen = *m;
    // A file from before v1.2 / v1.3 has no gaming / game_lfe_gen key: keep the defaults of the
    // version that wrote it, not the v1.5.0 new-install defaults.
    if (!kv.contains("gaming")) cfg.gaming = kLegacyGamingDefault;
    if (!kv.contains("game_lfe_gen")) cfg.gameLfeGen = kLegacyGameLfeGenDefault;
    if (auto it = kv.find("gaming"); it != kv.end()) if (auto m = ipc::parseGamingMode(it->second)) cfg.gaming = *m;
    b("game_lfe_gen", cfg.gameLfeGen);
    b("lfe_fold", cfg.lfeFold);
    // v1.6.0: experimental gates are honoured only by the version that saved them, so they are
    // off for new installs AND after every upgrade (or downgrade). Absent (any file before 1.6.0)
    // = off. The LFE settings they guard (lfe_gen, lfe_fold, game_lfe_gen) are never changed.
    cfg.expLfeGen = cfg.expLfeFold = false;
    if (auto it = kv.find("exp_gates_version"); it != kv.end() && it->second == kVersionString) {
        b("exp_lfe_gen", cfg.expLfeGen);
        b("exp_lfe_fold", cfg.expLfeFold);
    }
    f("lfe_reset_s", cfg.lfeResetSeconds);
    cfg.lfeResetSeconds = clampLfeResetSeconds(cfg.lfeResetSeconds);   // older files may hold up to 600
    b("eq_enabled", cfg.eq.enabled);
    for (size_t c = 0; c < kBusChannels; ++c) {
        bool on = cfg.eq.channelOn[c];
        b(std::format("eq{}_on", c).c_str(), on);
        cfg.eq.channelOn[c] = on;
        for (size_t band = 0; band < kEqBands; ++band)
            if (auto it = kv.find(std::format("eq{}_b{}", c, band)); it != kv.end())
                if (auto v = ipc::parseEqBand(it->second)) cfg.eq.bands[c][band] = eqClampBand(c, band, *v);
    }
    if (cfg.bufferMs != 0) cfg.bufferMs = std::clamp<uint32_t>(cfg.bufferMs, 1, 200);   // v1.7.0: was 5..200
    return true;
}

bool saveConfig(const std::filesystem::path& file, const EngineConfig& cfg) {
    const auto tmp = std::filesystem::path(file).concat(L".tmp");
    {
        std::ofstream out(tmp, std::ios::trunc);
        if (!out) return false;
        out << "# LegacyAVR engine configuration (written by AVREngine)\n";
        out << "input_device=" << toUtf8(cfg.inputDeviceId) << '\n';
        out << "output_device=" << toUtf8(cfg.outputDeviceId) << '\n';
        out << "codec=" << ipc::codecToken(cfg.codec) << '\n';
        out << "bitrate=" << cfg.bitrate << '\n';
        out << "output_mode=" << ipc::outputModeToken(cfg.outputMode) << '\n';
        out << "buffer_ms=" << cfg.bufferMs << '\n';
        out << "upmix=" << ipc::upmixToken(cfg.upmix) << '\n';
        out << "stereo_as_20=" << (cfg.stereoAs20 ? 1 : 0) << '\n';
        out << "night_mode=" << (cfg.nightMode ? 1 : 0) << '\n';
        out << "master_db=" << cfg.masterDb << '\n';
        for (size_t c = 0; c < kBusChannels; ++c) {
            out << "gain" << c << '=' << cfg.gainDb[c] << '\n';
            out << "mute" << c << '=' << (cfg.mute[c] ? 1 : 0) << '\n';
        }
        out << "centre_level=" << cfg.centreLevel << '\n';
        out << "centre_floor=" << cfg.centreFloor << '\n';
        out << "dialog_boost=" << cfg.dialogBoost << '\n';
        out << "surround_level=" << cfg.surroundLevel << '\n';
        out << "surround_delay_ms=" << cfg.surroundDelayMs << '\n';
        out << "lfe_crossover_hz=" << cfg.lfeCrossoverHz << '\n';
        out << "lfe_level_db=" << cfg.lfeLevelDb << '\n';
        out << "bass_db=" << cfg.bassDb << '\n';
        out << "mid_db=" << cfg.midDb << '\n';
        out << "treble_db=" << cfg.trebleDb << '\n';
        out << "upmix_lfe=" << (cfg.upmixLfe ? 1 : 0) << '\n';
        for (size_t c = 0; c < kBusChannels; ++c) out << "delay" << c << "_ms=" << cfg.delayMs[c] << '\n';
        out << "sub_bass_db=" << cfg.subBassDb << '\n';
        out << "delay_enabled=" << (cfg.delayEnabled ? 1 : 0) << '\n';
        out << "upmix_hold_ms=" << cfg.upmixHoldMs << '\n';
        out << "layout_reset_ms=" << cfg.layoutResetMs << '\n';
        out << "chime_sound=" << cfg.chimeSound << '\n';
        out << "chime_level_db=" << cfg.chimeLevelDb << '\n';
        out << "dedicated_sub=" << (cfg.dedicatedSub ? 1 : 0) << '\n';
        out << "lfe_gen=" << ipc::lfeGenToken(cfg.lfeGen) << '\n';
        out << "gaming=" << ipc::gamingToken(cfg.gaming) << '\n';
        out << "game_lfe_gen=" << (cfg.gameLfeGen ? 1 : 0) << '\n';
        out << "lfe_fold=" << (cfg.lfeFold ? 1 : 0) << '\n';
        out << "exp_gates_version=" << kVersionString << '\n';
        out << "exp_lfe_gen=" << (cfg.expLfeGen ? 1 : 0) << '\n';
        out << "exp_lfe_fold=" << (cfg.expLfeFold ? 1 : 0) << '\n';
        out << "lfe_reset_s=" << cfg.lfeResetSeconds << '\n';
        out << "eq_enabled=" << (cfg.eq.enabled ? 1 : 0) << '\n';
        for (size_t c = 0; c < kBusChannels; ++c) {
            out << "eq" << c << "_on=" << (cfg.eq.channelOn[c] ? 1 : 0) << '\n';
            for (size_t band = 0; band < kEqBands; ++band)
                out << "eq" << c << "_b" << band << '=' << ipc::eqBandToken(cfg.eq.bands[c][band]) << '\n';
        }
        if (!out) return false;
    }
    std::error_code ec;
    std::filesystem::rename(tmp, file, ec);   // atomic replace on NTFS
    return !ec;
}

} // namespace avr::win
