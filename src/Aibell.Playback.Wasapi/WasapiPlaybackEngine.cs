using Aibell.Application.Discs;
using Aibell.Application.Playback;
using Aibell.Playback.Core;

namespace Aibell.Playback.Wasapi;

/// <summary>The built-in player on Windows: the managed decoders, with the sound going to the default WASAPI device in shared mode.</summary>
public static class WasapiPlaybackEngine
{
    /// <param name="http">Client for network streams.</param>
    /// <param name="soundFontPath">A SoundFont 2 file the user chose for MIDI playback, or null for the built-in instruments.</param>
    /// <param name="drives">Where audio CD tables of contents come from; without it the built-in player does not play discs.</param>
    /// <param name="passwordPrompt">Asks for the password of a protected file; without it such files are refused.</param>
    public static PcmPlaybackEngine Create(HttpClient? http = null, string? soundFontPath = null, IOpticalDriveService? drives = null,
        AudioPasswordPrompt? passwordPrompt = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("WASAPI is only used on Windows.");
        return new PcmPlaybackEngine(render => new WasapiOutput(render), http, soundFontPath, drives, passwordPrompt);
    }
}
