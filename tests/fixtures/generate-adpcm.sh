#!/usr/bin/env bash
# Regenerates tests/fixtures/adpcm: 4-bit ADPCM files encoded by FFmpeg (a development tool only; nothing of it is linked or shipped) from a
# synthetic tone plus noise, with FFmpeg's own decode of each as the black-box reference (<name>.s16.gz, interleaved little-endian 16-bit
# samples of every block, padding included). ADPCM decoding is integer arithmetic, so the managed decoders must match it sample for sample.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/adpcm"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$out"

src() { # name rate channels seconds
    ffmpeg -hide_banner -loglevel error -y -f lavfi -i "sine=frequency=440:sample_rate=$2:duration=$4" \
        -f lavfi -i "anoisesrc=r=$2:d=$4:a=0.3:seed=7" -filter_complex "[0][1]amix=inputs=2:normalize=0,volume=1.4" -ac "$3" -c:a pcm_s16le "$work/$1.wav"
}
ref() { # file
    ffmpeg -hide_banner -loglevel error -y -i "$1" -f s16le -c:a pcm_s16le - | gzip -n -9 > "$1.s16.gz"
}

src stereo 22050 2 0.3
src mono 11025 1 0.4
# Full-scale clipping drives the step index to its top and the MS delta far up.
ffmpeg -hide_banner -loglevel error -y -f lavfi -i "sine=frequency=97:sample_rate=8000:duration=0.4" -af "volume=30" -c:a pcm_s16le "$work/loud.wav"

ffmpeg -hide_banner -loglevel error -y -i "$work/stereo.wav" -c:a adpcm_ima_wav "$out/ima_stereo_22k.wav"
ffmpeg -hide_banner -loglevel error -y -i "$work/mono.wav" -c:a adpcm_ima_wav -block_size 256 "$out/ima_mono_11k.wav"
ffmpeg -hide_banner -loglevel error -y -i "$work/loud.wav" -c:a adpcm_ima_wav "$out/ima_loud_8k.wav"
ffmpeg -hide_banner -loglevel error -y -i "$work/stereo.wav" -c:a adpcm_ms "$out/ms_stereo_22k.wav"
ffmpeg -hide_banner -loglevel error -y -i "$work/mono.wav" -c:a adpcm_ms -block_size 256 "$out/ms_mono_11k.wav"
ffmpeg -hide_banner -loglevel error -y -i "$work/loud.wav" -c:a adpcm_ms "$out/ms_loud_8k.wav"
ffmpeg -hide_banner -loglevel error -y -i "$work/stereo.wav" -c:a adpcm_ima_qt "$out/ima4_stereo_22k.aifc"
ffmpeg -hide_banner -loglevel error -y -i "$work/mono.wav" -c:a adpcm_ima_qt "$out/ima4_mono_11k.aifc"
ffmpeg -hide_banner -loglevel error -y -i "$work/loud.wav" -c:a adpcm_ima_qt "$out/ima4_loud_8k.aifc"
for f in "$out"/*.wav "$out"/*.aifc; do ref "$f"; done
echo "Generated ADPCM fixtures in $out"
