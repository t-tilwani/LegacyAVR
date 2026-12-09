#include "Eac3Frame.h"

namespace avr {

namespace {
// MSB-first bit reader over a byte buffer; reading past the end returns zero bits and sets `bad`.
struct Bits {
    const uint8_t* p;
    size_t bytes;
    size_t pos = 0;
    bool bad = false;
    uint32_t get(int n) noexcept {
        uint32_t v = 0;
        for (int i = 0; i < n; ++i) {
            const size_t byte = pos >> 3;
            uint32_t b = 0;
            if (byte < bytes) b = (p[byte] >> (7 - (pos & 7))) & 1u;
            else bad = true;
            v = (v << 1) | b;
            ++pos;
        }
        return v;
    }
};

constexpr uint16_t kAc3Kbps[19] = {32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640};
constexpr uint32_t kRates[3] = {48000, 44100, 32000};
} // namespace

int Ac3FrameInfo::channels() const noexcept {
    static constexpr int full[8] = {2, 1, 2, 3, 3, 4, 4, 5};   // acmod 0 = 1+1 (dual mono)
    return full[acmod & 7] + (lfeOn ? 1 : 0);
}

size_t ac3FrameBytes(uint8_t fscod, uint8_t frmsizecod) noexcept {
    if (fscod > 2 || frmsizecod > 37) return 0;
    const uint32_t kbps = kAc3Kbps[frmsizecod / 2];
    uint32_t words = 0;
    switch (fscod) {
        case 0: words = kbps * 2; break;                                        // 48 kHz
        case 1: words = kbps * 1000u * 1536u / 44100u / 16u + (frmsizecod & 1); break;   // 44.1 kHz
        case 2: words = kbps * 3; break;                                        // 32 kHz
    }
    return size_t(words) * 2;
}

std::optional<Ac3FrameInfo> readAc3FrameHeader(const uint8_t* data, size_t available) noexcept {
    if (!data || available < 6 || data[0] != 0x0B || data[1] != 0x77) return std::nullopt;
    Ac3FrameInfo info;
    info.bsid = uint8_t(data[5] >> 3);
    Bits r{data, available};
    r.get(16);   // sync word
    if (info.bsid <= 10) {
        // AC-3: crc1(16) fscod(2) frmsizecod(6) bsid(5) bsmod(3) acmod(3) [cmixlev][surmixlev][dsurmod] lfeon(1)
        r.get(16);
        const uint8_t fscod = uint8_t(r.get(2));
        const uint8_t frmsizecod = uint8_t(r.get(6));
        info.frameBytes = ac3FrameBytes(fscod, frmsizecod);
        if (info.frameBytes == 0) return std::nullopt;
        info.sampleRate = kRates[fscod] >> (info.bsid > 8 ? info.bsid - 8 : 0);   // bsid 9 / 10: half / quarter rate
        r.get(5);
        r.get(3);
        info.acmod = uint8_t(r.get(3));
        if ((info.acmod & 1) && info.acmod != 1) r.get(2);   // cmixlev
        if (info.acmod & 4) r.get(2);                         // surmixlev
        if (info.acmod == 2) r.get(2);                        // dsurmod
        info.lfeOn = r.get(1) != 0;
        info.type = Ac3StreamType::Ac3;
        if (r.bad) return std::nullopt;
        return info;
    }
    if (info.bsid > 16) return std::nullopt;
    // E-AC-3: strmtyp(2) substreamid(3) frmsiz(11) fscod(2) [fscod2(2) | numblkscod(2)] acmod(3) lfeon(1)
    //         bsid(5) dialnorm(5) compre(1)[compr(8)] [acmod==0: dialnorm2(5) compr2e(1)[compr2(8)]]
    //         [strmtyp==1: chanmape(1)[chanmap(16)]]
    info.eac3 = true;
    info.type = Ac3StreamType(r.get(2));
    info.substreamId = uint8_t(r.get(3));
    info.frameBytes = (size_t(r.get(11)) + 1) * 2;
    const uint8_t fscod = uint8_t(r.get(2));
    if (fscod == 3) {
        const uint8_t fscod2 = uint8_t(r.get(2));
        if (fscod2 == 3) return std::nullopt;
        info.sampleRate = kRates[fscod2] / 2;
        info.blocks = 6;
    } else {
        info.sampleRate = kRates[fscod];
        static constexpr uint8_t blk[4] = {1, 2, 3, 6};
        info.blocks = blk[r.get(2)];
    }
    info.acmod = uint8_t(r.get(3));
    info.lfeOn = r.get(1) != 0;
    r.get(5);                      // bsid (already read)
    r.get(5);                      // dialnorm
    if (r.get(1)) r.get(8);        // compre / compr
    if (info.acmod == 0) {
        r.get(5);                  // dialnorm2
        if (r.get(1)) r.get(8);    // compr2e / compr2
    }
    if (info.type == Ac3StreamType::Dependent && r.get(1)) {
        info.hasChanmap = true;
        info.chanmap = uint16_t(r.get(16));
    }
    if (r.bad || info.type == Ac3StreamType::Reserved) return std::nullopt;
    return info;
}

} // namespace avr
