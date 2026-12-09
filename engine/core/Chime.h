// LegacyAVR - activation chime (v1.6.0; v1.8.0: several sounds, adjustable level, every speaker).
//
// Short, gentle, original synthesised cues (bells and a beep), each about 0.3 - 1.2 s. They are
// built once in prepare() (not real-time) and played from tables, so mixing is allocation-free.
// v1.8.0: the cue is added to every speaker the output carries (the LFE only with a dedicated
// subwoofer - the caller decides which planes), at a level chosen in Engine Settings, after the
// processing and before the safety limiter. It reaches only the configured output, never the
// capture input (the host refuses an input that is the output endpoint).
#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace avr {

// v1.8.0 cue choices (Engine Settings > Activation sound). Stored as an index - append only.
enum class ChimeSound : uint32_t {
    TwoNote = 0,    // the v1.6 chime: A5 then E6
    SoftBell = 1,   // one soft bell note
    Rising = 2,     // three quick rising notes
    Beep = 3,       // short 1 kHz beep
    LowTwoNote = 4, // the two-note chime an octave lower (A4 then E5)
    Count = 5,
};
[[nodiscard]] const char* chimeSoundName(ChimeSound s) noexcept;
[[nodiscard]] inline ChimeSound clampChimeSound(uint32_t v) noexcept {
    return v < uint32_t(ChimeSound::Count) ? ChimeSound(v) : ChimeSound::TwoNote;
}

class ActivationChime {
public:
    static constexpr float kPeak = 0.063f;        // v1.6 level, ~ -24 dBFS per speaker (the default)
    static constexpr double kLengthSec = 0.9;     // length of the two-note chime
    static constexpr double kMaxLengthSec = 1.2;  // longest cue

    // Builds every waveform at `sampleRate`, each normalised to a peak of 1.0 (allocates -
    // call from configure()).
    void prepare(double sampleRate);
    // Starts `sound` from the beginning (an unknown index plays the two-note chime).
    void trigger(ChimeSound sound = ChimeSound::TwoNote) noexcept;
    void stop() noexcept { active_ = false; pos_ = 0; }
    [[nodiscard]] bool active() const noexcept { return active_; }
    [[nodiscard]] ChimeSound sound() const noexcept { return sound_; }
    // The table of `s` (normalised to 1.0).
    [[nodiscard]] size_t length(ChimeSound s = ChimeSound::TwoNote) const noexcept;
    [[nodiscard]] float sample(size_t i, ChimeSound s = ChimeSound::TwoNote) const noexcept;

    // Adds the next `frames` samples x `gain` into each non-null plane of `planes`. Real-time safe.
    void mix(float* const* planes, size_t planeCount, size_t frames, float gain) noexcept;

private:
    std::array<std::vector<float>, size_t(ChimeSound::Count)> tables_{};
    ChimeSound sound_ = ChimeSound::TwoNote;
    size_t pos_ = 0;
    bool active_ = false;
};

} // namespace avr
