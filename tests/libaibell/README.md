# Shared decoder test assets

Copied from https://github.com/tiglate/libaibell at commit
`f88edbd089b827b10e4c594a405674c09d8dd018` (tag v1.1.0), matching NuGet version 1.1.0.

These fixtures, regeneration scripts, and test builders support Aibell integration tests.
The decoder implementation comes exclusively from NuGet. See LICENSE and the fixture
README files for provenance and licensing.

`fixtures/generate-rar3-aes.py` and `fixtures/generate-mp4-encrypted.sh` are left out: they hold the known test passwords and keys of the
encrypted RAR and MP4 fixtures, which code scanning and the secret gate report as stored credentials. The files they made are here; the
scripts stay in libaibell, whose fixture README documents the test key.
