# Shared decoder test assets

Copied from https://github.com/tiglate/libaibell at commit
`f88edbd089b827b10e4c594a405674c09d8dd018` (tag v1.1.0), matching NuGet version 1.1.0.

These fixtures, regeneration scripts, and test builders support Aibell integration tests.
The decoder implementation comes exclusively from NuGet. See LICENSE and the fixture
README files for provenance and licensing.

`fixtures/generate-rar3-aes.py` is left out: it writes the known test passwords into encrypted RAR fixtures, which code scanning
reports as clear-text password storage. The archives it made are here; the script stays in libaibell.
