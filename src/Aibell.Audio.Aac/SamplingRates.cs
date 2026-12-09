namespace Aibell.Audio.Aac;

/// <summary>The sampling_frequency_index table of ISO/IEC 14496-3 subclause 1.6.3.4 (Table 1.18).</summary>
public static class SamplingRates
{
    private static readonly int[] Rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    public static int Count => Rates.Length;

    public static int FromIndex(int index) => (uint)index < (uint)Rates.Length ? Rates[index] : throw new AacException("The AAC sampling frequency index is reserved.");

    public static int ToIndex(int rate) => Array.IndexOf(Rates, rate);

    // Table 4.82 (ISO/IEC 14496-3, 4.5.1.1): the lower bound of the frequency range each table rate serves, from 96,000 Hz down to 8,000 Hz.
    private static readonly int[] TableThresholds = [92017, 75132, 55426, 46009, 37566, 27713, 23004, 18783, 13856, 11502, 9391, 0];

    /// <summary>
    /// The index (0 to 11) of the scalefactor-band, TNS and SBR tables that serve <paramref name="rate"/> (Table 4.82): the rate's own index for
    /// the standard rates, the 8,000 Hz tables for 7,350 Hz, and the nearest range for any other rate.
    /// </summary>
    public static int TableIndex(int rate)
    {
        int index = 0;
        while (rate < TableThresholds[index]) index++;
        return index;
    }

    /// <summary>The table index for a sampling frequency index: itself, except 7,350 Hz (index 12), which uses the 8,000 Hz tables.</summary>
    public static int TableIndexOf(int samplingIndex) => samplingIndex == 12 ? 11 : samplingIndex;

    /// <summary>The rate whose tables serve <paramref name="rate"/> (Table 4.82): 8,000 Hz for 7,350 Hz, 24,000 Hz for 23,999 Hz.</summary>
    public static int NominalRate(int rate) => Rates[TableIndex(rate)];
}
