#!/usr/bin/env python3
"""Writes the RAR 1.3/1.4 fixtures in rar13/: small archives in the RAR 1.4 format with synthetic content.

No program that still runs writes this format, so this script codes it itself: the containers, the RAR 1.3 cipher, the 16-bit checksum,
and a compressed stream made only of literals and "static mode" matches, chosen to drive the decoder's adaptive tables through their
limits (a literal repeated past the renormalization point, every literal table, static mode entered and left). The streams are
deterministic, and UnRAR extracts every archive (`unrar t -psecret 'rar13/*.rar'`).

    python3 -I tests/fixtures/generate-rar13.py
"""

import os
import struct
import sys

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "rar13")


class RankCode:
    """A rank code: counts of codes of lengths 2..12, assigned in rank order, shorter codes first."""

    def __init__(self, counts):
        self.codes = []
        code = 0
        for length, count in enumerate(counts, start=2):
            code <<= 1
            for _ in range(count):
                self.codes.append((code, length))
                code += 1


L1 = RankCode([2, 1, 2, 2, 4, 5, 4, 4, 8, 0, 224])
H = [RankCode(c) for c in ([0, 0, 8, 8, 8, 9, 0, 0, 0, 0, 224], [0, 0, 0, 4, 40, 16, 16, 4, 0, 47, 130],
                           [0, 0, 0, 2, 5, 46, 64, 116, 24, 0, 0], [0, 0, 0, 0, 2, 14, 202, 33, 6, 0, 0],
                           [0, 0, 0, 0, 0, 0, 255, 2, 0, 0, 0])]


class Bits:
    def __init__(self):
        self.bits = []

    def put(self, value, count):
        for i in range(count - 1, -1, -1):
            self.bits.append(value >> i & 1)

    def code(self, rank_code, rank):
        code, length = rank_code.codes[rank]
        self.put(code, length)

    def bytes(self):
        padded = self.bits + [0] * (-len(self.bits) % 8)
        return bytes(int("".join(map(str, padded[i:i + 8])), 2) for i in range(0, len(padded), 8))


def renormalize(table, nxt):
    for group in range(8):
        for i in range(32):
            rank = group * 32 + i
            table[rank] = table[rank] & 0xFF00 | 7 - group
    for i in range(256):
        nxt[i] = 0
    for group in range(8):
        nxt[7 - group] = group * 32


def adapt(table, nxt, rank, limit):
    while True:
        entry = table[rank]
        count = entry & 0xFF
        if count + 1 > limit:
            renormalize(table, nxt)
            continue
        target = nxt[count]
        nxt[count] += 1
        table[rank] = table[target]
        table[target] = entry + 1
        return entry


class Encoder:
    """The decoder's model run forwards: it picks the codes that make the decoder produce the wanted bytes."""

    def __init__(self):
        self.c = [(-i & 0xFF) << 8 for i in range(256)]
        self.h = [i << 8 for i in range(256)]
        self.next_c = [0] * 256
        self.next_h = [0] * 256
        self.long_weight = self.literal_weight = 0x80
        self.literal_mean = 0x3500
        self.literal_run = 0
        self.window = bytearray()
        self.tables_used = set()
        self.new_file()

    def new_file(self):
        self.out = Bits()
        self.flag_bits = 0
        self.static = False
        self.start = len(self.window)

    def literal_code(self):
        m = self.literal_mean
        table = 4 if m > 0x75FF else 3 if m > 0x5DFF else 2 if m > 0x35FF else 1 if m > 0x0DFF else 0
        self.tables_used.add(table)
        return H[table]

    def flag_bit(self, bit):
        if self.flag_bits == 0:
            # Every flag this script needs is a 1 (a literal while the literal weight is at least the long weight): flag byte 0xFF.
            rank = next(r for r in range(256) if self.c[r] >> 8 == 0xFF)
            self.out.code(H[2], rank)
            adapt(self.c, self.next_c, rank, 255)
            self.flag_bits = 8
        assert bit == 1
        self.flag_bits -= 1

    def literal(self, value):
        assert self.long_weight <= self.literal_weight
        code = self.literal_code()
        rank = next(r for r in range(256) if self.h[r] >> 8 == value)
        if self.static:
            self.out.code(code, rank + 1)
        else:
            self.flag_bit(1)
            self.out.code(code, rank)
            if self.literal_run >= 16 and self.flag_bits == 0:
                self.static = True
            self.literal_run += 1
        self.literal_mean += rank
        self.literal_mean -= self.literal_mean >> 8
        self.literal_weight += 16
        if self.literal_weight > 0xFF:
            self.literal_weight = 0x90
            self.long_weight >>= 1
        adapt(self.h, self.next_h, rank, 161)
        self.window.append(value)

    def static_match(self, distance, length):
        assert self.static and length in (3, 4) and 0 < distance < 1 << 13
        self.out.code(self.literal_code(), 0)
        self.out.put(0, 1)
        self.out.put(1 if length == 4 else 0, 1)
        self.out.code(H[2], distance >> 5)
        self.out.put(distance & 31, 5)
        for _ in range(length):
            self.window.append(self.window[-distance])

    def leave_static(self):
        assert self.static
        self.out.code(self.literal_code(), 0)
        self.out.put(1, 1)
        self.static = False
        self.literal_run = 0

    def file_bytes(self):
        return bytes(self.window[self.start:])


