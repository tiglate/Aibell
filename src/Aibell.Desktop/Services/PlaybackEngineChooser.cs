using AlsaRuntime = ManagedAlsa.AlsaRuntime;
using PipeWireRuntime = ManagedPipeWire.PipeWireRuntime;
using Aibell.Application.Settings;
using Aibell.Infrastructure.Settings;
using Aibell.Playback.Alsa;
using Aibell.Playback.PipeWire;
using WasapiRuntime = ManagedWasapi.WasapiRuntime;

namespace Aibell.Desktop.Services;

/// <summary>
/// The saved choice decides the player for the whole run. If the chosen player cannot run here, the next one that can takes over
/// and the reason is logged to <c>logs/playback.log</c>; the saved choice stays, so Preferences still show what the user picked.
/// When no player can run (no sound device at all), the chosen one is kept and reports the problem when playback starts.
/// </summary>
public static class PlaybackEngineChooser
{
    public delegate bool Availability(PlaybackEngineKind kind, out string? problem);

    /// <summary>The SoundFont the user chose for MIDI, if any.</summary>
    public static string? SavedSoundFont(string settingsPath)
    {
        try
        {
            using JsonApplicationSettingsStore settings = new(settingsPath);
            return settings.LoadAsync().GetAwaiter().GetResult().SoundFontPath;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>The outputs this system offers, in the order Preferences list them: PipeWire and ALSA on Linux, WASAPI elsewhere.</summary>
    public static IReadOnlyList<PlaybackEngineKind> Offered { get; } = OperatingSystem.IsLinux()
        ? [PlaybackEngineKind.PipeWire, PlaybackEngineKind.Alsa]
        : [PlaybackEngineKind.Wasapi];

    public static PlaybackEngineKind Choose(string settingsPath, string dataDirectory) => Choose(settingsPath, dataDirectory, IsAvailable);

    public static PlaybackEngineKind Choose(string settingsPath, string dataDirectory, Availability canRun)
    {
        ArgumentNullException.ThrowIfNull(canRun);
        PlaybackEngineKind saved = PlaybackEngineDefaults.Preferred;
        try
        {
            using JsonApplicationSettingsStore settings = new(settingsPath);
            saved = settings.LoadAsync().GetAwaiter().GetResult().PlaybackEngine;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
        }
        if (canRun(saved, out string? problem)) return saved;

        // The chosen player cannot run here, so the next one that can takes over.
        foreach (PlaybackEngineKind fallback in FallbacksFor(saved))
        {
            if (!canRun(fallback, out _)) continue;
            Log(dataDirectory, $"Using {Describe(fallback)} because {Describe(saved)} is unavailable: {problem}");
            return fallback;
        }
        Log(dataDirectory, $"No player can run here; keeping {Describe(saved)}: {problem}");
        return saved;
    }

    /// <summary>The players to try, in order, when the chosen one cannot run.</summary>
    private static IEnumerable<PlaybackEngineKind> FallbacksFor(PlaybackEngineKind chosen) => chosen switch
    {
        PlaybackEngineKind.PipeWire => [PlaybackEngineKind.Alsa],
        PlaybackEngineKind.Alsa => [PlaybackEngineKind.PipeWire],
        _ => [],
    };

    /// <summary>Whether a player can run on this machine. The check opens the device, so it is not free.</summary>
    public static bool IsAvailable(PlaybackEngineKind kind, out string? problem) => kind switch
    {
        PlaybackEngineKind.PipeWire => PipeWireRuntime.IsAvailable(out problem),
        PlaybackEngineKind.Alsa => AlsaRuntime.IsAvailable(out problem),
        _ => WasapiRuntime.IsAvailable(out problem),
    };

    /// <summary>The name of a player, for the log.</summary>
    private static string Describe(PlaybackEngineKind kind) => kind switch
    {
        PlaybackEngineKind.PipeWire => "PipeWire",
        PlaybackEngineKind.Alsa => "ALSA",
        _ => "WASAPI",
    };

    private static void Log(string dataDirectory, string message)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(dataDirectory, "logs"));
            File.AppendAllText(Path.Combine(dataDirectory, "logs", "playback.log"), $"{DateTimeOffset.Now:u} {message}{Environment.NewLine}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
        }
    }
}
