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
| Block length reset (Table 13) | Only the first new frame of a packet reads the previous and current block indices; a frame continued into the next packet carries the state on. | Synthetic reservoir streams; Microsoft-encoded files with variable blocks match FFmpeg. |
| D-block-carry: variable blocks without the reservoir | Only the stream start (or a reset after damage) reads the previous and current indices; every later frame carries them from the frame before, like the reservoir case. A seek restores the state recorded at the target packet, decoding forward from the last known packet when it is not known yet. | FFmpeg rejects crafted streams that re-send the state in every frame and decodes the carried form sample for sample (fixture `crafted_v2_stereo_44k_var`, seeks included). |
| D-v1-pointer: v1 without noise mode | The envelope pointer starts at the first coded bin, so coded coefficient j (bin j + 3) is scaled by envelope value j, not j + 3. With noise mode on, bins and envelope stay aligned. | 6.7 reads "q_i E_i D"; FFmpeg decodes crafted streams with a stepped envelope this way (25 to 35 dB off with bin indexing, 135 dB with this; fixture `crafted_v1_mono_44k_diff`). FFmpeg-encoded v1 test tones match either way. |
| K = 0 | The whole packet after the two four-bit fields continues the pending frame (no W-bit field). | 6.2 text; synthetic streams. |
| Seeking | Reservoir streams learn K per codec packet (reading only packet headers) and restart at the last packet whose first new frame is at or before the target; two frames are dropped after the reset. The ASF reader restarts from recorded packet boundaries. | Sample-exact against FFmpeg on fixed-block files and Microsoft-encoded reservoir files. |
| Noise after a seek | The noise sequence restarts at 0, so noise-mode streams differ from a continuous decode in the noise fill only (about −45 dB). | Measured. |
| Missing envelope after a seek | A block that reuses an envelope never received is silent instead of failing. | Only reachable in the dropped frames. |
| Final drain after a short block | Samples past the last block's window tail are zero. | FFmpeg instead repeats stale samples from about three frames earlier there (a buffer artifact, not followed); the crafted fixtures end on a full-length block. |

**Verified** against FFmpeg (≈135 dB SNR with differential envelopes, 95 to 120 dB with LSP envelopes, float rounding): v1 and v2, mono and
stereo, 8 to 48 kHz, 24 to 128 kbit/s; and (locally, not in the repository) Microsoft-encoded v2 files with the reservoir and variable blocks.
Crafted streams (`CraftedStreams`, random but well-formed, decoded by FFmpeg and compared with `ReferenceComparisonTests`) also cover the LSP
envelope, substituted noise bands and their gains, short blocks reusing an envelope, mid/side with one channel coded, v2 variable blocks with
and without the reservoir, and v1 short blocks without noise mode.

**Open: v1 short blocks with noise mode on.** FFmpeg reads these differently and no Microsoft stream is at hand (Annex C lists v1 short blocks
as lacking evidence). With mono streams at 32 and 44.1 kHz FFmpeg parses cleanly only when the block carries none of the noise-band flags
6.3 calls for, yet even then its output differs; stereo streams at the same rate parse as specified. The decoder keeps the specification's
reading (band edges by the v1 formula at every block size, flags for every intersected band). Long-block v1 noise-mode streams match.
