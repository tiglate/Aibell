namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Writes SBR fill elements with a real sbr_header() (Table 4.63) for the header-state tests: EXT_SBR_DATA (13), or EXT_SBR_DATA_CRC (14) with the
/// 10-bit CRC computed over everything after it to the end of the fill. sbr_data() is left as zero bits until S4 writes it.
/// </summary>
internal static class SbrStreamWriter
{
    /// <summary>The bits of sbr_header() for <paramref name="header"/>; extra_1/extra_2 are written only when asked (else the defaults apply).</summary>
    internal static (int Value, int Bits)[] HeaderBits(SbrHeader header, bool extra1 = true, bool extra2 = true)
    {
        List<(int, int)> fields = [(header.AmpRes, 1), (header.StartFreq, 4), (header.StopFreq, 4), (header.XoverBand, 3), (0, 2), (extra1 ? 1 : 0, 1), (extra2 ? 1 : 0, 1)];
        if (extra1) fields.AddRange([(header.FreqScale, 2), (header.AlterScale, 1), (header.NoiseBands, 2)]);
        if (extra2) fields.AddRange([(header.LimiterBands, 2), (header.LimiterGains, 2), (header.InterpolFreq, 1), (header.SmoothingMode, 1)]);
        return [.. fields];
    }

    /// <summary>
    /// An SBR fill: bs_header_flag, the header when given, then zero bits up to <paramref name="bytes"/> (the fill's count, type nibble
    /// included). With <paramref name="crc"/> the type is 14 and the CRC leads the payload; <paramref name="flipCrc"/> spoils it.
    /// </summary>
    internal static SbrInjector.Element Fill(SbrHeader? header, bool crc = false, bool flipCrc = false, int bytes = 8, bool extra1 = true, bool extra2 = true)
    {
        List<(int Value, int Bits)> body = [(header is null ? 0 : 1, 1)];
        if (header is { } h) body.AddRange(HeaderBits(h, extra1, extra2));
        if (!crc) return SbrInjector.Fill(13, [.. body], bytes);
        // The CRC covers [type start + 4 + 10, type start + 8·count): the body and the zero padding SbrInjector.Fill appends.
        int bodyBits = body.Sum(f => f.Bits);
        int count = Math.Max(bytes, (4 + 10 + bodyBits + 7) / 8);
        int padding = 8 * count - 4 - 10 - bodyBits;
        List<(int, int)> covered = [.. body];
        for (int left = padding; left > 0; left -= Math.Min(left, 16)) covered.Add((0, Math.Min(left, 16)));
        byte[] packed = AacTestData.Pack([.. covered]);
        int value = SbrCrc10.Compute(packed, 0, bodyBits + padding) ^ (flipCrc ? 1 : 0);
        return SbrInjector.Fill(14, [(value, 10), .. body], count);
    }

    /// <summary>A header with the given table inputs and the default tuning fields.</summary>
    internal static SbrHeader Header(int start, int stop, int xover = 0, int freqScale = 2, int alterScale = 1, int noiseBands = 2, int limiterBands = 2) =>
        new(0, start, stop, xover, freqScale, alterScale, noiseBands, limiterBands, 2, 1, 1);
}
