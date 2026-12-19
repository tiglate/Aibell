#!/usr/bin/env bash
# Regenerates tests/fixtures/adpcm: 4-bit ADPCM files encoded by FFmpeg (a development tool only; nothing of it is linked or shipped) from a
# synthetic tone plus noise, with FFmpeg's own decode of each as the black-box reference (<name>.s16.gz, interleaved little-endian 16-bit
# samples of every block, padding included). ADPCM decoding is integer arithmetic, so the managed decoders must match it sample for sample.
# The G.721 and G.723 files (g72*) hold FFmpeg's adpcm_g726 codes rewrapped in the Antex layout by g72x-antex.py (FFmpeg writes only the
# raw format 0x0045), with the codes themselves as <name>.codes.gz. FFmpeg's G.726 decoder does not follow the Recommendation bit for bit
# (it drifts, and on the clipped tone some samples differ by nearly 65 536), so only the plain mono files get its decode, as an approximate
# reference.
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
ffmpeg -hide_banner -loglevel error -y -i "$work/stereo.wav" -c:a adpcm_yamaha "$out/yamaha_stereo_22k.wav"
ffmpeg -hide_banner -loglevel error -y -i "$work/mono.wav" -c:a adpcm_yamaha "$out/yamaha_mono_11k.wav"
ffmpeg -hide_banner -loglevel error -y -i "$work/loud.wav" -c:a adpcm_yamaha "$out/yamaha_loud_8k.wav"
# G.726 at 8 kHz: the tone plus noise and the clipped tone, at 24, 32 and 40 kbit/s.
src mono8k 8000 1 0.4
for kbit in 24 32 40; do
    for name in mono8k loud; do
        ffmpeg -hide_banner -loglevel error -y -i "$work/$name.wav" -c:a adpcm_g726 -b:a "${kbit}k" "$work/${name}_$kbit.wav"
    done
done
g72x() { # out tag aux inputs...
    local target="$out/$1"; shift
    python3 "$here/g72x-antex.py" "$1" "$2" "$target" "${@:3}"
    gzip -n -9 -f "$target.codes"
    case "$(basename "$target")" in
        *_mono_8k.wav) ffmpeg -hide_banner -loglevel error -y -i "$3" -f s16le -c:a pcm_s16le - | gzip -n -9 > "$target.s16.gz" ;;
    esac
}
g72x g721_mono_8k.wav 0x0040 0 "$work/mono8k_32.wav"
g72x g723_24_mono_8k.wav 0x0014 0 "$work/mono8k_24.wav"
g72x g723_40_mono_8k.wav 0x0014 0 "$work/mono8k_40.wav"
g72x g721_stereo_8k.wav 0x0040 0 "$work/mono8k_32.wav" "$work/loud_32.wav"
g72x g723_24_stereo_aux_8k.wav 0x0014 2 "$work/mono8k_24.wav" "$work/loud_24.wav"
g72x g723_40_loud_aux_8k.wav 0x0014 4 "$work/loud_40.wav"
ffmpeg -hide_banner -loglevel error -y -i "$work/stereo.wav" -c:a adpcm_ima_qt "$out/ima4_stereo_22k.aifc"
ffmpeg -hide_banner -loglevel error -y -i "$work/mono.wav" -c:a adpcm_ima_qt "$out/ima4_mono_11k.aifc"
ffmpeg -hide_banner -loglevel error -y -i "$work/loud.wav" -c:a adpcm_ima_qt "$out/ima4_loud_8k.aifc"
for f in "$out"/*.wav "$out"/*.aifc; do
    case "$(basename "$f")" in g72*) ;; *) ref "$f" ;; esac
done
echo "Generated ADPCM fixtures in $out"
