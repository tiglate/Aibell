namespace Aibell.Audio.Aac;

/// <summary>The data is not valid AAC (or is damaged). Decoders skip the frame; nothing here is a programming error.</summary>
public class AacException(string message) : Exception(message)
{
}

/// <summary>The stream is valid but uses a feature this decoder does not implement (for example SBR or a data-partitioned profile).</summary>
public sealed class AacUnsupportedException(string message) : AacException(message)
{
}

/// <summary>
/// The block decoded but failed a trusted ADTS CRC (<see cref="AacDecoder.HonourCrcMismatch"/>): nothing from it was committed, and the next raw
/// data block of the frame can still be decoded (its position is known), so a player conceals this AU only (P17, P18).
/// </summary>
public sealed class AacCrcException(string message) : AacException(message)
{
}
