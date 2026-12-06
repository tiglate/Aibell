#!/usr/bin/env bash
# Regenerates tests/fixtures/aac-he-synthetic: the ADTS streams and their .fields.txt sidecars come from the C# generator
# (HeSyntheticFixtures.Writer_ExplicitGenerate); the .m4a files are ffmpeg stream copies of them, which gives MP4s whose
# AudioSpecificConfig is copied from ADTS (AOT 2 at the core rate): implicit SBR in MP4.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
AIBELL_WRITE_SYNTHETIC=1 dotnet test "$root/tests/Aibell.Audio.Aac.Tests" --filter "FullyQualifiedName~HeSyntheticFixtures.Writer_ExplicitGenerate"
cd "$here/aac-he-synthetic"
for name in implicit_24k_mono implicit_late_24k_mono; do
    ffmpeg -loglevel error -y -i "$name.aac" -c copy -map_metadata -1 -fflags +bitexact -flags:a +bitexact "$name.m4a"
done
