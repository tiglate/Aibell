# Test fixtures

Shared codec test media and regeneration scripts live in `tests/libaibell/fixtures`.
Test builders in `tests/libaibell/Aibell.Audio.*.Tests` were copied from libaibell at
commit `8fea624e32d2553386cdb439d0bb03c82ba872d8` (MIT). No decoder source is built here.

This directory keeps only the fixtures that the player itself uses:

- `fixture.m3u` and `podcast.xml` exercise playlist and podcast parsing.
- `corrupt.mp3` is intentionally invalid and must produce a per-item import error.

Do not commit personal music libraries or copied user databases.
