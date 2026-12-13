#!/usr/bin/env bash
# AAC with a program_config_element instead of a channel configuration (FFmpeg's -aac_pce): ADTS with channel configuration 0 and the PCE in its
# first frame, MP4 and Matroska with the PCE in the AudioSpecificConfig. Input channel i (in FFmpeg's order for the layout) is a sine of
# 300 * (i + 1) Hz, so the tests can tell which speaker each output channel carries. The 5.1 ADTS file also gets FFmpeg's decode (s16le) as reference.
# config_40 is 4.0 without -aac_pce: FFmpeg writes channel configuration 4 (centre, front pair, back centre) for it.
set -euo pipefail
command -v ffmpeg >/dev/null || { echo "ffmpeg is required to generate AAC fixtures." >&2; exit 1; }
out="$(cd "$(dirname "$0")" && pwd)/aac-pce"
mkdir -p "$out"

encode() {
    local layout="$1" name="$2" channels="$3" pce="${4:-1}"
    local inputs=() merge=""
    for ((i = 0; i < channels; i++)); do
        inputs+=(-f lavfi -i "sine=frequency=$((300 * (i + 1))):sample_rate=48000:duration=0.5")
        merge+="[$i:a]"
    done
    ffmpeg -hide_banner -loglevel error -y "${inputs[@]}" -filter_complex "${merge}amerge=inputs=$channels,channelmap=channel_layout=$layout" \
        -c:a aac -b:a 384k -aac_pce "$pce" -f adts "$out/$name.aac"
    ffmpeg -hide_banner -loglevel error -y -i "$out/$name.aac" -c:a copy -map_metadata -1 -fflags +bitexact "$out/$name.m4a"
    ffmpeg -hide_banner -loglevel error -y -i "$out/$name.aac" -c:a copy -map_metadata -1 -fflags +bitexact "$out/$name.mka"
}

encode "5.1" surround_51 6
encode "7.1" surround_71 8
encode "6.0(front)" front_60 6
encode "quad(side)" quad_side 4
encode "4.0" config_40 4 0
ffmpeg -hide_banner -loglevel error -y -i "$out/surround_51.aac" -f s16le -acodec pcm_s16le - | gzip -9n > "$out/surround_51.pcm.gz"
