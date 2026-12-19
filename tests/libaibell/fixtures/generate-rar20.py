#!/usr/bin/env python3
"""Writes the RAR 2.x fixtures in rar20/: archives in the RAR 1.5-4.x format whose files use the RAR 2.x compression (unpack version 20,
and 26 for one file).

Current RAR no longer writes this compression, so this script codes it itself. Each stream is a list of explicit tokens (literals, the
four kinds of match, table changes, audio samples) that a model of the decoder turns into the file's bytes; the Huffman tables are then
built from the symbols the tokens use, and the bits written. UnRAR extracts every archive (`unrar t 'rar20/*.rar'`): since it checks each
file's CRC, a model that read the format differently from RAR would produce bytes UnRAR rejects. The tokens are chosen so that each
open reading gives different bytes: matches at distances just below and at each length threshold, a repeat of the last match after a
lengthened one, audio long enough for the predictors to adapt, table changes in the middle of a channel cycle (also changing the
channel count, and keeping the previous code lengths across such changes and between LZ and audio), and audio that goes on from one file of a solid archive to the next.

    python3 -I tests/fixtures/generate-rar20.py
"""

import heapq
import math
import os
import random
import struct
import sys
import zlib

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "rar20")

MAIN, DIST, REP, AUDIO, PRE = 298, 48, 28, 257, 19
LENGTH_BASES = [0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 12, 14, 16, 20, 24, 28, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224]
LENGTH_BITS = [0] * 8 + [1] * 4 + [2] * 4 + [3] * 4 + [4] * 4 + [5] * 4
DIST_BITS = [0, 0, 0, 0] + [w for w in range(1, 16) for _ in (0, 1)] + [16] * 14
SHORT_BITS = [2, 2, 3, 4, 5, 6, 6, 6]


def bases(bits):
    out = [1]
    for b in bits[:-1]:
        out.append(out[-1] + (1 << b))
    return out


DIST_BASES = bases(DIST_BITS)
SHORT_BASES = bases(SHORT_BITS)


def slot_of(value, base_list, bit_list):
    for s in range(len(base_list) - 1, -1, -1):
        if base_list[s] <= value:
            assert value < base_list[s] + (1 << bit_list[s]), value
            return s, value - base_list[s]
    raise ValueError(value)


class Bits:
    def __init__(self):
        self.bits = []

    def put(self, value, count):
        for i in range(count - 1, -1, -1):
            self.bits.append(value >> i & 1)

    def bytes(self):
        padded = self.bits + [0] * (-len(self.bits) % 8)
        return bytes(int("".join(map(str, padded[i:i + 8])), 2) for i in range(0, len(padded), 8))


