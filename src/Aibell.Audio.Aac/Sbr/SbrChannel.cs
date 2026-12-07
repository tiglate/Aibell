namespace Aibell.Audio.Aac;

/// <summary>
/// One SBR channel's frame data: the grid, the delta flags, invf, the reconstructed envelope and noise indices and their dequantised values,
/// and the sinusoid flags. An element keeps a committed and a working copy per channel and swaps them when a frame is accepted, so a rejected
/// frame leaves the committed rows, the predictor base of the next frame, untouched (P31).
/// </summary>
internal sealed class SbrChannel
{
    /// <summary>Row stride of <see cref="Envelope"/> and <see cref="EnvelopeOrig"/>: one row per envelope, indexed by band.</summary>
    public const int Stride = SbrFrequencyTables.MaxBands;

    public const int NoiseStride = SbrFrequencyTables.MaxNoiseBands;

    public readonly SbrGrid Grid = new();

    public readonly int[] DfEnv = new int[SbrGrid.MaxEnvelopes];

    public readonly int[] DfNoise = new int[SbrGrid.MaxNoiseFloors];

    public readonly int[] InvfMode = new int[SbrFrequencyTables.MaxNoiseBands];

    /// <summary>bs_invf_mode of the previous accepted frame (bs_invf_mode′ of Table 4.175, used from S5).</summary>
    public readonly int[] PreviousInvfMode = new int[SbrFrequencyTables.MaxNoiseBands];

    /// <summary>E(k, l) at [l·Stride + k]: reconstructed indices (level, or balance for the second channel of a coupled pair).</summary>
    public readonly int[] Envelope = new int[SbrGrid.MaxEnvelopes * Stride];

    /// <summary>Q(k, l) at [l·NoiseStride + k].</summary>
    public readonly int[] Noise = new int[SbrGrid.MaxNoiseFloors * NoiseStride];

    /// <summary>E_Orig(k, l) after dequantisation (and coupling), at [l·Stride + k] (p712-713).</summary>
    public readonly double[] EnvelopeOrig = new double[SbrGrid.MaxEnvelopes * Stride];

    /// <summary>Q_Orig(k, l) after dequantisation (and coupling), at [l·NoiseStride + k].</summary>
    public readonly double[] NoiseOrig = new double[SbrGrid.MaxNoiseFloors * NoiseStride];

    public bool AddHarmonicFlag;

    /// <summary>bs_add_harmonic per high band (all zero when the flag is 0).</summary>
    public readonly bool[] AddHarmonic = new bool[SbrFrequencyTables.MaxBands];

    /// <summary>This frame's amp_res after the FIXFIX one-envelope override (Review G30).</summary>
    public int AmpRes;

    /// <summary>The last envelope row is a trusted base for a time delta at l = 0 (committed copy only; P28).</summary>
    public bool EnvelopeRowValid;

    /// <summary>The last noise row is a trusted base for a time delta at l = 0 (committed copy only; P28).</summary>
    public bool NoiseRowValid;

    /// <summary>The number of bands of envelope row <paramref name="l"/>: NHigh or NLow by r(l).</summary>
    public int Bands(SbrFrequencyTables tables, int l) => Grid.FreqRes[l] != 0 ? tables.NHigh : tables.NLow;
}
