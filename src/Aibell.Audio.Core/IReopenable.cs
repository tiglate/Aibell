namespace Aibell.Audio;

/// <summary>
/// A stream that can open another, independent reader of the same bytes, for work done apart from the reader that plays it (a background scan).
/// </summary>
public interface IReopenable
{
    /// <summary>A new stream over the same bytes, positioned at the start and owned by the caller; null when the bytes cannot be read again.</summary>
    Stream? Reopen();
}
