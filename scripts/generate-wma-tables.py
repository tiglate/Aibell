#!/usr/bin/env python3
"""Generates src/Aibell.Audio.Wma/WmaTables.g.cs from the numerical tables embedded in the "Windows Media Audio bitstream specification"
(first edition, revision 1, 2026-12-05), Annex A: the attachment WMA-Numerical-Tables.zip, extracted with
`pdfdetach -saveall` and unzipped. Only the WMA Standard (v1/v2) tables are used.

Every file is checked against the SHA-256 digest and row count of the attachment's table-index.tsv, and the A.2 consistency checks are
applied: each code is unique and prefix free, every spectral symbol from 2 on has a run and a magnitude, every short-block band row adds
up to its block size, and the Table 30 literals hold.

usage: generate-wma-tables.py <WMA-Numerical-Tables dir> <output dir>
"""
import hashlib
import os
import sys


def fail(message):
    sys.exit("generate-wma-tables: " + message)


def read(directory, name, index):
    path = os.path.join(directory, name)
    with open(path, "rb") as f:
        data = f.read()
    rows, digest = index[name]
    if hashlib.sha256(data).hexdigest() != digest:
        fail(f"{name}: SHA-256 differs from table-index.tsv")
    lines = data.decode("ascii").split("\n")
    if lines and lines[-1] == "":
        lines.pop()
    header = lines[0].split("\t")
    body = [line.split("\t") for line in lines[1:]]
    if len(body) != rows:
        fail(f"{name}: {len(body)} rows, table-index.tsv says {rows}")
    return header, body


def check_prefix_free(name, codes):
    if len(set(codes)) != len(codes):
        fail(f"{name}: duplicate code")
    ordered = sorted(codes)
    for a, b in zip(ordered, ordered[1:]):
        if b.startswith(a):
            fail(f"{name}: {a} is a prefix of {b}")
    for c in codes:
        if not c or any(ch not in "01" for ch in c) or len(c) > 32:
            fail(f"{name}: bad code {c!r}")


def as_int(code):
    return int(code, 2)


