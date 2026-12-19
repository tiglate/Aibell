#!/usr/bin/env bash
# Regenerates tests/fixtures/rar5-links: RAR 5 archives whose entries are links and copies rather than files, made by the RAR command-line
# tool (RAR 5.0 or later; a development tool only) from a few synthetic files made here. links.rar holds a Unix symbolic link to a file, one
# to a directory and one that points nowhere (-ol), a hard link (-oh) and two copies of an identical file stored once (-oi); links_solid.rar
# holds the same in a solid archive. The files in rar5-links/source are the reference: an entry that refers to a file must extract to it.
#   tests/fixtures/generate-rar5-links.sh
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/rar5-links"
rar="${RAR:-rar}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
rm -rf "$out"
mkdir -p "$out/source" "$work/tree/dir"

cd "$work/tree"
python3 -I - <<'PY'
text = "".join(f"Line {i} of a file that is stored once and copied twice.\n" for i in range(200))
open("original.txt", "w").write(text)
open("copy1.txt", "w").write(text)
open("copy2.txt", "w").write(text)
open("dir/inner.txt", "w").write("A file inside a directory.\n" * 20)
open("target.txt", "w").write("The file the links point to.\n" * 30)
PY
ln -s target.txt symlink.txt
ln -s dir dirlink
ln -s missing/nowhere.txt dangling
ln target.txt hardlink.txt
touch -d 2024-01-01T00:00:00 original.txt copy1.txt copy2.txt dir/inner.txt target.txt dir
touch -h -d 2024-01-01T00:00:00 symlink.txt dirlink dangling

# The order is fixed so that each copy and hard link comes after the file it refers to.
files=(target.txt original.txt copy1.txt copy2.txt hardlink.txt symlink.txt dirlink dangling dir/inner.txt)
"$rar" a -idq -ma5 -m3 -ol -oh -oi1:1 -ts- "$out/links.rar" "${files[@]}" > /dev/null
"$rar" a -idq -ma5 -m3 -s -ol -oh -oi1:1 -ts- "$out/links_solid.rar" "${files[@]}" > /dev/null
cp original.txt target.txt "$out/source/"
cp dir/inner.txt "$out/source/"
