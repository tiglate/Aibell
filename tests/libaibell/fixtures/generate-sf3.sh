#!/usr/bin/env bash
# Regenerates tests/fixtures/sf3: Ogg Vorbis streams encoded by FFmpeg (a development tool only; nothing of it is linked or shipped) for the tests that
# build SoundFont 3 banks around them. The tests decode the same streams with the managed Vorbis decoder for their references.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/sf3"
mkdir -p "$out"
# (FFmpeg's sine source is fixed at 1/8 of full scale, so the tones are written out with aevalsrc.)
# 441 Hz at 44.1 kHz: exactly 100 samples a cycle, so loops can sit on whole cycles.
ffmpeg -hide_banner -loglevel error -y -f lavfi -i "aevalsrc=0.8*sin(2*PI*441*t):s=44100:d=0.5" -ac 1 -c:a libvorbis -q:a 6 -fflags +bitexact -map_metadata -1 "$out/sine441_mono.ogg"
# 882 Hz at 22.05 kHz: 25 samples a cycle.
ffmpeg -hide_banner -loglevel error -y -f lavfi -i "aevalsrc=0.6*sin(2*PI*882*t):s=22050:d=0.5" -ac 1 -c:a libvorbis -q:a 4 -fflags +bitexact -map_metadata -1 "$out/sine882_mono_22k.ogg"
# Not usable in a SoundFont 3: compressed samples must be mono.
ffmpeg -hide_banner -loglevel error -y -f lavfi -i "aevalsrc=0.8*sin(2*PI*441*t)|0.8*sin(2*PI*441*t):s=44100:d=0.2" -ac 2 -c:a libvorbis -q:a 3 -fflags +bitexact -map_metadata -1 "$out/sine441_stereo.ogg"
echo "Generated SoundFont 3 fixtures in $out"
