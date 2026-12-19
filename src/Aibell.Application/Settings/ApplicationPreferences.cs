using Aibell.Domain.Playback;

namespace Aibell.Application.Settings;

/// <summary>
/// The player to use when the user has not chosen one. Linux gets the PipeWire output, with ALSA
/// as the fallback when no PipeWire daemon is running; Windows gets WASAPI.
/// </summary>
public static class PlaybackEngineDefaults
{
    /// <summary>The player to use when nothing has been chosen.</summary>
    public static PlaybackEngineKind Preferred => OperatingSystem.IsLinux()
        ? PlaybackEngineKind.PipeWire
        : PlaybackEngineKind.Wasapi;
}

public sealed record ApplicationPreferences(
    double Volume,
    bool IsMuted,
    bool ShuffleEnabled,
    RepeatMode RepeatMode,
    IReadOnlyList<TrackColumnPreference>? TrackColumns = null,
    bool IsPlayQueueVisible = true,
    double PlayQueueWidth = 260,
    IReadOnlyList<PlayQueueEntry>? PlayQueue = null,
    ApplicationTheme Theme = ApplicationTheme.System,
    bool ShowDesktopNotifications = false,
    string? PodcastDownloadFolder = null,
    IReadOnlyList<string>? PodcastDownloadFolderHistory = null,
    double PodcastPlaybackRate = 1.0,
    bool PodcastAutoRefresh = true,
    bool OnlineLookup = false,
    bool IsSidebarVisible = true,
    double SidebarWidth = 240,
    double SidebarPlaylistsFraction = 0.5,
    double SidebarNowPlayingHeight = 250,
    double SidebarLibraryFraction = 0.3,
    EqualizerSettings? Equalizer = null,
    PlaybackEngineKind PlaybackEngine = PlaybackEngineKind.PipeWire,
    string? Language = null,
    bool RadioCatalogEnabled = false,
    string? SoundFontPath = null,
    bool LyricsEnabled = true,
    bool VisualizerEnabled = true,
    ClassicPlayerPreferences? ClassicPlayer = null,
    double Balance = 0,
    bool EqualizerAuto = false,
    IReadOnlyDictionary<string, EqualizerSettings>? EqualizerTrackCurves = null,
    ReplayGainMode ReplayGain = ReplayGainMode.Off)
{
    /// <summary>How many tracks remember their own equalizer curve (see <see cref="EqualizerAuto"/>); the oldest are forgotten first.</summary>
    public const int MaximumEqualizerTrackCurves = 5000;

    public static ApplicationPreferences Default { get; } = new(
        Volume: 0.8,
        IsMuted: false,
        ShuffleEnabled: false,
        RepeatMode.Off,
        PlaybackEngine: PlaybackEngineDefaults.Preferred);
}

public enum ApplicationTheme { System, Light, Dark }

/// <summary>
/// Which output the built-in player sends its sound to. Every player decodes with the managed (C#) decoders.
/// Applied when the application starts. The values are saved as numbers: 0 to 2 were the miniaudio, VLC and
/// "C# Playback" players, which are gone, and settings that still hold them load as <see cref="PlaybackEngineDefaults.Preferred"/>.
/// </summary>
public enum PlaybackEngineKind
{
    /// <summary>The managed PipeWire output (Linux).</summary>
    PipeWire = 3,

    /// <summary>The ALSA output (Linux).</summary>
    Alsa = 4,

    /// <summary>The WASAPI output (Windows).</summary>
    Wasapi = 5,
}

public sealed record TrackColumnPreference(
    string Kind,
    bool IsVisible,
    double? Width = null);
