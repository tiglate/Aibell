namespace Aibell.Audio.Aac;

/// <summary>
/// The backward-adaptive predictors of AAC Main (ISO/IEC 13818-7 clause 13, referenced by ISO/IEC 14496-3 4.6.6) for one channel: a second-order
/// lattice predictor per spectral line below PRED_SFB_MAX, adapted every long frame from the reconstructed values.
/// </summary>
/// <remarks>
/// <para>Arithmetic follows 13.3.2.2: single precision with round-to-nearest-even for every intermediate result (no wider intermediates and no fused
/// multiply-add; .NET's scalar float operations are IEEE single), the six state variables stored as the 16 most significant bits of their float
/// (truncated), the estimate rounded to 16 bits with <c>flt_round_inf</c> before any use (13.3.2.3), and b/VAR taken from the two tables of
/// <c>make_inv_tables</c> (13.3.2.4), which give 0 for VAR below 2. The spec fixes these operations but not the order of every product; the order
/// here is the equations' own, left to right.</para>
/// </remarks>
internal sealed class MainPredictor
{
    public const int MaxPredictors = 672;
    private const float Alpha = 0.90625f;
    private const float A = 0.953125f;
    private const float B = 0.953125f;
    private const int ResetGroups = 30;

    /// <summary>PRED_SFB_MAX per sampling-frequency table index (13818-7 Table 62; 7.35 kHz uses the 8 kHz tables).</summary>
    public static readonly int[] PredSfbMax = [33, 33, 38, 40, 40, 40, 41, 41, 37, 37, 37, 34];

    private static readonly float[] MantissaTable = BuildMantissaTable();
    private static readonly float[] ExponentTable = BuildExponentTable();

    private readonly float[] r0 = new float[MaxPredictors];
    private readonly float[] r1 = new float[MaxPredictors];
    private readonly float[] cor0 = new float[MaxPredictors];
    private readonly float[] cor1 = new float[MaxPredictors];
    private readonly float[] var0 = new float[MaxPredictors];
    private readonly float[] var1 = new float[MaxPredictors];

    public MainPredictor() => Reset();

    /// <summary>Initialises every predictor (13.3.3): r0 = r1 = 0, COR1 = COR2 = 0, VAR1 = VAR2 = 1.</summary>
    public void Reset()
    {
        Array.Clear(r0);
        Array.Clear(r1);
        Array.Clear(cor0);
        Array.Clear(cor1);
        Array.Fill(var0, 1f);
        Array.Fill(var1, 1f);
    }

    /// <summary>
    /// Runs the predictors of one long frame over <paramref name="spectrum"/> (the scaled, inversely quantized values after M/S and intensity stereo):
    /// bands whose prediction is on get the estimate added, every predictor below PRED_SFB_MAX adapts to the reconstructed value, then the signalled
    /// reset group (13.3.3) and the predictors of noise-substituted bands (14496-3 4.6.13.4) are initialised. A short frame resets the whole bank.
    /// <paramref name="intensityOff"/> is true for the right channel of a pair, whose intensity bands are never predicted (13818-7 12.2.4).
    /// Returns the bands that were predicted.
    /// </summary>
    public int Apply(Span<float> spectrum, ChannelStream stream, IcsInfo info, int tableIndex, bool intensityOff, bool ignore = false)
    {
        if (info.IsShort)
        {
            Reset();
            return 0;
        }
        int bands = PredSfbMax[tableIndex];
        int[] offsets = info.SwbOffset;
        int predicted = 0;
        for (int sfb = 0; sfb < bands; sfb++)
        {
            bool noise = sfb < info.MaxSfb && stream.IsNoise(0, sfb);
            bool used = !ignore && info.PredictorDataPresent && info.PredictionUsed[sfb] && !noise && !(intensityOff && sfb < info.MaxSfb && stream.IsIntensity(0, sfb));
            if (used) predicted++;
            for (int k = offsets[sfb]; k < offsets[sfb + 1]; k++) spectrum[k] = Run(k, spectrum[k], used);
            if (noise) ResetRange(offsets[sfb], offsets[sfb + 1]);
        }
        if (info.PredictorDataPresent && info.PredictorReset)
        {
            for (int k = info.PredictorResetGroup - 1; k < offsets[bands]; k += ResetGroups) ResetRange(k, k + 1);
        }
        return predicted;
    }

