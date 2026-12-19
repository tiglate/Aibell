#!/usr/bin/env bash
# Regenerates tests/fixtures/wma: short WMA Standard files encoded by FFmpeg (a development tool only; nothing of it is linked or shipped) from
# a synthetic signal (two tones and pink noise), with FFmpeg's own decode of each as the black-box reference (<name>.s16.gz, interleaved
# little-endian 16-bit samples). FFmpeg's encoder writes fixed-size blocks without the bit reservoir (option word 0x0001); the 32 kbit/s
# stereo and the low-rate mono files have noise mode on (no band is substituted). The managed decoder is float, so the tests allow a rounding step.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/wma"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$out"

src() { # name rate channels seconds
    ffmpeg -hide_banner -loglevel error -y -f lavfi -i "sine=frequency=330:sample_rate=$2:duration=$4" \
        -f lavfi -i "anoisesrc=r=$2:d=$4:a=0.15:seed=3:c=pink" -f lavfi -i "sine=frequency=2500:sample_rate=$2:duration=$4" \
        -filter_complex "[0][1][2]amix=inputs=3:normalize=0,aformat=channel_layouts=stereo,pan=stereo|c0=c0|c1=0.6*c0+0.4*c1" -ac "$3" "$work/$1.wav"
}
enc() { # source codec bitrate name
    ffmpeg -hide_banner -loglevel error -y -i "$work/$1.wav" -c:a "$2" -b:a "$3" -map_metadata -1 -fflags +bitexact -flags +bitexact "$out/$4.wma"
    ffmpeg -hide_banner -loglevel error -y -i "$out/$4.wma" -f s16le -c:a pcm_s16le - | gzip -n -9 > "$out/$4.s16.gz"
}

src s44 44100 2 0.5
src m22 22050 1 0.6
src m32 32000 1 0.6
src m16 16000 1 0.6
enc s44 wmav2 128k v2_stereo_44k_128
enc s44 wmav2 32k v2_stereo_44k_32_noise
enc s44 wmav1 64k v1_stereo_44k_64
enc m22 wmav2 32k v2_mono_22k_32
enc m32 wmav1 48k v1_mono_32k_48_noise
enc m16 wmav2 24k v2_mono_16k_24_noise

# Tags in the Content Description and Extended Content Description objects, as FFmpeg's ASF muxer writes them.
ffmpeg -hide_banner -loglevel error -y -i "$work/s44.wav" -c:a wmav2 -b:a 64k -metadata title="Fixture Tone" -metadata artist="Aibell" \
    -metadata album="Fixtures" -metadata album_artist="Aibell Tests" -metadata composer="Generator" -metadata genre="Electronic" \
    -metadata track="3/12" -metadata disc="1/2" -metadata date="2024" -metadata comment="Synthetic" -metadata copyright="CC0" \
    -metadata REPLAYGAIN_TRACK_GAIN="-6.50 dB" -metadata REPLAYGAIN_TRACK_PEAK="0.5" -fflags +bitexact -flags +bitexact "$out/tags.wma"

# Two chapters, which FFmpeg's ASF muxer writes as a Marker Object ("Intro" at 0 ms, "Verse" at 300 ms).
chapters="$work/chapters.txt"
printf ';FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=300\ntitle=Intro\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=300\nEND=500\ntitle=Verse\n' > "$chapters"
ffmpeg -hide_banner -loglevel error -y -i "$work/s44.wav" -i "$chapters" -map 0:a -map_metadata 1 -map_chapters 1 -c:a wmav2 -b:a 64k \
    -fflags +bitexact -flags +bitexact "$out/markers.wma"

# Crafted streams for branches FFmpeg's encoder never writes (v1 without noise mode and a non-flat envelope; variable blocks without the
# reservoir), written by the test project from fixed seeds and decoded by FFmpeg the same way.
AIBELL_WMA_CRAFT_DIR="$work/crafted" dotnet test "$here/../Aibell.Audio.Wma.Tests" --filter "FullyQualifiedName~CraftedStreams.WriteFixtures" >/dev/null
for f in "$work"/crafted/*.wma; do
    name="$(basename "$f" .wma)"
    cp "$f" "$out/$name.wma"
    ffmpeg -hide_banner -loglevel error -y -i "$out/$name.wma" -f s16le -c:a pcm_s16le - | gzip -n -9 > "$out/$name.s16.gz"
done
echo "Generated WMA fixtures in $out"
