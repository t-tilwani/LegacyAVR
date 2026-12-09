// LegacyAVR - AC-3 / E-AC-3 sync-frame header reader (v1.8.0 groundwork for 7.1 Dolby Digital Plus).
//
// NOT used by the audio path yet. 7.1 Dolby Digital Plus (see docs/DD71-PLAN.md) is an AC-3 or
// E-AC-3 "independent" 5.1 frame followed by an E-AC-3 "dependent" frame that carries the extra
// channels; the dependent frame's channel map says which speakers it replaces or adds. This reader
// decodes just enough of each header to check such a stream: sync word, stream type, substream,
// frame size, sample rate, blocks, channel mode, LFE and the channel map. It never writes.
//
// References: ATSC A/52 (AC-3 BSI, Table 5.18 frame sizes; E-AC-3 Annex E, Table E2.5 chanmap).
#pragma once

#include <cstddef>
#include <cstdint>
#include <optional>

namespace avr {

enum class Ac3StreamType : uint8_t {
    Ac3 = 0xFF,          // plain AC-3 frame (bsid <= 10)
    Independent = 0,     // E-AC-3 strmtyp 0
    Dependent = 1,       // E-AC-3 strmtyp 1 (needs the independent frame before it)
    Converted = 2,       // E-AC-3 strmtyp 2 (converted from AC-3)
    Reserved = 3,
};

struct Ac3FrameInfo {
    bool eac3 = false;                 // bsid 11..16
    uint8_t bsid = 0;
    Ac3StreamType type = Ac3StreamType::Ac3;
    uint8_t substreamId = 0;           // E-AC-3 only
    size_t frameBytes = 0;             // whole sync frame incl. sync word and CRC
    uint32_t sampleRate = 0;           // 48000 / 44100 / 32000 (half rates for E-AC-3 fscod2)
    uint8_t blocks = 6;                // audio blocks of 256 samples (AC-3 always 6)
    uint8_t acmod = 0;                 // channel mode (A/52 Table 5.8)
    bool lfeOn = false;
    bool hasChanmap = false;           // dependent E-AC-3 frames only
    uint16_t chanmap = 0;              // A/52 Table E2.5, MSB = bit 0 (Left)

    [[nodiscard]] uint32_t samples() const noexcept { return uint32_t(blocks) * 256u; }
    // Full-bandwidth channels of acmod (+1 with LFE).
    [[nodiscard]] int channels() const noexcept;
};

// Reads the header of the sync frame at `data` (needs at least 16 bytes, or the full frame
// when `available` is smaller than that). nullopt when it is not a valid AC-3 / E-AC-3 header.
[[nodiscard]] std::optional<Ac3FrameInfo> readAc3FrameHeader(const uint8_t* data, size_t available) noexcept;

// AC-3 frame size in bytes for a frmsizecod (0..37) and fscod (0 = 48 kHz, 1 = 44.1, 2 = 32);
// 0 when invalid.
[[nodiscard]] size_t ac3FrameBytes(uint8_t fscod, uint8_t frmsizecod) noexcept;

// Channel-map bits (A/52 Table E2.5). Bit 0 is the MSB of the 16-bit field.
namespace chanmap {
inline constexpr uint16_t bit(int n) noexcept { return uint16_t(0x8000u >> n); }
inline constexpr uint16_t L = bit(0), C = bit(1), R = bit(2), Ls = bit(3), Rs = bit(4),
                          LcRc = bit(5), LrsRrs = bit(6), Cs = bit(7), Ts = bit(8), LsdRsd = bit(9),
                          LwRw = bit(10), VhlVhr = bit(11), Vhc = bit(12), LtsRts = bit(13), Lfe2 = bit(14);
// The usual 7.1 dependent substream (as on Blu-ray, and in HellGauss' md71): its four channels are
// Ls Rs (side, replacing the core surrounds) and Lrs Rrs (back). = 0x1A00.
inline constexpr uint16_t k71SideAndBack = Ls | Rs | LrsRrs;
static_assert(k71SideAndBack == 0x1A00);
} // namespace chanmap

} // namespace avr
