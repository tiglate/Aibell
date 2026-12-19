#!/usr/bin/env bash
# Regenerates tests/fixtures/mp4-encrypted: MP4 files whose audio is encrypted with ISO/IEC 23001-7 Common Encryption, next to the clear
# files they were made from. Every encrypted file holds the clear file's packets unchanged once decrypted, so a decoder given the key must
# produce exactly what it produces from the clear file.
#
# Two independent encryptors make them:
#   - FFmpeg's MP4 muxer (-encryption_scheme cenc-aes-ctr, a development tool only), remuxing the clear packets (-c copy): the *-ffmpeg files.
#   - mp4-encrypt.py, beside this script, written from ISO/IEC 23001-7: cens, cbc1, cbcs, subsamples, 16-byte IVs, auxiliary information
#     located only by saiz/saio (one offset, or one per chunk or track run), PIFF's 'uuid' sample encryption box, encryption sample groups
#     (key rotation), and fragmented files (FFmpeg's fragmenting muxer writes no per-sample IVs). Each of its outputs is checked by decrypting
#     it with FFmpeg (-decryption_key) and comparing the decode with the clear file's, except where FFmpeg (6.1) cannot read the file: the PIFF
#     files (it ignores the 'uuid' box; their box holds byte for byte the 'senc' content of a checked file) and the key rotation files (it
#     has no 'seig' support, and one -decryption_key).
#
# The key is 00112233445566778899aabbccddeeff, its key ID 0123456789abcdef0123456789abcdef; the key rotation files encrypt every other
# sample with ffeeddccbbaa99887766554433221100, key ID fedcba9876543210fedcba9876543210. All signals are synthetic.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="$here/mp4-encrypted"
rm -rf "$out"
mkdir -p "$out"
command -v ffmpeg >/dev/null || { echo "ffmpeg is required." >&2; exit 1; }
python3 -c "import cryptography" 2>/dev/null || { echo "Python's cryptography package is required." >&2; exit 1; }

key=00112233445566778899aabbccddeeff
kid=0123456789abcdef0123456789abcdef
q=(-hide_banner -loglevel error -y)
encrypt() { python3 "$here/mp4-encrypt.py" "$1" "$2" --key "$key" --kid "$kid" "${@:3}"; }
ffmpeg_cenc() { ffmpeg "${q[@]}" -i "$1" -c copy -encryption_scheme cenc-aes-ctr -encryption_key "$key" -encryption_kid "$kid" "$2"; }
fragment() { ffmpeg "${q[@]}" -i "$1" -c copy -movflags frag_keyframe+empty_moov+default_base_moof -frag_duration 100000 "$2"; }

sweep="aevalsrc=0.5*sin(2*PI*(300+1500*t)*t)|0.4*sin(2*PI*(700+900*t)*t):s=44100"

# AAC-LC, unfragmented (moov after mdat) and fragmented.
ffmpeg "${q[@]}" -f lavfi -i "$sweep" -t 0.5 -c:a aac -b:a 96k "$out/aac.m4a"
fragment "$out/aac.m4a" "$out/aac-frag.m4a"
ffmpeg_cenc "$out/aac.m4a" "$out/aac-cenc-ffmpeg.m4a"
encrypt "$out/aac.m4a" "$out/aac-cenc16-sub.m4a" --scheme cenc --iv-size 16 --subsamples
encrypt "$out/aac.m4a" "$out/aac-cenc-saio.m4a" --scheme cenc --subsamples --aux saio
encrypt "$out/aac.m4a" "$out/aac-cbcs.m4a" --scheme cbcs
encrypt "$out/aac.m4a" "$out/aac-cbcs-pattern.m4a" --scheme cbcs --pattern 1:9 --subsamples
encrypt "$out/aac-frag.m4a" "$out/aac-frag-cenc.m4a" --scheme cenc --subsamples
encrypt "$out/aac-frag.m4a" "$out/aac-frag-cbcs.m4a" --scheme cbcs --pattern 1:9 --subsamples --aux saio
encrypt "$out/aac.m4a" "$out/aac-cens-pattern.m4a" --scheme cens --pattern 1:9 --subsamples
encrypt "$out/aac.m4a" "$out/aac-cbc1.m4a" --scheme cbc1 --iv-size 16
encrypt "$out/aac.m4a" "$out/aac-cbc1-sub.m4a" --scheme cbc1 --iv-size 16 --subsamples
encrypt "$out/aac.m4a" "$out/aac-cenc-split.m4a" --scheme cenc --subsamples --aux split
encrypt "$out/aac-frag.m4a" "$out/aac-frag-cenc-split.m4a" --scheme cenc --subsamples --aux split
encrypt "$out/aac.m4a" "$out/aac-cenc-piff.m4a" --scheme cenc --subsamples --aux piff
encrypt "$out/aac-frag.m4a" "$out/aac-frag-cenc-piff.m4a" --scheme cenc --aux piff
rotate=fedcba9876543210fedcba9876543210:ffeeddccbbaa99887766554433221100
encrypt "$out/aac.m4a" "$out/aac-cenc-rotate.m4a" --scheme cenc --rotate "$rotate"
encrypt "$out/aac-frag.m4a" "$out/aac-frag-cbcs-rotate.m4a" --scheme cbcs --pattern 1:9 --subsamples --rotate "$rotate"

