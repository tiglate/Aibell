#!/usr/bin/env python3
"""Joins two ALAC M4A files (one sample entry, one chunk each, as alac-mux.py writes them) into one track that switches sample entries: the
first file's packets use entry 1, the second's entry 2 (ISO/IEC 14496-12 8.7.4). With "fragmented" the movie box has empty tables and an
'mvex' box, and each half is a movie fragment whose 'tfhd' names its entry (sample_description_index, flag 0x02).
usage: alac-splice.py first.m4a second.m4a out.m4a [fragmented]   (a development tool for generate-alac-apple.sh)"""
import struct, sys

def box(kind, payload=b""):
    return struct.pack(">I4s", 8 + len(payload), kind) + payload

def full(kind, payload, version=0, flags=0):
    return box(kind, struct.pack(">I", version << 24 | flags) + payload)

def children(data, start, end):
    out, pos = {}, start
    while pos + 8 <= end:
        size, kind = struct.unpack_from(">I4s", data, pos)
        out.setdefault(kind, (pos + 8, pos + size))
        pos += size
    return out

def read(path):
    data = open(path, "rb").read()
    moov = children(data, 0, len(data))[b"moov"]
    trak = children(data, *moov)[b"trak"]
    mdia = children(data, *trak)[b"mdia"]
    minf = children(data, *mdia)[b"minf"]
    stbl = children(data, *minf)[b"stbl"]
    tables = children(data, *stbl)
    s, e = tables[b"stsd"]
    entry = data[s + 8:e]  # the one sample entry box, header included
    s, _ = tables[b"stsz"]
    count = struct.unpack_from(">I", data, s + 8)[0]
    sizes = struct.unpack_from(">%dI" % count, data, s + 12)
    s, _ = tables[b"stco"]
    offset = struct.unpack_from(">I", data, s + 8)[0]
    s, _ = tables[b"stts"]
    runs = [struct.unpack_from(">II", data, s + 8 + 8 * i) for i in range(struct.unpack_from(">I", data, s + 4)[0])]
    durations = [d for c, d in runs for _ in range(c)]
    packets, pos = [], offset
    for n in sizes:
        packets.append(data[pos:pos + n])
        pos += n
    rate = struct.unpack_from(">I", data, children(data, *children(data, *trak)[b"mdia"])[b"mdhd"][0] + 12)[0]
    return entry, packets, durations, rate

first, second, dst = sys.argv[1], sys.argv[2], sys.argv[3]
fragmented = len(sys.argv) > 4 and sys.argv[4] == "fragmented"
(e1, p1, d1, rate), (e2, p2, d2, _) = read(first), read(second)
total = sum(d1) + sum(d2)

def moov(chunk_offsets):
    stsd = full(b"stsd", struct.pack(">I", 2) + e1 + e2)
    if fragmented:
        tables = full(b"stts", struct.pack(">I", 0)) + full(b"stsc", struct.pack(">I", 0)) + full(b"stsz", struct.pack(">II", 0, 0)) + full(b"stco", struct.pack(">I", 0))
    else:
        runs = []
        for d in d1 + d2:
            if runs and runs[-1][1] == d:
                runs[-1][0] += 1
            else:
                runs.append([1, d])
        tables = (full(b"stts", struct.pack(">I", len(runs)) + b"".join(struct.pack(">II", c, d) for c, d in runs))
                  + full(b"stsc", struct.pack(">I", 2) + struct.pack(">III", 1, len(p1), 1) + struct.pack(">III", 2, len(p2), 2))
                  + full(b"stsz", struct.pack(">II", 0, len(p1) + len(p2)) + b"".join(struct.pack(">I", len(p)) for p in p1 + p2))
                  + full(b"stco", struct.pack(">I", 2) + b"".join(struct.pack(">I", o) for o in chunk_offsets)))
    stbl = box(b"stbl", stsd + tables)
    minf = box(b"minf", full(b"smhd", b"\0\0\0\0") + box(b"dinf", full(b"dref", struct.pack(">I", 1) + full(b"url ", b"", 0, 1))) + stbl)
    mdhd = full(b"mdhd", struct.pack(">IIII", 0, 0, rate, 0 if fragmented else total) + struct.pack(">HH", 0x55C4, 0))
    hdlr = full(b"hdlr", struct.pack(">I4s", 0, b"soun") + b"\0" * 12 + b"Sound\0")
    tkhd = full(b"tkhd", struct.pack(">IIIII", 0, 0, 1, 0, 0 if fragmented else total) + b"\0" * 52, 0, 7)
    mvhd = full(b"mvhd", struct.pack(">IIII", 0, 0, rate, 0 if fragmented else total) + b"\0" * 80)
    mvex = box(b"mvex", full(b"trex", struct.pack(">IIIII", 1, 1, 0, 0, 0))) if fragmented else b""
    return box(b"moov", mvhd + box(b"trak", tkhd + box(b"mdia", mdhd + hdlr + minf)) + mvex)

def fragment(number, description, packets, durations):
    def moof(data_offset):
        tfhd = full(b"tfhd", struct.pack(">II", 1, description), 0, 0x020002)
        trun = full(b"trun", struct.pack(">Ii", len(packets), data_offset) + b"".join(struct.pack(">II", d, len(p)) for d, p in zip(durations, packets)), 0, 0x000301)
        return box(b"moof", full(b"mfhd", struct.pack(">I", number)) + box(b"traf", tfhd + trun))
    size = len(moof(0))
    return moof(size + 8) + box(b"mdat", b"".join(packets))

ftyp = box(b"ftyp", b"M4A " + struct.pack(">I", 0) + b"M4A mp42isom")
if fragmented:
    out = ftyp + moov([]) + fragment(1, 1, p1, d1) + fragment(2, 2, p2, d2)
else:
    start = len(ftyp) + 8
    out = ftyp + box(b"mdat", b"".join(p1 + p2)) + moov([start, start + sum(map(len, p1))])
open(dst, "wb").write(out)
