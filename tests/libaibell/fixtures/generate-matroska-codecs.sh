#!/usr/bin/env bash
# Regenerates tests/fixtures/matroska-codecs: existing AAC, FLAC, MPEG audio and PCM fixtures remuxed unchanged by FFmpeg (a development tool only;
# nothing of it is linked or shipped) into Matroska audio (.mka). The packets are the same as in the source files, so the Matroska decoder must
# give what the decoders of those files give. The AAC streams are also put in MP4 files without an edit list or iTunSMPB, so both play the whole
# media.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/matroska-codecs"
rm -rf "$out"
mkdir -p "$out"
command -v ffmpeg >/dev/null || { echo "ffmpeg is required to generate these fixtures." >&2; exit 1; }

remux() { # source name extension [ffmpeg options...]
    local source="$1" name="$2" extension="$3"
    shift 3
    ffmpeg -hide_banner -loglevel error -y -i "$here/$source" -map 0:a -c copy "$@" "$out/$name.$extension"
}

remux aac-mp4/noedit_stereo_44k.m4a aac_stereo mka
remux aac-mp4/noedit_stereo_44k.m4a aac_stereo m4a -use_editlist 0 -map_metadata -1
remux aac-mp4/surround_48k.m4a aac_6ch mka
remux aac-mp4/surround_48k.m4a aac_6ch m4a -use_editlist 0 -map_metadata -1
remux aac-he/noise_44k_ps.aac he_aac_ps mka
remux aac-he/noise_44k_ps.aac he_aac_ps m4a -use_editlist 0
remux flac/s16_stereo_44k.flac flac_stereo mka
remux flac/s16_surround_48k.flac flac_6ch mka
remux mp3/mpeg1_44k_stereo_128k.mp3 mp3_stereo mka
remux mp3-layer2/enc_32k_stereo_256k.mp2 mp2_stereo mka
remux generated/fixture.wav pcm_s16_mono mka
remux generated/variants/pcm-u8-mono-8k.wav pcm_u8_mono mka
remux generated/variants/pcm-s24-stereo-48k.wav pcm_s24_stereo mka
remux generated/variants/pcm-f32-stereo-44k.wav pcm_f32_stereo mka
remux alac/s16_stereo_44k.m4a alac_stereo mka
remux alac/s24_stereo_96k.m4a alac_s24_stereo mka
remux alac/s16_6ch_48k.m4a alac_6ch mka
remux adpcm/ima_stereo_22k.wav ima_stereo mka
remux adpcm/ms_stereo_22k.wav ms_adpcm_stereo mka
remux gsm/tone_8k.wav gsm_mono mka
ffmpeg -hide_banner -loglevel error -y -i "$here/generated/fixture.wav" -c:a pcm_s16be "$out/pcm_s16be_mono.mka"
ffmpeg -hide_banner -loglevel error -y -i "$here/generated/variants/pcm-s24-stereo-48k.wav" -c:a pcm_s24be "$out/pcm_s24be_stereo.mka"
# Cover art as attachments (the Matroska cover art convention's "cover.jpg", and another picture).
ffmpeg -hide_banner -loglevel error -y -i "$here/xiph-containers/vorbis_stereo.mka" -map 0:a -c copy \
    -attach "$here/artwork/cover.jpg" -metadata:s:t:0 mimetype=image/jpeg -metadata:s:t:0 filename=cover.jpg \
    -attach "$here/artwork/back.png" -metadata:s:t:1 mimetype=image/png -metadata:s:t:1 filename=back.png "$out/cover_vorbis.mka"
# Three audio tracks for track selection: AC-3 (not decoded here) first, Opus (English, the default) and FLAC (a French commentary).
ffmpeg -hide_banner -loglevel error -y -i "$here/generated/fixture.wav" -i "$here/generated/fixture.opus" -i "$here/generated/fixture.flac" \
    -map 0:a -map 1:a -map 2:a -c:a:0 ac3 -c:a:1 copy -c:a:2 copy -metadata:s:a:0 language=eng -metadata:s:a:1 language=eng \
    -metadata:s:a:2 language=fre -metadata:s:a:2 title=Commentary -disposition:a:0 0 -disposition:a:1 default -disposition:a:2 0 \
    "$out/multitrack.mka"
# Two chapters (FFmpeg's metadata format; it writes them as one ordinary edition with an English ChapterDisplay each).
chapters="$(mktemp)"
trap 'rm -f "$chapters"' EXIT
printf ';FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=150\ntitle=Opening\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=150\nEND=400\ntitle=Second part\n' > "$chapters"
ffmpeg -hide_banner -loglevel error -y -i "$out/flac_stereo.mka" -i "$chapters" -map 0:a -map_metadata 1 -map_chapters 1 -c copy "$out/chapters.mka"
ls -l "$out"