    // One predictor (13.3.2.1): the estimate from the stored state, the reconstruction, then the LMS update of the state.
    private float Run(int k, float received, bool used)
    {
        float state0 = r0[k], state1 = r1[k];
        float k1 = cor0[k] * InverseVariance(var0[k]);
        float k2 = cor1[k] * InverseVariance(var1[k]);
        float estimate = RoundInf(k1 * state0 + k2 * state1);
        float reconstructed = used ? estimate + received : received;

        float e0 = reconstructed;
        float e1 = e0 - k1 * state0;
        cor0[k] = Truncate(Alpha * cor0[k] + state0 * e0);
        var0[k] = Truncate(Alpha * var0[k] + 0.5f * (state0 * state0 + e0 * e0));
        cor1[k] = Truncate(Alpha * cor1[k] + state1 * e1);
        var1[k] = Truncate(Alpha * var1[k] + 0.5f * (state1 * state1 + e1 * e1));
        r1[k] = Truncate(A * (state0 - k1 * e0));
        r0[k] = Truncate(A * e0);
        return reconstructed;
    }

    private void ResetRange(int from, int to)
    {
        for (int k = from; k < to; k++)
        {
            r0[k] = r1[k] = cor0[k] = cor1[k] = 0f;
            var0[k] = var1[k] = 1f;
        }
    }

    // b / VAR rounded to 16 bits through the tables: the 7 mantissa bits and the exponent of the (truncated) variance.
    private static float InverseVariance(float variance)
    {
        int bits = BitConverter.SingleToInt32Bits(variance);
        return MantissaTable[bits >> 16 & 0x7F] * ExponentTable[bits >> 23 & 0xFF];
    }

    /// <summary>The 16 most significant bits of a float: what the state variables keep (13.3.2.2).</summary>
    internal static float Truncate(float value) => BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(value) & unchecked((int)0xFFFF0000));

    /// <summary><c>flt_round_inf</c> (13.3.2.3): to a 7-bit mantissa, half a unit rounded away from zero, by adding the unit and the elided one.</summary>
    internal static float RoundInf(float value)
    {
        int bits = BitConverter.SingleToInt32Bits(value);
        int truncated = bits & unchecked((int)0xFFFF0000);
        if ((bits & 0x8000) == 0) return BitConverter.Int32BitsToSingle(truncated);
        int signExponent = truncated & unchecked((int)0xFF800000);
        float unit = BitConverter.Int32BitsToSingle(signExponent | 0x00010000);
        float elided = BitConverter.Int32BitsToSingle(signExponent);
        return BitConverter.Int32BitsToSingle(truncated) + unit - elided;
    }

    // make_inv_tables (13.3.2.4): b / 1.m rounded to 16 bits for the 128 mantissas, and 1 / 2^e for exponents above 1.0 (0 otherwise).
    private static float[] BuildMantissaTable()
    {
        float[] table = new float[128];
        for (int i = 0; i < table.Length; i++)
        {
            float divisor = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(1f) + (i << 16));
            table[i] = RoundEven(B / divisor);
        }
        return table;
    }

    private static float[] BuildExponentTable()
    {
        float[] table = new float[256];
        for (int i = 0; i < table.Length; i++)
        {
            float power = BitConverter.Int32BitsToSingle(i << 23);
            table[i] = power > 1f ? 1f / power : 0f;
        }
        return table;
    }

    // flt_round_even as 13.3.2.4 writes it, for the table's values (b / 1.m lies in (0.47, 0.96]): to 8 significant bits.
    private static float RoundEven(float value)
    {
        int exponent = (int)Math.Floor(Math.Log2(value)) + 1; // frexp: value = m * 2^exponent with m in [0.5, 1)
        float scaled = value * (1 << (8 - exponent));
        int whole = (int)scaled;
        if (scaled - whole >= 0.5f) whole++;
        if (scaled - whole == 0.5f) whole &= -2;
        return (float)whole / (1 << (8 - exponent));
    }
}
