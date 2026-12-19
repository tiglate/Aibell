#!/usr/bin/env bash
# Regenerates tests/fixtures/opus-ambisonics: ambisonic Ogg Opus files (RFC 8486, channel mapping families 2 and 3) encoded by libopus through a
# small C helper compiled here (a development tool only; nothing of it is linked or shipped), plus <name>.f32.gz, the float samples libopus's own
# multistream or projection decoder gives for the same packets, pre-skip and end trimming applied. FFmpeg writes family 2 but not family 3, which
# needs libopus's projection API. Every input channel carries its own tone. The decoder is written from RFC 6716, RFC 7845 and RFC 8486.
# Needs a C compiler and libopus 1.3 or later with its headers.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/opus-ambisonics"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$out"

cat > "$work/ambi.c" <<'C'
#include <opus/opus_multistream.h>
#include <opus/opus_projection.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
/* ambi <family 2|3> <channels> <in.f32> <head.bin> <packets.bin> <ref.f32>: 20 ms packets at 48 kHz. */
int main(int argc, char **argv)
{
    if (argc != 7) return 2;
    int family = atoi(argv[1]), channels = atoi(argv[2]), streams, coupled, error, lookahead = 0;
    FILE *in = fopen(argv[3], "rb"), *head = fopen(argv[4], "wb"), *packets = fopen(argv[5], "wb"), *ref = fopen(argv[6], "wb");
    unsigned char table[2 + 2 * 255 * 255], mapping[255];
    int tableLength;
    OpusMSEncoder *ms = NULL; OpusMSDecoder *msd = NULL; OpusProjectionEncoder *pe = NULL; OpusProjectionDecoder *pd = NULL;
    if (family == 2) {
        ms = opus_multistream_surround_encoder_create(48000, channels, 2, &streams, &coupled, mapping, OPUS_APPLICATION_AUDIO, &error);
        if (error != OPUS_OK) return 3;
        opus_multistream_encoder_ctl(ms, OPUS_SET_BITRATE(channels * 48000));
        opus_multistream_encoder_ctl(ms, OPUS_GET_LOOKAHEAD(&lookahead));
        msd = opus_multistream_decoder_create(48000, channels, streams, coupled, mapping, &error);
        table[0] = streams; table[1] = coupled; memcpy(table + 2, mapping, channels); tableLength = 2 + channels;
    } else {
        pe = opus_projection_ambisonics_encoder_create(48000, channels, 3, &streams, &coupled, OPUS_APPLICATION_AUDIO, &error);
        if (error != OPUS_OK) return 3;
        opus_projection_encoder_ctl(pe, OPUS_SET_BITRATE(channels * 48000));
        opus_projection_encoder_ctl(pe, OPUS_GET_LOOKAHEAD(&lookahead));
        opus_int32 size;
        opus_projection_encoder_ctl(pe, OPUS_PROJECTION_GET_DEMIXING_MATRIX_SIZE(&size));
        opus_projection_encoder_ctl(pe, OPUS_PROJECTION_GET_DEMIXING_MATRIX(table + 2, size));
        pd = opus_projection_decoder_create(48000, channels, streams, coupled, table + 2, size, &error);
        table[0] = streams; table[1] = coupled; tableLength = 2 + size;
    }
    if (error != OPUS_OK) return 4;
    unsigned char id[19] = {'O','p','u','s','H','e','a','d', 1, (unsigned char)channels, lookahead & 255, lookahead >> 8, 0x80, 0xBB, 0, 0, 0, 0, (unsigned char)family};
    fwrite(id, 1, 19, head); fwrite(table, 1, tableLength, head);
    float pcm[960 * 255], out[960 * 255];
    unsigned char packet[65536];
    size_t got;
    long total = 0;
    long decoded = 0;
    /* Packets go on, silent once the input ends, until they cover the encoder's lookahead too. */
    while ((got = fread(pcm, sizeof(float) * channels, 960, in)) > 0 || decoded < total + lookahead) {
        memset(pcm + got * channels, 0, (960 - got) * channels * sizeof(float));
        total += got;
        decoded += 960;
        int length = ms ? opus_multistream_encode_float(ms, pcm, 960, packet, sizeof packet) : opus_projection_encode_float(pe, pcm, 960, packet, sizeof packet);
        if (length < 0) return 5;
        unsigned char le[4] = {length & 255, length >> 8 & 255, 0, 0};
        fwrite(le, 1, 4, packets); fwrite(packet, 1, length, packets);
        int frames = ms ? opus_multistream_decode_float(msd, packet, length, out, 960, 0) : opus_projection_decode_float(pd, packet, length, out, 960, 0);
        if (frames != 960) return 6;
        fwrite(out, sizeof(float) * channels, 960, ref);
    }
    fprintf(stdout, "%d %ld\n", lookahead, total);
    return 0;
}
C
cc -O2 -o "$work/ambi" "$work/ambi.c" -lopus

