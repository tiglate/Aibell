#!/usr/bin/env python3
"""Encrypts the first audio track of a clear MP4 file with ISO/IEC 23001-7 Common Encryption, for test fixtures.

Written from ISO/IEC 23001-7 (Common Encryption) and ISO/IEC 14496-12 (the ISO base media file format). It handles what the fixtures need:
an unfragmented file whose samples the sample table locates, or a fragmented file whose track fragments set default-base-is-moof.

  mp4-encrypt.py IN OUT --scheme cenc|cens|cbc1|cbcs --key HEX --kid HEX [--iv-size 8|16] [--pattern C:S] [--subsamples]
                [--aux senc|saio|split|piff] [--rotate KID2:KEY2]

cenc: AES-128 CTR over the protected bytes of each sample, the counter block starting at the sample's IV (an 8-byte IV followed by zeros).
cens: as cenc, but only the encrypted blocks of a pattern of C encrypted and S clear 16-byte blocks, starting again at each subsample, take
keystream (one keystream across the sample); a final partial block stays clear. 0:0 encrypts every byte, as cenc.
cbc1: AES-128 CBC from each sample's 16-byte IV over the whole blocks of its protected bytes, the chain running on across subsamples; a
final partial block of each subsample stays clear.
cbcs: AES-128 CBC from a constant IV, restarting at each subsample, with a pattern of C encrypted and S clear 16-byte blocks (0:0 for all
blocks); a final partial block stays clear.
--subsamples splits each sample into two subsamples (3 and 4 clear bytes, the rest protected; for cens and cbc1 the protected runs are
whole blocks and the remainder joins the clear bytes, as those schemes require); without it the whole sample is protected.
--aux senc writes a sample encryption box ('senc') with 'saiz' and 'saio' pointing at it; --aux saio writes the auxiliary information in a
'free' box, so a reader can only find it through 'saiz' and 'saio'; --aux split does the same with one 'saio' offset per chunk (or, in a
fragment, per track run); --aux piff writes PIFF's sample encryption box (a 'uuid' box, PIFF 1.1 5.3.2) and no 'saiz'/'saio'.
--rotate maps every other sample (1, 3, 5...) to an encryption sample group ('seig', ISO/IEC 23001-7 6) with key ID KID2, encrypted with
KEY2: in an unfragmented file a group of the sample table, in a fragmented one a group of each track fragment (index 0x10001).
IVs are deterministic, so the output is reproducible. Needs the 'cryptography' package.
"""
import argparse
import struct
import sys

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

CONTAINERS = {b"moov", b"trak", b"mdia", b"minf", b"stbl", b"mvex", b"moof", b"traf", b"edts", b"udta", b"dinf"}


class Box:
    def __init__(self, kind, payload=b"", children=None, prefix=b""):
        self.kind, self.payload, self.children, self.prefix = kind, payload, children, prefix

    def serialize(self):
        body = self.prefix + (b"".join(c.serialize() for c in self.children) if self.children is not None else self.payload)
        return struct.pack(">I4s", 8 + len(body), self.kind) + body

    def find(self, kind):
        return next((c for c in self.children or [] if c.kind == kind), None)

    def find_all(self, kind):
        return [c for c in self.children or [] if c.kind == kind]


def parse(data, start, end):
    boxes = []
    p = start
    while p + 8 <= end:
        size, kind = struct.unpack(">I4s", data[p:p + 8])
        header = 8
        if size == 1:
            size, header = struct.unpack(">Q", data[p + 8:p + 16])[0], 16
        elif size == 0:
            size = end - p
        body_start, body_end = p + header, p + size
        if kind == b"mdat" and header != 8:
            raise SystemExit("only mdat boxes with an 8-byte header are supported")
        if kind in CONTAINERS:
            boxes.append(Box(kind, children=parse(data, body_start, body_end)))
        elif kind == b"stsd":
            boxes.append(Box(kind, prefix=bytes(data[body_start:body_start + 8]), children=parse_entries(data, body_start + 8, body_end)))
        else:
            boxes.append(Box(kind, payload=bytes(data[body_start:body_end])))
        boxes[-1].offset = p
        p += size
    return boxes


