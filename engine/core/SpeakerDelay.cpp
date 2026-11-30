#include "SpeakerDelay.h"

#include "LiveParams.h"

#include <algorithm>
#include <cmath>

namespace avr {

void SpeakerDelay::prepare() {
    for (auto& l : line_) l.assign(kBufferFrames, 0.0f);
    current_.fill(0);
    write_.fill(0);
}

void SpeakerDelay::clear() noexcept {
    for (auto& l : line_) std::fill(l.begin(), l.end(), 0.0f);
}

uint32_t SpeakerDelay::toSamples(float ms) noexcept {
    if (!(ms > 0.0f)) return 0;   // also NaN
    const float c = std::min(ms, kDelayMaxMs);
    return uint32_t(std::lround(double(c) * double(kBusRate) / 1000.0));
}

void SpeakerDelay::process(float* const* bus, size_t frames, const std::array<float, kBusChannels>& delayMs) noexcept {
    constexpr size_t mask = kBufferFrames - 1;
    for (size_t c = 0; c < kBusChannels; ++c) {
        auto& line = line_[c];
        if (line.size() != kBufferFrames) continue;   // not prepared
        const uint32_t target = toSamples(delayMs[c]);
        const uint32_t from = current_[c];
        float* x = bus[c];
        size_t w = write_[c];
        if (target == 0 && from == 0) {
            // Bypass, but keep the line filled so a later delay starts from real audio.
            for (size_t i = 0; i < frames; ++i) { line[w] = x[i]; w = (w + 1) & mask; }
        } else if (target == from) {
            for (size_t i = 0; i < frames; ++i) {
                line[w] = x[i];
                x[i] = line[(w - target) & mask];
                w = (w + 1) & mask;
            }
        } else {
            // Cross-fade from the old tap to the new one across the block.
            const float step = frames ? 1.0f / float(frames) : 1.0f;
            float a = 0.0f;
            for (size_t i = 0; i < frames; ++i) {
                line[w] = x[i];
                a += step;
                x[i] = (1.0f - a) * line[(w - from) & mask] + a * line[(w - target) & mask];
                w = (w + 1) & mask;
            }
            current_[c] = target;
        }
        write_[c] = w;
    }
}

} // namespace avr
