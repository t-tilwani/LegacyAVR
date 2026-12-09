# 7.1 Dolby Digital Plus - groundwork and plan

**Status (v1.8.0): groundwork only - not available, nothing is visible to users.** When it is built it will
be an **experimental** mode, off by default and after every update, like the other experimental switches
(`exp_gates_version`, see ARCHITECTURE section 8).

## How 7.1 Dolby Digital Plus is carried

A 7.1 E-AC-3 stream (as on Blu-ray) is two sync frames for every 1536 samples:

1. an **independent** 5.1 frame - an AC-3 frame (bsid 8, the "Blu-ray compatible" core that plain Dolby
   Digital decoders can still play) or an E-AC-3 independent frame (strmtyp 0), and
2. an E-AC-3 **dependent** frame (strmtyp 1) right after it, carrying 4 channels (acmod 2/2) and a
   **channel map** (chanmap 0x1A00 = Ls, Rs and the Lrs/Rrs pair). A 7.1 decoder replaces the core's
   surrounds with the dependent frame's side pair and adds the back pair; a 5.1 decoder ignores the
   dependent frame and plays the core.

Over HDMI both frames travel back to back in **one IEC 61937 E-AC-3 burst** (data type 0x15, 24576 bytes,
192 kHz transport). Optical cannot carry E-AC-3 at all. HDMI ARC (not eARC) carries E-AC-3 on most TVs,
but whether a TV passes the 7.1 dependent frame through to the AVR varies.

## What v1.8.0 already contains (compiled and tested, not used by the audio path)

| Piece | Where | Purpose later |
|---|---|---|
| Sync-frame header reader | `engine/core/Eac3Frame.h/.cpp` (`readAc3FrameHeader`, `ac3FrameBytes`, `chanmap::k71SideAndBack`) | Check every frame the 7.1 encoder produces (type, size, channel map) before it is packed; tests and diagnostics. |
| Multi-frame E-AC-3 burst packer | `engine/core/Iec61937.h/.cpp` (`iecPackEac3Frames`) | Packs core + dependent frame into one burst. The existing detector reads such a burst back (test `Dd71Prep.PacksCoreAndDependentFramesIntoOneBurst`). |
| Reserved command | `SET_EXP_DD71` in `engine/ipc/ControlProtocol.*`, handled in `EngineHost.cpp` | Always answers `ERR 7.1 Dolby Digital Plus is not available in this build`. Becomes the experimental gate. |
| Reserved config field | `EngineConfig::expDd71` (`engine/win/ConfigStore.h`) | Always loaded as off and never saved yet. Becomes `exp_dd71`, stamped like the other gates. |
| Reserved telemetry flag | `TF2_Dd71Active = 1u << 15` (`TelemetryLayout.h`, `TelemetryFlags2.Dd71Active` in the UI) | Never set yet. Will say "7.1 is being sent" so the dashboard can show it. |
| State dump key | `dd71_available=0` in `GET_STATE` | The dashboard can decide whether to offer the switch. |
| Tests | `tests/test_core.cpp` (`Dd71Prep.*`), `tests/test_codec.cpp` (`Dd71Prep.FfmpegFramesMatchTheReader`), `ui/LegacyAVR.UI.Tests/V18Tests.cs` (`Dd71GroundworkTests`) | Pin the reader against real FFmpeg frames, the packer, the reserved names and that nothing is visible. |

Nothing in `ProcessingCore`, the encoders, the bus, the dashboard or the installer behaves differently
because of these pieces.

## Plan for the experimental mode

The internal bus stays 5.1 (FL FR FC LFE SL SR) - that is the core foundation and is not widened.

1. **Keep the back pair.** In 7.1 mode `ChannelMatrix` keeps writing today's 7.1 -> 5.1 fold-down into the
   bus (that *is* the core mix) and additionally copies the unfolded side and back pairs (SL SR BL BR) into
   a small extension buffer (4 planes, preallocated in `configure()`).
