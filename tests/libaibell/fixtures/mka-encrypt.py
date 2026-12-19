#!/usr/bin/env python3
"""Encrypts the first audio track of a Matroska or WebM file, as the WebM encryption specification describes, for test fixtures.

Written from the WebM encryption specification (https://www.webmproject.org/docs/webm-encryption/) and RFC 9559, not from the decoder in
src/Aibell.Audio.Matroska:

- The TrackEntry gains a ContentEncodings element: one ContentEncoding of type 1 (encryption), scope 1 (the frames), whose ContentEncryption
  has ContentEncAlgo 5 (AES), the ContentEncKeyID and ContentEncAESSettings with AESSettingsCipherMode 1 (CTR).
- Each frame becomes a signal byte (bit 0: encrypted, bit 1: partitioned) and the frame. An encrypted frame has an 8-byte IV after the signal
  byte; the AES-128-CTR counter block is the IV followed by eight zero bytes. A partitioned frame then has a partition count and that many
  4-byte big-endian offsets into the frame; the sections they cut are clear and encrypted in turn, the first clear, and the encrypted sections
  are encrypted as one stream.
- Every frame of a laced block is encoded on its own (the block is written again with Xiph lacing, since the frame sizes change).

The file is written again with the new sizes. SeekHead, Cues, Void and CRC-32 elements are dropped (their offsets and checksums would be
wrong); everything else is kept. Deterministic: the IVs count from a fixed value.

Options:
  --clear-every K   leave every K-th frame (1-based: frames K, 2K, ...) unencrypted (signal byte 0)
  --partitions N    cut each encrypted frame with N offsets (N odd: the last section is encrypted; N even: it is clear)
  --lace N          first group up to N consecutive unlaced SimpleBlocks of the track (in one cluster) into one Xiph-laced block
"""

import argparse
import struct
import sys

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

SEGMENT, SEEKHEAD, CUES, VOID, CRC32 = 0x18538067, 0x114D9B74, 0x1C53BB6B, 0xEC, 0xBF
TRACKS, TRACKENTRY, TRACKNUMBER, TRACKTYPE, CONTENTENCODINGS = 0x1654AE6B, 0xAE, 0xD7, 0x83, 0x6D80
CLUSTER, SIMPLEBLOCK, BLOCKGROUP, BLOCK = 0x1F43B675, 0xA3, 0xA0, 0xA1
MASTERS = {SEGMENT, TRACKS, TRACKENTRY, CLUSTER, BLOCKGROUP}


def read_vint(data, pos, keep_marker):
    first = data[pos]
    length = 1
    while length <= 8 and not first & (0x80 >> (length - 1)):
        length += 1
    if length > 8:
        raise ValueError("bad EBML variable-size integer")
    value = first if keep_marker else first & (0xFF >> length)
    for b in data[pos + 1:pos + length]:
        value = value << 8 | b
    return value, length


def elements(data, start, end):
    pos = start
    while pos < end:
        eid, n = read_vint(data, pos, True)
        size, m = read_vint(data, pos + n, False)
        body = pos + n + m
        if size == (1 << (7 * m)) - 1:
            raise ValueError("elements of unknown size are not handled")
        yield eid, data[body:body + size]
        pos = body + size


