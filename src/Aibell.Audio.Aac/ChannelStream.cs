namespace Aibell.Audio.Aac;

internal enum WindowSequence
{
    OnlyLong = 0,
    LongStart = 1,
    EightShort = 2,
    LongStop = 3
}

/// <summary>ics_info(): the window layout shared by a channel or a common-window pair.</summary>
internal sealed class IcsInfo
{
    public WindowSequence Sequence;
    public int WindowShape;
    public int MaxSfb;
    public int NumWindowGroups;
    public int NumWindows;
    public int NumSwb;
    public int[] SwbOffset = [];
    public readonly int[] GroupLength = new int[8];

    // AAC Main prediction side information (13818-7 13.3.1), valid for long windows.
    public bool PredictorDataPresent;
    public bool PredictorReset;
    public int PredictorResetGroup;
    public readonly bool[] PredictionUsed = new bool[64];

    public bool IsShort => Sequence == WindowSequence.EightShort;

    /// <summary>Reads ics_info. <paramref name="tableIndex"/> selects the scalefactor-band tables (0 to 11, Table 4.82).</summary>
    public void Read(ref BitReader reader, int tableIndex, int objectType)
    {
        PredictorDataPresent = false;
        if (reader.ReadFlag()) throw new AacException("The ics_reserved_bit is set.");
        Sequence = (WindowSequence)reader.ReadBits(2);
        WindowShape = reader.ReadBit();
        if (IsShort)
        {
            MaxSfb = (int)reader.ReadBits(4);
            uint grouping = reader.ReadBits(7);
            NumWindows = 8;
            NumWindowGroups = 1;
            GroupLength[0] = 1;
            for (int i = 0; i < 7; i++)
            {
                if ((grouping >> (6 - i) & 1) != 0) GroupLength[NumWindowGroups - 1]++;
                else GroupLength[NumWindowGroups++] = 1;
            }
            SwbOffset = ScaleFactorBandTables.Short[tableIndex];
        }
        else
        {
            MaxSfb = (int)reader.ReadBits(6);
            NumWindows = 1;
            NumWindowGroups = 1;
            GroupLength[0] = 1;
            SwbOffset = ScaleFactorBandTables.Long[tableIndex];
            if (reader.ReadFlag())
            {
                // predictor_data_present: in AAC-LC the flag is forbidden (ISO/IEC 14496-3 4.6.4), so it marks a damaged block that the player
                // conceals rather than a stream it refuses (P5).
                if (objectType != 1) throw new AacException("The predictor_data_present flag is set in an AAC-LC stream, where it is forbidden.");
                PredictorDataPresent = true;
                PredictorReset = reader.ReadFlag();
                if (PredictorReset)
                {
                    PredictorResetGroup = (int)reader.ReadBits(5);
                    if (PredictorResetGroup is 0 or 31) throw new AacException("The predictor reset group number is 0 or 31.");
                }
                int bands = Math.Min(MaxSfb, MainPredictor.PredSfbMax[tableIndex]);
                for (int sfb = 0; sfb < bands; sfb++) PredictionUsed[sfb] = reader.ReadFlag();
                Array.Clear(PredictionUsed, bands, PredictionUsed.Length - bands);
            }
        }
        NumSwb = SwbOffset.Length - 1;
        if (MaxSfb > NumSwb) throw new AacException("max_sfb is larger than the number of scalefactor bands.");
    }
}

/// <summary>
/// Everything one individual_channel_stream() decodes to, in preallocated arrays: codebooks, scalefactors, quantized and
/// reconstructed spectrum, pulse and TNS data. Reused for every frame.
/// </summary>
internal sealed class ChannelStream
{
    public const int BandStride = 64;
    public const int SpectrumLength = 1024;

    public IcsInfo Info = new();
    public readonly IcsInfo OwnInfo;
    public int GlobalGain;
    public readonly byte[] Codebook = new byte[8 * BandStride];
    public readonly int[] ScaleFactor = new int[8 * BandStride];
    public readonly int[] Quantized = new int[SpectrumLength];
    public readonly float[] Spectrum = new float[SpectrumLength];

    public bool PulsePresent;
    public int PulseCount;
    public int PulseStartSfb;
    public readonly int[] PulseOffset = new int[4];
    public readonly int[] PulseAmplitude = new int[4];

    public bool TnsPresent;
    public readonly int[] TnsFilterCount = new int[8];
    public readonly int[] TnsResolution = new int[8];
    public readonly int[,] TnsLength = new int[8, 4];
    public readonly int[,] TnsOrder = new int[8, 4];
    public readonly int[,] TnsDirection = new int[8, 4];
    public readonly int[,] TnsCompress = new int[8, 4];
    public readonly int[,,] TnsCoefficient = new int[8, 4, 32];

    public ChannelStream()
    {
        OwnInfo = Info;
    }

    public bool IsNoise(int group, int sfb) => Codebook[group * BandStride + sfb] == Codebooks.NoiseBook;

    public bool IsIntensity(int group, int sfb) => Codebook[group * BandStride + sfb] >= Codebooks.IntensityBook2;
}
