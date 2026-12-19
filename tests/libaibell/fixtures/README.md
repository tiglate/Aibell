# Migration Fixtures

Fixtures in this directory are synthetic and safe to redistribute. Do not commit personal music libraries or copied user databases.

- `generated/` contains committed one-second tone files in common codecs so tests do not depend on FFmpeg. `generate-media.sh` reproducibly refreshes them.
- `generated/variants/` holds tag and format variants (Unicode ID3v2.4, ID3v2.3 + ID3v1, lyrics, MP4 chapters, two FLAC pictures, repeated Vorbis fields, 8/24-bit and float WAV, 24-bit FLAC, iTunes `ilst` tags with a PNG `covr` in AAC and ALAC (`tags-cover-aac.m4a`, `tags-cover-alac.m4a`), and a tagged Opus-in-MP4 stream copy (`tags-opus.mp4`)). Refresh with `generate-variants.sh`, after `generate-media.sh`: `tags-opus.mp4` is copied from `generated/fixture.opus`. The tag tests of each project (for example `Mp3TagTests`, `FlacMetadataTests`, `Mp4TagTests`) read them.
- `mp3/chapters.mp3` (made by `generate-mp3.sh`) has two chapters that FFmpeg's MP3 muxer writes as ID3v2 `CHAP` frames under a `CTOC`
  ("Opening" 0–200 ms, "Second part" 200–500 ms); it has no reference decode.
- `rar/` holds RAR 3/4 and RAR 5 archives of small synthetic files (`rar/source`) and two `.rsn` sets of synthetic SPC files, made with the RAR command-line tool by
  `generate-rar.sh` (writing the 3/4 format needs RAR 6.x or older; set `RAR`). They test `Aibell.Archive.Rar` and the RSN track handling.
  `r5_volumes*.partN.rar` are RAR 5 volume sets (RAR 7 writes no RAR 3/4 volumes; those tests cut single archives in two themselves, and
  `songs4_volumes.rsn` with `songs4_volumes.r00` is `songs4.rsn` cut the same way by `generate-rar.sh`, which UnRAR extracts), and
  `r4_encrypted`, `r5_encrypted` and `r5_encrypted_headers` are encrypted with the password `test`.
