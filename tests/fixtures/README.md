# Test fixtures

Most test media (the generated one-second tones, tag variants, artwork, codec streams and RAR sets) lives in the libaibell submodule,
under `external/libaibell/tests/fixtures`, together with the scripts that regenerate it. Test projects link those files through
`$(LibAibellRoot)tests/fixtures/...`.

This directory keeps only the fixtures that the player itself uses:

- `fixture.m3u` and `podcast.xml` exercise playlist and podcast parsing.
- `corrupt.mp3` is intentionally invalid and must produce a per-item import error.

Do not commit personal music libraries or copied user databases.
