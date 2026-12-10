namespace Aibell.Desktop.ViewModels;

/// <summary>
/// The warning shown on a radio card whose audio Aibell cannot play. The built-in player decodes HE-AAC, v2 (parametric stereo) included,
/// so a catalog entry still marked "HE-AAC" is not flagged.
/// </summary>
public sealed record RadioFormatNotice(string Format)
{
    public static RadioFormatNotice? For(string? unsupportedFormat)
    {
        if (string.IsNullOrWhiteSpace(unsupportedFormat) || unsupportedFormat == "HE-AAC") return null;
        return new RadioFormatNotice(unsupportedFormat);
    }
}