def parse_entries(data, start, end):
    entries = []
    p = start
    while p + 8 <= end:
        size, kind = struct.unpack(">I4s", data[p:p + 8])
        version = struct.unpack(">H", data[p + 16:p + 18])[0]
        fields = 28 + {1: 16, 2: 36}.get(version, 0)
        entries.append(Box(kind, prefix=bytes(data[p + 8:p + 8 + fields]), children=parse(data, p + 8 + fields, p + size)))
        p += size
    return entries


def full_box(kind, version, flags, body):
    return Box(kind, payload=struct.pack(">I", version << 24 | flags) + body)


def protect_entry(entry, args):
    original = entry.kind
    entry.kind = b"enca"
    if args.scheme in ("cenc", "cbc1"):
        tenc = full_box(b"tenc", 0, 0, bytes([0, 0, 1, args.iv_size]) + args.kid)
    elif args.scheme == "cens":
        crypt, skip = args.pattern
        tenc = full_box(b"tenc", 1, 0, bytes([0, crypt << 4 | skip, 1, args.iv_size]) + args.kid)
    else:
        crypt, skip = args.pattern
        tenc = full_box(b"tenc", 1, 0, bytes([0, crypt << 4 | skip, 1, 0]) + args.kid + bytes([16]) + args.constant_iv)
    sinf = Box(b"sinf", children=[Box(b"frma", payload=original), full_box(b"schm", 0, 0, args.scheme.encode() + struct.pack(">I", 0x10000)),
                                  Box(b"schi", children=[tenc])])
    entry.children.append(sinf)


def subsamples_of(size, args):
    if not args.subsamples or size < 16:
        return []
    first = (size - 7) // 2
    if args.scheme in ("cens", "cbc1"):
        first = first // 16 * 16
        rest = size - 3 - first
        second = (rest - 4) // 16 * 16
        return [(3, first), (rest - second, second)]
    return [(3, first), (4, size - 7 - first)]


def pattern_blocks(length, crypt, skip):
    """The indices of the encrypted 16-byte blocks of a protected run of `length` bytes."""
    if crypt == 0 and skip == 0:
        crypt = 1 << 30
    blocks, chosen, block = length // 16, [], 0
    while block < blocks:
        run = min(crypt, blocks - block)
        chosen.extend(range(block, block + run))
        block += run + skip
    return chosen


def rotated(index, args):
    return args.rotate is not None and index % 2 == 1


def encrypt_sample(sample, index, args):
    """Encrypts one sample; returns the ciphertext and its auxiliary information (IV, subsamples)."""
    data = bytearray(sample)
    runs = subsamples_of(len(data), args) or [(0, len(data))]
    ranges, at = [], 0
    for clear, protected in runs:
        ranges.append((at + clear, at + clear + protected))
        at += clear + protected
    key = args.rotate[1] if rotated(index, args) else args.key
    if args.scheme in ("cenc", "cens", "cbc1"):
        iv = (0x1122334455660000 + index).to_bytes(8, "big") + (b"" if args.iv_size == 8 else (0x7700000000000000 + index).to_bytes(8, "big"))
        counter = iv + bytes(16 - len(iv))
        if args.scheme == "cenc" or (args.scheme == "cens" and args.pattern == (0, 0)):
            pieces = ranges
        else:
            pattern = args.pattern if args.scheme == "cens" else (0, 0)
            pieces = [(a + 16 * k, a + 16 * k + 16) for a, b in ranges for k in pattern_blocks(b - a, *pattern)]
        protected = b"".join(bytes(data[a:b]) for a, b in pieces)
        if args.scheme == "cbc1":
            stream = Cipher(algorithms.AES(key), modes.CBC(counter)).encryptor().update(protected)
        else:
            stream = Cipher(algorithms.AES(key), modes.CTR(counter)).encryptor().update(protected)
        p = 0
        for a, b in pieces:
            data[a:b] = stream[p:p + b - a]
            p += b - a
    else:
        iv = b""
        crypt, skip = args.pattern
        if crypt == 0 and skip == 0:
            crypt = 1 << 30
        for a, b in ranges:
            blocks = (b - a) // 16
            chosen, block = [], 0
            while block < blocks:
                run = min(crypt, blocks - block)
                chosen.extend(range(block, block + run))
                block += run + skip
            if not chosen:
                continue
            clear = b"".join(bytes(data[a + 16 * k:a + 16 * k + 16]) for k in chosen)
            cipher = Cipher(algorithms.AES(key), modes.CBC(args.constant_iv)).encryptor().update(clear)
            for n, k in enumerate(chosen):
                data[a + 16 * k:a + 16 * k + 16] = cipher[16 * n:16 * n + 16]
    aux = iv
    if args.subsamples:
        runs = subsamples_of(len(data), args)
        aux += struct.pack(">H", len(runs)) + b"".join(struct.pack(">HI", c, p) for c, p in runs)
    return bytes(data), aux


