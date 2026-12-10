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
# The plain 33-byte packing of the same encodes: raw .gsm (busy, the seek test), AIFF-C 'GSM ' (FFmpeg cannot write it, so the frames are wrapped
# here; numSampleFrames counts frames, as FFmpeg's reader takes it) and QuickTime 'agsm' (tone). GSM encoding is deterministic, so these frames are
# those of the WAVE files and decode to the same references (<name>.wav.s16.gz); the tests check that, and FFmpeg's decodes of the new files too.
ffmpeg -hide_banner -loglevel error -y -i "$work/busy.wav" -c:a libgsm -f gsm "$out/busy_8k.gsm"
# A pure 440 Hz tone, which the encoder carries in the long-term predictor: a cold seek never plays it right, so the seek tests repeat its steady
# frames into long files and hold seeks to the decode from the start (no FFmpeg reference needed).
ffmpeg -hide_banner -loglevel error -y -f lavfi -i "sine=frequency=440:sample_rate=8000:duration=3" -c:a libgsm -f gsm "$out/sine_8k.gsm"
ffmpeg -hide_banner -loglevel error -y -i "$work/tone.wav" -c:a libgsm -f gsm "$work/tone.gsm"
ffmpeg -hide_banner -loglevel error -y -i "$work/tone.gsm" -c:a copy -map_metadata -1 -fflags +bitexact "$out/tone_8k.mov"
python3 -I - "$work/tone.gsm" "$out/tone_8k.aifc" <<'PY'
import struct, sys
data = open(sys.argv[1], 'rb').read()
frames = len(data) // 33
data = data[:frames * 33]
name = b'\x0eGSM 6.10 (ETSI)'
rate = struct.pack('>HQ', 16383 + 12, 8000 << (63 - 12))  # 8000 as an 80-bit extended float
comm = struct.pack('>hIh', 1, frames, 16) + rate + b'GSM ' + name + (b'\x00' if len(name) % 2 else b'')
ssnd = struct.pack('>II', 0, 0) + data
chunks = b'FVER' + struct.pack('>II', 4, 0xA2805140) + b'COMM' + struct.pack('>I', len(comm)) + comm + b'SSND' + struct.pack('>I', len(ssnd)) + ssnd
open(sys.argv[2], 'wb').write(b'FORM' + struct.pack('>I', 4 + len(chunks)) + b'AIFC' + chunks)
PY
for file in busy_8k.gsm tone_8k.mov tone_8k.aifc; do
    ffmpeg -hide_banner -loglevel error -y -i "$out/$file" -f s16le -c:a pcm_s16le - | cmp -s - <(gzip -dc "$out/${file%.*}.wav.s16.gz") \
        || { echo "$file does not decode like its WAVE twin in FFmpeg" >&2; exit 1; }
done
echo "Generated GSM fixtures in $out"
