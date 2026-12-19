#!/usr/bin/env bash
# Regenerates tests/fixtures/xiph-containers: existing Ogg Opus and Ogg Vorbis fixtures remuxed unchanged by FFmpeg (a development tool only;
# nothing of it is linked or shipped) into WebM, Matroska audio (.mka) and MP4. The packets are the same as in the Ogg files, so the decoders of
# these containers must give exactly what the Ogg decoders give, trimmed the same way.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/xiph-containers"
rm -rf "$out"
mkdir -p "$out"
command -v ffmpeg >/dev/null || { echo "ffmpeg is required to generate these fixtures." >&2; exit 1; }

remux() { # source name extension [ffmpeg options...]
    local source="$1" name="$2" extension="$3"
    shift 3
    ffmpeg -hide_banner -loglevel error -y -i "$here/$source" -map 0:a -c copy "$@" "$out/$name.$extension"
}

remux opus/hybrid_stereo_swb.opus opus_stereo webm
remux opus/hybrid_stereo_swb.opus opus_stereo mka
remux opus/hybrid_stereo_swb.opus opus_stereo mp4
remux opus/silk_mono_nb.opus opus_mono mp4
remux opus/long_48k.opus opus_long mp4
remux opus/long_48k.opus opus_long webm
remux opus-surround/surround_6ch.opus opus_6ch mka
remux opus-surround/surround_6ch.opus opus_6ch mp4
# Fragmented MP4: an empty sample table, then movie fragments of about 100 ms (several trun runs per file).
remux opus/long_48k.opus opus_long_frag mp4 -movflags frag_keyframe+empty_moov+default_base_moof -frag_duration 100000
remux opus-surround/surround_6ch.opus opus_6ch_frag mp4 -movflags frag_keyframe+empty_moov+default_base_moof -frag_duration 100000
remux vorbis/stereo_44k_q3.ogg vorbis_stereo webm
remux vorbis/stereo_44k_q3.ogg vorbis_stereo mka
remux vorbis/surround_48k_q4.ogg vorbis_6ch mka
# Tags as FFmpeg writes them: the title in the segment information, the rest as one Tag without a target level.
remux vorbis/stereo_44k_q3.ogg tagged_vorbis mka -metadata title="Tagged Title" -metadata artist="Tagged Artist" -metadata album="Tagged Album" \
    -metadata album_artist="Tagged Album Artist" -metadata genre="Tagged Genre" -metadata composer="Tagged Composer" -metadata comment="Tagged Comment" \
    -metadata track="3/9" -metadata disc="2/2" -metadata date="2001-05-17"
# The same file written to a pipe, which FFmpeg cannot seek back in: the Segment has an unknown size, as in a live recording.
ffmpeg -hide_banner -loglevel error -i "$out/tagged_vorbis.mka" -c copy -f matroska - > "$out/tagged_vorbis_live.mka"
ls -l "$out"
