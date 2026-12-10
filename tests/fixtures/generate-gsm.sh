#!/usr/bin/env bash
# Regenerates tests/fixtures/gsm: GSM 6.10 WAVE files (WAVE_FORMAT_GSM610, Microsoft's 65-byte packing of two frames) encoded by FFmpeg's
# libgsm_ms encoder (a development tool only; nothing of it is linked or shipped), with FFmpeg's own decode of each as the black-box reference
# (<name>.s16.gz, little-endian 16-bit samples of every block). GSM 06.10 decoding is bit-exact fixed-point arithmetic (ETSI EN 300 961), so the
# managed decoder must match it sample for sample; the 65-byte packing was worked out against these references.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/gsm"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$out"

# A tone over noise with a fade (quiet blocks too), full-scale clipping (saturating arithmetic), and near-silence (the smallest block amplitudes).
ffmpeg -hide_banner -loglevel error -y -f lavfi -i "sine=frequency=440:sample_rate=8000:duration=3" -f lavfi -i "anoisesrc=r=8000:d=3:c=pink:a=0.3:seed=7" \
    -filter_complex "[0][1]amix=inputs=2:normalize=0,afade=t=out:st=2:d=1" -ac 1 -c:a pcm_s16le "$work/tone.wav"
ffmpeg -hide_banner -loglevel error -y -f lavfi -i "sine=frequency=97:sample_rate=8000:duration=0.6" -af "volume=30" -c:a pcm_s16le "$work/loud.wav"
ffmpeg -hide_banner -loglevel error -y -f lavfi -i "anoisesrc=r=8000:d=0.6:a=0.0005:seed=3" -c:a pcm_s16le "$work/quiet.wav"
# Loud limited music: after a seek the decoder needs 40 blocks of pre-roll to be sample-exact again (the seek regression test).
ffmpeg -hide_banner -loglevel error -y -f lavfi -i "sine=frequency=330:sample_rate=8000:duration=10" -f lavfi -i "anoisesrc=r=8000:d=10:c=pink:a=0.9:seed=2" \
    -filter_complex "[0]volume=8[s];[s][1]amix=inputs=2:normalize=0,volume=3,alimiter=limit=1:level=0" -ac 1 -c:a pcm_s16le "$work/busy.wav"
for name in tone loud quiet busy; do
    ffmpeg -hide_banner -loglevel error -y -i "$work/$name.wav" -c:a libgsm_ms "$out/${name}_8k.wav"
    ffmpeg -hide_banner -loglevel error -y -i "$out/${name}_8k.wav" -f s16le -c:a pcm_s16le - | gzip -n -9 > "$out/${name}_8k.wav.s16.gz"
done
echo "Generated GSM fixtures in $out"
