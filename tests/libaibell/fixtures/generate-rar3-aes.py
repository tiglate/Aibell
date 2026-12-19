#!/usr/bin/env python3
"""Writes the RAR 3.x AES fixtures in rar3-aes/: archives in the RAR 1.5-4.x format whose files are encrypted with AES-128, for the cases
RAR 7 can no longer write and the RAR 6 fixtures (rar/r4_encrypted.rar) leave out.

- long.rar: stored files encrypted with long passwords, one per file, whose UTF-16 form and salt fill whole SHA-1 blocks, so that RAR's
  key derivation changes its own input as it goes (see below). The passwords are in PASSWORDS.
- headers.rar: encrypted headers (rar -hp), every header after the archive header with a salt of its own, and files encrypted with the
  same password ("headers").

The key derivation hashes, 2^18 times, the UTF-16LE password and salt followed by a 24-bit counter, with RAR's SHA-1: a whole 64-byte
block that it hashes straight from the input of an update (not through its partial-block buffer) gets message schedule words 64-79
written back over it, little-endian, and later rounds hash the changed input. UnRAR extracts both archives
(`unrar t -p<password> tests/fixtures/rar3-aes/long.rar` for each password, `unrar t -pheaders tests/fixtures/rar3-aes/headers.rar`):
since it checks each file's CRC, a key derivation that read the format differently would be rejected. AES itself is done by openssl.

    python3 -I tests/fixtures/generate-rar3-aes.py
"""

import os
import struct
import subprocess
import zlib

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "rar3-aes")

PASSWORDS = {
    "first.txt": "a password of thirty characters",
    "second.txt": "a much longer password, with accents (é, ü) and seventy-five characters in all",
}


def rol(x, n):
    return ((x << n) | (x >> (32 - n))) & 0xFFFFFFFF


class Sha1:
    def __init__(self):
        self.h = [0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476, 0xC3D2E1F0]
        self.buffer = bytearray()
        self.length = 0

    def copy(self):
        c = Sha1()
        c.h, c.buffer, c.length = list(self.h), bytearray(self.buffer), self.length
        return c

    def compress(self, block):
        w = list(struct.unpack(">16I", bytes(block)))
        for t in range(16, 80):
            w.append(rol(w[t - 3] ^ w[t - 8] ^ w[t - 14] ^ w[t - 16], 1))
        a, b, c, d, e = self.h
        for t in range(80):
            if t < 20:
                f, k = (b & c) | (~b & d), 0x5A827999
            elif t < 40:
                f, k = b ^ c ^ d, 0x6ED9EBA1
            elif t < 60:
                f, k = (b & c) | (b & d) | (c & d), 0x8F1BBCDC
            else:
                f, k = b ^ c ^ d, 0xCA62C1D6
            a, b, c, d, e = (rol(a, 5) + f + e + k + w[t]) & 0xFFFFFFFF, a, rol(b, 30), c, d
        self.h = [(x + y) & 0xFFFFFFFF for x, y in zip(self.h, (a, b, c, d, e))]
        return w

    def update(self, data, mutate):
        """Hashes data (a bytearray when mutate is set, which is changed as RAR changes it)."""
        self.length += len(data)
        i = 0
        if len(self.buffer) + len(data) >= 64:
            i = 64 - len(self.buffer)
            self.buffer += data[:i]
            self.compress(self.buffer)
            self.buffer = bytearray()
            while i + 64 <= len(data):
                w = self.compress(data[i:i + 64])
                if mutate:
                    data[i:i + 64] = struct.pack("<16I", *w[64:80])
                i += 64
        self.buffer += data[i:]

    def digest(self):
        c = self.copy()
        bits = c.length * 8
        c.update(bytearray(b"\x80" + b"\x00" * ((55 - c.length) % 64) + struct.pack(">Q", bits)), False)
        return struct.pack(">5I", *c.h)


def derive(password, salt):
    data = bytearray(password.encode("utf-16-le") + salt)
    sha = Sha1()
    iv = bytearray(16)
    rounds = 1 << 18
    for i in range(rounds):
        sha.update(data, True)
        sha.update(bytearray(struct.pack("<I", i)[:3]), False)
        if i % (rounds // 16) == 0:
            iv[i // (rounds // 16)] = sha.digest()[19]
    digest = sha.digest()
    key = b"".join(digest[w * 4:w * 4 + 4][::-1] for w in range(4))
    return key, bytes(iv)


def aes(data, key, iv):
    data += bytes(-len(data) % 16)
    return subprocess.run(["openssl", "enc", "-aes-128-cbc", "-nopad", "-K", key.hex(), "-iv", iv.hex()],
                          input=data, capture_output=True, check=True).stdout


def header(kind, flags, body):
    size = 7 + len(body)
    head = struct.pack("<BHH", kind, flags, size) + body
    return struct.pack("<H", zlib.crc32(head) & 0xFFFF) + head


def file_block(name, plain, password, salt):
    """A stored file header and its data, encrypted with the password and salt."""
    key, iv = derive(password, salt)
    packed = aes(plain, key, iv)
    body = struct.pack("<IIBIIBBHI", len(packed), len(plain), 3, zlib.crc32(plain), 0x58210000, 29, 0x30, len(name), 0o100644)
    body += name.encode() + salt
    return header(0x74, 0x8000 | 0x04 | 0x400, body), packed


SIGNATURE = b"Rar!\x1a\x07\x00"

# The files of both archives, named apart from the passwords.
SOURCES = ["first.txt", "second.txt", "one.txt", "two.txt"]


def contents(name):
    return "".join(f"{name}: line {i} of a file that only its password opens.\n" for i in range(12)).encode()


def long_archive():
    out = bytearray(SIGNATURE + header(0x73, 0, bytes(6)))
    for index, (name, password) in enumerate(PASSWORDS.items()):
        head, packed = file_block(name, contents(name), password, bytes(range(index * 8, index * 8 + 8)))
        out += head + packed
    out += header(0x7B, 0x4000, b"")
    return bytes(out)


def encrypted_headers_archive():
    """Every header after the archive header: a salt, then the header encrypted with the key and IV that salt gives."""
    password = "headers"
    out = bytearray(SIGNATURE + header(0x73, 0x80, bytes(6)))
    blocks = []
    for index, name in enumerate(("one.txt", "two.txt")):
        blocks.append(file_block(name, contents(name), password, bytes([0xA0 + index] * 8)))
    blocks.append((header(0x7B, 0x4000, b""), b""))
    for index, (head, packed) in enumerate(blocks):
        salt = bytes([0x10 + index]) * 8
        key, iv = derive(password, salt)
        out += salt + aes(head, key, iv) + packed
    return bytes(out)


def main():
    os.makedirs(os.path.join(OUT, "source"), exist_ok=True)
    for name in SOURCES:
        with open(os.path.join(OUT, "source", name), "wb") as f:
            f.write(contents(name))
    with open(os.path.join(OUT, "long.rar"), "wb") as f:
        f.write(long_archive())
    with open(os.path.join(OUT, "headers.rar"), "wb") as f:
        f.write(encrypted_headers_archive())
    print("wrote long.rar, headers.rar, source")


if __name__ == "__main__":
    main()
