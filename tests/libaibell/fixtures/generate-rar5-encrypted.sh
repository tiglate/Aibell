#!/usr/bin/env bash
# Regenerates tests/fixtures/rar5-encrypted: RAR 5 archives encrypted with the password "secret", made by the RAR command-line tool (RAR
# 5.0 or later; a development tool only) from synthetic files made here (rar5-encrypted/source): stored files, whose data is padded to
# whole AES blocks (stored.rar), a solid archive (solid.rar), a stored volume set with encrypted headers whose large file is cut across
# four volumes (volumes.partN.rar), and BLAKE2sp checksums instead of CRC-32, keyed with the password (blake2.rar) and, for comparison,
# without encryption (blake2_plain.rar).
#   tests/fixtures/generate-rar5-encrypted.sh
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/rar5-encrypted"
rar="${RAR:-rar}"
rm -rf "$out"
mkdir -p "$out/source"

cd "$out/source"
python3 -I - <<'PY'
def lcg(seed):
    state = seed
    while True:
        state = (state * 6364136223846793005 + 1442695040888963407) & 0xFFFFFFFFFFFFFFFF
        yield (state >> 33) & 0x7FFFFFFF

open("short.txt", "w").write("Thirty-one bytes of plain text.")
open("block.txt", "w").write("Exactly two AES blocks of text!\n")
rng = lcg(7)
words = "alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu".split()
open("words.txt", "w").write(" ".join(words[next(rng) % len(words)] for _ in range(4000)) + "\n")
noise = bytearray()
while len(noise) < 70000:
    if next(rng) % 4:
        noise += bytes(next(rng) & 0xFF for _ in range(64))
    else:
        noise += bytes([next(rng) & 0xFF]) * 300
open("large.bin", "wb").write(bytes(noise[:70000]))
PY
touch -d 2024-01-01T00:00:00 short.txt block.txt words.txt large.bin

files=(short.txt block.txt words.txt large.bin)
"$rar" a -idq -ma5 -m0 -psecret -ts- "$out/stored.rar" short.txt block.txt > /dev/null
"$rar" a -idq -ma5 -m3 -s -psecret -ts- "$out/solid.rar" "${files[@]}" > /dev/null
"$rar" a -idq -ma5 -m0 -hpsecret -v20k -ts- "$out/volumes.rar" "${files[@]}" > /dev/null
"$rar" a -idq -ma5 -m3 -htb -psecret -ts- "$out/blake2.rar" "${files[@]}" > /dev/null
"$rar" a -idq -ma5 -m3 -htb -ts- "$out/blake2_plain.rar" "${files[@]}" > /dev/null
