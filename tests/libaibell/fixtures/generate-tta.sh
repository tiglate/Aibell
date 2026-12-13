#!/usr/bin/env bash
# TTA1 files made by FFmpeg's TTA encoder (a black box) from synthetic signals, with the SHA-256 of the source PCM (interleaved little-endian,
# 2 or 3 bytes a sample) as reference: TTA is lossless, so decoding must give back exactly these samples. The spec's own conformance vectors (tta/*.tta with tta/*.pcm, vector-index.tsv) come from the TTA1
# specification's TTA-Synthetic-Vectors.zip and are not generated here.
set -euo pipefail
command -v ffmpeg >/dev/null || { echo "ffmpeg is required to generate TTA fixtures." >&2; exit 1; }
out="$(cd "$(dirname "$0")" && pwd)/tta"
mkdir -p "$out"

make() {
    local name="$1" format="$2" codec="$3"; shift 3
    ffmpeg -hide_banner -loglevel error -y "$@" -f "$format" -acodec "$codec" - | sha256sum | cut -d' ' -f1 > "$out/$name.pcm.sha256"
    ffmpeg -hide_banner -loglevel error -y "$@" -c:a tta -map_metadata -1 -fflags +bitexact "$out/$name.tta"
}

# 16-bit stereo at 44.1 kHz, 2.2 s: three frames (46080, 46080, 4860 samples); also in Matroska (A_TTA1).
make stereo_44k_s16 s16le pcm_s16le -f lavfi -i "sine=frequency=440:sample_rate=44100:duration=2.2" \
    -f lavfi -i "anoisesrc=color=pink:sample_rate=44100:duration=2.2:seed=3:amplitude=0.2" \
    -filter_complex "[0:a][1:a]amerge=inputs=2,volume=0.8,aformat=sample_fmts=s16" -ar 44100
ffmpeg -hide_banner -loglevel error -y -i "$out/stereo_44k_s16.tta" -c:a copy -map_metadata -1 -fflags +bitexact "$out/stereo_44k_s16.mka"
# 24-bit 5.1 at 48 kHz, 1.05 s: two frames (50155 and 245 samples); each channel a different tone.
make surround_48k_s24 s24le pcm_s24le -f lavfi -i "aevalsrc=0.5*sin(2*PI*220*t)|0.5*sin(2*PI*330*t)|0.5*sin(2*PI*440*t)|0.3*sin(2*PI*55*t)|0.4*sin(2*PI*550*t)|0.4*sin(2*PI*660*t):s=48000:d=1.05:c=5.1" \
    -af "aformat=sample_fmts=s32" -sample_fmt s32 -bits_per_raw_sample 24
