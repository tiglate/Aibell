namespace Aibell.Desktop.ViewModels;

/// <summary>
/// The warning shown on a radio card whose audio the active playback engine cannot play. It exists only for the built-in player: with VLC
/// selected nothing is shown. The built-in player decodes HE-AAC (v2 without its parametric stereo image), so a catalog entry still marked
/// "HE-AAC" is not flagged.
/// </summary>
public sealed record RadioFormatNotice(string Format, bool WindowsAlternative)
{
    public static RadioFormatNotice? For(string? unsupportedFormat, Uri stream, bool vlcInUse, bool windows)
    {
        if (string.IsNullOrWhiteSpace(unsupportedFormat) || vlcInUse || unsupportedFormat == "HE-AAC") return null;
        return new RadioFormatNotice(unsupportedFormat, false);
    }
}
