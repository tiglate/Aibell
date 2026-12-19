#!/usr/bin/env python3
"""Writes the QCELP 13K fixtures of tests/fixtures/qcelp.

No free encoder writes QCELP (FFmpeg only decodes it), so the frames are synthetic: random transmission codes for every rate, drawn so that the
decoder accepts them (the LSP and gain bounds of 3GPP2 C.S0020-0 section 2.4.8.7.3, pitch lags below 140.5), and packed into the bit layouts of
Tables 2.4.7.1-1 to 2.4.7.4-1. The layouts and the LSP codebooks are read from src/Aibell.Audio.Qcelp/QcelpTables.g.cs, which
scripts/generate-qcelp-tables.py extracts from the standard. The output is deterministic.

- mixed.qcp: variable rate (RFC 3625), 5 s of Rate 1, 1/2, 1/4 and 1/8 frames in runs, with a few blank frames.
- fixed.qcp: fixed rate, 2 s of Rate 1 frames in 35-byte packets (RFC 3625 section 5, example 2).
- special.qcp: variable rate, frames the decoder treats as erasures (erasure packets, reserved bits set, an all-ones Rate 1/8 frame, an
  invalid fractional lag, LSPs out of bounds) among normal ones.
- sqcp.3g2: the frames of mixed.qcp in a 3G2 file, ten frames a sample, with an 'sqcp' sample entry (3GPP2 C.S0050-B section 8.4.6.1).
- mp4a.3g2: the same in an 'mp4a' sample entry with object type 0xE1 (section 8.4.6.3).

usage: generate-qcelp.py [output dir]
"""
import os
import random
import re
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
TABLES = os.path.join(HERE, "..", "..", "src", "Aibell.Audio.Qcelp", "QcelpTables.g.cs")
OUT = sys.argv[1] if len(sys.argv) > 1 else os.path.join(HERE, "qcelp")

source = open(TABLES, encoding="utf-8").read()


def table(name):
    body = re.search(name + r" =>?\s*\[(.*?)\];", source, re.S).group(1)
    return [int(v) for v in re.findall(r"-?\d+", body)]


LSPV = [table("LspVq%d" % i) for i in range(1, 6)]
PACKING = {4: table("Rate1Packing"), 3: table("Rate2Packing"), 2: table("Rate4Packing"), 1: table("Rate8Packing")}
SIZES = {4: 34, 3: 16, 2: 7, 1: 3, 0: 0, 14: 0}
# Code numbers, as in QcelpCodes.
LSPV0, LSP0, PLAG, PFRAC, PGAIN, CBINDEX, CBGAIN, CBSIGN, CBSEED, RESERVED = 0, 5, 15, 19, 23, 27, 43, 59, 75, 76

rng = random.Random(733)


def lsp_frequencies(indices):
    w, total = [], 0
    for v, index in enumerate(indices):
        total += LSPV[v][2 * index] / 16384
        w.append(total)
        total += LSPV[v][2 * index + 1] / 16384
        w.append(total)
    return [0] + w


def valid_lsp(indices, rate):
    wq = lsp_frequencies(indices)
    if rate in (4, 3):
        return 0.66 < wq[10] < 0.985 and all(abs(wq[n] - wq[n - 4]) >= 0.0931 for n in range(5, 11))
    # The bounds of section 2.4.8.7.3, plus a spacing of 0.08 between every other frequency: FFmpeg decodes Rate 1/4 frames that
    # are closer than that differently, so the fixtures leave them out to stay comparable.
    return (0.70 < wq[10] < 0.97 and all(abs(wq[n] - wq[n - 3]) >= 0.08 for n in range(4, 11))
            and all(abs(wq[n] - wq[n - 2]) >= 0.08 for n in range(3, 11)))