- `rar-sokolow/` is not generated here: it holds the `.rar` and `.cbr` files of Stephan Sokolow's
  [RAR Test Files](https://github.com/ssokolow/rar-test-files) (`build/` at commit `16b785c2b1b504e99fc307676e5369a26d3ce060`), with
  their inputs in `rar-sokolow/source`. They are dedicated to the public domain under CC0 (`rar-sokolow/LICENSE.md`, `LICENSE.cc0`).
  RAR 3.93 for DOS wrote the `rar3` archives and RAR 6.0.2 the `rar5` ones, each plain, solid, locked (`-k`), with a recovery record
  (`-rr`) and, for RAR 3 only, with authenticity verification (`-av`, which current RAR no longer writes). The self-extracting
  executables of that set are left out. Update the set by copying the files again from a newer commit.
- `rar-rarfile/` is not generated here either: six archives from the test files of Marko Kreen's
  [rarfile](https://github.com/markokr/rarfile) (`test/files/` at commit `d2f7df6fc843dae356fd6b0a85971dc36fd6e757`), under the ISC
  licence in `rar-rarfile/LICENSE`. `rar15-comment.rar` (RAR 1.5, one file compressed with the RAR 1.5 algorithm) and
  `rar202-comment-nopsw.rar` (RAR 2.0, stored) carry archive and file comments inside their headers; `rar2-unix-owner.rar` (RAR 2.0
  compression) carries an old Unix-owner block. No current RAR writes these formats. `rar5-symlink-win.rar` holds Windows symbolic links
  and a junction, `rar5-dups.rar` a file followed by eight copies of it, and `rar3-symlink-unix.rar` RAR 3 Unix symbolic links.
- `rar5-links/` holds RAR 5 archives of links and copies written by `generate-rar5-links.sh` with RAR 5.0 or later: `links.rar` has Unix
  symbolic links (to a file, to a directory and to nothing), a hard link and two copies of an identical file stored once
  (`-ol -oh -oi1:1`), and `links_solid.rar` the same in a solid archive. The files they refer to are in `rar5-links/source`.
- `rar13/` holds RAR 1.4 archives written by `generate-rar13.py`, since no program that still runs writes the format: a compressed stream
  of literals and static-mode matches built to drive the decoder's adaptive tables through their limits (`literals.rar`, and
  `encrypted.rar` with the password `secret`), a solid pair, stored files with a directory and an archive comment, a stored encrypted
  file, and a stored file split over `volume.rar` and `volume.r00`. Their sources are in `rar13/source`. UnRAR extracts all of them
  (`unrar t -psecret 'tests/fixtures/rar13/*.rar'`, quoted so that UnRAR expands it), which is what checks the generator.
- `rar20/` holds archives in the RAR 1.5-4.x format compressed with the RAR 2.x algorithm, written by `generate-rar20.py`, since current
  RAR no longer writes it: `lz.rar` (an LZ stream using every kind of symbol, matches on both sides of each length threshold and more
  than 256 KiB of output, plus a small file marked with unpack version 26), `audio.rar` (audio blocks of one to four channels, table
  changes in the middle of a channel cycle, including changes of the channel count, LZ blocks in between, and tables that keep the
  previous code lengths across those changes) and `solid.rar` (six solid
  files: LZ files, the first ending with the second's tables, then audio files that go on from one file to the next). Their sources are
  in `rar20/source`. `encrypted.rar` (password `secret`) holds the LZ file and a stored file under the RAR 2.x block cipher, and a stored
  file marked with unpack version 15 under the RAR 1.5 cipher. The script models the decoder to turn tokens into bytes; UnRAR checks each file's CRC
  (`unrar t 'tests/fixtures/rar20/*.rar'`), so a model that read the format differently would be rejected.
- `rar5-encrypted/` holds RAR 5 archives encrypted with the password `secret`, written by `generate-rar5-encrypted.sh` with RAR 5.0 or
  later: stored files padded to whole AES blocks (`stored.rar`), a solid archive (`solid.rar`), a stored volume set with encrypted
  headers whose large file is cut across four volumes (`volumes.part1.rar` on), and BLAKE2sp checksums keyed with the password
  (`blake2.rar`) and unencrypted (`blake2_plain.rar`). Their sources are in `rar5-encrypted/source`.
- `rar3-aes/` holds RAR 2.9-4.x archives encrypted with AES-128, written by `generate-rar3-aes.py` (RAR 7 no longer writes the format;
  the script uses openssl for AES): `long.rar` has two files with long passwords, which make RAR's key derivation change its own hash
  input, and `headers.rar` has encrypted headers (password `headers`). The passwords are listed in the script. UnRAR extracts both,
  which is what checks the script; a variant without the hash-input change is rejected. Their sources are in `rar3-aes/source`.
- `artwork/` contains original geometric PNG covers. Regenerate them with
  `python3 tests/fixtures/generate-artwork.py`. Artwork tests embed them only in
  disposable media copies; application artwork reading never writes audio tags.
- `AtlMetadataWritingSafetyTests` edits disposable audio copies, preserving the
  committed fixtures. Optional `AIBELL_METADATA_WRITE_TESTS=1` cases use FFmpeg
  to compare decoded PCM hashes before and after each metadata/artwork save.

Generate the media corpus with `tests/fixtures/generate-media.sh`. The synthesized tone contains no third-party recording.

The original PNG artwork fixture also has a JPEG variant for embedded-image
round-trip coverage. Regenerate it with:
`ffmpeg -i artwork/cover.png -frames:v 1 -q:v 3 -y artwork/cover.jpg`.

## AAC program config element fixtures

`aac-pce/` holds AAC-LC from FFmpeg's encoder with `-aac_pce 1`, made by `generate-aac-pce.sh`: ADTS with channel configuration 0 and the PCE
in the first frame only, and MP4 and Matroska remuxes whose AudioSpecificConfig carries the PCE. Input channel *i* of each layout (5.1, 7.1,
6.0(front), quad(side)) is a sine of 300·(*i* + 1) Hz, so `PceTests` can tell which speaker every output channel carries. `config_40` is FFmpeg's 4.0
without `-aac_pce`, for which it writes channel configuration 4 (centre, front pair, back centre) instead of a PCE.
`surround_51.pcm.gz` is FFmpeg's decode of the 5.1 ADTS file, in the PCE's channel order.

FFmpeg is only a partial oracle here. Its encoder writes PCEs that do not follow ISO/IEC 13818-7 §8.5.2.2: the front pair before the centre SCE,
and the LFE of 4.1/5.1/6.1/7.1 as a lone *side* SCE. Its decoder (8.x, measured 2026-12-09) silences channels of several of its own layouts:
6.0(front), 6.1(front), 7.0, 7.1(wide) and more. The tests therefore check each channel's tone, and compare PCM against FFmpeg only for 5.1.

## AAC Main prediction fixtures

`aac-main/` holds AAC Main encodes with prediction made by `generate-aac-main.sh` (FFmpeg's `-profile:a aac_main -aac_pred 1`) from
synthetic noise, tones and clicks, as ADTS and remuxed MP4. `main_ms` and `main_mono` carry FFmpeg's decode as reference (`.pcm.gz`).
`main_stereo` combines prediction with intensity stereo; there FFmpeg's decoder runs the right channel's predictors before intensity stereo,
against ISO/IEC 14496-3 Figure 4.2 and 13818-7 12.2.4, so its reference (`.faad.pcm.gz`) is faad2's decode through GStreamer's `faad`
element, used as a black box. faad2 drops the first frame. `main_pns` adds PNS, which is random, so the tests only count the tools it uses.

## TTA fixtures

`tta/` holds the TTA1 specification's conformance vectors (the `.tta` streams with their `.pcm` references, the Annex B trace
`mono16-impulse-trace.tsv` and `vector-index.tsv`, from the spec's embedded `TTA-Synthetic-Vectors.zip`), plus FFmpeg TTA encodes of synthetic
signals made by `generate-tta.sh`: `stereo_44k_s16` (three frames, also remuxed to Matroska as A_TTA1) and `surround_48k_s24` (24-bit 5.1). As
TTA is lossless, their references are the SHA-256 digests of the source PCM (`.pcm.sha256`).

`protected_utf8.tta` is password-protected (format 2, password `Café-π`): one second of 440 Hz left and 660 Hz right, written by the TTA tests'
encoder (`TtaPasswordTests.WriteProtectedFixture`, run by hand) because FFmpeg's encoder cannot protect files. Its key is the password's raw UTF-8
bytes, which is how FFmpeg reads non-ASCII passwords; `ffmpeg -password 'Café-π' -i protected_utf8.tta -f s16le -` gives back the exact signal.

## AAC LTP fixtures

`aac-ltp/` holds AAC LTP streams (object type 4) written by `LtpSyntheticFixtures` through `generate-aac-ltp.sh`, because FFmpeg's
experimental LTP encoder writes no LTP data. They cover lags reaching the past output, the pending aliased half and the zero half, every
coefficient, TNS (the analysis filter in the LTP loop), common-window pairs with a second LTP set and M/S, long start and stop windows and
KBD shapes. Their references (`.pcm.gz`) are FFmpeg's decodes, which ours match at 16 bits. faad2's decodes match until the first block
that uses LTP and then depart by 45 to 60 dB from both, so they are not used. `ltp_stereo.m4a` is a stream copy into MP4.

## HE-AAC (SBR) fixtures and oracles

`aac-he/` holds short fdkaac encodes made by `generate-aac-he.sh` from synthetic signals (no third-party recordings). `aac-he-synthetic/`
holds LC streams with injected SBR payloads. fdkaac and libfdk-aac (an upstream build pointed to by `AIBELL_FDK_LIB`) are development
tools only: nothing from them is linked into Aibell or shipped, apart from these encoded test signals.

**Oracle licensing (Q7).** The SBR gates compare against ffmpeg's `aac` and `aac_fixed` decoders, and may use GStreamer `faad`, run as
external processes on the fixtures at test time (`OracleHarness`). They are black boxes: no source, tables or reference PCM from them is
stored in the repository, and the tests are skipped when ffmpeg is absent. No GPL code or data enters the repository.

### G31 corpus measurement (2026-12-06)

`scripts/g31-corpus.sh` encodes a throwaway corpus (not committed) and runs the env-gated `G31CorpusTests` over it: 96 fdkaac HE-AAC ADTS
streams of 10 s (pink noise, a sweep, clicks and a mixed tone/noise signal; 32, 44.1 and 48 kHz; mono and stereo; 24, 32, 48 and 64 kbit/s),
19,648 AUs. Native encoder transitions only; artificial splices were not measured. The per-stream cadence figures (header count, HF
return mean and maximum) changed only with the sample rate and signal: bitrate and channel count did not move them, so they rest on about
12 distinct configurations, not 96.

| Metric | Result |
|---|---|
| (a) header AUs with df_env[0] = df_noise[0] = 0 on every channel | 1,982 of 1,982 (100 %); fdkaac sends a header every 8-11 AUs |
| (b) AUs until HF returns after a cut at every AU (Reset, two AUs of pre-roll, P28) | mean 2.77, max 9, over 18,880 cuts; 480 cuts near the end of a stream reached it before the next header |
| (c) coupling switches | 0 (fdkaac kept one coupling mode per stream) |
| (d) count-changing header resets | 0 |
| (c + d) time-coded rows the decoder could not apply (`NoDeltaHistory`) | 1, right after a range failure (below) |
| (e) restoring AUs whose first border is past slot 0 | 2,076 (the clicks streams; the restoring AU still renders HF) |

Four native stereo sweep streams (32 kHz 32 kbit/s, 44.1 kHz 64 kbit/s, 48 kHz 48 and 64 kbit/s) each carry one AU whose time-coded envelope
leaves 0-127 (`EnvelopeRange`, Errata D10). ffmpeg's float and fixed decoders drop HF at the same AU of the 48 kHz 64 kbit/s stream. After
it, P28 restores HF from the next frequency-coded rows (two AUs later there) while ffmpeg waits for the next header (nine AUs later): with
the Aibell policy the band returns about 0.3 s earlier. The longest wait for HF after a cut was 8 AUs at a 16 kHz core (0.51 s), 7 at
22.05 kHz (0.33 s) and 9 at 24 kHz (0.38 s).

## Encrypted MP4 fixtures

`mp4-encrypted/` holds MP4 files whose audio is encrypted with ISO/IEC 23001-7 Common Encryption, next to the clear files they were made from
(`aac.m4a`, `aac-frag.m4a`, `alac.m4a`, `opus.mp4`, `opus-frag.mp4`; GSM uses `gsm/tone_8k.mov`). `generate-mp4-encrypted.sh` makes them
with two independent encryptors: FFmpeg's MP4 muxer (`-encryption_scheme cenc-aes-ctr` over the clear packets, the `*-ffmpeg` files, whose IVs
are random, so they change at each run) and `mp4-encrypt.py`, written from ISO/IEC 23001-7, for what FFmpeg cannot write: `cens` and `cbcs`
with and without a pattern, `cbc1`, subsamples, 16-byte IVs, auxiliary information found only through `saiz`/`saio` (one offset, or one per
chunk or track run: the `*-split` files), PIFF's `uuid` sample encryption box (`*-piff`), key rotation through encryption sample groups
(`*-rotate`: every other sample is in a `seig` group with the key `ffeeddccbbaa99887766554433221100`, key ID
`fedcba9876543210fedcba9876543210`), and fragmented files. The script checks that FFmpeg's decryption (`-decryption_key`) of every file
gives the clear file's audio, except the ALAC ones (FFmpeg cannot decode its own encrypted ALAC), the PIFF ones (FFmpeg 6.1 ignores the
`uuid` box; it holds byte for byte the `senc` content of a checked file) and the key rotation ones (FFmpeg has no `seig` support). Every encrypted file holds the
clear file's packets once decrypted, so the tests require its decode to equal the clear file's sample for sample. The key is
`00112233445566778899aabbccddeeff`, the key ID `0123456789abcdef0123456789abcdef`; the signals are synthetic.

## Encrypted Matroska fixtures

`matroska-encrypted/` holds WebM and Matroska files whose audio track is encrypted as the WebM encryption specification describes
(`ContentEncAlgo` 5, AES-128-CTR), made by `generate-matroska-encrypted.sh` from clear files of `matroska-codecs/` and `xiph-containers/`
(Opus, Vorbis, AAC, FLAC, MP3, ALAC, PCM and GSM through `A_MS/ACM`). `mka-encrypt.py`, written from the specification and encrypting with
Python's `cryptography` package, writes them: frames encrypted whole, clear frames among encrypted ones, partitioned frames with odd and even
numbers of offsets, laced blocks, and an 8-byte key ID. FFmpeg cannot decrypt WebM, so no second tool checks them; the frame format was compared with
Chromium's WebM parser by reading only. Every file holds the clear
file's frames once decrypted, so the tests require its decode to equal the clear file's sample for sample. The key and key ID are the ones of
the encrypted MP4 fixtures (`webm-opus-kid8.webm`: key ID `0011223344556677`).

## ADPCM fixtures

`adpcm/` holds IMA ADPCM (0x0011), Microsoft ADPCM (0x0002) and Yamaha ADPCM (0x0020) WAVE files and IMA4 AIFF-C files, encoded by FFmpeg
(`adpcm_ima_wav`, `adpcm_ms`, `adpcm_yamaha`, `adpcm_ima_qt`) by `generate-adpcm.sh` from a synthetic tone plus noise and a clipped 97 Hz
tone. Each has FFmpeg's own decode as `<name>.s16.gz`, and the decoders must match it sample for sample. FFmpeg writes the Yamaha files with a
block size of 1024 bytes, which the decoder ignores: the stream has no block headers.

The G.721 (0x0040) and G.723 (0x0014) files (`g72*`) hold FFmpeg's `adpcm_g726` codes at 32, 24 and 40 kbit/s, which FFmpeg writes only
in its raw format 0x0045. `g72x-antex.py` rewraps them in the Antex layout of Microsoft's Multimedia Standards Update (sub-blocks of 8
frames, most significant bit first, stereo built from two mono encodes, and in the `_aux` files 2 or 4 bytes of auxiliary data at the start
of each block), and writes the codes themselves as `<name>.codes.gz`, one byte each in frame order. The tests decode those codes directly
and require the WAVE file to decode the same. FFmpeg's G.726 decoder does not follow the Recommendation bit for bit: it drifts (51, 40 and
17 dB from this decoder at 32, 24 and 40 kbit/s), and on the clipped tone some of its samples differ by nearly 65 536, so its decode of the plain mono files
(`<name>.s16.gz`) only bounds the error. The arithmetic is checked against all 80 G.726 Appendix II test sequences (every rate, 16 kbit/s
included; from reset and after homing; the cross-law sets), which the ITU publishes but which are not committed here: set
`AIBELL_G726_VECTORS` to the folder holding their `DISK1` (μ-law) and `DISK2` (A-law) folders. Their files end with a shorter line and a
checksum, which the tests verify.