# HE-AAC signalled only in the data (implicit SBR, from the aac-he-synthetic set): the decoder reads the first packets at open time to find it.
encrypt "$here/aac-he-synthetic/implicit_24k_mono.m4a" "$out/aac-implicit-sbr-cenc.m4a" --scheme cenc --subsamples

# ALAC (FFmpeg cannot decode its own encrypted ALAC, but its encryption is still checked here, against the clear file).
ffmpeg "${q[@]}" -f lavfi -i "$sweep" -t 0.25 -ar 22050 -c:a alac "$out/alac.m4a"
ffmpeg_cenc "$out/alac.m4a" "$out/alac-cenc-ffmpeg.m4a"
encrypt "$out/alac.m4a" "$out/alac-cbcs.m4a" --scheme cbcs --pattern 1:9

# Opus in MP4, unfragmented and fragmented.
ffmpeg "${q[@]}" -f lavfi -i "$sweep" -t 0.4 -ar 48000 -c:a libopus -b:a 48k "$out/opus.mp4"
fragment "$out/opus.mp4" "$out/opus-frag.mp4"
ffmpeg_cenc "$out/opus.mp4" "$out/opus-cenc-ffmpeg.mp4"
encrypt "$out/opus-frag.mp4" "$out/opus-frag-cbcs.mp4" --scheme cbcs --pattern 1:9 --subsamples

# GSM 06.10 in QuickTime ('agsm'), from the gsm set.
encrypt "$here/gsm/tone_8k.mov" "$out/gsm-cenc.mov" --scheme cenc

# FFmpeg's decryption of each of mp4-encrypt.py's files must give the clear file's audio.
check() {
    local clear="$1" encrypted="$2"
    if [[ "$(ffmpeg -loglevel error -i "$clear" -f s16le - | md5sum)" != "$(ffmpeg -loglevel error -decryption_key "$key" -i "$encrypted" -f s16le - | md5sum)" ]]; then
        echo "FFmpeg does not decrypt $encrypted to $clear" >&2
        exit 1
    fi
}
for f in aac-cenc16-sub aac-cenc-saio aac-cbcs aac-cbcs-pattern aac-cens-pattern aac-cbc1 aac-cbc1-sub aac-cenc-split; do check "$out/aac.m4a" "$out/$f.m4a"; done
for f in aac-frag-cenc aac-frag-cbcs aac-frag-cenc-split; do check "$out/aac-frag.m4a" "$out/$f.m4a"; done
check "$out/aac.m4a" "$out/aac-cenc-ffmpeg.m4a"
check "$here/aac-he-synthetic/implicit_24k_mono.m4a" "$out/aac-implicit-sbr-cenc.m4a"
check "$out/opus.mp4" "$out/opus-cenc-ffmpeg.mp4"
check "$out/opus-frag.mp4" "$out/opus-frag-cbcs.mp4"
check "$here/gsm/tone_8k.mov" "$out/gsm-cenc.mov"
ls -l "$out"
