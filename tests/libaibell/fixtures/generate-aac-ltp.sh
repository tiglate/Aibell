#!/usr/bin/env bash
# Regenerates tests/fixtures/aac-ltp: AAC LTP streams (object type 4) written by the C# generator (LtpTests.Writer_ExplicitGenerate), since
# FFmpeg's encoder writes no LTP data. Their references are FFmpeg's decodes (a black box). faad2 (GStreamer's faad element) was compared
# too: it matches FFmpeg until the first block that uses LTP, then departs by 45 to 60 dB, so it is not used as a reference. ltp_stereo is
# also remuxed to MP4 (AudioSpecificConfig with object type 4).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
AIBELL_WRITE_SYNTHETIC=1 dotnet test "$root/tests/Aibell.Audio.Aac.Tests" --filter "FullyQualifiedName~LtpTests.Writer_ExplicitGenerate"
cd "$here/aac-ltp"
for name in ltp_mono ltp_stereo ltp_tns ltp_windows; do
    ffmpeg -loglevel error -y -i "$name.aac" -f s16le -acodec pcm_s16le - | gzip -9n > "$name.pcm.gz"
done
ffmpeg -loglevel error -y -i ltp_stereo.aac -c copy -map_metadata -1 -fflags +bitexact -flags:a +bitexact ltp_stereo.m4a
