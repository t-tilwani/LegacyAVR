// LegacyAVR - per-speaker delay / time alignment (v1.7.0).
//
// One delay line per bus channel, 0 .. kDelayMaxMs (30 ms, about 10 m of path difference) in
// whole samples at 48 kHz. A change of delay is cross-faded over one block (old tap -> new
// tap), so moving a slider never clicks. Delay 0 is a bypass for that channel.
//
// Real-time safe: the buffers are allocated in prepare(); process() only reads and writes them.
#pragma once

#include "Types.h"

#include <array>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace avr {

class SpeakerDelay {
public:
    static constexpr size_t kBufferFrames = 4096;   // power of two > 30 ms (1440) + one block (1536)

    // Allocates the delay lines and clears them (not real-time).
    void prepare();
    // Empties the delay lines (current delays are kept).
    void clear() noexcept;
    // Delay in ms -> whole samples, clamped to 0 .. kDelayMaxMs.
    [[nodiscard]] static uint32_t toSamples(float ms) noexcept;
    // Processes one block in place. `delayMs[c]` is the wanted delay of channel c; a change is
    // cross-faded over this block.
    void process(float* const* bus, size_t frames, const std::array<float, kBusChannels>& delayMs) noexcept;
    [[nodiscard]] uint32_t currentSamples(size_t channel) const noexcept { return current_[channel]; }

private:
    std::array<std::vector<float>, kBusChannels> line_{};
    std::array<uint32_t, kBusChannels> current_{};
    std::array<size_t, kBusChannels> write_{};
};

} // namespace avr