2. **Same processing on the extension.** Gains, mutes, Custom EQ (the SL/SR bands for both pairs), speaker
   delay, Night Mode and the limiter run on the extension planes with the matching surround settings, so
   the dependent frame matches the core.
3. **Encode the dependent frame.** A second encoder produces E-AC-3 frames tagged as a dependent
   substream with chanmap 0x1A00 from the 4 extension planes. FFmpeg's stock encoder cannot do this. Two
   ways, in order of preference:
   * a **vcpkg overlay port** of FFmpeg with HellGauss' patch to `libavcodec/ac3enc.c` and `eac3enc.c`
     (about 60 lines: strmtyp 1, compression field, chanmap, no converter fields), made **opt-in through a
     private encoder option** so the normal encoders are byte-for-byte unchanged; or
   * a separate DLL built from a minimal AC-3 / E-AC-3 encoder subset (the approach of eac371enc), kept
     out of the main executable for LGPL reasons.
   Either way FFmpeg stays dynamically linked and its LGPL source obligations are met as today (the patch
   is published with the FFmpeg source information in the release).
4. **Pair and pack.** Per block: core frame (existing AC-3 640 kbps or E-AC-3 encoder) + dependent frame ->
   `readAc3FrameHeader` checks both -> `iecPackEac3Frames` -> output ring. The output must be opened as
   E-AC-3 (192 kHz IEC 61937) even when the core is AC-3.
5. **Gate and fall back.** `exp_dd71` (stamped, off after every update), offered only when
   `dd71_available=1`, the codec is Dolby Digital Plus, the output reports E-AC-3 support and the source is
   7.x. Anything else keeps today's 7.1 -> 5.1 fold-down. `TF2_Dd71Active` lights the dashboard indicator.
6. **UI.** One switch in Engine Settings > Experimental, a note in the Effective output, Settings Guide
   entries; the Mixer can stay 5.1 with the back pair following the surround trims at first.

### Verification

* Native tests: decode the paired output with FFmpeg's E-AC-3 decoder (it supports dependent substreams)
  and check that 8 channels come back in the right places, as `Mapping.Ac3ChannelOrder` does for 5.1.
* Before writing the mode: play a known-good 7.1 E-AC-3 file (for example one made with eac371enc)
  through a player with bitstream passthrough (Kodi, MPC-HC) over the same HDMI / ARC path and check
  that the AVR shows Dolby Digital Plus 7.1. If it does not, the mode cannot help that setup.

### Risks

* Many older AVRs decode Dolby Digital Plus only as 5.1, or not at all; TVs may drop the dependent frame
  on ARC.
* A second encoder costs roughly 40-60 % more encoder CPU (still a few percent of one core).
* The patched encoder path is new code in the audio thread: it must keep the real-time rules (no
  allocation after `configure()`).

## Research notes (December 2026)

* **HG3112/md71** - the original (HellGauss, April 2025): patched FFmpeg (`ffmpeg_eac371`) that writes
  dependent E-AC-3 frames with chanmap 0x1A00, a muxer (`md71`) that interleaves core and dependent frames
  and fixes CRCs, and drag-and-drop scripts for files. The bundled FFmpeg source is an April 2025 master
  snapshot; apart from the two encoder files (small header changes) it matches upstream.
* **MartinEesmaa/md71** - a fork with one cosmetic commit (headers, licence comment, build number); it does
  not change behaviour and does not actually build outside MSVC.
* **blenheimears/eac371enc** - a standalone encoder (v0.1.6-TEST) built from the same patched code, without
  FFmpeg: raw PCM in, AC-3 core + dependent E-AC-3 out, streaming capable. Its output decodes as correct
  7.1 in FFmpeg. Immature (new, test version, licence files it refers to are missing).

No malicious code was found in any of them. None ships binaries in its repository; build from source.