## Sun audio fixtures

`au/` holds Sun audio files written by FFmpeg by `generate-au.sh`: μ-law, A-law, 8-, 16-, 24- and 32-bit PCM and 32- and 64-bit float, all
from one 16-bit source (a tone plus noise), with FFmpeg's decode of each as `<name>.s16.gz`; every one must decode to it exactly. The G.721
and G.723 files hold FFmpeg's `adpcm_g726le` codes at 32, 24 and 40 kbit/s (and a clipped tone at 32 kbit/s). Their reference is the codes
themselves, `<name>.codes.gz`, taken from FFmpeg's `adpcm_g726` encode of the same source in a WAVE file, where they are packed most
significant bit first: the tests decode the codes and require the `.au` file, packed least significant bit first, to decode the same.
FFmpeg writes encoding 23 (G.721) for every rate, so the script patches the 24 and 40 kbit/s files' headers to Sun's encodings 25 and 26.

## GSM 6.10 fixtures

`gsm/` holds short GSM 6.10 WAVE files (Microsoft's 65-byte packing, format 0x0031) encoded by FFmpeg's `libgsm_ms` from synthetic signals by
`generate-gsm.sh`, each with FFmpeg's own decode as `<name>.s16.gz`. The decoder follows the fixed-point description of ETSI EN 300 961 and must
match these sample for sample. No written description of the 65-byte packing was found: its bit order was worked out against these references
(black-box testing).
`busy_8k.gsm` (raw), `tone_8k.aifc` (AIFF-C `GSM `, wrapped by the script since FFmpeg cannot write it) and `tone_8k.mov` (QuickTime `agsm`)
hold the same encodes in the plain 33-byte packing, so they decode to the references of their WAVE twins; the script checks that FFmpeg decodes
them so too. `sine_8k.gsm` is a pure 440 Hz tone, which a seek that starts from a cold decoder never plays right (about 30 dB off at any
pre-roll); the seek tests repeat its steady frames into four-minute files and check that seeks are exact: at once when the background scan can read the file, after playing otherwise. `busy_8k` (ten seconds of loud, limited music) is the seek regression file: the decoder needs 40 blocks of pre-roll before every seek
target in it is sample-exact.

## WMA fixtures

`wma/` holds short WMA 1 and WMA 2 files encoded by FFmpeg from a synthetic signal by `generate-wma.sh`, each with FFmpeg's own decode
(`<name>.s16.gz`) as the black-box reference; FFmpeg's encoder writes fixed blocks without the bit reservoir. The two `crafted_*` files
there are written by the test project's `CraftedStreams` from fixed seeds (v1 without noise mode, and variable blocks without the reservoir)
and decoded by FFmpeg the same way. `wma-spec/` holds the WMA
Standard conformance fixtures of Annex B of the "Windows Media Audio bitstream specification" (its `WMA-Synthetic-Vectors.zip`): codec
packets in RIFF/WAVE and in ASF with the measured PCM. The reservoir and variable block sizes are covered by synthetic streams built in
`ReservoirTests`; for real encoder output, point `AIBELL_WMA_COMPARE_DIR` at a folder of `name.wma` files with `name.f32` reference decodes
(for example `ffmpeg -i name.wma -f f32le name.f32`) and run `ReferenceComparisonTests`. Such files stay out of the repository. `wma/tags.wma` carries FFmpeg's ASF tags (Content Description and Extended Content Description: title, artist, album, album artist, composer, genre, track and disc numbers, date, comment, copyright and ReplayGain) and has no reference decode. `wma/markers.wma` has two chapters, which FFmpeg's ASF muxer writes as a Marker Object ("Intro" at 0 ms and "Verse" at 300 ms); it has no reference decode either.

## Vorbis floor 0 fixture

No encoder has written Vorbis floor type 0 since libVorbis 1.0, so `vorbis/floor0_stereo.ogg` is built by the test project
(`VorbisFloor0Tests.BuildFixture`, from a fixed seed; a test checks the committed bytes still match). Like the encoders of that time, it puts the
first audio packets on the setup header's page. `floor0_stereo.f32.gz` is libvorbis's decode of it, made as a black box with
`gst-launch-1.0 filesrc location=floor0_stereo.ogg ! oggdemux ! vorbisdec ! audio/x-raw,format=F32LE ! filesink location=floor0_stereo.f32`
and then `gzip -9 -n`. (`oggdec` stops early on such streams; GStreamer decodes them in full.) A real floor-0 recording from 2000
(libVorbis beta 1/2, 5 min 7 s) was also checked against the same decoder during development: same length, 92 dB SNR. It is not committed.

## Opus in-band FEC

`opus/fec_silk_wb.opus` (SILK-only wideband, mono, 32 kbit/s) and `opus/fec_hybrid_stereo.opus` (hybrid, 40 kbit/s) are encoded by FFmpeg's
libopus with forward error correction on (`-fec 1 -packet_loss 20`), from a synthetic voiced signal. `generate-opus-fec.sh` compiles a small C
helper against libopus that drops two packets, the first at or after audio packets 10 and 30 whose successor carries LBRR data for them (found
by decoding both ways from a copy of the decoder state), lists them in `<name>.lost.txt`, and stores libopus's decode with each recovered by
`opus_decode(..., decode_fec = 1)` as `<name>.lost.f32.gz` (no pre-skip or end trimming).

## Ambisonic Opus

`opus-ambisonics/` holds Ogg Opus files with channel mapping families 2 and 3 (RFC 8486): first-order ambisonics (`family2_foa`,
`family3_foa`), first order with a non-diegetic stereo pair (`family2_foa_stereo`) and second order (`family3_soa`), each input channel a tone
of its own. `generate-opus-ambisonics.sh` compiles a small C helper against libopus 1.3 or later (FFmpeg writes family 2 but not family 3,
which needs libopus's projection API), encodes 20 ms packets, writes the Ogg pages itself, and stores libopus's own multistream or projection
decode of the same packets as `<name>.f32.gz`, pre-skip and end trimming applied.

## Opus and Vorbis outside Ogg

`xiph-containers/` holds Ogg Opus and Ogg Vorbis fixtures from `opus/`, `opus-surround/` and `vorbis/` remuxed unchanged by FFmpeg into WebM,
Matroska audio and MP4 (`generate-xiph-containers.sh`). The packets are the Ogg files' own, so the Matroska and MP4 decoders must give exactly
what the Ogg decoders give. Shapes FFmpeg does not write (laced blocks, BlockGroups, unknown sizes, header stripping, encryption) are built
from the same frames by the Matroska test project's `MatroskaBuilder`. `opus_long_frag.mp4` and `opus_6ch_frag.mp4` are fragmented MP4 (an empty sample
table, then fragments of about 100 ms) and must decode exactly like their Ogg sources too. `tagged_vorbis_live.mka` is `tagged_vorbis.mka` written by FFmpeg
to a pipe: its Segment has an unknown size, as a live recording's has, and the tag writer must tag it.

`matroska-codecs/` holds AAC, FLAC, MPEG audio and PCM fixtures from `aac-mp4/`, `aac-he/`, `flac/`, `mp3/`, `mp3-layer2/` and `generated/`
remuxed unchanged by FFmpeg into Matroska audio (`generate-matroska-codecs.sh`); the big-endian PCM files are the same WAV audio rewritten as
`pcm_s16be` and `pcm_s24be`. The AAC streams are also remuxed into MP4 files without an edit list or iTunSMPB (`aac_stereo.m4a`, `aac_6ch.m4a`,
`he_aac_ps.m4a`) so the MP4 decoder plays the same whole media. The ALAC files of `alac/` and the IMA and Microsoft ADPCM WAV files of `adpcm/`
(and `gsm/tone_8k.wav`, GSM 6.10) are remuxed the same way (`A_ALAC`, and `A_MS/ACM` with the WAVEFORMATEX as private data). Each `.mka` must decode exactly like its source. `multitrack.mka` holds three audio tracks for track selection: AC-3 (encoded from `generated/fixture.wav`; not decoded by this library), then `generated/fixture.opus` (English, the default track) and `generated/fixture.flac` (a French track named "Commentary") copied unchanged. `chapters.mka` is `flac_stereo.mka` with two chapters added from an FFmpeg metadata file ("Opening" 0–150 ms and "Second part" 150–400 ms).
`cover_vorbis.mka` is `xiph-containers/vorbis_stereo.mka` with `artwork/cover.jpg` and `artwork/back.png` attached as `cover.jpg` and
`back.png` (FFmpeg's layout: the Attachments element before the clusters, with a SeekHead entry); the cover art writer must keep its audio
and other attachments.

`alac-apple/a16_stereo_switch.m4a` and `a16_stereo_switch_frag.m4a` join `a16_stereo_frame1000.m4a` and `a16_stereo_frame16384.m4a` into one
track with two sample entries (`alac-splice.py`, run by `generate-alac-apple.sh`): the second half's chunk, or its movie fragment's `tfhd`, names
the second entry. They must decode as the two references joined end to end. FFmpeg decodes only the first half of them.

`alac/s16_stereo_44k_deep.caf`, `s16_mono_8k.caf`, `s24_stereo_96k.caf` and `s16_6ch_48k.caf` are the packets of the `.m4a` files of the same
names remuxed by FFmpeg into Core Audio Format files (`generate-alac.sh`), and must decode to the same `.pcm.gz` references. FFmpeg writes
the magic cookie in its `frma`/`alac` atoms, puts the packet table after the audio data, and counts the last, partial packet as whole in it.
The CAF tests also build CAF files from the MP4 fixtures' packets, with priming and remainder frames, an unknown data size and damage.

## LOAS/LATM fixtures

`latm/` holds ADTS fixtures remuxed unchanged by FFmpeg into LOAS/LATM (`generate-latm.sh`): `ms_22k_stereo.latm` (AAC-LC, the
StreamMuxConfig every 20 elements), `ms_22k_stereo_smc1.latm` (the same with it in every element), `noise_44k_ps.latm` (HE-AAC v2 from
`aac-he/`) and `config_40.latm` (channel configuration 0 with a program config element, from `aac-pce/`). Each must decode exactly like its
ADTS source. The syntax FFmpeg does not write (audioMuxVersion 1, several sub-frames, fixed frame lengths, other data, length escapes, junk
and damage) is built by `LoasAacDecoderTests` from the same access units.

## CAF fixtures

`caf/` is made by `generate-caf.sh`: FFmpeg writes CAF files from synthetic signals made in the script (a stereo tone with noise at
44.1 kHz, a 24-bit 5.1 one at 48 kHz, a 32-bit stereo one at 48 kHz and a 24-bit one stored as floats).
- Linear PCM (`s16be_`, `s16le_`, `s32be_`, `f32le_`, `f64be_`, and `s24le_6ch_48k.caf`, whose `chan` chunk is FFmpeg's 5.1 tag): the
  decoder must reproduce the signal bit for bit (`<signal>.pcm.gz`, interleaved little-endian 32-bit integers holding the samples shifted up
  to 32 bits).
- μ-law, A-law and IMA4 (`ulaw_`, `alaw_`, `ima4_stereo_44k.caf`): FFmpeg also writes the same encoding to AIFF-C (`.aifc`), which the
  AIFF decoder must decode identically.
- MPEG audio (`mp2_`, `mp3_stereo_44k.caf`): the same frames are also copied out bare (`.mp2`, `.mp3`), which the MPEG audio decoder must
  decode identically.
- FLAC and Opus (`flac_stereo_44k.caf`, `opus_stereo_48k.caf`): FFmpeg copies the frames of `flac_stereo_44k.flac` and the Ogg Opus file
  `opus_stereo_48k.opus` into CAF, and their decoders must decode the CAF files identically. FFmpeg writes FLAC into CAF without a magic
  cookie and with a wrong frame count, so the script adds the cookie (a 'dfLa' box holding the FLAC file's STREAMINFO) and sets the frames
  per packet and the packet table's counts. The Opus file is left as FFmpeg writes it (no cookie, no priming frames, a wrong frame count);
  the tests patch in a cookie or a packet table.

FFmpeg cannot write AAC into CAF, so the CAF tests build AAC files in memory from the frames of `aac/ms_22k_stereo.aac`, with a magic
cookie and packet table written from the specification; they must decode like the ADTS file. FFmpeg writes no marker, region, instrument
or MIDI chunks either: `CafMetadataTests` builds them.

## QCELP fixtures

`qcelp/` holds synthetic QCELP 13K files written by `generate-qcelp.py`. No free encoder writes QCELP (FFmpeg only decodes it), so the script
draws random transmission codes for every rate, keeps the ones the decoder accepts (the LSP and gain bounds of 3GPP2 C.S0020-0 section
2.4.8.7.3, pitch lags below 140.5) and packs them as the standard's packet tables lay them out. It reads the tables from
`src/Aibell.Audio.Qcelp/QcelpTables.g.cs` and is deterministic.

- `mixed.qcp`: variable rate (RFC 3625), 250 frames of Rate 1, 1/2, 1/4 and 1/8 in runs, with three blank frames.
- `fixed.qcp`: fixed rate, 100 Rate 1 frames in 35-byte packets.
- `special.qcp`: frames the decoder plays as erasures (erasure packets, reserved bits set, an all-ones Rate 1/8 frame, an invalid fractional
  lag, LSPs out of bounds, jumping Rate 1/4 gains), then a rate octet with no frame size, which ends the audio.
- `sqcp.3g2` and `mp4a.3g2`: the frames of `mixed.qcp`, ten to a sample, as an 'sqcp' sample entry and as 'mp4a' with object type 0xE1
  (3GPP2 C.S0050-B section 8.4.6). Both must decode exactly like `mixed.qcp`.

The tests compare `mixed.qcp` and `fixed.qcp` with FFmpeg's `qcelp` decoder when it is installed, frame by frame (median correlation and SNR),
not sample for sample: FFmpeg departs from the standard's postfilter and Rate 1/4 and 1/8 rounding (see the QCELP wiki page). It also skips
blank frames, decodes only the first frame of each 3G2 sample, and decodes some Rate 1/4 frames differently when their LSP frequencies are
close together. The generator therefore keeps every other frequency at least 0.08 apart.