def random_lsp(rate):
    while True:
        indices = [rng.randrange(len(t) // 2) for t in LSPV]
        if valid_lsp(indices, rate):
            return indices


def pack(rate, codes):
    bits = PACKING[rate]
    out = bytearray(SIZES[rate])
    for k, entry in enumerate(bits):
        if codes.get(entry >> 3, 0) >> (entry & 7) & 1:
            out[k >> 3] |= 0x80 >> (k & 7)
    return bytes(out)


def frame(rate, voiced=True, level=0, overrides=None):
    codes = {}
    if rate in (4, 3, 2):
        for v, index in enumerate(random_lsp(rate)):
            codes[LSPV0 + v] = index
    if rate in (4, 3):
        for i in range(4):
            lag = rng.randrange(1, 124) if voiced else 0
            codes[PLAG + i] = lag
            codes[PFRAC + i] = rng.randrange(2) if lag else 0
            codes[PGAIN + i] = rng.randrange(4)
        subframes = 16 if rate == 4 else 4
        for s in range(subframes):
            codes[CBINDEX + s] = rng.randrange(128)
            codes[CBSIGN + s] = rng.randrange(2)
            codes[CBGAIN + s] = rng.randrange(1, 8) if rate == 4 and s % 4 == 3 else rng.randrange(2, 9) + level
    elif rate == 2:
        gain = rng.randrange(3, 8) + level
        for i in range(5):
            gain = max(0, min(15, gain + rng.choice((-1, 0, 1))))
            codes[CBGAIN + i] = gain
    elif rate == 1:
        for i in range(10):
            codes[LSP0 + i] = rng.randrange(2)
        codes[CBSEED] = rng.randrange(16)
        codes[CBGAIN] = rng.randrange(4)
    codes.update(overrides or {})
    packed = pack(rate, codes) if rate in PACKING else b""
    if rate == 1 and packed[0] == 0xFF and packed[1] == 0xFF:
        return frame(rate)
    return bytes([rate]) + packed


def mixed():
    frames = []
    pattern = [(4, 30), (3, 20), (2, 15), (1, 25), (0, 2), (4, 20), (1, 12), (2, 20), (3, 30), (4, 20), (0, 1), (1, 20), (4, 35)]
    for rate, count in pattern:
        for _ in range(count):
            frames.append(frame(rate))
    assert len(frames) == 250
    return frames


def special():
    frames = [frame(4) for _ in range(10)]
    frames += [bytes([14]), bytes([14])]
    frames += [frame(3) for _ in range(5)]
    reserved = bytearray(frame(4))
    reserved[1 + 32] |= 0x40  # Rate 1 bits 9 and 8 are reserved: transmitted bits 256 and 257, in byte 32.
    frames.append(bytes(reserved))
    frames += [frame(1) for _ in range(3)]
    frames.append(bytes([1, 0xFF, 0xFF, 0x00]))
    frames += [frame(2) for _ in range(5)]
    quarter = bytearray(frame(2))
    quarter[-1] |= 0x80  # Rate 1/4 bits 5 and 4 are reserved: transmitted bits 48 and 49, in byte 6.
    frames.append(bytes(quarter))
    frames += [bytes([14]) for _ in range(5)]
    frames += [frame(4) for _ in range(5)]
    frames += [bytes([0]) for _ in range(3)]
    frames.append(frame(4, overrides={PLAG + 2: 125, PFRAC + 2: 1}))  # a lag of 141.5
    frames += [frame(3) for _ in range(3)]
    frames.append(frame(3, overrides={LSPV0 + v: 0 for v in range(5)}))  # wq(10) far below 0.66
    frames += [frame(2) for _ in range(3)]
    frames.append(frame(2, overrides={CBGAIN + 2: 15, CBGAIN + 1: 0, CBGAIN + 3: 0}))  # gains that jump
    frames.append(bytes([7, 1, 2, 3]))  # a rate octet with no frame: the end
    frames += [frame(3) for _ in range(5)]
    return frames


def chunk(name, body):
    return name + struct.pack("<I", len(body)) + body + (b"\0" if len(body) & 1 else b"")


def qcp(frames, fixed_size=0):
    guid = bytes([0x41, 0x6D, 0x7F, 0x5E, 0x15, 0xB1, 0xD0, 0x11, 0xBA, 0x91, 0x00, 0x80, 0x5F, 0xB4, 0xB9, 0x7E])
    rates = [(34, 4), (16, 3), (7, 2), (3, 1)] + [(0, 0)] * 4
    fmt = bytes([1, 0]) + guid + struct.pack("<H", 2) + b"Qcelp 13K".ljust(80, b"\0")
    fmt += struct.pack("<HHHHHI", 14000, fixed_size or 35, 160, 8000, 16, 0 if fixed_size else 4)
    fmt += b"".join(bytes(pair) for pair in rates) + bytes(20)
    assert len(fmt) == 150
    vrat = struct.pack("<II", 0 if fixed_size else 1, len(frames))
    data = b"".join(frames)
    body = b"QLCM" + chunk(b"fmt ", fmt) + chunk(b"vrat", vrat) + chunk(b"data", data)
    return b"RIFF" + struct.pack("<I", len(body)) + body


def box(name, *parts):
    body = b"".join(parts)
    return struct.pack(">I", 8 + len(body)) + name + body


def full(name, version, flags, *parts):
    return box(name, struct.pack(">I", version << 24 | flags), *parts)


def descriptor(tag, body):
    # ISO/IEC 14496-1 subclause 8.3.3: the length in 7-bit groups, the top bit set on all but the last.
    length, groups = len(body), []
    while True:
        groups.insert(0, length & 0x7F)
        length >>= 7
        if not length:
            break
    return bytes([tag] + [g | 0x80 for g in groups[:-1]] + groups[-1:]) + body


def three_g2(frames, per_sample, entry_type):
    samples = [b"".join(frames[i:i + per_sample]) for i in range(0, len(frames), per_sample)]
    durations = [len(frames[i:i + per_sample]) * 160 for i in range(0, len(frames), per_sample)]
    total = sum(durations)
    audio = struct.pack(">6xH", 1) + bytes(8) + struct.pack(">HHHHI", 1, 16, 0, 0, 8000 << 16)
    if entry_type == b"sqcp":
        entry = box(b"sqcp", audio, box(b"dqcp", b"TEST", bytes([0, per_sample])))
    else:
        header = qcp(frames[:0])[8:12 + 8 + 150]  # "QLCM" and the 'fmt ' chunk.
        config = descriptor(0x04, bytes([0xE1, 0x15]) + bytes(3) + struct.pack(">II", 14000, 14000) + descriptor(0x05, header))
        es = descriptor(0x03, struct.pack(">HB", 1, 0) + config + descriptor(0x06, b"\x02"))
        entry = box(b"mp4a", audio, full(b"esds", 0, 0, es))
    stsd = full(b"stsd", 0, 0, struct.pack(">I", 1), entry)
    stts_runs = []
    for d in durations:
        if stts_runs and stts_runs[-1][1] == d:
            stts_runs[-1][0] += 1
        else:
            stts_runs.append([1, d])
    stts = full(b"stts", 0, 0, struct.pack(">I", len(stts_runs)), b"".join(struct.pack(">II", c, d) for c, d in stts_runs))
    stsc = full(b"stsc", 0, 0, struct.pack(">IIII", 1, 1, 1, 1))
    stsz = full(b"stsz", 0, 0, struct.pack(">II", 0, len(samples)), b"".join(struct.pack(">I", len(s)) for s in samples))
    ftyp = box(b"ftyp", b"3g2a", struct.pack(">I", 0), b"3g2a")

    def moov(first_offset):
        offsets, at = [], first_offset
        for s in samples:
            offsets.append(at)
            at += len(s)
        stco = full(b"stco", 0, 0, struct.pack(">I", len(offsets)), b"".join(struct.pack(">I", o) for o in offsets))
        stbl = box(b"stbl", stsd, stts, stsc, stsz, stco)
        minf = box(b"minf", full(b"smhd", 0, 0, bytes(4)), box(b"dinf", full(b"dref", 0, 0, struct.pack(">I", 1), full(b"url ", 0, 1))), stbl)
        mdhd = full(b"mdhd", 0, 0, struct.pack(">IIIIHH", 0, 0, 8000, total, 0x55C4, 0))
        hdlr = full(b"hdlr", 0, 0, bytes(4), b"soun", bytes(12), b"SoundHandler\0")
        mdia = box(b"mdia", mdhd, hdlr, minf)
        matrix = struct.pack(">9I", 0x10000, 0, 0, 0, 0x10000, 0, 0, 0, 0x40000000)
        tkhd = full(b"tkhd", 0, 7, struct.pack(">IIIII", 0, 0, 1, 0, total), bytes(8), struct.pack(">HHHH", 0, 0, 0x100, 0), matrix,
                    struct.pack(">II", 0, 0))
        mvhd = full(b"mvhd", 0, 0, struct.pack(">IIIIIH", 0, 0, 8000, total, 0x10000, 0x100), bytes(10), matrix, bytes(24),
                    struct.pack(">I", 2))
        return box(b"moov", mvhd, box(b"trak", tkhd, mdia))

    size = len(moov(0))
    mdat = box(b"mdat", *samples)
    return ftyp + moov(len(ftyp) + size + 8) + mdat


def write(name, data):
    with open(os.path.join(OUT, name), "wb") as f:
        f.write(data)


os.makedirs(OUT, exist_ok=True)
mixed_frames = mixed()
write("mixed.qcp", qcp(mixed_frames))
write("fixed.qcp", qcp([frame(4) for _ in range(100)], fixed_size=35))
write("special.qcp", qcp(special()))
write("sqcp.3g2", three_g2(mixed_frames, 10, b"sqcp"))
write("mp4a.3g2", three_g2(mixed_frames, 10, b"mp4a"))
