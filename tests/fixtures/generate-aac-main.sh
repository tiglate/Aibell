#!/usr/bin/env bash
# AAC Main with prediction (FFmpeg's -profile:a aac_main -aac_pred 1), 44.1 kHz, 3 s. The source is correlated stereo pink noise with a 330 Hz
# tone and a click every 0.75 s (for short windows):
# - main_stereo: prediction with intensity stereo, no PNS. Its reference is faad2's decode (GStreamer's faad element, a black box): FFmpeg's
#   decoder runs the right channel's predictors before intensity stereo (see AacDecoder.Reconstruct), so here its output is not the spec's.
# - main_ms: prediction without intensity stereo, FFmpeg's decode as reference (FFmpeg and faad2 agree there).
# - main_pns: prediction, intensity stereo and PNS together (PNS is random, so the tests only count the tools).
# - main_mono: a mono tone with prediction, FFmpeg's decode as reference.
# Each ADTS file is also remuxed to MP4. References are interleaved s16le; FFmpeg keeps the first (silent) frame, faad2 drops it.
set -euo pipefail
command -v ffmpeg >/dev/null || { echo "ffmpeg is required to generate AAC fixtures." >&2; exit 1; }
command -v gst-launch-1.0 >/dev/null || { echo "GStreamer with the faad element is required for the main_stereo reference." >&2; exit 1; }
out="$(cd "$(dirname "$0")" && pwd)/aac-main"
mkdir -p "$out"

source_args=(-f lavfi -i "anoisesrc=color=pink:sample_rate=44100:duration=3:seed=7"
    -f lavfi -i "anoisesrc=color=pink:sample_rate=44100:duration=3:seed=8"
    -f lavfi -i "sine=frequency=330:sample_rate=44100:duration=3"
    -f lavfi -i "aevalsrc=if(lt(mod(t\,0.75)\,0.003)\,0.7\,0):s=44100:d=3"
    -filter_complex "[0:a]volume=0.3,asplit=2[n0a][n0b];[1:a]volume=0.1[n1];[2:a]volume=0.4,asplit=2[s0][s1];[3:a]asplit=2[c0][c1];[n0a][s0][c0]amix=inputs=3:normalize=0[l];[n0b][s1][n1][c1]amix=inputs=4:normalize=0[r];[l][r]amerge=inputs=2[a]"
    -map "[a]")

encode() {
    local name="$1"; shift
    ffmpeg -hide_banner -loglevel error -y "$@" -c:a aac -profile:a aac_main -aac_pred 1 -f adts "$out/$name.aac"
    ffmpeg -hide_banner -loglevel error -y -i "$out/$name.aac" -c:a copy -map_metadata -1 -fflags +bitexact "$out/$name.m4a"
}

encode main_stereo "${source_args[@]}" -aac_is 1 -aac_pns 0 -b:a 96k
encode main_ms "${source_args[@]}" -aac_is 0 -aac_pns 0 -b:a 96k
encode main_pns "${source_args[@]}" -aac_is 1 -aac_pns 1 -b:a 64k
encode main_mono -f lavfi -i "sine=frequency=440:sample_rate=44100:duration=3" -ac 1 -b:a 64k

gst-launch-1.0 -q filesrc location="$out/main_stereo.aac" ! aacparse ! faad ! audioconvert ! audio/x-raw,format=S16LE \
    ! filesink location=/dev/stdout | gzip -9n > "$out/main_stereo.faad.pcm.gz"
for name in main_ms main_mono; do
    ffmpeg -hide_banner -loglevel error -y -i "$out/$name.aac" -f s16le -acodec pcm_s16le - | gzip -9n > "$out/$name.pcm.gz"
done
