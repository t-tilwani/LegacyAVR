#include "ProcessingCore.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstring>

namespace avr {

namespace {
constexpr float kActivityThreshold = 3.2e-4f;       // -70 dBFS
// v1.2.0: a non-front channel more than 50 dB below the louder front channel is treated
// as leakage (Windows/app mixing residue, dither), not as surround content. Before, any
// such residue above -70 dBFS made stereo look like multichannel, which silently blocked
// "Lossless PCM 2.0" and the stereo upmixer.
constexpr float kLeakRatio = 3.1623e-3f;            // -50 dB
constexpr uint64_t kIdleUs = 40'000;                // no capture data for 40 ms => keep-alive
constexpr uint64_t kLfeGenConfirmUs = 3'000'000;    // Auto LFE generation: confirmed 5.0 source
} // namespace

QueueSizing queueSizing(uint32_t bufferMs, uint32_t renderPeriodFrames, uint32_t capturePacketFrames) noexcept {
    QueueSizing q;
    const uint32_t guard = kBusRate / 1000 * 2;   // 2 ms scheduling guard
    q.floorFrames = capturePacketFrames + renderPeriodFrames / 2 + guard;
    // v1.7.0: a fixed margin is used as chosen, also below the floor (1..200 ms). Before 1.7
    // it was raised to the floor, which made anything under ~15 ms the same as Automatic.
    q.marginFrames = bufferMs == 0 ? q.floorFrames : bufferMs * (kBusRate / 1000);
    q.targetFrames = uint32_t(kBlockFrames) + q.marginFrames;
    return q;
}

bool ProcessingCore::configure(const CoreConfig& cfg, LiveParams& params,
                               SpscRing<float>& input, SpscRing<uint8_t>& output, std::string& error) {
    cfg_ = cfg;
    params_ = &params;
    in_ = &input;
    out_ = &output;

    if (cfg.inChannels == 0 || cfg.inChannels > 32) { error = "unsupported capture channel count"; return false; }
    if (cfg.inRate < 8000 || cfg.inRate > 384000) { error = "unsupported capture sample rate"; return false; }

    matrix_.configure(cfg.inChannels, cfg.inMask);

    UpmixSettings us;
    upmixer_.configure(us);
    upmixer_.reset();
    upmixRev_ = ~0u;
    bass_.reset();
    eq_.reset();                 // v1.4.0: targets are pulled from params on the first block
    eqRev_ = ~0u;
    lastTestActive_ = false;
    bass_.setGenerator(params.lfeCrossoverHz.load(), params.lfeLevelDb.load());

    night_.configure(CompressorSettings{});
    night_.reset();
    limiter_.configure(-0.3f, 120.0f);
    limiter_.reset();

    if (!resampler_.open(cfg.inRate, int(kBusChannels), kMaxInputChunk, error)) return false;

    encMain_.close();
    enc2_.close();
    enc3_.close();
    enc31_.close();
    enc5_.close();
    delay_.prepare();
    encIec_ = IecType::None;
    chime_.prepare(double(kBusRate));
    chimeSeen_ = params.chimeRequest.load();   // never replay a request from before this pipeline
    if (cfg.bitstream()) {
        const int mainCh = cfg.mainEncoderChannels();
        if (!encMain_.open(cfg.codec, cfg.bitrate, mainCh, error)) {
            // 5.0 not accepted by this encoder build: 5.1 with a silent LFE.
            if (mainCh == 6 || !encMain_.open(cfg.codec, cfg.bitrate, 6, error)) return false;
            error.clear();
        }
        if (!enc2_.open(cfg.codec, cfg.bitrate, 2, error)) return false;
        // v1.6.0: a 5.0 encoder for the stereo -> 5.0 upmix and the experimental fold, next to
        // the 5.1 one that passes a source LFE through. v1.7.0: also with a subwoofer, for the
        // upmix with its LFE switched off. Optional.
        if (encMain_.channels() == 6 && AudioEncoder::supportsChannels(cfg.codec, 5)) {
            std::string e5;
            if (!enc5_.open(cfg.codec, cfg.bitrate, 5, e5) || enc5_.iecType() != encMain_.iecType()) enc5_.close();
        }
        // v1.5.0: real 3.1 / 3.0 for the stereo -> 3.x upmix where the codec has the layout
        // (AC-3 / E-AC-3). DTS has none: the 3.x upmix then travels in the 5.x stream with
        // silent surrounds (and the dashboard says so). Optional - a failure keeps encMain_.
        // v1.7.0: 3.0 always, 3.1 with a subwoofer, so the upmix's LFE switches live.
        if (AudioEncoder::supportsChannels(cfg.codec, 3)) {
            std::string e3;
            if (!enc3_.open(cfg.codec, cfg.bitrate, 3, e3) || enc3_.iecType() != encMain_.iecType())
                enc3_.close();
        }
        if (cfg.dedicatedSub && AudioEncoder::supportsChannels(cfg.codec, 4)) {
            std::string e4;
            if (!enc31_.open(cfg.codec, cfg.bitrate, 4, e4) || enc31_.iecType() != encMain_.iecType())
                enc31_.close();
        }
        encIec_ = encMain_.iecType();
        outBytesPerFrame_ = iecBurstBytes(encIec_) / encMain_.codecFrameSamples();
        if (encIec_ == IecType::EAC3) outBytesPerFrame_ = iecBurstBytes(encIec_) / kBlockFrames;
    } else {
        if (cfg.pcmChannels != 2 && cfg.pcmChannels != 6 && cfg.pcmChannels != 8) {
            error = "PCM output supports 2, 6 or 8 channels";
            return false;
        }
        outBytesPerFrame_ = size_t(cfg.pcmChannels) * sizeof(float);
    }

    // --- buffers ------------------------------------------------------------------
    inScratch_.assign(kMaxInputChunk * cfg.inChannels, 0.0f);
    words_.assign(kMaxInputChunk * 2, 0);
    stagingCap_ = kBlockFrames + size_t(resampler_.maxOutput(int(kMaxInputChunk)));
    silence_.assign(kBlockFrames * kBusChannels, 0.0f);
    for (size_t c = 0; c < kBusChannels; ++c) {
        matrixBuf_[c].assign(kMaxInputChunk, 0.0f);
        stagingBuf_[c].assign(stagingCap_, 0.0f);
        matrixPtr_[c] = matrixBuf_[c].data();
        stagingPtr_[c] = stagingBuf_[c].data();
        silencePtr_[c] = silence_.data() + c * kBlockFrames;
    }
    burst_.assign(kIecMaxBurstBytes, 0);
    pcmOut_.assign(kBlockFrames * 8, 0.0f);
    stagingFrames_ = 0;
    frequencyRange.configure();

    // --- state --------------------------------------------------------------------
    gainLin_.fill(0.0f);   // fade in from silence on start
    lastActiveUs_.fill(0);
    lastInputUs_ = 0;
    contentStereo_ = true;
    detectEligible_ = cfg.inChannels >= 2 && (cfg.inRate == 48000 || cfg.inRate == 192000);
    detector_.reset();
    lastNight_ = false;
    primed_ = false;
    startUs_ = 0;
    lastMultiUs_ = 0;
    multiSinceUs_ = 0;
    lastSignalUs_ = 0;
    nowUs_ = 0;
    decisionMask_ = 0;
    latchedMask_ = 0;
    silentSinceUs_ = 0;
    blockBudgetUs_ = 1e6 * double(kBlockFrames) / double(kBusRate);

    sizing_ = queueSizing(cfg.bufferMs, cfg.renderPeriodFrames, cfg.capturePacketFrames);
    drift_.reset(double(sizing_.targetFrames));

    inputMeters.reset();
    outputMeters.reset();
    emitMeters.reset();
    lfeFoldMeter.reset();
    stats.blocks = 0;
    stats.outputOverruns = 0;
    stats.inputDrops = 0;
    stats.encoderErrors = 0;
    stats.silenceInserts = 0;
    stats.outputRequest = 0;
    stats.pcmSwitchStatus = 0;
    stats.pcmBlockMask = 0;
    stats.pcmHoldSeconds = 0.0f;
    stats.streamKind = static_cast<uint32_t>(StreamKind::None);
    stats.contentMask = 0;
    stats.inputActive = false;
    stats.passthrough = false;
    stats.bitstreamBlocked = false;
    stats.requestedIec = static_cast<uint16_t>(encIec_);
    stats.encoderChannels = cfg.bitstream() ? uint32_t(encMain_.channels()) : uint32_t(cfg.pcmChannels);
    stats.procState = static_cast<uint32_t>(ProcessingState::Idle);
    stats.lfeGenGain = 0.0f;
    stats.lfeStatus = static_cast<uint32_t>(LfeStatus::None);
    stats.lfeGameOverride = false;
    // Note: params.lfeInhibited / lastSoundUs are deliberately NOT reset here - the
    // native-LFE latch belongs to the playback session, not to one pipeline instance.
    stats.emitChannels = 0;
    stats.emitMask = 0;
    stats.lfeChannelOut = cfg.formatHasLfe();
    stats.lfeFolded = false;
    stats.lfeFoldOptional = false;
    stats.chimeActive = false;
    stats.postPushFill = float(sizing_.targetFrames);
    stats.driftPpm = 0.0f;
    return true;
}

double ProcessingCore::outputFillFrames() const noexcept {
    return out_ ? double(out_->size()) / double(outBytesPerFrame_) : 0.0;
}

double ProcessingCore::captureFillFrames() const noexcept {
    return in_ ? double(in_->size()) / double(cfg_.inChannels) : 0.0;
}

void ProcessingCore::refreshUpmixSettings() noexcept {
    const uint32_t rev = params_->upmixRevision.load(std::memory_order_acquire);
    if (rev == upmixRev_) return;
    upmixRev_ = rev;
    UpmixSettings s;
    s.centreLevel = params_->centreLevel.load(std::memory_order_relaxed);
    s.dialogBoost = params_->dialogBoost.load(std::memory_order_relaxed);
    s.surroundLevel = params_->surroundLevel.load(std::memory_order_relaxed);
    s.surroundDelayMs = params_->surroundDelayMs.load(std::memory_order_relaxed);
    s.lfeCrossoverHz = params_->lfeCrossoverHz.load(std::memory_order_relaxed);
    s.lfeLevelDb = params_->lfeLevelDb.load(std::memory_order_relaxed);
    s.centreFloor = params_->centreFloor.load(std::memory_order_relaxed);
    upmixer_.configure(s);   // coefficients only; filter state is kept (no click)
    bass_.setGenerator(s.lfeCrossoverHz, s.lfeLevelDb);
}

void ProcessingCore::updateContent(size_t frames, uint64_t nowUs) noexcept {
    const size_t ch = cfg_.inChannels;
    const size_t meterCh = std::min(ch, kMaxInChannels);
    std::array<float, kMaxInChannels> pk{};
    for (size_t i = 0; i < frames; ++i) {
        const float* f = inScratch_.data() + i * ch;
        for (size_t c = 0; c < meterCh; ++c) pk[c] = std::max(pk[c], std::fabs(f[c]));
    }
    float front = 0.0f;
    for (size_t c = 0; c < meterCh; ++c)
        if (matrix_.speakerOf(c) & kMaskStereo) front = std::max(front, pk[c]);
    const float leak = front * kLeakRatio;

    // v1.8.0: the hold after the last sound on a channel is the user's "upmix delay" (was a
    // fixed 1.5 s); a channel heard in this packet always counts, even with a 0 ms hold.
    const uint64_t holdUs =
        uint64_t(std::min(params_->upmixHoldMs.load(std::memory_order_relaxed), kHoldMaxMs)) * 1000u;
    uint32_t mask = 0, heard = 0;
    bool any = false;
    for (size_t c = 0; c < meterCh; ++c) {
        const uint32_t spk = matrix_.speakerOf(c);
        const bool isFront = (spk & kMaskStereo) != 0;
        if (pk[c] > kActivityThreshold) {
            any = true;
            if (isFront || pk[c] > leak) {
                lastActiveUs_[c] = nowUs;
                heard |= spk;
            }
        }
        if (lastActiveUs_[c] != 0 && nowUs - lastActiveUs_[c] < holdUs) mask |= spk;
    }
    mask |= heard;
    if (any) lastSignalUs_ = nowUs;

    // v1.8.0 steadier layout: keep every channel heard since audio started (a 5.0 source whose
    // LFE shows up later stays 5.1) until every channel has been silent for layoutResetMs.
    if (any) {
        silentSinceUs_ = 0;
    } else {
        if (silentSinceUs_ == 0) silentSinceUs_ = nowUs;
        const uint64_t resetUs =
            uint64_t(std::min(params_->layoutResetMs.load(std::memory_order_relaxed), kHoldMaxMs)) * 1000u;
        if (nowUs - silentSinceUs_ >= resetUs) latchedMask_ = 0;
    }
    latchedMask_ |= heard;
    decisionMask_ = mask;

    // v1.3.0 native-LFE latch. Uses the input's configured speaker mask (which capture
    // channel IS the LFE), not the active-content layout: a 5.1/7.1 source whose LFE is
    // merely quiet looks like "5.0" in the layout, and v1.2 Auto would generate an LFE for it.
    bool sound = false, nativeLfe = false;
    for (size_t c = 0; c < meterCh; ++c) {
        if (pk[c] > kSilenceThreshold) sound = true;
        if (matrix_.speakerOf(c) == SPK_LFE && pk[c] > kNativeLfeThreshold) nativeLfe = true;
    }
    if (sound) params_->lastSoundUs.store(nowUs, std::memory_order_relaxed);
    if (nativeLfe) params_->lfeInhibited.store(true, std::memory_order_relaxed);

    stats.contentMask.store(latchedMask_, std::memory_order_relaxed);
    if (matrix_.isStereoEndpoint()) { contentStereo_ = true; return; }
    // Anything beyond FL/FR active within the hold window => multichannel content.
    const bool wasStereo = contentStereo_;
    contentStereo_ = (mask & ~kMaskStereo) == 0;
    if (!contentStereo_) {
        lastMultiUs_ = nowUs;
        if (wasStereo || multiSinceUs_ == 0) multiSinceUs_ = nowUs;
    }
}

void ProcessingCore::forwardBitstream(size_t frames) noexcept {
    const IecType t = detector_.type();
    stats.passthrough.store(true, std::memory_order_relaxed);
    stats.requestedIec.store(static_cast<uint16_t>(t), std::memory_order_relaxed);
    stats.streamKind.store(static_cast<uint32_t>(t == IecType::AC3    ? StreamKind::BitstreamAC3
                                                 : t == IecType::EAC3 ? StreamKind::BitstreamEAC3
                                                                      : StreamKind::BitstreamDTS),
                           std::memory_order_relaxed);
    stats.procState.store(static_cast<uint32_t>(ProcessingState::Bitstream), std::memory_order_relaxed);
    stats.emitChannels.store(0, std::memory_order_relaxed);   // bit-exact: levels are not decoded
    stats.emitMask.store(0, std::memory_order_relaxed);
    stagingFrames_ = 0;

    if (!cfg_.bitstream()) {
        // Shared / PCM output cannot carry IEC 61937: output silence, flag it for the UI.
        stats.bitstreamBlocked.store(true, std::memory_order_relaxed);
        const size_t bytes = frames * outBytesPerFrame_;
        if (out_->writeAvailable() >= bytes) out_->fill(0, bytes);
        return;
    }
    stats.bitstreamBlocked.store(false, std::memory_order_relaxed);
    // Words are forwarded bit-exact; the renderer is (re)opened with the matching
    // IEC subtype by the host when requestedIec differs from its current type.
    const size_t bytes = frames * 4;
    if (out_->writeAvailable() >= bytes)
        out_->write(reinterpret_cast<const uint8_t*>(words_.data()), bytes);
    else
        stats.outputOverruns.fetch_add(1, std::memory_order_relaxed);
}

bool ProcessingCore::step(uint64_t nowUs) noexcept {
    if (!in_ || !out_) return false;
    bool produced = false;
    const size_t ch = cfg_.inChannels;
    nowUs_ = nowUs;

    refreshUpmixSettings();
    if (startUs_ == 0) startUs_ = nowUs ? nowUs : 1;
    updateLfeInhibit(nowUs);

    // Prime the output ring with exactly `target` frames of digital silence (zero words
    // are also the IEC 61937 idle pattern). While the first block is being assembled the
    // renderer drains about one block, so the first real block lands on the target.
    //  v1.1 primed (target - 1 block) in whole encoded blocks: the ring ran nearly dry
    //  before the first real block and an underrun-guard silence block was injected at
    //  every start (the failing check in Pipeline.ResampleEncodeAndDriftLock).
    //  Whole blocks would overshoot instead, and the deliberately slow drift loop needs
    //  ~10 s to bleed that off - priming to the exact frame avoids both.
    if (!primed_) {
        primed_ = true;
        const double want = drift_.target();
        const double have = outputFillFrames();
        if (have < want) {
            const size_t frames = size_t(want - have);
            out_->fill(0, std::min(frames * outBytesPerFrame_, out_->writeAvailable()));
        }
        produced = true;
    }

    // Latency guard: never let the capture backlog exceed ~100 ms (e.g. after a stall).
    const size_t maxBacklog = std::max<size_t>(kBlockFrames * 2, cfg_.inRate / 10);
    size_t avail = in_->readAvailable() / ch;
    if (avail > maxBacklog) {
        in_->discard((avail - kBlockFrames) * ch);
        stats.inputDrops.fetch_add(1, std::memory_order_relaxed);
    }

    const auto test = static_cast<TestSignal>(params_->testSignal.load(std::memory_order_relaxed));

    while ((avail = in_->readAvailable() / ch) > 0) {
        const size_t n = std::min(avail, kMaxInputChunk);
        in_->read(inScratch_.data(), n * ch);
        lastInputUs_ = nowUs;
        stats.inputActive.store(true, std::memory_order_relaxed);

        inputMeters.analyseInterleaved(inScratch_.data(), ch, n, cfg_.inRate);
        updateContent(n, nowUs);

        if (detectEligible_) {
            // Exact float -> int16 conversion: a bit-transparent mixer path (100% volume,
            // no enhancements) reproduces IEC 61937 words exactly.
            for (size_t i = 0; i < n; ++i) {
                for (size_t k = 0; k < 2; ++k) {
                    const float v = inScratch_[i * ch + k] * 32768.0f;
                    words_[2 * i + k] = static_cast<int16_t>(std::clamp(std::lrint(v), -32768L, 32767L));
                }
            }
            detector_.feed(words_.data(), n * 2);
            const bool rateOk = iecTransportRate(detector_.type()) == cfg_.inRate;
            if (detector_.locked() && rateOk && test == TestSignal::Off) {
                forwardBitstream(n);
                produced = true;
                continue;
            }
        }
        if (stats.passthrough.load(std::memory_order_relaxed)) {
            stats.passthrough.store(false, std::memory_order_relaxed);
            stats.bitstreamBlocked.store(false, std::memory_order_relaxed);
            stats.requestedIec.store(static_cast<uint16_t>(encIec_), std::memory_order_relaxed);
        }
        stats.streamKind.store(static_cast<uint32_t>(StreamKind::Pcm), std::memory_order_relaxed);

        matrix_.apply(inScratch_.data(), n, matrixPtr_.data());
        for (size_t c = 0; c < kBusChannels; ++c) stageCursor_[c] = stagingPtr_[c] + stagingFrames_;
        const int got = resampler_.process(matrixPtr_.data(), int(n), stageCursor_.data(),
                                           int(stagingCap_ - stagingFrames_));
        if (got > 0) stagingFrames_ += size_t(got);

        while (stagingFrames_ >= kBlockFrames) {
            frequencyRange.analyse(stagingPtr_.data(), kBlockFrames);   // input content, before processing
            processBlock(stagingPtr_.data(), contentStereo_, true);
            produced = true;
            stagingFrames_ -= kBlockFrames;
            if (stagingFrames_ > 0)
                for (size_t c = 0; c < kBusChannels; ++c)
                    std::memmove(stagingPtr_[c], stagingPtr_[c] + kBlockFrames, stagingFrames_ * sizeof(float));

            // Drift: compare the post-push output fill with the target and trim the ratio.
            if (!blockDropped_) {
                const double fill = outputFillFrames();
                const double ppm = drift_.update(fill);
                resampler_.setCompensationPpm(ppm);
                stats.driftPpm.store(float(ppm), std::memory_order_relaxed);
                stats.postPushFill.store(float(drift_.smoothedFill()), std::memory_order_relaxed);
                // Underrun guard: what is queued plus what is already staged for the next
                // block must cover that block and half a render period. If not, the
                // renderer would starve before the next push (capture stall / clock
                // step): inject one silent block of cushion instead of a hard dropout.
                // (Counting the staged frames avoids false alarms from the capture-packet
                // phase, which v1.1 mistook for an imminent underrun.)
                if (fill + double(stagingFrames_) < double(kBlockFrames) + 0.5 * double(cfg_.renderPeriodFrames)) {
                    pushSilenceBlock();
                    stats.silenceInserts.fetch_add(1, std::memory_order_relaxed);
                }
            }
        }
    }

    // Keep-alive: WASAPI loopback delivers nothing while the endpoint is silent.
    // Keep the encoder running so the AVR stays locked (no 0.5-1 s re-sync clipping
    // the start of the next sound) and so test signals play with no input at all.
    if (!produced && nowUs - lastInputUs_ > kIdleUs) {
        const double lowWater = double(sizing_.marginFrames);
        for (int guard = 0; guard < 4 && outputFillFrames() < lowWater; ++guard) {
            stats.inputActive.store(false, std::memory_order_relaxed);
            stats.streamKind.store(static_cast<uint32_t>(StreamKind::None), std::memory_order_relaxed);
            updateContent(0, nowUs);
            pushSilenceBlock();
            frequencyRange.decay(kBlockFrames);
            if (test == TestSignal::Off)
                stats.procState.store(static_cast<uint32_t>(ProcessingState::Idle), std::memory_order_relaxed);
            produced = true;
            if (blockDropped_) break;
        }
    }
    updateOutputRequest(nowUs);
    return produced;
}

void ProcessingCore::updateLfeInhibit(uint64_t nowUs) noexcept {
    // Release the native-LFE latch once every input channel has been silent for the
    // configured interval (loopback delivers nothing at all while Windows plays nothing,
    // which counts as silence too). The generator then fades back in on its own ramp.
    if (!params_->lfeInhibited.load(std::memory_order_relaxed)) return;
    const float sec = clampLfeResetSeconds(params_->lfeResetSeconds.load(std::memory_order_relaxed));
    const uint64_t last = params_->lastSoundUs.load(std::memory_order_relaxed);
    if (nowUs > last && nowUs - last >= uint64_t(double(sec) * 1e6))
        params_->lfeInhibited.store(false, std::memory_order_relaxed);
}

void ProcessingCore::pushSilenceBlock() noexcept {
    std::fill(silence_.begin(), silence_.end(), 0.0f);   // processBlock works in place
    processBlock(silencePtr_.data(), contentStereo_, false);
}

void ProcessingCore::updateOutputRequest(uint64_t nowUs) noexcept {
    constexpr uint64_t kHoldUs = 1'500'000;   // content must be stable this long before switching
    const auto mode = static_cast<UpmixMode>(params_->upmixMode.load(std::memory_order_relaxed));
    const bool testActive = params_->testSignal.load(std::memory_order_relaxed) != uint32_t(TestSignal::Off);
    const bool gaming = params_->gamingActive.load(std::memory_order_relaxed);
    const bool passthrough = stats.passthrough.load(std::memory_order_relaxed);
    const uint32_t mask = decisionMask_;   // v1.8.0: the decision, not the held (latched) layout

    uint32_t req = 0;
    auto st = PcmSwitchStatus::NotApplicable;
    float hold = 0.0f;
    if (cfg_.stereoPcmOverride) {
        // Currently PCM 2.0: go back to the bitstream format as soon as multichannel
        // content, pre-encoded input, a test signal, a game or another stereo mode appears.
        if (mode != UpmixMode::PcmDirect || testActive || !contentStereo_ || gaming || passthrough) {
            req = 2;
            st = PcmSwitchStatus::ReturningToBitstream;
        } else {
            st = PcmSwitchStatus::Active;
        }
    } else if (mode == UpmixMode::PcmDirect) {
        if (!cfg_.bitstream()) st = PcmSwitchStatus::BlockedOutput;
        else if (passthrough) st = PcmSwitchStatus::BlockedPassthrough;
        else if (testActive) st = PcmSwitchStatus::BlockedTest;
        else if (gaming) st = PcmSwitchStatus::BlockedGaming;
        else if (!contentStereo_) st = PcmSwitchStatus::BlockedSurround;
        else if ((mask & kMaskStereo) == 0) st = PcmSwitchStatus::NoSignal;
        else {
            const uint64_t since = std::max(startUs_, lastMultiUs_);
            const uint64_t stable = nowUs > since ? nowUs - since : 0;
            hold = float(double(stable) / 1e6);
            if (stable > kHoldUs) {
                req = 1;
                st = PcmSwitchStatus::Requested;
            } else {
                st = PcmSwitchStatus::WaitingForStereo;
            }
        }
    }
    stats.pcmBlockMask.store(st == PcmSwitchStatus::BlockedSurround ? (mask & ~kMaskStereo) : 0u,
                             std::memory_order_relaxed);
    stats.pcmHoldSeconds.store(hold, std::memory_order_relaxed);
    stats.pcmSwitchStatus.store(static_cast<uint32_t>(st), std::memory_order_relaxed);
    stats.outputRequest.store(req, std::memory_order_relaxed);
}

void ProcessingCore::applyGains(float* const* planes) noexcept {
    const bool muteAll = params_->muteAll.load(std::memory_order_relaxed);
    const float master = params_->masterDb.load(std::memory_order_relaxed);
    // v1.4.0 EQ audition: only the soloed channel plays (temporary, saved mutes untouched).
    const int32_t solo = params_->auditionChannel.load(std::memory_order_relaxed);
    for (size_t c = 0; c < kBusChannels; ++c) {
        const float g = params_->gainDb[c].load(std::memory_order_relaxed);
        const bool soloedOut = solo >= 0 && solo < int32_t(kBusChannels) && int32_t(c) != solo;
        const bool muted = muteAll || soloedOut || params_->mute[c].load(std::memory_order_relaxed) || g <= kGainMuteDb;
        const float target = muted ? 0.0f : dbToLin(std::clamp(g, kGainMinDb, kGainMaxDb) + master);
        const float start = gainLin_[c];
        if (start == target) {
            if (target != 1.0f)
                for (size_t i = 0; i < kBlockFrames; ++i) planes[c][i] *= target;
        } else {
            const float d = (target - start) / float(kBlockFrames);   // de-zippered ramp
            float gg = start;
            for (size_t i = 0; i < kBlockFrames; ++i) { gg += d; planes[c][i] *= gg; }
        }
        gainLin_[c] = target;
    }
}

void ProcessingCore::processBlock(float* const* planes, bool stereoContent, bool realInput) noexcept {
    const auto t0 = std::chrono::steady_clock::now();
    const auto test = static_cast<TestSignal>(params_->testSignal.load(std::memory_order_relaxed));
    const auto rawMode = static_cast<UpmixMode>(params_->upmixMode.load(std::memory_order_relaxed));
    const bool gaming = params_->gamingActive.load(std::memory_order_relaxed);
    // v1.3.0: Game Mode's own LFE toggle forces generation on (Always semantics) while a
    // game is active and overrides the general setting; otherwise the general mode applies.
    // v1.6.0: LFE generation (and Game Mode's toggle) is experimental: honoured only while its
    // gate is on, and - as in v1.5.0 - only with a dedicated subwoofer.
    const bool genAllowed = params_->expLfeGen.load(std::memory_order_relaxed) && cfg_.createsLfe();
    const bool gameForce = gaming && genAllowed && params_->gameLfeGen.load(std::memory_order_relaxed);
    const auto lfeMode = gameForce ? LfeGenMode::Always
                                   : static_cast<LfeGenMode>(params_->lfeGenMode.load(std::memory_order_relaxed));
    // Native-LFE latch: suppresses Auto and game-forced generation (the user's general
    // "Always" keeps its v1.2 behaviour).
    const bool latch = params_->lfeInhibited.load(std::memory_order_relaxed);
    const bool latchApplies = latch && (gameForce || lfeMode == LfeGenMode::Auto);
    bool inhibitedNow = false;
    bool upmixedLfe = false;
    // v1.6.0: the upmixer creates an LFE only with a dedicated subwoofer (createsLfe). A source
    // LFE is passed through whenever the block leaves with an LFE channel; it is folded into
    // the fronts when the block has none (required) or, without a subwoofer, when the
    // experimental fold gate and the fold setting are both on (optional). Never discarded.
    const bool createsLfe = cfg_.createsLfe();
    // v1.7.0: the user can switch the upmix's own LFE off (Upmixing card): 3.0 / 5.0 then.
    const bool upmixLfeOn = createsLfe && params_->upmixLfe.load(std::memory_order_relaxed);
    const bool optionalFold = !cfg_.dedicatedSub && params_->expLfeFold.load(std::memory_order_relaxed) &&
                              params_->lfeFold.load(std::memory_order_relaxed);
    // PcmDirect behaves like Passthrough inside the DSP (no upmix); the switch to a PCM
    // 2.0 output is done by the host when updateOutputRequest() asks for it.
    const bool pcmDirect = rawMode == UpmixMode::PcmDirect;
    auto mode = pcmDirect ? UpmixMode::Passthrough : rawMode;
    // Games: stereo is never upmixed (no format/upmix churn when a game briefly plays
    // stereo, and less CPU). Real multichannel game audio is untouched anyway.
    if (gaming) mode = UpmixMode::Passthrough;

    bool twoCh = false;
    bool threeCh = false;
    AudioEncoder* three = nullptr;   // v1.7.0: enc3_ (3.0) or enc31_ (3.1)
    bool upmixLfeOff = false;        // v1.7.0: upmixing with a sub but its LFE switched off
    bool fiveCh = false;      // v1.6.0: 5.0 encoder (no subwoofer)
    bool genEnable = false;
    auto ps = ProcessingState::Idle;
    if (test != TestSignal::Off) {
        tests_.render(test, params_->testMask.load(std::memory_order_relaxed), planes, kBlockFrames);
        ps = ProcessingState::TestSignal;
    } else {
        tests_.render(TestSignal::Off, 0, silencePtr_.data(), 0);   // resets generator state
        if (stereoContent) {
            upmixer_.process(planes, kBlockFrames, mode);
            const bool upmixed = mode != UpmixMode::Passthrough;
            // Without a subwoofer (or on PCM 2.0) the upmixer's LFE would only duplicate the
            // bass the front speakers already play: drop it (3.1 -> 3.0, 5.1 -> 5.0). v1.7.0:
            // the same when the user switched the upmix's LFE off.
            if (upmixed && !upmixLfeOn) std::memset(planes[LFE], 0, kBlockFrames * sizeof(float));
            upmixedLfe = upmixed && upmixLfeOn;
            upmixLfeOff = upmixed && createsLfe && !upmixLfeOn;
            // "Always" LFE generation also covers stereo that is kept as stereo (2.0 -> 2.1).
            genEnable = !upmixed && lfeMode == LfeGenMode::Always && !pcmDirect && genAllowed;
            if (genEnable && latchApplies) { genEnable = false; inhibitedNow = true; }
            const bool keep20 = !gaming && (pcmDirect || params_->stereoAsTwoChannel.load(std::memory_order_relaxed));
            twoCh = !upmixed && keep20 && !genEnable && bass_.generatorGain() <= 0.0f;
            // Stereo -> 3.x: the 3.1 / 3.0 encoder (surrounds are silent in this mode).
            three = !upmixed || mode != UpmixMode::Upmix31 || bass_.generatorGain() > 0.0f ? nullptr
                  : upmixLfeOn ? (enc31_.isOpen() ? &enc31_ : nullptr)
                               : (enc3_.isOpen() ? &enc3_ : nullptr);
            threeCh = three != nullptr;
            // Stereo -> 5.0 (no subwoofer, or the upmix's LFE switched off): the 5.0 encoder.
            fiveCh = upmixed && mode == UpmixMode::Upmix51 && !upmixLfeOn && enc5_.isOpen() &&
                     bass_.generatorGain() <= 0.0f;
            ps = upmixed ? (mode == UpmixMode::Upmix51 ? ProcessingState::StereoUpmix51 : ProcessingState::StereoUpmix31)
                 : cfg_.stereoPcmOverride ? ProcessingState::StereoPcm
                 : genEnable              ? ProcessingState::StereoLfeGen
                                          : ProcessingState::StereoKept;
        } else {
            // Multichannel source: LFE generation when it has no LFE of its own.
            const uint32_t mask = stats.contentMask.load(std::memory_order_relaxed);
            const bool hasLfe = (mask & SPK_LFE) != 0;
            const bool confirmed = multiSinceUs_ != 0 && nowUs_ - multiSinceUs_ >= kLfeGenConfirmUs;
            genEnable = genAllowed && !hasLfe && (lfeMode == LfeGenMode::Always || (lfeMode == LfeGenMode::Auto && confirmed));
            // Experimental fold without a subwoofer: the LFE goes to the fronts, so send 5.0.
            fiveCh = optionalFold && enc5_.isOpen();
            if (genEnable && latchApplies) { genEnable = false; inhibitedNow = true; }
            const bool fold71 = (mask & (SPK_BL | SPK_BR)) != 0 && (mask & (SPK_SL | SPK_SR)) != 0;
            ps = fold71 ? (genEnable ? ProcessingState::FoldDown71LfeGen : ProcessingState::FoldDown71)
                        : (genEnable ? ProcessingState::LfeGen : ProcessingState::Discrete);
        }
    }

    // LFE generation (ramped; runs on while fading out after it was disabled).
    if (genEnable || bass_.generatorGain() > 0.0f) bass_.generateLfe(planes, kBlockFrames, genEnable);
    stats.lfeGenGain.store(bass_.generatorGain(), std::memory_order_relaxed);

    // Bass control (not on test signals: calibration must stay flat). v1.4.0: the custom EQ
    // replaces it - while Custom EQ is on the shelf glides to 0 dB; the saved value is kept.
    const bool eqOn = params_->eqEnabled.load(std::memory_order_relaxed);
    bass_.setBassDb(eqOn ? 0.0f : params_->bassDb.load(std::memory_order_relaxed));
    // v1.7.0: mid and treble next to bass, replaced by Custom EQ the same way.
    bass_.setMidDb(eqOn ? 0.0f : params_->midDb.load(std::memory_order_relaxed));
    bass_.setTrebleDb(eqOn ? 0.0f : params_->trebleDb.load(std::memory_order_relaxed));
    // v1.8.0: sub bass (bell at 40 Hz), replaced by Custom EQ the same way.
    bass_.setSubBassDb(eqOn ? 0.0f : params_->subBassDb.load(std::memory_order_relaxed));
    if (test == TestSignal::Off) bass_.applyBass(planes, kBlockFrames);

    // v1.4.0 custom per-channel EQ, on the routed / upmixed output channels (every PCM
    // path; bitstream passthrough never gets here). Test signals stay flat as well.
    if (const uint32_t rev = params_->eqRevision.load(std::memory_order_acquire); rev != eqRev_) {
        eqRev_ = rev;
        eq_.pull(*params_);
    } else {
        eq_.setEnabled(eqOn);
    }
    if (test == TestSignal::Off) {
        if (lastTestActive_) eq_.clearState();   // the filters missed the test signal
        eq_.process(planes, kBlockFrames);
    }
    lastTestActive_ = test != TestSignal::Off;
    stats.eqHeadroomDb.store(eq_.headroomDb(), std::memory_order_relaxed);
    stats.eqActiveMask.store(eq_.activeMask(), std::memory_order_relaxed);

    applyGains(planes);

    // v1.7.0 per-speaker delay (time alignment), on every PCM path incl. test signals so
    // distances can be checked with them. Cross-faded when a value changes.
    // v1.8.0: only while the Speaker delay switch is on; off, every channel crossfades to no delay.
    const bool delayOn = params_->delayEnabled.load(std::memory_order_relaxed);
    for (size_t c = 0; c < kBusChannels; ++c)
        delayMs_[c] = delayOn ? params_->delayMs[c].load(std::memory_order_relaxed) : 0.0f;
    delay_.process(planes, kBlockFrames, delayMs_);

    // v1.6.0: which encoder / format this block leaves in, and so whether it has an LFE channel.
    AudioEncoder* enc = nullptr;
    bool blockLfeOut = cfg_.formatHasLfe();
    if (cfg_.bitstream()) {
        enc = twoCh ? &enc2_ : threeCh ? three : fiveCh ? &enc5_ : &encMain_;
        blockLfeOut = enc->channels() == 6 || enc->channels() == 4;
    }
    // Fold the (trimmed) source LFE into the front speakers - low-passed, -3 dB each, ramped -
    // when the block has no LFE channel (required: nothing is discarded) or the experimental
    // fold is on without a subwoofer. Otherwise it is passed through in the LFE channel and the
    // AVR's bass management handles it. The limiter below keeps the fronts under the ceiling.
    const bool folding = !blockLfeOut || optionalFold;
    if (folding) {
        lfeFoldMeter.analyse(&planes[LFE], 1, kBlockFrames);
        bass_.foldLfeIntoFronts(planes, kBlockFrames, true);
    } else if (bass_.foldGain() > 0.0f) {
        bass_.foldLfeIntoFronts(planes, kBlockFrames, false, false);   // ramp the fold out, keep the LFE
    }
    stats.lfeChannelOut.store(blockLfeOut, std::memory_order_relaxed);
    // v1.7.0 fix: report a fold only when the LFE plane can carry something (a multichannel
    // source, a test signal or generated LFE). A stereo upmix without an LFE "folded" nothing,
    // yet the Mixer relabelled its LFE strip "LFE -> FL/FR".
    const bool lfeHasContent = test != TestSignal::Off || !stereoContent || bass_.generatorGain() > 0.0f;
    stats.lfeFolded.store(folding && lfeHasContent, std::memory_order_relaxed);
    // The fold is the user's experimental choice when the block could have carried the LFE: it
    // has an LFE channel, or it went to the 5.0 encoder only because of the fold.
    stats.lfeFoldOptional.store(folding && optionalFold && (blockLfeOut || fiveCh), std::memory_order_relaxed);

    const bool night = params_->nightMode.load(std::memory_order_relaxed) && test == TestSignal::Off;
    if (night) {
        if (!lastNight_) night_.reset();
        night_.process(planes, kBusChannels, kBlockFrames);
    }
    lastNight_ = night;

    // v1.6.0 activation chime: one per request, added before the limiter.
    if (const uint32_t req = params_->chimeRequest.load(std::memory_order_relaxed); req != chimeSeen_) {
        chimeSeen_ = req;
        if (!params_->muteAll.load(std::memory_order_relaxed))
            chime_.trigger(clampChimeSound(params_->chimeSound.load(std::memory_order_relaxed)));
    }
    // v1.8.0: on every speaker at once (the test-sound button too), at the chosen level. The LFE
    // only with a dedicated subwoofer and when this block carries an LFE channel.
    if (chime_.active()) {
        float* const targets[kBusChannels] = {planes[FL], planes[FR], planes[FC],
                                              cfg_.dedicatedSub && blockLfeOut ? planes[LFE] : nullptr,
                                              planes[SL], planes[SR]};
        const float lvl = std::clamp(params_->chimeLevelDb.load(std::memory_order_relaxed), kChimeLevelMinDb, kChimeLevelMaxDb);
        chime_.mix(targets, kBusChannels, kBlockFrames, (lvl == lvl) ? dbToLin(lvl) : dbToLin(kChimeLevelDefaultDb));
    }
    stats.chimeActive.store(chime_.active(), std::memory_order_relaxed);

    limiter_.process(planes, kBusChannels, kBlockFrames);
    outputMeters.analyse(planes, kBusChannels, kBlockFrames);

    // Latency guard on the output side: if the renderer stalled and the ring is far
    // above target, drop this block rather than accumulating delay.
    blockDropped_ = false;
    if (outputFillFrames() > drift_.target() + 3.0 * kBlockFrames) {
        blockDropped_ = true;
        stats.outputOverruns.fetch_add(1, std::memory_order_relaxed);
    } else if (cfg_.bitstream()) {
        stats.encoderChannels.store(uint32_t(enc->channels()), std::memory_order_relaxed);
        if (!enc->encodeBlock(planes, &ProcessingCore::onPacket, this))
            stats.encoderErrors.fetch_add(1, std::memory_order_relaxed);
        // Output visualiser: exactly the channels inside the bitstream.
        const int ec = enc->channels();
        if (ec == 5) {
            const std::array<const float*, 5> ep{planes[FL], planes[FR], planes[FC], planes[SL], planes[SR]};
            emitMeters.analyse(ep.data(), 5, kBlockFrames);
            stats.emitMask.store(SPK_FL | SPK_FR | SPK_FC | SPK_SL | SPK_SR, std::memory_order_relaxed);
        } else {
            // 2, 3, 4 and 6 channels are a prefix of the bus order (FL FR FC LFE SL SR).
            // emitMask is the slot layout (meter labels follow it); a silent LFE slot - 5.0
            // refused by the encoder build - is labelled by the host / UI from dedicatedSub.
            emitMeters.analyse(planes, size_t(ec), kBlockFrames);
            const uint32_t m = ec == 2 ? kMaskStereo
                             : ec == 3 ? (SPK_FL | SPK_FR | SPK_FC)
                             : ec == 4 ? (SPK_FL | SPK_FR | SPK_FC | SPK_LFE)
                                       : kMask51Side;
            stats.emitMask.store(m, std::memory_order_relaxed);
        }
        stats.emitChannels.store(uint32_t(enc->channels()), std::memory_order_relaxed);
    } else {
        const bool genActive = bass_.generatorGain() > 0.0f;
        emitPcm(planes, twoCh || (stereoContent && mode == UpmixMode::Passthrough && test == TestSignal::Off && !genActive));
    }

    if (realInput || test != TestSignal::Off) {
        stats.procState.store(static_cast<uint32_t>(ps), std::memory_order_relaxed);
        // LFE status indicator: where the LFE output comes from right now.
        auto ls = LfeStatus::None;
        const bool sourceLfe = !stereoContent && (stats.contentMask.load(std::memory_order_relaxed) & SPK_LFE) != 0;
        if (test != TestSignal::Off) ls = LfeStatus::TestSignal;
        else if (bass_.generatorGain() > 0.0f) ls = LfeStatus::Generated;
        else if (sourceLfe) ls = folding ? LfeStatus::Folded : LfeStatus::Source;
        else if (upmixedLfe) ls = LfeStatus::Upmixed;
        else if (upmixLfeOff) ls = LfeStatus::UpmixOff;
        else if (inhibitedNow) ls = LfeStatus::Inhibited;
        stats.lfeStatus.store(static_cast<uint32_t>(ls), std::memory_order_relaxed);
        stats.lfeGameOverride.store(gameForce, std::memory_order_relaxed);
    }
    stats.correlation.store(upmixer_.correlation(), std::memory_order_relaxed);
    stats.dialog.store(upmixer_.dialogActivity(), std::memory_order_relaxed);
    stats.nightGrDb.store(night ? night_.gainReductionDb() : 0.0f, std::memory_order_relaxed);
    stats.limiterGrDb.store(limiter_.gainReductionDb(), std::memory_order_relaxed);
    stats.blocks.fetch_add(1, std::memory_order_relaxed);

    const double us = std::chrono::duration<double, std::micro>(std::chrono::steady_clock::now() - t0).count();
    const float load = float(us / blockBudgetUs_);
    stats.dspLoad.store(stats.dspLoad.load(std::memory_order_relaxed) * 0.95f + load * 0.05f,
                        std::memory_order_relaxed);
}

void ProcessingCore::onPacket(void* user, const uint8_t* data, size_t bytes) {
    auto* self = static_cast<ProcessingCore*>(user);
    const size_t n = iecPackBurst(self->encIec_, data, bytes, self->burst_.data(), self->burst_.size());
    if (n == 0) return;   // frame too large for the burst (cannot happen with normalised bitrates)
    if (self->out_->writeAvailable() < n) {   // whole bursts only - never split one
        self->stats.outputOverruns.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    self->out_->write(self->burst_.data(), n);
}

void ProcessingCore::emitPcm(float* const* planes, bool twoChannelContent) noexcept {
    const size_t oc = cfg_.pcmChannels;
    float* o = pcmOut_.data();
    uint32_t mask = kMaskStereo;
    if (oc == 2) {
        if (twoChannelContent) {
            for (size_t i = 0; i < kBlockFrames; ++i) { o[2 * i] = planes[FL][i]; o[2 * i + 1] = planes[FR][i]; }
        } else {
            downmix51ToStereo(planes, kBlockFrames, o);
        }
    } else if (oc == 6) {      // device 5.1: FL FR FC LFE BL/SL BR/SR
        for (size_t i = 0; i < kBlockFrames; ++i)
            for (size_t c = 0; c < 6; ++c) o[6 * i + c] = planes[c][i];
        mask = kMask51Side;    // slot layout; without a subwoofer the LFE slot is silent
    } else {                   // device 7.1: FL FR FC LFE BL BR SL SR -> surrounds on the side pair
        for (size_t i = 0; i < kBlockFrames; ++i) {
            float* f = o + 8 * i;
            f[0] = planes[FL][i]; f[1] = planes[FR][i]; f[2] = planes[FC][i]; f[3] = planes[LFE][i];
            f[4] = 0.0f; f[5] = 0.0f; f[6] = planes[SL][i]; f[7] = planes[SR][i];
        }
        // Slot layout. The bus is 5.1, so the back pair of a 7.1 device stays silent (7.x
        // sources are folded to 5.x by the matrix) - the host / UI label says so.
        mask = kMask71;
    }
    emitMeters.analyseInterleaved(o, oc, kBlockFrames, kBusRate);
    stats.emitChannels.store(uint32_t(oc), std::memory_order_relaxed);
    stats.emitMask.store(mask, std::memory_order_relaxed);

    const size_t bytes = kBlockFrames * oc * sizeof(float);
    if (out_->writeAvailable() < bytes) {
        stats.outputOverruns.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    out_->write(reinterpret_cast<const uint8_t*>(o), bytes);
}

} // namespace avr
