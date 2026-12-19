#!/usr/bin/env bash
# Regenerates tests/fixtures/caf: Core Audio Format files of every codec FFmpeg writes into CAF besides ALAC (FFmpeg is a development tool only;
# nothing of it is linked or shipped), encoded from synthetic signals made here.
# - Uncompressed PCM: the signal is the reference (<name>.pcm.gz, interleaved little-endian 32-bit integers holding the samples shifted up to
#   32 bits, channels in the order stored).
# - mu-law, A-law and IMA4: the same encoding is also written to AIFF-C (<name>.aifc), which the AIFF decoder must decode identically.
# - MPEG audio: the same frames are also written bare (<name>.mp2, <name>.mp3), which the MPEG audio decoder must decode identically.
# - FLAC and Opus: the frames are copied into CAF from a FLAC file and an Ogg Opus file (flac_stereo_44k.flac, opus_stereo_48k.opus), which
#   their decoders must decode identically. FFmpeg writes no magic cookie and a wrong frame count for FLAC in CAF; the script adds the cookie
#   (the 'dfLa' box of Xiph's "Encapsulation of FLAC in ISO Base Media File Format", from the FLAC file's STREAMINFO) and sets the frames per
#   packet and the packet table's frame counts. The Opus file keeps FFmpeg's layout: no cookie and no priming frames.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/caf"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$out"

python3 -I - "$work" <<'PY'
import math, struct, sys, gzip
work = sys.argv[1]
def lcg(seed):
    state = seed
    while True:
        state = (state * 6364136223846793005 + 1442695040888963407) & 0xFFFFFFFFFFFFFFFF
        yield (state >> 33) & 0x7FFFFFFF
def make(name, rate, channels, bits, seconds):
    n = int(rate * seconds)
    noise = lcg(len(name) * 7919 + channels)
    peak = (1 << (bits - 1)) - 1
    with open(f"{work}/{name}.s32", "wb") as f, gzip.GzipFile(f"{work}/{name}.pcm.gz", "wb", mtime=0) as g:
        for i in range(n):
            for c in range(channels):
                t = i / rate
                v = 0.45 * math.sin(2 * math.pi * (220 * (c + 1)) * t) + 0.2 * math.sin(2 * math.pi * 3000.0 * t + c) + 0.05 * ((next(noise) / 0x7FFFFFFF) * 2 - 1)
                s = max(-peak - 1, min(peak, int(round(v * peak))))
                b = struct.pack("<i", s << (32 - bits))
                f.write(b)
                g.write(b)
make("s16_stereo_44k", 44100, 2, 16, 0.4)
make("s24_6ch_48k", 48000, 6, 24, 0.2)
make("s32_stereo_48k", 48000, 2, 32, 0.2)
make("f_stereo_44k", 44100, 2, 24, 0.2)
PY

enc() { # source rate channels output [ffmpeg output args...]
    local src=$1 rate=$2 ch=$3 dest=$4; shift 4
    ffmpeg -hide_banner -loglevel error -y -f s32le -ar "$rate" -ac "$ch" -i "$work/$src.s32" "$@" "$out/$dest"
}

enc s16_stereo_44k 44100 2 s16be_stereo_44k.caf -c:a pcm_s16be
enc s16_stereo_44k 44100 2 s16le_stereo_44k.caf -c:a pcm_s16le
enc s24_6ch_48k 48000 6 s24le_6ch_48k.caf -c:a pcm_s24le -channel_layout 5.1
enc s32_stereo_48k 48000 2 s32be_stereo_48k.caf -c:a pcm_s32be
enc f_stereo_44k 44100 2 f32le_stereo_44k.caf -c:a pcm_f32le
enc f_stereo_44k 44100 2 f64be_stereo_44k.caf -c:a pcm_f64be
for codec in pcm_mulaw:ulaw pcm_alaw:alaw adpcm_ima_qt:ima4; do
    enc s16_stereo_44k 44100 2 "${codec#*:}_stereo_44k.caf" -c:a "${codec%%:*}"
    enc s16_stereo_44k 44100 2 "${codec#*:}_stereo_44k.aifc" -c:a "${codec%%:*}" -f aiff
done
enc s16_stereo_44k 44100 2 mp2_stereo_44k.caf -c:a mp2 -b:a 192k
ffmpeg -hide_banner -loglevel error -y -i "$out/mp2_stereo_44k.caf" -c copy -f mp2 "$out/mp2_stereo_44k.mp2"
enc s16_stereo_44k 44100 2 mp3_stereo_44k.caf -c:a libmp3lame -b:a 128k
ffmpeg -hide_banner -loglevel error -y -i "$out/mp3_stereo_44k.caf" -c copy -write_xing 0 -id3v2_version 0 -f mp3 "$out/mp3_stereo_44k.mp3"

for name in s16_stereo_44k s24_6ch_48k s32_stereo_48k f_stereo_44k; do cp "$work/$name.pcm.gz" "$out/"; done

enc s16_stereo_44k 44100 2 flac_stereo_44k.flac -c:a flac -frame_size 4096
ffmpeg -hide_banner -loglevel error -y -i "$out/flac_stereo_44k.flac" -c copy "$work/flac.caf"
enc s16_stereo_44k 44100 2 opus_stereo_48k.opus -c:a libopus -b:a 96k -ar 48000
ffmpeg -hide_banner -loglevel error -y -i "$out/opus_stereo_48k.opus" -c copy "$out/opus_stereo_48k.caf"

python3 -I - "$out/flac_stereo_44k.flac" "$work/flac.caf" "$out/flac_stereo_44k.caf" <<'PY'
import struct, sys
flac, caf, dest = (open(sys.argv[1], "rb").read(), open(sys.argv[2], "rb").read(), sys.argv[3])
assert flac[:4] == b"fLaC" and flac[4] & 0x7F == 0
streaminfo = flac[8:42]
block = streaminfo[2:4]                      # the maximum block size, which every frame but the last has (fixed blocksize)
total = int.from_bytes(streaminfo[13:18], "big") & 0xFFFFFFFFF
dfla = struct.pack(">I", 0) + bytes([0x80, 0, 0, 34]) + streaminfo   # version and flags, then STREAMINFO marked as the last block
cookie = struct.pack(">I", 8 + len(dfla)) + b"dfLa" + dfla
out = bytearray(caf[:8])
p = 8
while p < len(caf):
    kind, size = caf[p:p + 4], struct.unpack(">q", caf[p + 4:p + 12])[0]
    body = bytearray(caf[p + 12:p + 12 + size])
    if kind == b"desc":
        body[20:24] = b"\0\0" + block
    if kind == b"pakt":
        packets = struct.unpack(">q", body[:8])[0]
        frames = int.from_bytes(block, "big")
        body[8:24] = struct.pack(">qii", total, 0, packets * frames - total)
    out += kind + struct.pack(">q", len(body)) + body
    if kind == b"desc":
        out += b"kuki" + struct.pack(">q", len(cookie)) + cookie
    p += 12 + size
open(dest, "wb").write(out)
PY