def checksum16(data):
    s = 0
    for b in data:
        s = (s + b) & 0xFFFF
        s = (s << 1 | s >> 15) & 0xFFFF
    return s


def encrypt(data, password):
    a = b = c = 0
    for p in password:
        a = (a + p) & 0xFF
        b ^= p
        c = (c + p) & 0xFF
        c = (c << 1 | c >> 7) & 0xFF
    out = bytearray()
    for value in data:
        b = (b + c) & 0xFF
        a = (a + b) & 0xFF
        out.append((value + a) & 0xFF)
    return bytes(out)


DOS_TIME = (2001 - 1980) << 25 | 1 << 21 | 1 << 16  # 2001-01-01 00:00:00


def main_header(flags=0, extra=b""):
    return b"RE~^" + struct.pack("<HB", 7 + len(extra), flags) + extra


def file_header(name, packed, size, checksum, method=3, file_flags=0, attributes=0x20, version=2):
    name = name.encode("latin-1")
    return struct.pack("<IIHHIBBBBB", len(packed), size, checksum, 21 + len(name), DOS_TIME, attributes, file_flags, version,
                       len(name), method) + name + packed


def compressed_one():
    """Literals until static mode starts, static literals and matches, a leave; one byte exactly 162 times, so that its use count
    passes the renormalization limit (161) on the last use only, then other literals, which move by the renormalized table (UnRAR
    rejects the stream when the limit is taken as 160 or 162); the same byte again until the literal mean falls to the smallest
    table; then high-ranked bytes, which raise it to the largest."""
    e = Encoder()
    for value in b"RAR 1.3 adaptive ranks, static mode.":
        e.literal(value)
    assert e.static
    e.static_match(5, 4)
    e.literal(ord("!"))
    e.static_match(12, 3)
    e.leave_static()
    for i in range(162):
        if e.static and i % 40 == 0:
            e.leave_static()
        e.literal(ord("x"))
    for value in b" past the limit ":
        e.literal(value)
    for i in range(400):
        if e.static and i % 40 == 0:
            e.leave_static()
        e.literal(ord("x"))
    for i in range(400):
        if e.static and i % 64 == 0:
            e.leave_static()
        e.literal(e.h[255 - i % 64] >> 8)  # whatever sits at a high rank now
    assert e.tables_used == {0, 1, 2, 3, 4}, e.tables_used
    return e


def solid_pair():
    e = Encoder()
    for value in b"first file of a solid pair; " * 3:
        e.literal(value)
    first, first_packed = e.file_bytes(), e.out.bytes()
    e.new_file()
    for value in b"second file, decoded with the tables the first one left. ":
        e.literal(value)
    if e.static:
        e.static_match(29, 4)
    return (first, first_packed), (e.file_bytes(), e.out.bytes())


def write(name, data):
    with open(os.path.join(OUT, name), "wb") as f:
        f.write(data)


def main():
    os.makedirs(os.path.join(OUT, "source"), exist_ok=True)

    e = compressed_one()
    data, packed = e.file_bytes(), e.out.bytes()
    write("source/literals.bin", data)
    write("literals.rar", main_header() + file_header("LITERALS.BIN", packed, len(data), checksum16(data)))
    write("encrypted.rar", main_header() + file_header("LITERALS.BIN", encrypt(packed, b"secret"), len(data), checksum16(data),
                                                       file_flags=0x04))

    (first, first_packed), (second, second_packed) = solid_pair()
    write("source/first.txt", first)
    write("source/second.txt", second)
    write("solid.rar", main_header(flags=0x08) + file_header("FIRST.TXT", first_packed, len(first), checksum16(first))
          + file_header("SECOND.TXT", second_packed, len(second), checksum16(second)))

    text = b"Stored in a RAR 1.4 archive, in a directory, behind an archive comment.\r\n"
    write("source/stored.txt", text)
    comment = b"An archive comment."
    write("stored.rar", main_header(flags=0x02, extra=struct.pack("<H", len(comment)) + comment)
          + file_header("DIR", b"", 0, 0, method=0, attributes=0x10)
          + file_header("DIR\\STORED.TXT", text, len(text), checksum16(text), method=0))
    write("stored_encrypted.rar", main_header()
          + file_header("STORED.TXT", encrypt(text, b"secret"), len(text), checksum16(text), method=0, file_flags=0x04))

    # A stored file split over two volumes: each part's header has the whole file's size and checksum.
    half = len(text) // 2
    write("volume.rar", main_header(flags=0x01) + file_header("STORED.TXT", text[:half], len(text), checksum16(text), method=0,
                                                              file_flags=0x02))
    write("volume.r00", main_header(flags=0x01) + file_header("STORED.TXT", text[half:], len(text), checksum16(text), method=0,
                                                              file_flags=0x01))
    return 0


if __name__ == "__main__":
    sys.exit(main())
