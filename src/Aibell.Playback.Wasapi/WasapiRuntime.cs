namespace Aibell.Playback.Wasapi;

/// <summary>
/// Whether the WASAPI output can be used on this machine: there has to be a default playback device to open.
/// The check opens and closes it, which is the only way to be sure.
/// </summary>
public static class WasapiRuntime
{
    /// <summary>True when the default playback device can be opened.</summary>
    public static bool IsAvailable(out string? problem)
    {
        if (!OperatingSystem.IsWindows())
        {
            problem = "WASAPI is only used on Windows.";
            return false;
        }
        try
        {
            using WasapiOutput output = new(_ => { });
            problem = null;
            return true;
        }
        catch (InvalidOperationException exception)
        {
            problem = "No Windows sound device could be opened: " + exception.Message;
            return false;
        }
    }
}
