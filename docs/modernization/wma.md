# WMA Standard decoder (`Aibell.Audio.Wma`)

Plays Windows Media Audio Standard in ASF (`.wma`): **v1** (tag 0x0160, WMA 1) and **v2** (tag 0x0161, WMA 2, 7, 8 and 9 Standard), mono
or stereo, with the bit reservoir, variable block sizes, differential or LSP envelopes and noise substitution. WMA Professional (0x0162),
Lossless (0x0163) and Voice (0x000A), and protected (DRM) files, are refused with `NotSupportedException`; on Windows they fall back to
Media Foundation.

**Sources.** The independent "Windows Media Audio bitstream specification" (first edition, revision 1, 2026-12-05), clauses 4 to 6 and
Annexes A and B, and Microsoft's ASF specification (revision 01.20.05) for the container. The code tables in `WmaTables.g.cs` are generated
from the specification's embedded `WMA-Numerical-Tables.zip` by `scripts/generate-wma-tables.py`, which checks each file's SHA-256 and the
Annex A.2 consistency rules. No other implementation was read; FFmpeg was only run as a black box to make fixtures and reference decodes.

**Routing.** `AudioSniffer` reports `AudioContainer.Asf`; `ManagedPcmSource` opens `WmaDecoder`. `.wma` goes to the managed decoder on every
system except Windows with the default engine, which keeps Media Foundation first (the "C# Playback" engine uses the managed one there too).

## Decisions where the specification leaves room

| Point | Decision | Evidence |
|---|---|---|
| Decoder delay (5.3, 6.7) | The buffer of frame f is presented at sample (f − 2)F: the first two frames are dropped and the last overlap tail is drained at the end. | Annex B `std-basis` alignment; FFmpeg's output length and alignment on every fixture. |
| Superframe count K (Table 12) | K counts the continuation frame, also in the first packet of a stream, where none exists. Frame index of a packet's first new frame = sum of the earlier K. | Microsoft-encoded files: decoded frames = ΣK − 1, equal to FFmpeg's count. |
| Block length reset (Table 13) | Only the first new frame of a packet reads the previous and current block indices; a frame continued into the next packet carries the state on. Every reservoir-free packet resets. | Synthetic reservoir streams; Microsoft-encoded files with variable blocks match FFmpeg. |
| K = 0 | The whole packet after the two four-bit fields continues the pending frame (no W-bit field). | 6.2 text; synthetic streams. |
| Seeking | Reservoir streams learn K per codec packet (reading only packet headers) and restart at the last packet whose first new frame is at or before the target; two frames are dropped after the reset. The ASF reader restarts from recorded packet boundaries. | Sample-exact against FFmpeg on fixed-block files and Microsoft-encoded reservoir files. |
| Noise after a seek | The noise sequence restarts at 0, so noise-mode streams differ from a continuous decode in the noise fill only (about −45 dB). | Measured. |
| Missing envelope after a seek | A block that reuses an envelope never received is silent instead of failing. | Only reachable in the dropped frames. |

**Verified** against FFmpeg (≈135 dB SNR, float rounding): v1 and v2, mono and stereo, 16 to 48 kHz, 24 to 128 kbit/s, noise mode with no
band substituted, and (locally, not in the repository) Microsoft-encoded v2 files with the reservoir and variable blocks.

**Not verified** (implemented from the text only, no stream at hand): the LSP envelope (option bit 0 clear), substituted noise bands and their
gains (FFmpeg's encoder never marks a band), and v1 short-block band edges (Annex C lists these as open).
