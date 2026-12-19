#!/usr/bin/env bash
# Regenerates tests/fixtures/latm: existing ADTS fixtures remuxed unchanged by FFmpeg (a development tool only; nothing of it is linked or
# shipped) into LOAS/LATM (ISO/IEC 14496-3 subclause 1.7). The access units are the ADTS files' own, so LoasAacDecoder must give exactly what
# AdtsAacDecoder gives for the source.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/latm"
mkdir -p "$out"
command -v ffmpeg >/dev/null || { echo "ffmpeg is required to generate these fixtures." >&2; exit 1; }

latm() { # source name [ffmpeg options...]
    local source="$1" name="$2"
    shift 2
    ffmpeg -hide_banner -loglevel error -y -i "$here/$source" -c copy -f latm "$@" "$out/$name.latm"
}

# AAC-LC; FFmpeg repeats the StreamMuxConfig every 20 frames by default, the other elements reuse it (useSameStreamMux).
latm aac/ms_22k_stereo.aac ms_22k_stereo
# The same with the StreamMuxConfig in every element.
latm aac/ms_22k_stereo.aac ms_22k_stereo_smc1 -smc-interval 1
# HE-AAC v2 (SBR and parametric stereo, signalled implicitly as in the ADTS source).
latm aac-he/noise_44k_ps.aac noise_44k_ps
# Channel configuration 0: the AudioSpecificConfig carries a program config element (4.0).
latm aac-pce/config_40.aac config_40
ls -l "$out"
