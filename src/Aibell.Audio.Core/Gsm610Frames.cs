namespace Aibell.Audio;

/// <summary>
/// The two ways GSM 06.10 frames are stored in files. Neither is part of ETSI EN 300 961, which defines the 76 parameters of a frame (table 1.1)
/// and their widths but not how a file packs them; both were worked out by comparing <see cref="Gsm610Decoder"/>'s output with FFmpeg's decode of
/// FFmpeg-encoded files (black-box testing), which it matches sample for sample.
/// </summary>
public static class Gsm610Frames
{
    /// <summary>Bytes of a frame in the plain packing: raw .gsm files, AIFF-C 'GSM ', QuickTime and CAF 'agsm'.</summary>
    public const int StandardBytes = 33;

    /// <summary>Bytes of Microsoft's block of two frames (WAVE_FORMAT_GSM610).</summary>
    public const int MicrosoftBytes = 65;

    /// <summary>
    /// The plain packing: a 4-bit signature 0xD, then the 76 parameters in the order of table 1.1, each most significant bit first, filling the bytes
    /// from their most significant bit (4 + 260 bits). False when the signature is missing (not a GSM frame).
    /// </summary>
    public static bool UnpackStandard(ReadOnlySpan<byte> frame, Span<short> parameters)
    {
        if (frame.Length < StandardBytes || frame[0] >> 4 != 0xD) return false;
        ReadOnlySpan<byte> widths = Gsm610Decoder.ParameterBits;
        int bit = 4;
        for (int p = 0; p < Gsm610Decoder.Parameters; p++)
        {
            int value = 0;
            for (int j = 0; j < widths[p]; j++, bit++) value = value << 1 | frame[bit >> 3] >> (7 - (bit & 7)) & 1;
            parameters[p] = (short)value;
        }
        return true;
    }

    /// <summary>
    /// Frame <paramref name="index"/> (0 or 1) of Microsoft's 65-byte block: the 520 bits are read least significant bit first from each byte, and each
    /// parameter takes its bits least significant first, the first frame's 76 parameters then the second's.
    /// </summary>
    public static void UnpackMicrosoft(ReadOnlySpan<byte> block, int index, Span<short> parameters)
    {
        ReadOnlySpan<byte> widths = Gsm610Decoder.ParameterBits;
        int bit = index * 260;
        for (int p = 0; p < Gsm610Decoder.Parameters; p++)
        {
            int value = 0;
            for (int j = 0; j < widths[p]; j++, bit++) value |= (block[bit >> 3] >> (bit & 7) & 1) << j;
            parameters[p] = (short)value;
        }
    }
}