PIFF_SAMPLE_ENCRYPTION = bytes.fromhex("a2394f525a9b4f14a2446c427c648df4")


def aux_boxes(infos, groups, args):
    """The auxiliary information boxes of a sample table or track fragment: [senc, uuid or free, saiz, saio], with the offsets of the first
    sample of each group (chunk or track run) in the holder; saio's offsets are patched later."""
    flags = 2 if args.subsamples else 0
    if args.aux == "piff":
        holder = Box(b"uuid", payload=PIFF_SAMPLE_ENCRYPTION + struct.pack(">II", flags, len(infos)) + b"".join(infos))
        return [holder], None, []
    if args.aux == "senc":
        holder = full_box(b"senc", 0, flags, struct.pack(">I", len(infos)) + b"".join(infos))
        holder.data_skip = 8 + 8  # box header, version/flags and sample_count come before the first entry
    else:
        holder = Box(b"free", payload=b"".join(infos))
        holder.data_skip = 8
    sizes = [len(i) for i in infos]
    same = len(set(sizes)) == 1
    saiz = full_box(b"saiz", 0, 0, bytes([sizes[0] if same and sizes else 0]) + struct.pack(">I", len(infos)) + (b"" if same else bytes(sizes)))
    starts, at = [], 0
    for count in (groups if args.aux == "split" else [len(infos)]):
        starts.append(sum(sizes[:at]))
        at += count
    saio = full_box(b"saio", 0, 0, struct.pack(">I", len(starts)) + bytes(4 * len(starts)))
    return [holder, saiz, saio], (saio, holder), starts


def group_boxes(first, count, local, args):
    """With --rotate: the 'seig' sample group description and the sample-to-group box mapping the `count` samples from track sample `first`
    on, those of odd track index, to it."""
    if args.rotate is None:
        return []
    if args.scheme in ("cbcs",):
        entry = bytes([0, args.pattern[0] << 4 | args.pattern[1], 1, 0]) + args.rotate[0] + bytes([16]) + args.constant_iv
    else:
        pattern = args.pattern if args.scheme == "cens" else (0, 0)
        entry = bytes([0, pattern[0] << 4 | pattern[1], 1, args.iv_size]) + args.rotate[0]
    sgpd = full_box(b"sgpd", 1, 0, b"seig" + struct.pack(">II", len(entry), 1) + entry)
    index = 0x10001 if local else 1
    runs = [(1, index if rotated(first + i, args) else 0) for i in range(count)]
    sbgp = full_box(b"sbgp", 0, 0, b"seig" + struct.pack(">I", len(runs)) + b"".join(struct.pack(">II", n, g) for n, g in runs))
    return [sgpd, sbgp]


def offset_of(root_bytes_list, target):
    """The byte offset of box `target` within the serialization of a list of boxes."""
    position = 0

    def walk(box, base):
        nonlocal position
        if box is target:
            return base
        body = base + 8 + len(box.prefix)
        for child in box.children or []:
            found = walk(child, body)
            if found is not None:
                return found
            body += len(child.serialize())
        return None

    for box in root_bytes_list:
        found = walk(box, position)
        if found is not None:
            return found
        position += len(box.serialize())
    raise LookupError("box not found")


