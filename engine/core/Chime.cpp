#include "Chime.h"

#include <algorithm>
#include <cmath>
#include <numbers>

namespace avr {

namespace {
struct Partial { double ratio, weight, decaySec; };
struct Note { double hz, startSec, weight, decaySec; };

// Sum of decaying sine notes (4 ms attack), normalised to a peak of 1.0, with the last 50 ms
// faded to exact silence so the end never clicks.
std::vector<float> synth(double sampleRate, double lengthSec, const Note* notes, size_t noteCount,
                         const Partial* partials, size_t partialCount, double attackSec = 0.004) {
    const size_t n = size_t(lengthSec * sampleRate);
    std::vector<double> acc(n, 0.0);
    constexpr double twoPi = 2.0 * std::numbers::pi;
    for (size_t k = 0; k < noteCount; ++k) {
        const Note& note = notes[k];
        const size_t start = size_t(note.startSec * sampleRate);
        for (size_t i = start; i < n; ++i) {
            const double t = double(i - start) / sampleRate;
            const double env = (1.0 - std::exp(-t / attackSec)) * std::exp(-t / note.decaySec);
            double tone = std::sin(twoPi * note.hz * t);
            for (size_t p = 0; p < partialCount; ++p)
                tone += partials[p].weight * std::exp(-t / partials[p].decaySec) * std::sin(twoPi * partials[p].ratio * note.hz * t);
            acc[i] += note.weight * env * tone;
        }
    }
    double peak = 0.0;
    for (double v : acc) peak = std::max(peak, std::fabs(v));
    std::vector<float> out(n, 0.0f);
    const size_t fade = std::min(n, size_t(0.05 * sampleRate));
    for (size_t i = 0; i < n; ++i) {
        double v = peak > 0.0 ? acc[i] / peak : 0.0;
        if (fade > 0 && i + fade >= n) v *= double(n - 1 - i) / double(fade);
        out[i] = float(v);
    }
    return out;
}

// 1 kHz beep, 150 ms with 10 ms raised-cosine edges, in a 0.3 s table.
std::vector<float> beep(double sampleRate) {
    const size_t n = size_t(0.3 * sampleRate);
    const size_t on = size_t(0.15 * sampleRate);
    const size_t edge = size_t(0.01 * sampleRate);
    std::vector<float> out(n, 0.0f);
    for (size_t i = 0; i < on && i < n; ++i) {
        double g = 1.0;
        if (i < edge) g = 0.5 - 0.5 * std::cos(std::numbers::pi * double(i) / double(edge));
        else if (i + edge >= on) g = 0.5 - 0.5 * std::cos(std::numbers::pi * double(on - 1 - i) / double(edge));
        out[i] = float(g * std::sin(2.0 * std::numbers::pi * 1000.0 * double(i) / sampleRate));
    }
    return out;
}
} // namespace

const char* chimeSoundName(ChimeSound s) noexcept {
    switch (s) {
        case ChimeSound::TwoNote: return "Two-note chime";
        case ChimeSound::SoftBell: return "Soft bell";
        case ChimeSound::Rising: return "Rising three notes";
        case ChimeSound::Beep: return "Short beep";
        case ChimeSound::LowTwoNote: return "Low two-note chime";
        case ChimeSound::Count: break;
    }
    return "Two-note chime";
}

void ActivationChime::prepare(double sampleRate) {
    pos_ = 0;
    active_ = false;
    sound_ = ChimeSound::TwoNote;
    // Two soft bell tones a fifth apart, the second 110 ms after the first, with a quieter
    // octave partial that dies away faster: a rounded "ding-ding" rather than a beep (v1.6.0).
    static constexpr Partial octave[] = {{2.0, 0.25, 0.08}};
    static constexpr Note twoNote[] = {{880.0, 0.0, 0.55, 0.22}, {1318.51, 0.11, 0.45, 0.22}};
    static constexpr Note lowTwoNote[] = {{440.0, 0.0, 0.55, 0.30}, {659.26, 0.13, 0.45, 0.30}};
    // Bell: slightly inharmonic upper partials that fade quickly.
    static constexpr Partial bell[] = {{2.76, 0.30, 0.12}, {5.40, 0.12, 0.06}};
    static constexpr Note softBell[] = {{1046.5, 0.0, 1.0, 0.35}};
    static constexpr Note rising[] = {{659.26, 0.0, 0.40, 0.18}, {830.61, 0.10, 0.35, 0.18}, {987.77, 0.20, 0.35, 0.22}};
    tables_[size_t(ChimeSound::TwoNote)] = synth(sampleRate, kLengthSec, twoNote, 2, octave, 1);
    tables_[size_t(ChimeSound::SoftBell)] = synth(sampleRate, kMaxLengthSec, softBell, 1, bell, 2);
    tables_[size_t(ChimeSound::Rising)] = synth(sampleRate, 1.0, rising, 3, octave, 1);
    tables_[size_t(ChimeSound::Beep)] = beep(sampleRate);
    tables_[size_t(ChimeSound::LowTwoNote)] = synth(sampleRate, 1.0, lowTwoNote, 2, octave, 1);
}

void ActivationChime::trigger(ChimeSound sound) noexcept {
    sound_ = size_t(sound) < tables_.size() ? sound : ChimeSound::TwoNote;
    pos_ = 0;
    active_ = !tables_[size_t(sound_)].empty();
}

size_t ActivationChime::length(ChimeSound s) const noexcept {
    return size_t(s) < tables_.size() ? tables_[size_t(s)].size() : 0;
}

float ActivationChime::sample(size_t i, ChimeSound s) const noexcept {
    if (size_t(s) >= tables_.size()) return 0.0f;
    const auto& t = tables_[size_t(s)];
    return i < t.size() ? t[i] : 0.0f;
}

void ActivationChime::mix(float* const* planes, size_t planeCount, size_t frames, float gain) noexcept {
    if (!active_) return;
    const auto& t = tables_[size_t(sound_)];
    const size_t n = pos_ < t.size() ? std::min(frames, t.size() - pos_) : 0;
    for (size_t p = 0; p < planeCount; ++p) {
        float* x = planes[p];
        if (!x) continue;
        for (size_t i = 0; i < n; ++i) x[i] += gain * t[pos_ + i];
    }
    pos_ += n;
    if (pos_ >= t.size()) stop();
}

} // namespace avr