def main():
    if len(sys.argv) != 3:
        fail("usage: generate-wma-tables.py <WMA-Numerical-Tables dir> <output dir>")
    directory, out_dir = sys.argv[1], sys.argv[2]
    index = {}
    with open(os.path.join(directory, "table-index.tsv"), encoding="ascii") as f:
        for line in f.read().splitlines()[1:]:
            name, rows, digest = line.split("\t")
            index[name] = (int(rows), digest)

    spectral = []
    for t in range(6):
        name = f"STD-spectral-{t}.tsv"
        header, body = read(directory, name, index)
        if header != ["symbol", "bits", "run", "magnitude"]:
            fail(f"{name}: unexpected header {header}")
        codes, runs, mags = [], [], []
        for i, row in enumerate(body):
            symbol, bits, run, mag = row
            if int(symbol) != i:
                fail(f"{name}: symbols are not 0..n-1 in order")
            if i < 2:
                if run or mag:
                    fail(f"{name}: escape/end symbol {i} has a run or magnitude")
                runs.append(0)
                mags.append(0)
            else:
                if not run or not mag or int(mag) < 1 or int(run) < 0:
                    fail(f"{name}: symbol {i} lacks a run or magnitude")
                runs.append(int(run))
                mags.append(int(mag))
            codes.append(bits)
        check_prefix_free(name, codes)
        spectral.append((codes, runs, mags))
    # Table 30.
    c4 = spectral[4][0]
    if c4[0] != "111100000001" or c4[1] != "011110" or c4[2] != "00" or c4[3] != "100":
        fail("STD-spectral-4 disagrees with Table 30")
    if (spectral[4][1][2], spectral[4][2][2], spectral[4][1][3], spectral[4][2][3]) != (0, 1, 1, 1):
        fail("STD-spectral-4 runs/magnitudes disagree with Table 30")

    def delta_table(name, low, high):
        header, body = read(directory, name, index)
        if header != ["delta", "bits"]:
            fail(f"{name}: unexpected header {header}")
        deltas = [int(r[0]) for r in body]
        codes = [r[1] for r in body]
        check_prefix_free(name, codes)
        if low is not None and sorted(deltas) != list(range(low, high + 1)):
            fail(f"{name}: deltas are not {low}..{high}")
        if len(set(deltas)) != len(deltas):
            fail(f"{name}: duplicate delta")
        return codes, deltas

    exponent = delta_table("STD-exponent.tsv", -60, 60)
    noise = delta_table("STD-noise-gain.tsv", None, None)

    header, body = read(directory, "STD-frequencies.tsv", index)
    frequencies = [int(r[1]) for r in body]
    if [int(r[0]) for r in body] != list(range(len(body))) or frequencies != sorted(frequencies):
        fail("STD-frequencies: not ascending")

    header, body = read(directory, "STD-short-bands.tsv", index)
    short = {}
    for rate, size, band, width in body:
        key = (int(rate), int(size))
        widths = short.setdefault(key, [])
        if int(band) != len(widths):
            fail(f"STD-short-bands: band order at {key}")
        widths.append(int(width))
    for (rate, size), widths in short.items():
        if sum(widths) != size or any(w <= 0 for w in widths):
            fail(f"STD-short-bands: row {rate}/{size} does not add up to {size}")
    if sorted(short) != sorted((r, n) for r in (22050, 32000, 44100) for n in (128, 256, 512)):
        fail("STD-short-bands: unexpected rate classes or sizes")

    header, body = read(directory, "STD-LSP.tsv", index)
    lsp = [[] for _ in range(10)]
    for coordinate, i, value in body:
        c = int(coordinate)
        if int(i) != len(lsp[c]):
            fail("STD-LSP: index order")
        lsp[c].append(value)
    for c, values in enumerate(lsp):
        width = 3 if c in (0, 8, 9) else 4
        if len(values) != 1 << width:
            fail(f"STD-LSP: coordinate {c} has {len(values)} entries, not {1 << width}")

    def codes_line(codes):
        return "[" + ", ".join(str(as_int(c)) for c in codes) + "]"

    def lengths_line(codes):
        return "[" + ", ".join(str(len(c)) for c in codes) + "]"

    path = os.path.join(out_dir, "WmaTables.g.cs")
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("// <auto-generated> by scripts/generate-wma-tables.py from Annex A (WMA-Numerical-Tables.zip) of the \"Windows Media Audio bitstream "
                "specification\", first edition, revision 1. </auto-generated>\n")
        f.write("namespace Aibell.Audio.Wma;\n\ninternal static class WmaTables\n{\n")
        f.write("    /// <summary>STD-spectral-0..5: per symbol, the prefix code, its length, and the run and magnitude (symbol 0 escapes, 1 ends the block).</summary>\n")
        f.write("    public static readonly (uint[] Codes, byte[] Lengths, ushort[] Runs, ushort[] Magnitudes)[] Spectral =\n    [\n")
        for codes, runs, mags in spectral:
            f.write(f"        ({codes_line(codes)}, {lengths_line(codes)}, [{', '.join(map(str, runs))}], [{', '.join(map(str, mags))}]),\n")
        f.write("    ];\n\n")
        for title, (codes, deltas), what in (("Exponent", exponent, "STD-exponent: the signed differential exponent code"),
                                             ("NoiseGain", noise, "STD-noise-gain: the signed differential noise-band gain code")):
            f.write(f"    /// <summary>{what}, as (codes, lengths, deltas).</summary>\n")
            f.write(f"    public static readonly (uint[] Codes, byte[] Lengths, sbyte[] Deltas) {title} =\n")
            f.write(f"        ({codes_line(codes)}, {lengths_line(codes)}, [{', '.join(map(str, deltas))}]);\n\n")
        f.write("    /// <summary>STD-frequencies: the critical band edges in Hz.</summary>\n")
        f.write(f"    public static readonly int[] CriticalFrequencies = [{', '.join(map(str, frequencies))}];\n\n")
        f.write("    /// <summary>STD-short-bands: v2 exponent band widths by rate class and block size.</summary>\n")
        f.write("    public static readonly (int RateClass, int BlockSize, byte[] Widths)[] ShortBands =\n    [\n")
        for (rate, size) in sorted(short):
            f.write(f"        ({rate}, {size}, [{', '.join(map(str, short[(rate, size)]))}]),\n")
        f.write("    ];\n\n")
        f.write("    /// <summary>STD-LSP: the line spectral pair quantizer values l_j by coordinate j (0..9) and index.</summary>\n")
        f.write("    public static readonly double[][] Lsp =\n    [\n")
        for values in lsp:
            f.write(f"        [{', '.join(values)}],\n")
        f.write("    ];\n}\n")
    print("wrote", path)


if __name__ == "__main__":
    main()