def sample_table_offsets(stbl):
    stsz = stbl.find(b"stsz").payload
    fixed, count = struct.unpack(">II", stsz[4:12])
    sizes = [fixed] * count if fixed else list(struct.unpack(">%dI" % count, stsz[12:12 + 4 * count]))
    chunk_box = stbl.find(b"stco") or stbl.find(b"co64")
    wide = chunk_box.kind == b"co64"
    chunk_count = struct.unpack(">I", chunk_box.payload[4:8])[0]
    chunks = list(struct.unpack(">%d%s" % (chunk_count, "Q" if wide else "I"), chunk_box.payload[8:8 + chunk_count * (8 if wide else 4)]))
    stsc = stbl.find(b"stsc").payload
    runs = struct.unpack(">I", stsc[4:8])[0]
    entries = [struct.unpack(">III", stsc[8 + 12 * i:20 + 12 * i]) for i in range(runs)]
    offsets, sample, per_chunk = [], 0, []
    for r, (first, per, _) in enumerate(entries):
        last = entries[r + 1][0] - 1 if r + 1 < runs else chunk_count
        for chunk in range(first, last + 1):
            position = chunks[chunk - 1]
            taken = 0
            for _ in range(per):
                if sample >= count:
                    break
                offsets.append(position)
                position += sizes[sample]
                sample += 1
                taken += 1
            if taken:
                per_chunk.append(taken)
    return offsets, sizes, chunk_box, per_chunk


def shift_chunks(chunk_box, delta):
    wide = chunk_box.kind == b"co64"
    count = struct.unpack(">I", chunk_box.payload[4:8])[0]
    fmt = ">%d%s" % (count, "Q" if wide else "I")
    values = struct.unpack(fmt, chunk_box.payload[8:8 + count * (8 if wide else 4)])
    chunk_box.payload = chunk_box.payload[:8] + struct.pack(fmt, *[v + delta for v in values])