def encode_id(eid):
    return eid.to_bytes((eid.bit_length() + 7) // 8, "big")


def encode_size(size):
    length = 1
    while size >= (1 << (7 * length)) - 1:
        length += 1
    return ((1 << (7 * length)) | size).to_bytes(length, "big")


def element(eid, body):
    return encode_id(eid) + encode_size(len(body)) + body


def uint(value):
    return value.to_bytes(max(1, (value.bit_length() + 7) // 8), "big")


class Encryptor:
    def __init__(self, args):
        self.args = args
        self.count = 0

    def frame(self, data):
        self.count += 1
        if self.args.clear_every and self.count % self.args.clear_every == 0:
            return b"\x00" + data
        iv = struct.pack(">Q", 0x0123456789ABCDEF + self.count * 0x10001)
        stream = Cipher(algorithms.AES(self.args.key), modes.CTR(iv + bytes(8))).encryptor()
        n = self.args.partitions
        if n == 0:
            return b"\x01" + iv + stream.update(data) + stream.finalize()
        offsets = [len(data) * (j + 1) // (n + 1) for j in range(n)]
        bounds = [0] + offsets + [len(data)]
        out = bytearray()
        for p in range(n + 1):
            section = data[bounds[p]:bounds[p + 1]]
            out += stream.update(section) if p % 2 == 1 else section
        stream.finalize()
        return b"\x03" + iv + bytes([n]) + b"".join(struct.pack(">I", o) for o in offsets) + bytes(out)


def split_block(block):
    track, n = read_vint(block, 0, False)
    header = block[:n + 3]
    flags = block[n + 2]
    payload = block[n + 3:]
    lacing = flags & 0x06
    if lacing == 0:
        return track, header, [payload]
    count = payload[0] + 1
    pos = 1
    sizes = []
    if lacing == 0x02:
        for _ in range(count - 1):
            size = 0
            while True:
                b = payload[pos]
                pos += 1
                size += b
                if b != 255:
                    break
            sizes.append(size)
    elif lacing == 0x06:
        size, m = read_vint(payload, pos, False)
        pos += m
        sizes.append(size)
        for _ in range(count - 2):
            raw, m = read_vint(payload, pos, False)
            pos += m
            size += raw - ((1 << (7 * m - 1)) - 1)
            sizes.append(size)
    else:
        each = (len(payload) - 1) // count
        sizes = [each] * (count - 1)
    frames = []
    for size in sizes:
        frames.append(payload[pos:pos + size])
        pos += size
    frames.append(payload[pos:])
    return track, header, frames


def join_block(header, frames):
    if len(frames) == 1:
        return bytes(header[:-1]) + bytes([header[-1] & ~0x06]) + frames[0]
    lace = bytearray([len(frames) - 1])
    for f in frames[:-1]:
        size = len(f)
        while size >= 255:
            lace.append(255)
            size -= 255
        lace.append(size)
    return bytes(header[:-1]) + bytes([(header[-1] & ~0x06) | 0x02]) + bytes(lace) + b"".join(frames)


def first_audio_track(segment):
    for eid, body in elements(segment, 0, len(segment)):
        if eid != TRACKS:
            continue
        for tid, entry in elements(body, 0, len(body)):
            if tid != TRACKENTRY:
                continue
            fields = dict(elements(entry, 0, len(entry)))
            if fields.get(TRACKTYPE) == b"\x02":
                return int.from_bytes(fields[TRACKNUMBER], "big")
    raise ValueError("no audio track")


def rewrite(data, args):
    number = None
    encryptor = Encryptor(args)

    def master(eid, body):
        nonlocal number
        if eid == SEGMENT:
            number = first_audio_track(body)
        parts = []
        children = list(elements(body, 0, len(body)))
        if eid == CLUSTER and args.lace > 1:
            children = lace(children)
        for cid, child in children:
            if cid in (SEEKHEAD, CUES, VOID, CRC32):
                continue
            if cid in MASTERS:
                parts.append(master(cid, child))
            elif cid in (SIMPLEBLOCK, BLOCK):
                track, header, frames = split_block(child)
                if track == number:
                    child = join_block(header, [encryptor.frame(f) for f in frames])
                parts.append(element(cid, child))
            else:
                parts.append(element(cid, child))
        if eid == TRACKENTRY and int.from_bytes(dict(children).get(TRACKNUMBER, b"\x00"), "big") == number:
            if CONTENTENCODINGS in dict(children):
                raise ValueError("the track already has content encodings")
            encryption = element(0x5035, element(0x47E1, uint(5)) + element(0x47E2, args.kid) + element(0x47E7, element(0x47E8, uint(1))))
            parts.append(element(CONTENTENCODINGS, element(0x6240, element(0x5031, uint(0)) + element(0x5032, uint(1))
                                                           + element(0x5033, uint(1)) + encryption)))
        return element(eid, b"".join(parts))

    def lace(children):
        out = []
        group = []

        def flush():
            if group:
                header = group[0][0]
                frames = [f for _, f in group]
                out.append((SIMPLEBLOCK, join_block(header, frames)))
                group.clear()

        for cid, child in children:
            if cid == SIMPLEBLOCK:
                track, header, frames = split_block(child)
                if track == number and len(frames) == 1:
                    group.append((header, frames[0]))
                    if len(group) == args.lace:
                        flush()
                    continue
            flush()
            out.append((cid, child))
        flush()
        return out

    out = bytearray()
    for eid, body in elements(data, 0, len(data)):
        out += master(eid, body) if eid == SEGMENT else element(eid, body)
    return bytes(out)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("input")
    parser.add_argument("output")
    parser.add_argument("--key", default="00112233445566778899aabbccddeeff")
    parser.add_argument("--kid", default="0123456789abcdef0123456789abcdef")
    parser.add_argument("--clear-every", type=int, default=0)
    parser.add_argument("--partitions", type=int, default=0)
    parser.add_argument("--lace", type=int, default=0)
    args = parser.parse_args()
    args.key = bytes.fromhex(args.key)
    args.kid = bytes.fromhex(args.kid)
    with open(args.input, "rb") as f:
        data = f.read()
    with open(args.output, "wb") as f:
        f.write(rewrite(data, args))


if __name__ == "__main__":
    sys.exit(main())
