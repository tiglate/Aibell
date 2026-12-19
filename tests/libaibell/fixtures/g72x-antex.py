#!/usr/bin/env python3
"""Wraps FFmpeg's raw G.726 codes in the Antex WAVE layout of G.721 (0x0040) and G.723 (0x0014).

Usage: g72x-antex.py <tag> <aux> <out.wav> <left.wav> [<right.wav>]

The inputs are mono WAVE files that FFmpeg's adpcm_g726 encoder wrote (format 0x0045: one code after another, most significant bit
first). The output holds the same codes as Microsoft's Multimedia Standards Update (rev. 3.0, April 1994) lays them out: blocks of
nBlockAlign bytes, each starting with <aux> bytes of auxiliary data (here 0xA5), then the codes most significant bit first, the right
channel's code after the left one's in each frame. The format chunk carries the 2-byte nAuxBlockSize extension and a fact chunk the
frame count. <out.wav>.codes gets the codes as read from FFmpeg's files, one byte each, in frame order: the tests decode them directly
and require the WAVE file to decode the same.
"""
import struct
import sys

SUB_BLOCK = {3: 48, 4: 64, 5: 80}  # nBlockAlign of one channel without auxiliary data, by bits per code


def read_wave(path):
    data = open(path, "rb").read()
    assert data[:4] == b"RIFF" and data[8:12] == b"WAVE", path
    at, fmt, payload, frames = 12, None, None, None
    while at + 8 <= len(data):
        cid, size = data[at:at + 4], struct.unpack_from("<I", data, at + 4)[0]
        body = data[at + 8:at + 8 + size]
        if cid == b"fmt ":
            fmt = struct.unpack_from("<HHIIHH", body)
        elif cid == b"fact":
            frames = struct.unpack_from("<I", body)[0]
        elif cid == b"data":
            payload = body
        at += 8 + size + (size & 1)
    tag, channels, rate, _, _, bits = fmt
    assert tag == 0x0045 and channels == 1, f"{path}: not mono FFmpeg G.726"
    return rate, bits, frames, payload


def codes(payload, bits, count):
    value = int.from_bytes(payload, "big")
    total = len(payload) * 8
    return [(value >> (total - bits * (i + 1))) & ((1 << bits) - 1) for i in range(count)]


def main():
    tag, aux, out = int(sys.argv[1], 0), int(sys.argv[2]), sys.argv[3]
    inputs = [read_wave(p) for p in sys.argv[4:]]
    rate, bits, frames = inputs[0][0], inputs[0][1], min(i[2] for i in inputs)
    assert all(i[:2] == (rate, bits) for i in inputs)
    assert (tag == 0x0040 and bits == 4) or (tag == 0x0014 and bits in (3, 5))
    channels = len(inputs)
    streams = [codes(i[3], bits, frames) for i in inputs]
    interleaved = [streams[c][f] for f in range(frames) for c in range(channels)]
    payload_bits = len(interleaved) * bits
    value = 0
    for code in interleaved:
        value = value << bits | code
    pad = -payload_bits % 8
    stream = (value << pad).to_bytes((payload_bits + pad) // 8, "big")

    block_payload = SUB_BLOCK[bits] * channels
    data = bytearray()
    for start in range(0, len(stream), block_payload):
        data += b"\xA5" * aux + stream[start:start + block_payload]
    align = block_payload + aux
    fmt = struct.pack("<HHIIHHHH", tag, channels, rate, rate * bits * channels // 8, align, bits, 2, aux)
    chunks = b"fmt " + struct.pack("<I", len(fmt)) + fmt
    chunks += b"fact" + struct.pack("<II", 4, frames)
    chunks += b"data" + struct.pack("<I", len(data)) + bytes(data) + (b"\0" if len(data) & 1 else b"")
    with open(out, "wb") as f:
        f.write(b"RIFF" + struct.pack("<I", 4 + len(chunks)) + b"WAVE" + chunks)
    with open(out + ".codes", "wb") as f:
        f.write(bytes(interleaved))


if __name__ == "__main__":
    main()