def audio_track(moov):
    for trak in moov.find_all(b"trak"):
        hdlr = trak.find(b"mdia").find(b"hdlr").payload
        if hdlr[8:12] == b"soun":
            return trak
    raise SystemExit("no audio track")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("input")
    parser.add_argument("output")
    parser.add_argument("--scheme", choices=["cenc", "cens", "cbc1", "cbcs"], required=True)
    parser.add_argument("--key", required=True)
    parser.add_argument("--kid", required=True)
    parser.add_argument("--iv-size", type=int, choices=[8, 16], default=8)
    parser.add_argument("--pattern", default="0:0")
    parser.add_argument("--constant-iv", default="0f0e0d0c0b0a09080706050403020100")
    parser.add_argument("--subsamples", action="store_true")
    parser.add_argument("--aux", choices=["senc", "saio", "split", "piff"], default="senc")
    parser.add_argument("--rotate")
    args = parser.parse_args()
    if args.rotate is not None:
        kid2, key2 = args.rotate.split(":")
        args.rotate = (bytes.fromhex(kid2), bytes.fromhex(key2))
    if args.scheme == "cbc1" and args.iv_size != 16:
        raise SystemExit("cbc1 uses 16-byte IVs")
    args.key, args.kid, args.constant_iv = bytes.fromhex(args.key), bytes.fromhex(args.kid), bytes.fromhex(args.constant_iv)
    args.pattern = tuple(int(x) for x in args.pattern.split(":"))

    data = bytearray(open(args.input, "rb").read())
    top = parse(data, 0, len(data))
    moov = next(b for b in top if b.kind == b"moov")
    trak = audio_track(moov)
    track_id = struct.unpack(">I", trak.find(b"tkhd").payload[12 if trak.find(b"tkhd").payload[0] == 0 else 20:][:4])[0]
    stbl = trak.find(b"mdia").find(b"minf").find(b"stbl")
    for entry in stbl.find(b"stsd").children:
        protect_entry(entry, args)

    index = 0
    patches = []  # (saio box, holder box, the moof the offsets are measured from or None, offsets of each group in the holder)
    offsets, sizes, chunk_box, per_chunk = sample_table_offsets(stbl)
    if offsets:
        infos = []
        for offset, size in zip(offsets, sizes):
            cipher, aux = encrypt_sample(data[offset:offset + size], index, args)
            data[offset:offset + size] = cipher
            infos.append(aux)
            index += 1
        boxes, patch, starts = aux_boxes(infos, per_chunk, args)
        stbl.children += boxes + group_boxes(0, len(infos), False, args)
        if patch:
            patches.append((patch[0], patch[1], None, starts))

    default_size = 0
    mvex = moov.find(b"mvex")
    if mvex:
        for trex in mvex.find_all(b"trex"):
            if struct.unpack(">I", trex.payload[4:8])[0] == track_id:
                default_size = struct.unpack(">I", trex.payload[16:20])[0]
    for moof in (b for b in top if b.kind == b"moof"):
        growth = 0
        for traf in moof.find_all(b"traf"):
            tfhd = traf.find(b"tfhd").payload
            flags = struct.unpack(">I", tfhd[:4])[0] & 0xFFFFFF
            if struct.unpack(">I", tfhd[4:8])[0] != track_id:
                continue
            if not flags & 0x020000 or flags & 0x01:
                raise SystemExit("only fragments with default-base-is-moof are supported")
            at, size_default = 8, default_size
            if flags & 0x02:
                at += 4
            if flags & 0x08:
                at += 4
            if flags & 0x10:
                size_default = struct.unpack(">I", tfhd[at:at + 4])[0]
            infos, per_run = [], []
            for trun in traf.find_all(b"trun"):
                p = trun.payload
                run_flags = struct.unpack(">I", p[:4])[0] & 0xFFFFFF
                count = struct.unpack(">I", p[4:8])[0]
                per_run.append(count)
                q = 8
                if not run_flags & 0x01:
                    raise SystemExit("only track runs with a data offset are supported")
                data_offset = struct.unpack(">i", p[q:q + 4])[0]
                q += 4 + (4 if run_flags & 0x04 else 0)
                position = moof.offset + data_offset
                for _ in range(count):
                    size = size_default
                    if run_flags & 0x100:
                        q += 4
                    if run_flags & 0x200:
                        size = struct.unpack(">I", p[q:q + 4])[0]
                        q += 4
                    q += (4 if run_flags & 0x400 else 0) + (4 if run_flags & 0x800 else 0)
                    cipher, aux = encrypt_sample(data[position:position + size], index, args)
                    data[position:position + size] = cipher
                    infos.append(aux)
                    position += size
                    index += 1
            boxes, patch, starts = aux_boxes(infos, per_run, args)
            before = len(traf.serialize())
            traf.children += boxes + group_boxes(index - len(infos), len(infos), True, args)
            growth += len(traf.serialize()) - before
            if patch:
                patches.append((patch[0], patch[1], moof, starts))
        # The track's data follows the moof box, which grew: every run's data offset (from the moof) moves by as much.
        for traf in moof.find_all(b"traf"):
            for trun in traf.find_all(b"trun"):
                p = bytearray(trun.payload)
                p[8:12] = struct.pack(">i", struct.unpack(">i", p[8:12])[0] + growth)
                trun.payload = bytes(p)
        moof.growth = growth

    # Rebuild the file: the boxes in order, the moov grown by the protection boxes (chunk offsets after it move with it); mfra (absolute
    # offsets) is dropped. The mdat bytes are the encrypted ones.
    out_boxes = [b for b in top if b.kind != b"mfra"]
    old_moov = moov.offset
    delta = len(moov.serialize()) - (next((b.offset for b in top if b.offset > old_moov), len(data)) - old_moov)
    if chunk_box is not None and offsets and any(b.kind == b"mdat" and b.offset > old_moov for b in top):
        shift_chunks(chunk_box, delta)

    # saio: in a sample table an absolute file offset; in a track fragment an offset from the moof box (default-base-is-moof).
    for saio, holder, moof, starts in patches:
        value = offset_of(out_boxes if moof is None else [moof], holder) + holder.data_skip
        saio.payload = saio.payload[:8] + b"".join(struct.pack(">I", value + start) for start in starts)

    with open(args.output, "wb") as out:
        for box in out_boxes:
            if box.children is None and box.kind != b"stsd":
                end = box.offset + 8 + len(box.payload)
                out.write(struct.pack(">I4s", 8 + len(box.payload), box.kind) + bytes(data[box.offset + 8:end]))
            else:
                out.write(box.serialize())
    return 0


if __name__ == "__main__":
    sys.exit(main())
