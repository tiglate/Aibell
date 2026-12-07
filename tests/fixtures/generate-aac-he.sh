#!/usr/bin/env bash
# Generates tests/fixtures/aac-he: short HE-AAC (SBR) and HE-AAC v2 (SBR + PS) ADTS streams encoded by fdkaac, for the SBR parser
# closure tests (docs/he-aac-sbr-plan.md §6.2, route 2). fdkaac and libfdk-aac are development tools only: nothing from them is linked or
# redistributed except these encoded test signals, which contain no third-party recording.
#
# Ubuntu's libfdk-aac has HE removed, so point AIBELL_FDK_LIB at the lib/ of a local upstream fdk-aac build (-DBUILD_SHARED_LIBS=ON).
# The HF oracle gates (S5) decode these with ffmpeg as a black box at test time; no reference PCM is stored.
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$root/aac-he"
: "${AIBELL_FDK_LIB:?set AIBELL_FDK_LIB to the lib/ directory of an upstream fdk-aac build}"
command -v ffmpeg >/dev/null || { echo "ffmpeg is required to make the source signals." >&2; exit 1; }
command -v fdkaac >/dev/null || { echo "fdkaac is required to encode HE-AAC fixtures." >&2; exit 1; }
rm -rf "$out"
mkdir -p "$out"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

clicks="aevalsrc=if(lt(mod(t\,0.25)\,0.01)\,sin(2*PI*3000*t)*0.9\,0)+0.02*sin(2*PI*440*t)|if(lt(mod(t+0.1\,0.3)\,0.008)\,sin(2*PI*5000*t)*0.9\,0)"
noise="anoisesrc=c=pink:a=0.3:seed=7,aformat=channel_layouts=stereo"
sweep="aevalsrc=0.4*sin(2*PI*(200+3000*t)*t)|0.4*sin(2*PI*(200+3000*t)*t+0.01)"
tone="sine=f=1000"
# Panned, partly correlated stereo: fdkaac sends IID and ICC (with coarse/fine mode switches) for this, unlike the decorrelated noise.
pan="aevalsrc=exprs='0.5*sin(2*PI*440*t)+0.3*sin(2*PI*2500*t)*(0.5+0.5*sin(2*PI*0.7*t))+0.05*(random(0)-0.5)|0.2*sin(2*PI*440*t+0.8)+0.3*sin(2*PI*2500*t)*(0.5-0.5*sin(2*PI*0.7*t))+0.05*(random(1)-0.5)'"

# name input-rate channels profile bitrate source
make() {
    local name="$1" rate="$2" channels="$3" profile="$4" bitrate="$5" source="$6"
    ffmpeg -hide_banner -loglevel error -y -f lavfi -i "$source" -t 2 -ar "$rate" -ac "$channels" -c:a pcm_s16le "$work/$name.wav"
    LD_LIBRARY_PATH="$AIBELL_FDK_LIB" fdkaac -S -p "$profile" -f 2 -b "$bitrate" -o "$out/$name.aac" "$work/$name.wav"
}

make clicks_44k_stereo_coupled 44100 2 5 24 "$clicks:s=44100"
make clicks_44k_mono 44100 1 5 32 "$clicks:s=44100"
make noise_44k_stereo 44100 2 5 64 "$noise:r=44100"
make noise_44k_ps 44100 2 29 32 "$noise:r=44100"
make pan_44k_ps 44100 2 29 32 "$pan:s=44100"
make noise_44k_mono 44100 1 5 32 "$noise:r=44100"
make sweep_48k_stereo 48000 2 5 48 "$sweep:s=48000"
make tone_32k_mono 32000 1 5 24 "$tone:r=32000,volume=0.5"
make sweep_48k_mono 48000 1 5 32 "$sweep:s=48000"

# Equal-rate (downsampled) SBR (S9): MP4 with an extension rate equal to the core rate (`-s 1`).
make_downsampled() {
    local name="$1" rate="$2" channels="$3" bitrate="$4" source="$5"
    ffmpeg -hide_banner -loglevel error -y -f lavfi -i "$source" -t 2 -ar "$rate" -ac "$channels" -c:a pcm_s16le "$work/$name.wav"
    LD_LIBRARY_PATH="$AIBELL_FDK_LIB" fdkaac -S -p 5 -s 1 -b "$bitrate" -o "$out/$name.m4a" "$work/$name.wav"
}

make_downsampled noise_44k_mono_downsampled 44100 1 48 "$noise:r=44100"
make_downsampled clicks_48k_stereo_downsampled 48000 2 64 "$clicks:s=48000"
