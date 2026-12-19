# Aibell

[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/)
[![Avalonia](https://img.shields.io/badge/UI-Avalonia-8B44AC)](https://avaloniaui.net/)
[![License: MIT](https://img.shields.io/badge/license-MIT-green)](#license-and-credits)

**Aibell** is a desktop music player and library for Linux and Windows. It gives you a dense, practical view of your
collection, fast browsing and search, and local-first playback, in the spirit of Songbird and Banshee, with extras
like synced lyrics, internet radio, podcasts, a live visualizer and a built-in equalizer. And when you miss the late
nineties, [**Classic Player Mode**](#classic-player-mode) turns it into a compact, skinnable player in the style of Winamp,
with thousands of classic skins a click away.

Under the hood, Aibell ships its own audio decoders for the most common formats (MP3, FLAC, Ogg Vorbis, Opus, WAV, AIFF, CAF,
AAC, Apple Lossless and WMA), written in C#, so it plays your music without extra codecs, media players or system decoders.
Only the sound output is the operating system's: PipeWire or ALSA on Linux (chosen under **Preferences → Playback**) and
WASAPI on Windows.

![Aibell playing a track with synced lyrics and the visualizer behind the progress bar](screenshots/screenshot07.png)

## Classic Player Mode

Press **Ctrl+Shift+M** (or **View → Classic Player Mode**) and Aibell becomes a classic desktop player: a main window,
an equalizer and a playlist that snap together like magnets, drawn by any classic Winamp skin. It plays the same music
with the same engine, so you can switch back and forth without the song stopping, and Aibell opens in whichever mode you
left it.

| | |
| --- | --- |
| ![Classic Player Mode with Aibell's own skin: the spectrum visualizer, equalizer and playlist](screenshots/screenshot04.png) | ![Classic Player Mode with the original base skin](screenshots/screenshot02.png) |
| **Aibell's own skin**, drawn from scratch in Aibell's colours. | **The original base skin**, as many remember it. |
| ![Classic Player Mode with the Winamp5 Classified skin](screenshots/screenshot03.png) | ![Classic Player Mode with the doomed2 skin](screenshots/screenshot08.png) |
| **Winamp5 Classified**, a later classic. | **doomed2**, one of thousands from the skin museum. |

![Classic Player Mode next to its skin browser, showing skins from skins.webamp.org](screenshots/screenshot09.png)

**Skins from the museum, inside the player.** Browse and search the [Winamp Skin Museum](https://skins.webamp.org/) right
in Aibell (**Skins → Manage skins…**) and install a skin with one click, or install `.wsz` and `.zip` files you already
have. The browser appears when online lookups are switched on in **Preferences → Online**; skins the museum flags as not
safe for work are never shown.

- **Windows that behave like the original.** The three windows snap to each other and to the screen edges. Drag the main
  window and everything docked to it comes along; drag the equalizer or playlist and it comes away on its own. Roll any of
  them up into a thin bar, switch to double size, keep them on top, and find them where you left them next time. Prefer one
  tidy window? **Separate windows** in the options menu stacks all three in one.
- **A playlist that stays.** Unlike the Play Queue, the classic playlist keeps its tracks after they play, with shuffle,
  repeat and Previous/Next across the list. Add files or folders, drop them on the window, search your Aibell library
  (**J**), or load one of your Aibell playlists or an M3U/PLS file. Drag its corner to make it taller or wider; wide
  enough, its bottom bar gets a visualizer of its own.
- **The details you remember.** The scrolling title, the big time display (click it for time remaining), the spectrum
  visualizer, a working balance slider, and an equalizer whose **Auto** button gives each track the curve you set for it,
  or a preset that suits its genre.
- **The classic keys.** **Z X C V B** for previous, play, pause, stop and next, **L** to play files, **S** and **R** for
  shuffle and repeat, **Ctrl+D** for double size, **Ctrl+T** for remaining time, **Alt+G** / **Alt+E** for the equalizer
  and playlist, and the arrows to seek and pick tracks. Right-click anywhere for the options menu, including **Standard
  mode** to go back.

Classic Player Mode plays local music; radio, podcasts and MPD stay in the standard window. It draws classic (Winamp 2)
skins; modern `.wal` skins and Winamp plug-ins are not supported.

## A look around

| | |
| --- | --- |
| ![Internet radio: a searchable catalog of stations with genres and countries](screenshots/screenshot06.png) | ![Podcasts: subscriptions, downloads, resume and playback speed](screenshots/screenshot05.png) |
| **Internet radio.** Browse a station catalog by genre and country, or save your own. | **Podcasts.** Subscribe, download, and pick up where you left off. |

![The ten-band equalizer over the library, with an MPD server connected](screenshots/screenshot01.png)

## Features

**Your library**

- Browse by genre, artist and album in a compact three-pane view; search instantly with **Ctrl+F**.
- Point Aibell at your music folders; it notices added, changed and removed files on its own.
- Customize the track list: resize, reorder, hide and sort columns. Rate tracks; play counts are kept for you.
- Playlists and smart playlists (rules like "rating above 3 and genre is Rock"), with M3U, M3U8 and PLS import and export.
- Edit tags and cover art right from the app, with a backup you can restore (Matroska files: the main fields and cover art; WebM files: the main fields). Album covers can be looked up online.

**Playback**

- A play queue that survives restarts and accepts dropped files; shuffle, repeat, seek, volume and mute.
- **Visualizer:** a live spectrum glows behind the progress bar, like the classic players. On by default; turn it off in
  **Preferences → General**.
- **Equalizer:** ten bands with presets, plus pitch-preserving speed control for podcasts. **Auto** gives each track the curve
  you last set while it played, or else the preset that suits its genre. A **balance** control pans between the left and right
  speakers (with the built-in player; MPD plays centred).
- **ReplayGain:** evens out loudness by track or by album from the values in your files' tags (LAME, iTunes Sound Check and
  Opus gains count too), never pushing a track past its peak. Off by default; choose it in **Preferences → Playback**.
- **Lyrics:** a tab beside the queue shows the lyrics of the playing track, highlighting the current line when they are
  time-synced. You can search, edit and save them into the file. (Lyrics lookups are on by default and can be switched
  off in **Preferences → Online**.)
- Formats: MP3 (and MP1/MP2), FLAC (also in Ogg), Ogg Vorbis, Opus, WAV and RF64 (PCM, ADPCM, G.721/G.723, TrueSpeech and GSM 6.10), AIFF (also AIFF-C ima4, MACE and GSM), Apple CAF, Sun audio (`.au`), GSM 6.10 (raw `.gsm`, and QuickTime `agsm`), AAC (also LOAS/LATM `.latm`), Apple Lossless (M4A), QCELP (`.qcp`, `.3g2`), TTA (True Audio, password-protected files too: the player asks for the password), DSD (`.dsf` and `.dff`, DST-compressed `.dff` included, played as PCM at 1/32 of the DSD rate) and Windows Media Audio (WMA 1 to 9 Standard),
  Opus and Vorbis also in WebM, Opus in MP4, and Opus, Vorbis, AAC, FLAC, ALAC, TTA, MP3 (and MP1/MP2), PCM and ADPCM in Matroska audio (`.mka`),
  plus **MIDI** (with the built-in synthesizer or a SoundFont you provide, `.sf2` or `.sf3`) and **Super Nintendo music** (`.spc`
  files and `.rsn` archives). Encrypted MP4 and WebM files (Common Encryption, WebM encryption) play when you type in
  their key; Aibell keeps it only until it closes. Internet radio streams that change format part way (chained Ogg, LOAS
  broadcasts) keep each part's own format. WMA Professional, Lossless and Voice, a few rarer encodings and copy-protected
  (DRM) files cannot be played.
- **Audio CDs** play straight from the drive, with an optional online lookup for track names.

**Radio, podcasts and audiobooks**

- **Internet radio:** a built-in station catalog and your own saved stations.
- **Podcasts:** subscriptions, show notes, downloads, automatic resume and 1x–2x speed.
- **Audiobooks:** a shelf with saved positions and chapters.

**Works with MPD**

- Browse and play the library of a [Music Player Daemon](https://www.musicpd.org/) server, local or on your network, from the
  same interface, including its playlists, volume and outputs. Nothing connects until you press **Connect**.
- Edit the `mpd.conf` of an MPD running on your computer with a guided editor that keeps your comments and makes a backup on every save.

**Desktop**

- Copy music to a USB drive, memory card or portable player, with a preview first. Nothing on the device is ever deleted.
- Media keys and desktop notifications (MPRIS on Linux; system media controls and taskbar buttons on Windows).
- Light, dark or system theme, full keyboard control, and a plugin system for online lookups and lyrics.
- Available in English, Brazilian Portuguese, Spanish, Italian, French, German, Polish, Russian, Japanese, Simplified
  Chinese, Hebrew and Arabic. The language follows your system; set `AIBELL_LANGUAGE` (for example `AIBELL_LANGUAGE=de`)
  to override it. The translations have not been reviewed by native speakers.
- On tiling window managers (niri, sway, Hyprland, i3, ...) the window has no title bar; set `AIBELL_TITLE_BAR=on` or `off`
  to override the detection.

**Privacy:** online lookups (covers, track names) are **off by default** and only run when you ask. Lyrics lookups are on by
default and send a track's title, artist, album and length to lrclib.net; switch them off in Preferences. Your music files are
never changed unless you explicitly choose to write tags.

## Install and run

There is no signed release yet. On Ubuntu and other Debian-based systems you can build an installable package
(see [Debian and Ubuntu package](#debian-and-ubuntu-package)); on Windows 11 x64, `./make.ps1 msi` builds an `.msi` installer.
Otherwise, build from source.

### Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- The Linux PipeWire engine requires a running PipeWire service and `libpipewire-0.3.so.0`; the ALSA engine requires an
  ALSA device and `libasound`.
- Windows plays through WASAPI, the system's own audio interface, so it needs nothing extra.

On Linux the built-in player prefers PipeWire and falls back to ALSA when no PipeWire service runs. The C# decoders cover AAC-LC, AAC Main (with prediction), AAC LTP and HE-AAC v1 and v2 (with
parametric stereo), with any speaker layout a program config element describes (up to eight channels), but
not encrypted MP4 and a few rare codec variants, which cannot be played. The equalizer and pitch-preserving speed control
work with every output.

### Build and run

```bash
git clone https://github.com/tiglate/Aibell.git
cd Aibell
./make.sh run
```

The decoders come from the [libaibell](https://www.nuget.org/packages/libaibell/) NuGet package; PipeWire output uses [ManagedPipeWire](https://www.nuget.org/packages/ManagedPipeWire/). ALSA output uses [ManagedAlsa](https://www.nuget.org/packages/ManagedAlsa/). WASAPI output uses [ManagedWasapi](https://www.nuget.org/packages/ManagedWasapi/). The MPD client and configuration editor use [ManagedMpd](https://www.nuget.org/packages/ManagedMpd/). These packages restore automatically during the build.

`make.sh` is the one wrapper for building, testing and publishing:

```bash
./make.sh build       # restore and compile the solution
./make.sh run         # build and start the desktop application
./make.sh test        # run the automated tests
./make.sh coverage    # Linux x64: full native tests and per-module coverage floors
./make.sh format      # apply C# formatting (add --verify-no-changes to only check)
./make.sh secrets     # scan tracked source for secrets (Linux x64)
./make.sh publish     # self-contained package for this host
./make.sh clean       # remove build and publish output
```

`CONFIGURATION=Release` selects a release build, and `RID=win-x64 ./make.sh publish` publishes for another runtime
identifier. Published files go to `artifacts/<runtime-id>/`. On Windows, use `./make.ps1` from PowerShell or
`./make.sh` from Git Bash.

### Where your data lives

|                                       | Location                                                           |
| ------------------------------------- | ------------------------------------------------------------------ |
| Library, settings, logs, user plugins, MPD host and port | `~/.local/share/Aibell` (Linux), `%LOCALAPPDATA%\Aibell` (Windows) |
| Different profile                     | set `AIBELL_DATA_DIRECTORY` to an absolute folder                  |
| Album covers you save                 | `cover.jpg` inside the album folder                                |

Your music files are never moved, changed or deleted by the library, playlist, podcast or device features unless you explicitly
choose to write tags to a file.

### Environment variables

| Variable                | Purpose                                                                            |
| ----------------------- | ---------------------------------------------------------------------------------- |
| `AIBELL_DATA_DIRECTORY` | Absolute folder for the profile (library, settings, logs, user plugins)            |
| `AIBELL_AUDIO_NULL`     | `1` plays through a silent output paced like a real device (tests, no sound card)  |
| `AIBELL_LANGUAGE`       | UI language override, for example `pt-BR` or `ar`                                  |
| `AIBELL_TITLE_BAR`      | Set to `on` or `off` to override title-bar detection on Linux                      |

### Debian and Ubuntu package

```bash
./make.sh deb
sudo apt install ./artifacts/packages/aibell_*_amd64.deb
```

The package is self-contained (it carries the .NET runtime, ReadyToRun-compiled so it starts quickly) and targets
Ubuntu 24.04 and derivatives for x64. It installs to `/usr/lib/aibell`, adds the `aibell` command, a menu entry and icons, and
recommends the ALSA library. Remove it with `sudo apt remove aibell`; your library in `~/.local/share` is left alone.

### AppImage, Flatpak and Snap

```bash
./make.sh appimage --download-runtime   # once: fetches the pinned AppImage runtime; needs squashfs-tools
./make.sh flatpak                       # needs flatpak-builder and the freedesktop 24.08 Platform and Sdk
./make.sh snap                          # builds the snap with snapcraft; needs LXD
```

The results are written to `artifacts/packages`. The AppImage, the Flatpak and the Snap have been started on Linux (the Snap plays local files and radio and has working media controls;
`removable-media` needs `sudo snap connect aibell:removable-media`).

## Keyboard shortcuts

| Keys                                                 | Action                                            |
| ---------------------------------------------------- | ------------------------------------------------- |
| **Ctrl+F** / **Escape**                              | Focus search / clear a focused query              |
| **Space**                                            | Play or pause from the track, queue or radio list |
| **Alt+Left** / **Alt+Right**                         | Previous / next track from the library            |
| **Alt+Enter**                                        | Track properties                                  |
| **Ctrl+,**                                           | Preferences                                       |
| **Ctrl+Q**                                           | Quit after pending work finishes                  |
| **Ctrl+Shift+M**                                     | Switch to Classic Player Mode and back            |
| **Tab**, then arrows, **Page Up/Down**, **Home/End** | Adjust the focused seek or volume slider          |

## For developers

The solution is `Aibell.slnx`, split into layers that only depend inward: `Aibell.Domain` and `Aibell.Application` (rules and
ports), `Aibell.Infrastructure` (storage, metadata, plugins), `Aibell.Audio.*` (the managed decoders, from the libaibell NuGet package), `Aibell.Playback.*`
(shared decoder integration, a silent engine, and adapters for PipeWire, ALSA and WASAPI), `Aibell.Platform.*` and `Aibell.Desktop` (the Avalonia UI).
Tests live in `tests/Aibell.*.Tests`. The interface text is in `src/Aibell.Desktop/Resources/Strings*.resx`; to add a
language, copy `Strings.pt-BR.resx`, translate it, add the plural forms the language needs, list the culture in
`Aibell.Desktop.csproj` and in the `LocalizationTests`, and run the tests.

## Contributing

- Work on a branch and open a pull request; keep each change to one feature or fix, with tests.
- New code uses modern C# (file-scoped namespaces, nullable references, four-space indentation). Test methods are named
  `Action_ExpectedBehavior`. Keep the domain and application projects free of UI, database and operating-system
  dependencies, and prefer async APIs that take a `CancellationToken`.
- Run `./make.sh format`, `./make.sh test` and, on Linux, `./make.sh coverage` before pushing.
- NuGet package versions are pinned in `Directory.Packages.props` and locked per project; commit the regenerated
  `packages.lock.json` files with any dependency change.
- The project accepts no GPL-family or unverifiable dependencies, and no native decoders: every codec is written in C#.

## License and credits

Aibell is released under the **MIT License**; the full text is in the `LICENSE` file. The one exception is `Aibell.Audio.Alac`, the Apple Lossless
decoder, which is a port of Apple's code and stays under the **Apache License 2.0** (`licenses/libaibell/LICENSE.Alac` and `NOTICE`).
`Aibell.Archive.Rar` is MIT too but derives from libarchive's BSD-licensed RAR readers; its notice is in `licenses/libaibell/COPYING.Rar`.
The managed Opus decoder includes material from RFC 6716; its notice is in `licenses/libaibell/COPYING.Opus`.

Copyright (c) 2026 Tiglate Pileser III.

Aibell is an independent project, written from scratch on .NET and Avalonia. It owes a debt to two earlier players:

- **Songbird**, the open-source media player. Much of Aibell's
  interface (the browsing panes, the source list, the dense track table) follows Songbird's design, which in turn drew
  on iTunes. Aibell copies no Songbird code or artwork; the resemblance is a deliberate homage.
- **Banshee**, the Mono/GTK media player, whose practical library view and local-first approach inspired Aibell.
  Aibell contains no Banshee source code.

Thank you to the people behind both projects. Aibell is not affiliated with or endorsed by them. Songbird and iTunes are trademarks of
their respective owners.

Classic Player Mode is a homage to **Winamp** and reads the classic skin format Winamp 2 introduced. Its skin handling follows the
format as documented by [Webamp](https://github.com/captbaritone/webamp) (MIT License, Copyright (c) 2015 Jordan Eldredge), the
web re-creation of Winamp whose museum at skins.webamp.org the skin browser uses. Aibell ships no Winamp code or artwork: its own
skin, pixel font and digits are drawn from scratch. Aibell is not affiliated with or endorsed by Winamp, Webamp or the Winamp Skin
Museum; Winamp is a trademark of its owner, and each skin belongs to its author.

Third-party libraries keep their own licenses, including Avalonia (MIT), Microsoft .NET libraries (MIT) and ATL .NET (MIT).
