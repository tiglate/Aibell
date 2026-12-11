# Migration Fixtures

Fixtures in this directory are synthetic and safe to redistribute. Do not commit personal music libraries or copied user databases.

- `generated/` contains committed one-second tone files in common codecs so tests do not depend on FFmpeg. `generate-media.sh` reproducibly refreshes them.
- `generated/variants/` holds tag and format variants (Unicode ID3v2.4, ID3v2.3 + ID3v1, lyrics, MP4 chapters, two FLAC pictures, repeated Vorbis fields, 8/24-bit and float WAV, 24-bit FLAC). Refresh with `generate-variants.sh`; `MetadataVariantTests` characterizes how each is read.
- `rar/` holds RAR 3/4 and RAR 5 archives of small synthetic files (`rar/source`) and two `.rsn` sets of synthetic SPC files, made with the RAR command-line tool by
  `generate-rar.sh` (writing the 3/4 format needs RAR 6.x or older; set `RAR`). They test `Aibell.Archive.Rar` and the RSN track handling.
  `r5_volumes*.partN.rar` are RAR 5 volume sets (RAR 7 writes no RAR 3/4 volumes; those tests cut single archives in two themselves, and
  `songs4_volumes.rsn` with `songs4_volumes.r00` is `songs4.rsn` cut the same way by `generate-rar.sh`, which UnRAR extracts), and
  `r4_encrypted`, `r5_encrypted` and `r5_encrypted_headers` check that encryption is refused.
- `fixture.m3u` and `podcast.xml` exercise playlist and podcast parsing.
- `corrupt.mp3` is intentionally invalid and must produce a per-item import error.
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
(for example `ffmpeg -i name.wma -f f32le name.f32`) and run `ReferenceComparisonTests`. Such files stay out of the repository.

## Vorbis floor 0 fixture

No encoder has written Vorbis floor type 0 since libVorbis 1.0, so `vorbis/floor0_stereo.ogg` is built by the test project
(`VorbisFloor0Tests.BuildFixture`, from a fixed seed; a test checks the committed bytes still match). Like the encoders of that time, it puts the
first audio packets on the setup header's page. `floor0_stereo.f32.gz` is libvorbis's decode of it, made as a black box with
`gst-launch-1.0 filesrc location=floor0_stereo.ogg ! oggdemux ! vorbisdec ! audio/x-raw,format=F32LE ! filesink location=floor0_stereo.f32`
and then `gzip -9 -n`. (`oggdec` stops early on such streams; GStreamer decodes them in full.) A real floor-0 recording from 2000
(libVorbis beta 1/2, 5 min 7 s) was also checked against the same decoder during development: same length, 92 dB SNR. It is not committed.

## Opus and Vorbis outside Ogg

`xiph-containers/` holds Ogg Opus and Ogg Vorbis fixtures from `opus/`, `opus-surround/` and `vorbis/` remuxed unchanged by FFmpeg into WebM,
Matroska audio and MP4 (`generate-xiph-containers.sh`). The packets are the Ogg files' own, so the Matroska and MP4 decoders must give exactly
what the Ogg decoders give. Shapes FFmpeg does not write (laced blocks, BlockGroups, unknown sizes, header stripping, encryption) are built
from the same frames by the Matroska test project's `MatroskaBuilder`. `opus_long_frag.mp4` and `opus_6ch_frag.mp4` are fragmented MP4 (an empty sample
table, then fragments of about 100 ms) and must decode exactly like their Ogg sources too.

`matroska-codecs/` holds AAC, FLAC, MPEG audio and PCM fixtures from `aac-mp4/`, `aac-he/`, `flac/`, `mp3/`, `mp3-layer2/` and `generated/`
remuxed unchanged by FFmpeg into Matroska audio (`generate-matroska-codecs.sh`); the big-endian PCM files are the same WAV audio rewritten as
`pcm_s16be` and `pcm_s24be`. The AAC streams are also remuxed into MP4 files without an edit list or iTunSMPB (`aac_stereo.m4a`, `aac_6ch.m4a`,
`he_aac_ps.m4a`) so the MP4 decoder plays the same whole media. The ALAC files of `alac/` and the IMA and Microsoft ADPCM WAV files of `adpcm/`
(and `gsm/tone_8k.wav`, GSM 6.10) are remuxed the same way (`A_ALAC`, and `A_MS/ACM` with the WAVEFORMATEX as private data). Each `.mka` must decode exactly like its source.
`cover_vorbis.mka` is `xiph-containers/vorbis_stereo.mka` with `artwork/cover.jpg` and `artwork/back.png` attached as `cover.jpg` and
`back.png` (FFmpeg's layout: the Attachments element before the clusters, with a SeekHead entry); the cover art writer must keep its audio
and other attachments.

`alac-apple/a16_stereo_switch.m4a` and `a16_stereo_switch_frag.m4a` join `a16_stereo_frame1000.m4a` and `a16_stereo_frame16384.m4a` into one
track with two sample entries (`alac-splice.py`, run by `generate-alac-apple.sh`): the second half's chunk, or its movie fragment's `tfhd`, names
the second entry. They must decode as the two references joined end to end. FFmpeg decodes only the first half of them.
