#!/usr/bin/env bash
# Regenerates the in-band FEC fixtures in tests/fixtures/opus: SILK and hybrid Ogg Opus files encoded by FFmpeg's libopus with forward error
# correction on (-fec 1 -packet_loss 20), plus <name>.lost.f32.gz, what libopus's own decoder gives for the file's packets when two of them are
# lost, each recovered with opus_decode(..., decode_fec = 1) from the packet after it, as an application receiving them over RTP would.
# <name>.lost.txt lists the lost packets (counting audio packets from 0): the first at or after 10 and 30 whose successor carries LBRR data
# for them, since a frame the encoder left without LBRR is concealed, and concealment is not normative (this decoder's does not match libopus's
# sample for sample). No pre-skip or end trimming is applied. A small C helper is
# compiled here (a development tool only; nothing of it is linked or shipped). The decoder is written from RFC 6716 and RFC 7845.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/opus"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

cat > "$work/fec.c" <<'C'
#include <opus/opus.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
/* fec <channels> <packets.bin> <ref.f32> <from>...: packets as 4-byte little-endian lengths and bytes. For each <from>, the first packet at or
   after it whose successor carries LBRR data for it is lost (found by decoding it both with FEC and with concealment from a copy of the
   decoder's state, a single block of memory); its index is printed. */
static OpusDecoder *decoder, *copy;
static int size;
int main(int argc, char **argv)
{
    int channels = atoi(argv[1]), error, count = 0;
    FILE *in = fopen(argv[2], "rb"), *ref = fopen(argv[3], "wb");
    static unsigned char packets[4096][1500];
    static int lengths[4096], lost[4096];
    unsigned char le[4];
    while (fread(le, 1, 4, in) == 4) {
        lengths[count] = le[0] | le[1] << 8;
        if (fread(packets[count], 1, lengths[count], in) != (size_t)lengths[count]) return 3;
        count++;
    }
    size = opus_decoder_get_size(channels);
    decoder = malloc(size); copy = malloc(size);
    if (opus_decoder_init(decoder, 48000, channels) != OPUS_OK) return 4;
    int next = 4;
    float pcm[5760 * 2], fec[5760 * 2], plc[5760 * 2];
    for (int i = 0; i < count; i++) {
        int frames = opus_packet_get_nb_samples(packets[i], lengths[i], 48000);
        if (next < argc && i >= atoi(argv[next]) && i + 1 < count) {
            memcpy(copy, decoder, size);
            int fecFrames = opus_decode_float(copy, packets[i + 1], lengths[i + 1], fec, frames, 1);
            memcpy(copy, decoder, size);
            int plcFrames = opus_decode_float(copy, NULL, 0, plc, frames, 0);
            if (fecFrames != frames || plcFrames != frames) return 7;
            if (memcmp(fec, plc, sizeof(float) * channels * frames) != 0) { lost[i] = 1; next++; printf("%d ", i); }
        }
        int got = lost[i] ? opus_decode_float(decoder, packets[i + 1], lengths[i + 1], pcm, frames, 1)
                          : opus_decode_float(decoder, packets[i], lengths[i], pcm, 5760, 0);
        if (got != frames) return 5;
        fwrite(pcm, sizeof(float) * channels, got, ref);
    }
    printf("\n");
    return next == argc ? 0 : 6;
}
C
cc -O2 -o "$work/fec" "$work/fec.c" -lopus

python3 -I - "$work" <<'PY'
import math, struct, sys
work = sys.argv[1]
rate, n = 48000, 48000 * 2
state = 77
with open(f"{work}/speech.f32", "wb") as f:
    for i in range(n):
        t = i / rate
        state = (state * 6364136223846793005 + 1442695040888963407) & 0xFFFFFFFFFFFFFFFF
        noise = ((state >> 33) / 0x7FFFFFFF) * 2 - 1
        # A voiced, syllable-like signal: harmonics of a gliding pitch under a slow on/off envelope.
        pitch = 140 + 40 * math.sin(2 * math.pi * 1.3 * t)
        envelope = 0.5 + 0.5 * math.sin(2 * math.pi * 3 * t)
        v = envelope * sum(0.12 / k * math.sin(2 * math.pi * pitch * k * t) for k in range(1, 8)) + 0.01 * noise
        f.write(struct.pack("<ff", v, 0.8 * v))
PY

# Packets of an Ogg file, as 4-byte little-endian lengths and bytes (the two header packets left out).
packets() {
    python3 -I - "$1" "$2" <<'PY'
import struct, sys
data = open(sys.argv[1], "rb").read()
packets, current, at = [], b"", 0
while at < len(data):
    segments = data[at + 26]
    laces = data[at + 27:at + 27 + segments]
    body = at + 27 + segments
    for lace in laces:
        current += data[body:body + lace]
        body += lace
        if lace < 255:
            packets.append(current)
            current = b""
    at = body
with open(sys.argv[2], "wb") as f:
    for packet in packets[2:]:
        f.write(struct.pack("<I", len(packet)) + packet)
PY
}

encode() { # name channels bitrate cutoff (Hz; 8000 keeps libopus in SILK-only wideband, 0 lets it pick hybrid)
    ffmpeg -hide_banner -loglevel error -y -f f32le -ar 48000 -ac 2 -i "$work/speech.f32" -ac "$2" -c:a libopus -application voip -b:a "$3" \
        -cutoff "$4" -fec 1 -packet_loss 20 -frame_duration 20 "$out/$1.opus"
    packets "$out/$1.opus" "$work/$1.bin"
    "$work/fec" "$2" "$work/$1.bin" "$work/$1.f32" 10 30 > "$out/$1.lost.txt"
    gzip -9n < "$work/$1.f32" > "$out/$1.lost.f32.gz"
}
encode fec_silk_wb 1 32k 8000
encode fec_hybrid_stereo 2 40k 0
echo "Generated Opus FEC fixtures in $out"
