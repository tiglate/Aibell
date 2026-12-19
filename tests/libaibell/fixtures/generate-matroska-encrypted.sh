#!/usr/bin/env bash
# Regenerates tests/fixtures/matroska-encrypted: WebM and Matroska files whose audio track is encrypted as the WebM encryption specification
# describes (ContentEncAlgo 5, AES-128-CTR), made from clear files of the matroska-codecs and xiph-containers sets. Decrypted, every frame is
# the clear file's frame, so a decoder given the key must produce exactly what it produces from the clear file.
#
# mka-encrypt.py, beside this script, writes them; it is written from the WebM encryption specification and RFC 9559 and encrypts with
# Python's cryptography package, not with the library's code. FFmpeg cannot decrypt WebM, so no second tool checks them (the frame format was compared with
# Chromium's WebM parser by reading only). Laced blocks are outside the specification, which forbids lacing.
#
# The key is 00112233445566778899aabbccddeeff, its key ID 0123456789abcdef0123456789abcdef (webm-opus-kid8.webm: 0011223344556677). All
# signals are synthetic.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/matroska-encrypted"
rm -rf "$out"
mkdir -p "$out"
python3 -c "import cryptography" 2>/dev/null || { echo "Python's cryptography package is required." >&2; exit 1; }
encrypt() { python3 "$here/mka-encrypt.py" "$1" "$2" --key 00112233445566778899aabbccddeeff "${@:3}"; }
codecs="$here/matroska-codecs"
xiph="$here/xiph-containers"

# Every frame encrypted whole.
encrypt "$xiph/opus_stereo.webm" "$out/webm-opus.webm"
# A key ID that is not 16 bytes long.
encrypt "$xiph/opus_stereo.webm" "$out/webm-opus-kid8.webm" --kid 0011223344556677
# Clear frames among encrypted ones, and two partition offsets (clear, encrypted, clear sections).
encrypt "$xiph/vorbis_stereo.webm" "$out/webm-vorbis.webm" --clear-every 5 --partitions 2
# One partition offset (a clear head and an encrypted tail), read by the AAC decoder from the file.
encrypt "$codecs/aac_stereo.mka" "$out/mka-aac.mka" --partitions 1
# FLAC and MPEG audio are read as an elementary stream, across frame boundaries; laced blocks, partitions, clear frames.
encrypt "$codecs/flac_stereo.mka" "$out/mka-flac.mka" --lace 4 --clear-every 3 --partitions 3
encrypt "$codecs/mp3_stereo.mka" "$out/mka-mp3.mka" --lace 3
# ALAC (its frame headers are read when the file is opened), PCM (frame counts from the sizes), GSM through A_MS/ACM.
encrypt "$codecs/alac_stereo.mka" "$out/mka-alac.mka" --clear-every 4
encrypt "$codecs/pcm_u8_mono.mka" "$out/mka-pcm.mka" --lace 2 --partitions 1
encrypt "$codecs/gsm_mono.mka" "$out/mka-gsm.mka" --clear-every 2
ls -l "$out"
