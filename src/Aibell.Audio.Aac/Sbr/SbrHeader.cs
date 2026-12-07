namespace Aibell.Audio.Aac;

/// <summary>
/// sbr_header() (ISO/IEC 14496-3 Table 4.63, p518) with Note 3 applied: when bs_header_extra_1 or bs_header_extra_2 is 0, its fields take their
/// defaults, whatever an earlier header said (Errata C3). Values are the effective ones, so two headers compare field by field.
/// </summary>
internal readonly record struct SbrHeader(
    int AmpRes, int StartFreq, int StopFreq, int XoverBand,
    int FreqScale, int AlterScale, int NoiseBands,
    int LimiterBands, int LimiterGains, int InterpolFreq, int SmoothingMode)
{
    /// <summary>Reads one header; the reader may be soft (check <see cref="BitReader.Overrun"/> afterwards).</summary>
    public static SbrHeader Read(ref BitReader reader)
    {
        int ampRes = reader.ReadBit();
        int start = (int)reader.ReadBits(4);
        int stop = (int)reader.ReadBits(4);
        int xover = (int)reader.ReadBits(3);
        reader.Skip(2); // bs_reserved
        bool extra1 = reader.ReadFlag();
        bool extra2 = reader.ReadFlag();
        int freqScale = SbrConstants.DefaultFreqScale, alterScale = SbrConstants.DefaultAlterScale, noiseBands = SbrConstants.DefaultNoiseBands;
        if (extra1)
        {
            freqScale = (int)reader.ReadBits(2);
            alterScale = reader.ReadBit();
            noiseBands = (int)reader.ReadBits(2);
        }
        int limiterBands = SbrConstants.DefaultLimiterBands, limiterGains = SbrConstants.DefaultLimiterGains;
        int interpolFreq = SbrConstants.DefaultInterpolFreq, smoothingMode = SbrConstants.DefaultSmoothingMode;
        if (extra2)
        {
            limiterBands = (int)reader.ReadBits(2);
            limiterGains = (int)reader.ReadBits(2);
            interpolFreq = reader.ReadBit();
            smoothingMode = reader.ReadBit();
        }
        return new SbrHeader(ampRes, start, stop, xover, freqScale, alterScale, noiseBands, limiterBands, limiterGains, interpolFreq, smoothingMode);
    }

    /// <summary>
    /// True when a field whose change resets the SBR system differs (4.6.18.3.1, p700): start, stop, freq_scale, alter_scale, xover, noise_bands.
    /// </summary>
    public bool ResetFieldsDiffer(in SbrHeader other) =>
        StartFreq != other.StartFreq || StopFreq != other.StopFreq || FreqScale != other.FreqScale || AlterScale != other.AlterScale
        || XoverBand != other.XoverBand || NoiseBands != other.NoiseBands;
}

/// <summary>The SBR CRC (bs_sbr_crc_bits, semantics of Table 4.62): G10(x) = x^10 + x^9 + x^5 + x^4 + x + 1, initial value 0.</summary>
internal static class SbrCrc10
{
    private const int Polynomial = 0x233;

    /// <summary>The CRC of bits [<paramref name="startBit"/>, <paramref name="endBit"/>) of <paramref name="data"/>, MSB first.</summary>
    public static int Compute(ReadOnlySpan<byte> data, int startBit, int endBit)
    {
        int crc = 0;
        for (int bit = startBit; bit < endBit; bit++)
        {
            int input = data[bit >> 3] >> (7 - (bit & 7)) & 1;
            int feedback = (crc >> 9 & 1) ^ input;
            crc = crc << 1 & 0x3ff;
            if (feedback != 0) crc ^= Polynomial & 0x3ff;
        }
        return crc;
    }
}
