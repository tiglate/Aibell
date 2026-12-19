#!/usr/bin/env bash
# Regenerates tests/fixtures/au: Sun audio files written by FFmpeg (a development tool only; nothing of it is linked or shipped) from a
# synthetic tone plus noise, and from a clipped tone.
# - The PCM, float, A-law and μ-law files come from one 16-bit source, so every one of them decodes to that source's samples, or for the
#   two G.711 laws to FFmpeg's decode, exactly: <name>.s16.gz holds FFmpeg's decode (interleaved little-endian 16-bit samples).
# - The G.721 and G.723 files (encodings 23, 25 and 26) hold FFmpeg's adpcm_g726le codes, packed least significant bit first. FFmpeg's
#   G.726 decoder is not bit-exact, so the reference is the codes themselves, <name>.codes.gz (one byte each), taken from FFmpeg's
#   adpcm_g726 encode of the same source in a WAVE file, where it packs them most significant bit first: the tests decode the codes and
#   require the .au file to decode the same, which checks the bit order against a packing the reader did not produce. FFmpeg marks every
#   rate as encoding 23 (G.721), so the 24 and 40 kbit/s files get their own encodings, 25 and 26, patched into the header.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/au"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$out"

src() { # name rate channels seconds
    ffmpeg -hide_banner -loglevel error -y -f lavfi -i "sine=frequency=440:sample_rate=$2:duration=$4" \
        -f lavfi -i "anoisesrc=r=$2:d=$4:a=0.3:seed=7" -filter_complex "[0][1]amix=inputs=2:normalize=0,volume=1.4" -ac "$3" -c:a pcm_s16le "$work/$1.wav"
}
au() { # source codec out
    ffmpeg -hide_banner -loglevel error -y -i "$work/$1.wav" -c:a "$2" -f au "$out/$3"
}
ref() { # file
    ffmpeg -hide_banner -loglevel error -y -i "$out/$1" -f s16le -c:a pcm_s16le - | gzip -n -9 > "$out/$1.s16.gz"
}

src mono8k 8000 1 0.25
src stereo 22050 2 0.1
ffmpeg -hide_banner -loglevel error -y -f lavfi -i "sine=frequency=97:sample_rate=8000:duration=0.25" -af "volume=30" -c:a pcm_s16le "$work/loud.wav"

au mono8k pcm_mulaw mulaw_mono_8k.au
au mono8k pcm_alaw alaw_mono_8k.au
au stereo pcm_s8 s8_stereo_22k.au
au stereo pcm_s16be s16_stereo_22k.au
au mono8k pcm_s24be s24_mono_8k.au
au stereo pcm_s32be s32_stereo_22k.au
au stereo pcm_f32be f32_stereo_22k.au
au mono8k pcm_f64be f64_mono_8k.au
for f in mulaw_mono_8k alaw_mono_8k s8_stereo_22k s16_stereo_22k s24_mono_8k s32_stereo_22k f32_stereo_22k f64_mono_8k; do ref "$f.au"; done

g726() { # source kbit out
    ffmpeg -hide_banner -loglevel error -y -i "$work/$1.wav" -c:a adpcm_g726le -b:a "$2k" -f au "$out/$3"
    local encoding; case "$2" in 24) encoding=25 ;; 40) encoding=26 ;; *) encoding=23 ;; esac
    printf "$(printf '\\x%02x' "$encoding")" | dd of="$out/$3" bs=1 seek=15 count=1 conv=notrunc status=none
    ffmpeg -hide_banner -loglevel error -y -i "$work/$1.wav" -c:a adpcm_g726 -b:a "$2k" "$work/msb.wav"
    python3 -I - "$here/g72x-antex.py" "$work/msb.wav" "$out/$3.codes" <<'PY'
import importlib.util, sys
spec = importlib.util.spec_from_file_location("antex", sys.argv[1])
antex = importlib.util.module_from_spec(spec)
spec.loader.exec_module(antex)
rate, bits, frames, payload = antex.read_wave(sys.argv[2])
open(sys.argv[3], "wb").write(bytes(antex.codes(payload, bits, frames)))
PY
    gzip -n -9 -f "$out/$3.codes"
}
g726 mono8k 32 g721_mono_8k.au
g726 mono8k 24 g723_24_mono_8k.au
g726 mono8k 40 g723_40_mono_8k.au
g726 loud 32 g721_loud_8k.au