def huffman_lengths(freqs, limit=15):
    """Code lengths for the used symbols (at most `limit` bits); a lone symbol gets length 1."""
    used = [s for s, f in enumerate(freqs) if f]
    lengths = [0] * len(freqs)
    if not used:
        return lengths
    if len(used) == 1:
        lengths[used[0]] = 1
        return lengths
    weights = {s: freqs[s] for s in used}
    while True:
        heap = [(w, i, [s]) for i, (s, w) in enumerate(sorted(weights.items()))]
        heapq.heapify(heap)
        depth = dict.fromkeys(used, 0)
        counter = len(heap)
        while len(heap) > 1:
            w1, _, a = heapq.heappop(heap)
            w2, _, b = heapq.heappop(heap)
            for s in a + b:
                depth[s] += 1
            heapq.heappush(heap, (w1 + w2, counter, a + b))
            counter += 1
        if max(depth.values()) <= limit:
            for s in used:
                lengths[s] = depth[s]
            return lengths
        weights = {s: w // 2 + 1 for s, w in weights.items()}


def canonical(lengths):
    """Codes assigned in increasing symbol order within each length, shorter lengths first."""
    codes, code = {}, 0
    for length in range(1, 16):
        for s, l in enumerate(lengths):
            if l == length:
                codes[s] = (code, length)
                code += 1
        code <<= 1
    return codes


class Channel:
    def __init__(self):
        self.k = [0] * 5
        self.d = [0] * 4
        self.errors = [0] * 11
        self.last_byte = self.last_delta = self.count = 0


def sbyte(v):
    v &= 0xFF
    return v - 256 if v >= 128 else v


class Model:
    """The decoder's state, as this script reads the format: it turns tokens into bytes and symbols."""

    def __init__(self):
        self.out = bytearray()
        self.history = [0] * 4
        self.next = 0
        self.last_distance = self.last_length = 0
        self.channels = [Channel() for _ in range(4)]
        self.channel = 0
        self.channel_count = 1
        self.channel_delta = 0

    def copy(self, distance, length):
        assert 0 < distance <= len(self.out), (distance, len(self.out))
        self.history[self.next & 3] = distance
        self.next = self.next + 1 & 3
        self.last_distance, self.last_length = distance, length
        for _ in range(length):
            self.out.append(self.out[-distance])

    def recent(self, index):
        return self.history[self.next - 1 - index & 3]

    def sample(self, value):
        """Codes one audio sample; the delta symbol."""
        c = self.channels[self.channel]
        d, k = c.d, c.k
        d[3], d[2] = d[2], d[1]
        d[1] = c.last_delta - d[0]
        d[0] = c.last_delta
        predicted = 8 * c.last_byte + k[0] * d[0] + k[1] * d[1] + k[2] * d[2] + k[3] * d[3] + k[4] * self.channel_delta >> 3 & 0xFF
        delta = predicted - value & 0xFF
        error = sbyte(delta) * 8
        c.errors[0] += abs(error)
        for i in range(4):
            c.errors[1 + 2 * i] += abs(error - d[i])
            c.errors[2 + 2 * i] += abs(error + d[i])
        c.errors[9] += abs(error - self.channel_delta)
        c.errors[10] += abs(error + self.channel_delta)
        c.last_delta = self.channel_delta = sbyte(value - c.last_byte)
        c.last_byte = value
        c.count += 1
        if c.count & 0x1F == 0:
            best = min(range(11), key=lambda i: (c.errors[i], i))
            c.errors = [0] * 11
            if best:
                j = (best - 1) // 2
                if best & 1:
                    if k[j] >= -16:
                        k[j] -= 1
                elif k[j] < 16:
                    k[j] += 1
        self.out.append(value)
        channel = self.channel
        self.channel = (self.channel + 1) % self.channel_count
        return channel, delta


class Block:
    """Tokens coded with one set of tables. `audio` is the channel count, or 0 for LZ."""

    def __init__(self, audio=0, keep=False):
        self.audio, self.keep = audio, keep
        self.tokens = []
        self.symbols = []  # (table, symbol, [(value, bits)...]) or ("eof",)


class Stream:
    """Blocks of one solid chain (or one file); 'eof' tokens split it into files."""

    def __init__(self):
        self.model = Model()
        self.blocks = []
        self.used = set()
        self.precode_used = set()
        self.ends = []

    def block(self, audio=0, keep=False):
        b = Block(audio, keep)
        self.blocks.append(b)
        if audio:
            self.model.channel_count = audio
            if self.model.channel >= audio:
                self.model.channel = 0
        return b

    # Token helpers: each applies the token to the model and records its symbols.
    def lit(self, values):
        for v in values:
            self.blocks[-1].symbols.append(("main", v, []))
            self.model.out.append(v)

    def last(self):
        self.blocks[-1].symbols.append(("main", 256, []))
        self.used.add("last")
        self.model.copy(self.model.last_distance, self.model.last_length)

    def recent(self, index, length):
        distance = self.model.recent(index)
        base = length - 2 - (distance >= 0x101) - (distance >= 0x2000) - (distance >= 0x40000)
        slot, extra = slot_of(base, LENGTH_BASES, LENGTH_BITS)
        self.blocks[-1].symbols.append(("main", 257 + index, []))
        self.blocks[-1].symbols.append(("rep", slot, [(extra, LENGTH_BITS[slot])]))
        self.used.add(("recent", index))
        self.model.copy(distance, length)

    def short(self, distance):
        slot, extra = slot_of(distance, SHORT_BASES, SHORT_BITS)
        self.blocks[-1].symbols.append(("main", 261 + slot, [(extra, SHORT_BITS[slot])]))
        self.used.add(("short", slot))
        self.model.copy(distance, 2)

    def new(self, distance, length):
        base = length - 3 - (distance >= 0x2000) - (distance >= 0x40000)
        slot, extra = slot_of(base, LENGTH_BASES, LENGTH_BITS)
        dslot, dextra = slot_of(distance, DIST_BASES, DIST_BITS)
        self.blocks[-1].symbols.append(("main", 270 + slot, [(extra, LENGTH_BITS[slot])]))
        self.blocks[-1].symbols.append(("dist", dslot, [(dextra, DIST_BITS[dslot])]))
        self.used.add(("new", slot))
        self.model.copy(distance, length)

    def samples(self, values):
        b = self.blocks[-1]
        for v in values:
            channel, delta = self.model.sample(v)
            b.symbols.append((f"audio{channel}", delta, []))

    def eof(self):
        self.blocks[-1].symbols.append(("eof",))
        self.ends.append(len(self.model.out))

    def tones(self, count, periods):
        """`count` samples of one sine per channel, each for the channel the model is at."""
        for _ in range(count):
            channel = self.model.channel
            period = periods[channel]
            t = self.model.channels[channel].count
            self.samples([int(128 + (40 + 3 * period % 80) * math.sin(2 * math.pi * t / period + channel)) & 0xFF])

    def switch(self, audio=0, keep=False):
        """Ends the current block with a table change; the next block's tables follow it."""
        prev = self.blocks[-1]
        if prev.audio:
            prev.symbols.append((f"audio{self.model.channel}", 256, []))
            self.used.add("audio-change")
        else:
            prev.symbols.append(("main", 269, []))
            self.used.add("lz-change")
        return self.block(audio, keep)

    def files(self):
        """Writes the bits; the packed bytes of each file."""
        vector = [0] * (AUDIO * 4)
        result, bits = [], Bits()
        for index, b in enumerate(self.blocks):
            names = [f"audio{c}" for c in range(b.audio)] if b.audio else ["main", "dist", "rep"]
            sizes = [AUDIO] * b.audio if b.audio else [MAIN, DIST, REP]
            freqs = {n: [0] * s for n, s in zip(names, sizes)}
            for sym in b.symbols:
                if sym[0] != "eof":
                    freqs[sym[0]][sym[1]] += 1
            lengths = sum((huffman_lengths(freqs[n]) for n in names), [])
            codes = {}
            pos = 0
            for n, s in zip(names, sizes):
                codes[n] = canonical(lengths[pos:pos + s])
                pos += s
            # The table: mode bits, the precode, then the code lengths as changes from the previous ones.
            bits.put(1 if b.audio else 0, 1)
            bits.put(1 if b.keep else 0, 1)
            if not b.keep:
                vector = [0] * (AUDIO * 4)
            if b.audio:
                bits.put(b.audio - 1, 2)
            pre = []
            i = 0
            while i < len(lengths):
                run = 1
                while i + run < len(lengths) and lengths[i + run] == lengths[i]:
                    run += 1
                if lengths[i] == 0 and run >= 11:
                    n = min(run, 138)
                    pre.append((18, n - 11, 7))
                    i += n
                elif lengths[i] == 0 and run >= 3:
                    n = min(run, 10)
                    pre.append((17, n - 3, 3))
                    i += n
                elif i > 0 and lengths[i] == lengths[i - 1] and run >= 3:
                    n = min(run, 6)
                    pre.append((16, n - 3, 2))
                    i += n
                else:
                    pre.append(((lengths[i] - vector[i]) & 15, 0, 0))
                    i += 1
            for i, l in enumerate(lengths):
                vector[i] = l
            pre_freqs = [0] * PRE
            for s, _, _ in pre:
                pre_freqs[s] += 1
                self.precode_used.add(s)
            pre_lengths = huffman_lengths(pre_freqs)
            for l in pre_lengths:
                bits.put(l, 4)
            pre_codes = canonical(pre_lengths)
            for s, extra, count in pre:
                bits.put(*pre_codes[s])
                bits.put(extra, count)
            for sym in b.symbols:
                if sym[0] == "eof":
                    result.append(bits.bytes())
                    bits = Bits()
                    continue
                bits.put(*codes[sym[0]][sym[1]])
                for value, count in sym[2]:
                    bits.put(value, count)
        assert not bits.bits, "the stream must end with eof"
        return result


def file_header(name, data, packed, version, solid=False, dictionary=0, method=0x33, encrypted=False):
    flags = 0x8000 | dictionary << 5 | (0x10 if solid else 0) | (0x04 if encrypted else 0)
    name_bytes = name.encode("ascii")
    body = struct.pack("<BHHIIBIIBBHI", 0x74, flags, 32 + len(name_bytes), len(packed), len(data), 0,
                       zlib.crc32(data), 0x5A210000, version, method, len(name_bytes), 0x20) + name_bytes
    return struct.pack("<H", zlib.crc32(body) & 0xFFFF) + body + packed


def archive(path, members, solid=False):
    main = struct.pack("<BHHHI", 0x73, 0x08 if solid else 0, 13, 0, 0)
    out = b"Rar!\x1a\x07\x00" + struct.pack("<H", zlib.crc32(main) & 0xFFFF) + main
    for member in members:
        out += file_header(*member)
    with open(path, "wb") as f:
        f.write(out)


# --- The ciphers of RAR 1.5 and 2.x, for encrypted.rar --------------------------------------------------------------------------------

def crc_table():
    table = []
    for i in range(256):
        v = i
        for _ in range(8):
            v = 0xEDB88320 ^ (v >> 1) if v & 1 else v >> 1
        table.append(v)
    return table


CRC = crc_table()


def rar15_crypt(data, password):
    """The RAR 1.5 cipher (the same operation encrypts and decrypts): four 16-bit registers set from the password and its CRC-32."""
    secret = password.encode("latin-1")
    crc = zlib.crc32(secret) ^ 0xFFFFFFFF
    a, b, c, d = crc & 0xFFFF, crc >> 16, 0, 0
    for p in secret:
        q = CRC[p]
        c ^= (p ^ q) & 0xFFFF
        d = (d + p + (q >> 16)) & 0xFFFF
    out = bytearray(data)
    ror = lambda x: (x >> 1 | x << 15) & 0xFFFF
    for i in range(len(out)):
        a = (a + 0x1234) & 0xFFFF
        t = CRC[(a & 0x01FE) >> 1]
        b ^= t & 0xFFFF
        c = (c - (t >> 16)) & 0xFFFF
        a ^= c
        d = ror(ror(d) ^ b)
        a ^= d
        out[i] ^= a >> 8
    return bytes(out)


PERMUTATION = [
    215, 19, 149, 35, 73, 197, 192, 205, 249, 28, 16, 119, 48, 221, 2, 42, 232, 1, 177, 233, 14, 88, 219, 25, 223, 195, 244, 90, 87, 239,
    153, 137, 255, 199, 147, 70, 92, 66, 246, 13, 216, 40, 62, 29, 217, 230, 86, 6, 71, 24, 171, 196, 101, 113, 218, 123, 93, 91, 163, 178,
    202, 67, 44, 235, 107, 250, 75, 234, 49, 167, 125, 211, 83, 114, 157, 144, 32, 193, 143, 36, 158, 124, 247, 187, 89, 214, 141, 47, 121,
    228, 61, 130, 213, 194, 174, 251, 97, 110, 54, 229, 115, 57, 152, 94, 105, 243, 212, 55, 209, 245, 63, 11, 164, 200, 31, 156, 81, 176,
    227, 21, 76, 99, 139, 188, 127, 17, 248, 51, 207, 120, 189, 210, 8, 226, 41, 72, 183, 203, 135, 165, 166, 60, 98, 7, 122, 38, 155, 170,
    69, 172, 252, 238, 39, 134, 59, 128, 236, 27, 240, 80, 131, 3, 85, 206, 145, 79, 154, 142, 159, 220, 201, 133, 74, 64, 20, 129, 224,
    185, 138, 103, 173, 182, 43, 34, 254, 82, 198, 151, 231, 180, 58, 10, 118, 26, 102, 12, 50, 132, 22, 191, 136, 111, 162, 179, 45, 4,
    148, 108, 161, 56, 78, 126, 242, 222, 15, 175, 146, 23, 33, 241, 181, 190, 77, 225, 0, 46, 169, 186, 68, 95, 237, 65, 53, 208, 253,
    168, 9, 18, 100, 52, 116, 184, 160, 96, 109, 37, 30, 106, 140, 104, 150, 5, 204, 117, 112, 84,
]


class Rar20Cipher:
    """The RAR 2.x block cipher, encrypting: 32 rounds over 16-byte blocks, with key words changed by each block's ciphertext."""

    def __init__(self, password):
        secret = password.encode("latin-1")
        self.key = [0xD3A3B879, 0x3F6D12F7, 0x7515A235, 0xA4E7F123]
        self.perm = list(PERMUTATION)
        for j in range(256):
            for i in range(0, len(secret), 2):
                second = secret[i + 1] if i + 1 < len(secret) else 0
                u, v = CRC[(secret[i] - j) & 0xFF] & 0xFF, CRC[(second + j) & 0xFF] & 0xFF
                k = 1
                while u != v:
                    w = (u + i + k) & 0xFF
                    self.perm[u], self.perm[w] = self.perm[w], self.perm[u]
                    u, k = (u + 1) & 0xFF, k + 1
        padded = secret + bytes(-len(secret) % 16)
        for i in range(0, len(padded), 16):
            self.block(padded[i:i + 16])

    def sub(self, x):
        return sum(self.perm[(x >> s) & 0xFF] << s for s in (0, 8, 16, 24))

    def block(self, plain):
        rol = lambda x, n: ((x << n) | (x >> (32 - n))) & 0xFFFFFFFF
        a, b, c, d = (w ^ k for w, k in zip(struct.unpack("<4I", plain), self.key))
        for r in range(32):
            k = self.key[r & 3]
            u = a ^ self.sub(((c + rol(d, 11)) & 0xFFFFFFFF) ^ k)
            v = b ^ self.sub(((d ^ rol(c, 17)) + k) & 0xFFFFFFFF)
            a, b, c, d = c, d, u, v
        out = struct.pack("<4I", c ^ self.key[0], d ^ self.key[1], a ^ self.key[2], b ^ self.key[3])
        for j in range(4):
            self.key[j] ^= CRC[out[j]] ^ CRC[out[j + 4]] ^ CRC[out[j + 8]] ^ CRC[out[j + 12]]
        return out

    def encrypt(self, data):
        data += bytes(-len(data) % 16)
        return b"".join(self.block(data[i:i + 16]) for i in range(0, len(data), 16))


def lz_stream(rng):
    """Every LZ symbol class, distances on both sides of every length threshold, and more than 256 KiB of output."""
    s = Stream()
    s.block()
    s.lit(rng.randbytes(700))
    for distance in (1, 4, 5, 8, 9, 16, 17, 32, 33, 64, 65, 128, 129, 192, 193, 256):
        s.short(distance)
        s.lit(rng.randbytes(1))
    for slot in range(28):
        s.new(rng.randrange(300, 690), 3 + LENGTH_BASES[slot] + rng.randrange(1 << LENGTH_BITS[slot]))
        s.lit(rng.randbytes(1))
    # Recent distances at 256 and 257: only the second lengthens the match.
    for distance in (256, 257):
        s.new(distance, 5)
        s.lit(rng.randbytes(1))
        s.recent(0, 6)
        s.lit(rng.randbytes(1))
        s.last()
        s.lit(rng.randbytes(1))
    s.new(300, 4)
    s.new(400, 5)
    s.new(500, 6)
    s.new(600, 7)
    for index in (3, 2, 1, 0, 2):
        s.recent(index, 4 + index)
        s.lit(rng.randbytes(1))
    # Fill past 0x40000 with long matches, a literal now and then.
    while len(s.model.out) < 0x41000:
        s.new(rng.randrange(1000, min(5000, len(s.model.out))), 258)
        s.lit(rng.randbytes(1))
    for distance in (0x1FFF, 0x2000, 0x3FFFF, 0x40000, 0x40001):
        s.new(distance, 9)
        s.lit(rng.randbytes(1))
        s.recent(0, 9)
        s.lit(rng.randbytes(1))
        s.last()
        s.lit(rng.randbytes(1))
    # A table change that keeps the old lengths (coded as changes), then one that clears them.
    s.switch(keep=True)
    s.lit(b"kept tables: " + rng.randbytes(40))
    s.new(0x30000, 20)
    s.recent(1, 12)
    s.switch(keep=False)
    s.lit(b"fresh tables")
    s.new(12, 40)
    s.lit(b".\n")
    s.eof()
    return s


def sine(count, period, amplitude, phase=0.0, offset=128):
    return [int(offset + amplitude * math.sin(2 * math.pi * (i / period) + phase)) & 0xFF for i in range(count)]


def interleave(*tracks):
    return [v for frame in zip(*tracks) for v in frame]


def audio_stream():
    """Audio blocks of one to four channels, a table change in the middle of a cycle, and LZ blocks in between."""
    s = Stream()
    s.block(audio=1)
    s.samples(sine(150, 37, 90))
    s.switch(audio=2)
    left, right = sine(300, 50, 100), sine(300, 23, 60, 1.0)
    frames = interleave(left, right)
    s.samples(frames[:301])  # ends after a left sample: the next table starts at the right channel
    s.switch(audio=2, keep=True)
    s.samples(frames[301:])
    # Tables that keep the previous code lengths across a change of channel count, from audio to LZ and from LZ to audio: the lengths are
    # one vector, read as changes from what it held, whichever tables it now stands for.
    s.switch(audio=3, keep=True)
    s.samples(interleave(sine(120, 40, 80), sine(120, 29, 70, 0.5), sine(120, 61, 110, 2.0)))
    # Channel-count changes away from channel 0: four channels ending at channel 1, then three (the cursor stays on channel 1); four
    # ending at channel 3, then two (channel 3 no longer exists, so the cursor goes back to channel 0).
    s.switch(audio=4)
    s.tones(401, (31, 17, 43, 71))
    s.switch(audio=3)
    s.tones(300, (23, 37, 53))
    s.switch(audio=4)
    s.tones(402, (29, 13, 47, 61))
    assert s.model.channel == 3
    s.switch(audio=2, keep=True)
    assert s.model.channel == 0
    s.tones(200, (41, 19))
    s.switch(keep=True)
    s.lit(b"LZ between audio blocks ")
    # Every byte value, so that each length the audio tables around this block use overlaps a nonzero LZ length: a reader that dropped
    # the kept lengths at the switch would read them differently.
    s.lit(bytes(range(256)))
    s.new(1500, 60)
    s.new(30, 10)
    s.switch(audio=1, keep=True)
    s.samples(sine(90, 19, 40, 0.3))
    s.eof()
    return s


def solid_stream(rng):
    """Three files of a solid archive: the first ends with the second's tables; the third goes on with the same tables."""
    s = Stream()
    s.block()
    first = b"The first file of a solid RAR 2.0 archive.\n" * 3
    s.lit(first[:44])
    s.new(44, len(first) - 44)
    s.switch(keep=True)
    s.eof()
    s.lit(b"The second file starts with the tables the first one ended with. ")
    s.new(len(first) + 10, 30)
    s.lit(b"\n")
    s.eof()
    s.lit(b"The third goes on: ")
    s.recent(0, 30)
    s.short(20)
    s.lit(b"\n")
    # Audio across files: the third ends with two-channel audio tables; the fourth stops in the middle of a cycle and the fifth goes on
    # with the same tables, predictors and channel; the fifth ends with one-channel tables for the sixth.
    s.switch(audio=2)
    s.eof()
    s.tones(151, (29, 41))
    s.eof()
    assert s.model.channel == 1
    s.tones(150, (29, 41))
    s.switch(audio=1)
    s.eof()
    s.tones(100, (37,))
    s.eof()
    return s


def main():
    rng = random.Random(20)
    os.makedirs(os.path.join(OUT, "source"), exist_ok=True)

    def check(stream, required):
        missing = [r for r in required if r not in stream.used]
        assert not missing, missing

    lz = lz_stream(rng)
    check(lz, ["last", "lz-change"] + [("recent", i) for i in range(4)] + [("short", i) for i in range(8)] +
          [("new", i) for i in range(28)])
    (lz_packed,) = lz.files()
    lz_data = bytes(lz.model.out)

    small = Stream()
    small.block()
    small_data = b"A file marked with unpack version 26.\n" * 4
    small.lit(small_data[:38])
    small.new(38, len(small_data) - 38)
    small.eof()
    (small_packed,) = small.files()
    archive(os.path.join(OUT, "lz.rar"), [("lz.bin", lz_data, lz_packed, 20, False, 4),
                                          ("v26.txt", small_data, small_packed, 26, False, 0)])

    audio = audio_stream()
    check(audio, ["audio-change", "lz-change"])
    (audio_packed,) = audio.files()
    audio_data = bytes(audio.model.out)
    archive(os.path.join(OUT, "audio.rar"), [("audio.bin", audio_data, audio_packed, 20, False, 0)])

    solid = solid_stream(rng)
    check(solid, ["audio-change", "lz-change"])
    packed = solid.files()
    data = bytes(solid.model.out)
    parts = [data[a:b] for a, b in zip([0] + solid.ends, solid.ends)]
    names = ["first.txt", "second.txt", "third.txt", "fourth.bin", "fifth.bin", "sixth.bin"]
    archive(os.path.join(OUT, "solid.rar"), [(n, d, p, 20, i > 0, 0) for i, (n, d, p) in enumerate(zip(names, parts, packed))],
            solid=True)

    # Encrypted with the password "secret": the LZ file and a stored file with the RAR 2.x cipher (padded to whole blocks), a stored file
    # marked with unpack version 15 with the RAR 1.5 cipher. Each file starts its cipher afresh.
    password = "secret"
    stored_data = b"A stored file under the RAR 2.x block cipher.\n" * 3
    old_data = b"A stored file under the RAR 1.5 cipher.\n" * 3
    archive(os.path.join(OUT, "encrypted.rar"), [
        ("lz.bin", lz_data, Rar20Cipher(password).encrypt(lz_packed), 20, False, 4, 0x33, True),
        ("stored20.txt", stored_data, Rar20Cipher(password).encrypt(stored_data), 20, False, 0, 0x30, True),
        ("stored15.txt", old_data, rar15_crypt(old_data, password), 15, False, 0, 0x30, True),
    ])

    for name, content in [("lz.bin", lz_data), ("v26.txt", small_data), ("audio.bin", audio_data), ("stored20.txt", stored_data),
                          ("stored15.txt", old_data)] + list(zip(names, parts)):
        with open(os.path.join(OUT, "source", name), "wb") as f:
            f.write(content)

    assert {16, 17, 18} <= lz.precode_used, lz.precode_used
    print("wrote", ", ".join(sorted(os.listdir(OUT))))


if __name__ == "__main__":
    sys.exit(main())
