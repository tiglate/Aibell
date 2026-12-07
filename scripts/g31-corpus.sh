#!/usr/bin/env bash
# G31 corpus measurement (docs/he-aac-sbr-plan.md §5 S8, Review G31): encodes a throwaway corpus of fdkaac HE-AAC ADTS streams at several
# rates, bitrates and channel counts, then runs the env-gated G31CorpusTests over it, which prints how often SBR headers come with
# frequency-coded rows, how long HF takes to return after an arbitrary cut under P28, and the related transitions. Nothing it writes is
# committed: the corpus goes to a temporary directory (or $1). fdkaac and libfdk-aac are development tools only.
#
# Ubuntu's libfdk-aac has HE removed, so point AIBELL_FDK_LIB at the lib/ of a local upstream fdk-aac build (-DBUILD_SHARED_LIBS=ON).
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
: "${AIBELL_FDK_LIB:?set AIBELL_FDK_LIB to the lib/ directory of an upstream fdk-aac build}"
command -v ffmpeg >/dev/null || { echo "ffmpeg is required to make the source signals." >&2; exit 1; }
command -v fdkaac >/dev/null || { echo "fdkaac is required to encode HE-AAC." >&2; exit 1; }
out="${1:-$(mktemp -d)}"
mkdir -p "$out"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

declare -A sources=(
    [noise]="anoisesrc=c=pink:a=0.3:seed=7"
    [sweep]="aevalsrc=0.4*sin(2*PI*(200+800*t)*t)"
    [clicks]="aevalsrc=if(lt(mod(t\,0.25)\,0.01)\,sin(2*PI*3000*t)*0.9\,0)+0.02*sin(2*PI*440*t)"
    [music]="aevalsrc=0.2*sin(2*PI*220*t)*(1+sin(2*PI*0.5*t))+0.1*sin(2*PI*1760*t)*lt(mod(t\,1)\,0.5)+0.05*random(0)"
)
for signal in "${!sources[@]}"; do
    for rate in 32000 44100 48000; do
        for channels in 1 2; do
            wav="$work/${signal}_${rate}_${channels}.wav"
            ffmpeg -hide_banner -loglevel error -y -f lavfi -i "${sources[$signal]}" -t 10 -ar "$rate" -ac "$channels" -c:a pcm_s16le "$wav"
            for bitrate in 24 32 48 64; do
                LD_LIBRARY_PATH="$AIBELL_FDK_LIB" fdkaac -S -p 5 -f 2 -b "$bitrate" -o "$out/${signal}_${rate}_${channels}ch_${bitrate}k.aac" "$wav"
            done
        done
    done
done
echo "Corpus: $(ls "$out" | wc -l) streams in $out"
AIBELL_G31_CORPUS="$out" dotnet test "$root/tests/Aibell.Audio.Aac.Tests" --filter "FullyQualifiedName~G31CorpusTests" \
    --logger "console;verbosity=detailed" | grep -E '^G31' || true