python3 -I - "$work" "$out" <<'PY'
import gzip, math, struct, subprocess, sys
work, out = sys.argv[1], sys.argv[2]

def crc(data):
    value = 0
    for b in data:
        value ^= b << 24
        for _ in range(8):
            value = (value << 1 ^ 0x04C11DB7 if value & 0x80000000 else value << 1) & 0xFFFFFFFF
    return value

def page(serial, sequence, granule, flags, packet):
    laces = [255] * (len(packet) // 255) + [len(packet) % 255]
    header = struct.pack("<4sBBqIII", b"OggS", 0, flags, granule, serial, sequence, 0) + bytes([len(laces)]) + bytes(laces)
    body = header + packet
    return body[:22] + struct.pack("<I", crc(body)) + body[26:]

def make(name, family, channels, seconds):
    rate, n = 48000, int(48000 * seconds)
    with open(f"{work}/in.f32", "wb") as f:
        for i in range(n):
            t = i / rate
            f.write(struct.pack(f"<{channels}f", *(0.2 * math.sin(2 * math.pi * 220 * (c + 1) * t) for c in range(channels))))
    result = subprocess.run([f"{work}/ambi", str(family), str(channels), f"{work}/in.f32", f"{work}/head.bin", f"{work}/packets.bin", f"{work}/ref.f32"],
                            check=True, capture_output=True, text=True)
    preskip, total = map(int, result.stdout.split())
    head = open(f"{work}/head.bin", "rb").read()
    tags = b"OpusTags" + struct.pack("<I", 9) + b"libaibell" + struct.pack("<I", 0)
    raw = open(f"{work}/packets.bin", "rb").read()
    packets, at = [], 0
    while at < len(raw):
        length = struct.unpack_from("<I", raw, at)[0]
        packets.append(raw[at + 4:at + 4 + length])
        at += 4 + length
    serial = 0x5AB10000 + family * 256 + channels
    pages = [page(serial, 0, 0, 2, head), page(serial, 1, 0, 0, tags)]
    for i, packet in enumerate(packets):
        last = i == len(packets) - 1
        # RFC 7845 section 4: the granule position counts every decoded sample, the pre-skip included; the last page's trims the end.
        granule = min((i + 1) * 960, preskip + total)
        pages.append(page(serial, i + 2, granule, 4 if last else 0, packet))
    open(f"{out}/{name}.opus", "wb").write(b"".join(pages))
    reference = open(f"{work}/ref.f32", "rb").read()
    frame = 4 * channels
    with gzip.GzipFile(f"{out}/{name}.f32.gz", "wb", 9, mtime=0) as f:
        f.write(reference[preskip * frame:(preskip + total) * frame])

make("family2_foa", 2, 4, 0.5)
make("family2_foa_stereo", 2, 6, 0.5)
make("family3_foa", 3, 4, 0.5)
make("family3_soa", 3, 9, 0.5)
PY
echo "Generated Opus ambisonic fixtures in $out"
