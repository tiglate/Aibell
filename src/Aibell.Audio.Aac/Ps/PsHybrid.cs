namespace Aibell.Audio.Aac;

/// <summary>
/// The PS hybrid filterbank (8.6.4.3, p1142-1147; Tables 8.36-8.38, Figures 8.20-8.23): the lowest 3 (10/20-band grid) or 5 (34-band grid)
/// QMF bands are split by 13-tap linear-phase filters into 10 or 32 sub-subbands; the other bands pass through. Run on SBR's QMF matrix with
/// the six X_Low look-ahead slots (8.A.3, p1166), the filters are centred and add no delay. Synthesis adds each split band's sub-subbands back
/// (Figures 8.21/8.23), which restores the QMF band exactly (the prototypes are Nyquist filters: Q·g[6] = 1, other taps at multiples of Q zero).
/// </summary>
/// <remarks>
/// Layout: QMF input is band-major with <see cref="InputStride"/> slots per band (slots 0..31, plus 32..37 for bands 0..4); hybrid output is
/// band-major with <see cref="PsFrame.Slots"/> slots per hybrid band. The 6-slot history of bands 0..4 is kept whatever the grid, so a grid
/// change needs no refill (§7 PS2).
/// </remarks>
internal sealed class PsHybrid
{
    public const int Slots = PsFrame.Slots;
    public const int LookAhead = 6;
    public const int InputStride = Slots + LookAhead;
    public const int SplitBands = 5;
    public const int Bands20 = 71;
    public const int Bands34 = 91;
    private const int Taps = 13;
    private const int Centre = 6;

    // Table 8.37 (10/20 bands): g0 for Q = 8, g1,2 for Q = 2.
    private static readonly double[] G20Q8 =
    [
        0.00746082949812, 0.02270420949825, 0.04546865930473, 0.07266113929591, 0.09885108575264, 0.11793710567217, 0.125,
        0.11793710567217, 0.09885108575264, 0.07266113929591, 0.04546865930473, 0.02270420949825, 0.00746082949812,
    ];

    private static readonly double[] G20Q2 =
    [
        0, 0.01899487526049, 0, -0.07293139167538, 0, 0.30596630545168, 0.5, 0.30596630545168, 0, -0.07293139167538, 0, 0.01899487526049, 0,
    ];

    // Table 8.38 (34 bands): g0 for Q = 12, g1 for Q = 8, g2,3,4 for Q = 4.
    private static readonly double[] G34Q12 =
    [
        0.04081179924692, 0.03812810994926, 0.05144908135699, 0.06399831151592, 0.07428313801106, 0.08100347892914, 0.08333333333333,
        0.08100347892914, 0.07428313801106, 0.06399831151592, 0.05144908135699, 0.03812810994926, 0.04081179924692,
    ];

    private static readonly double[] G34Q8 =
    [
        0.01565675600122, 0.03752716391991, 0.05417891378782, 0.08417044116767, 0.10307344158036, 0.12222452249753, 0.125,
        0.12222452249753, 0.10307344158036, 0.08417044116767, 0.05417891378782, 0.03752716391991, 0.01565675600122,
    ];

    private static readonly double[] G34Q4 =
    [
        -0.05908211155639, -0.04871498374946, 0, 0.07778723915851, 0.16486303567403, 0.23279856662996, 0.25, 0.23279856662996,
        0.16486303567403, 0.07778723915851, 0, -0.04871498374946, -0.05908211155639,
    ];

    /// <summary>One split filter: the taps of G_q^p, applied as s(n) = Σ_i G(i)·x(n + 6 − i), and the hybrid band it feeds.</summary>
    private readonly record struct Filter(int Qmf, int Target, float[] Re, float[] Im);

    // 10/20 grid (Figure 8.20): QMF 0 gives G6 → s0, G7 → s1, G0 → s2, G1 → s3, G2 + G5 → s4, G3 + G4 → s5; QMF 1 gives G0 → s7, G1 → s6;
    // QMF 2 gives G0 → s8, G1 → s9; QMF k ≥ 3 → s(k + 7).
    private static readonly Filter[] Filters20 = Build20();

    // 34 grid (Figure 8.22): QMF 0..4 split 12/8/4/4/4 in order into s0..s31; QMF k ≥ 5 → s(k + 27).
    private static readonly Filter[] Filters34 = Build34();

    private readonly float[] historyRe = new float[SplitBands * LookAhead];
    private readonly float[] historyIm = new float[SplitBands * LookAhead];
    private readonly float[] lineRe = new float[LookAhead + InputStride];
    private readonly float[] lineIm = new float[LookAhead + InputStride];

    /// <summary>Hybrid bands of a grid: 71 (10/20 stereo bands) or 91 (34).</summary>
    public static int Bands(int stereoBands) => stereoBands == 34 ? Bands34 : Bands20;

    /// <summary>The QMF band a hybrid band belongs to (for the synthesis adders and the kmax partial reset).</summary>
    public static int QmfOf(int hybrid, int stereoBands)
    {
        if (stereoBands == 34)
        {
            return hybrid switch { < 12 => 0, < 20 => 1, < 24 => 2, < 28 => 3, < 32 => 4, _ => hybrid - 27 };
        }
        return hybrid switch { < 6 => 0, < 8 => 1, < 10 => 2, _ => hybrid - 7 };
    }

    public void Reset()
    {
        Array.Clear(historyRe);
        Array.Clear(historyIm);
    }

    /// <summary>
    /// Splits one frame. <paramref name="xRe"/>/<paramref name="xIm"/> hold 64 QMF bands × <see cref="InputStride"/> slots (look-ahead slots
    /// read only for bands 0..4); <paramref name="sRe"/>/<paramref name="sIm"/> receive <see cref="Bands"/> × 32 hybrid samples.
    /// </summary>
    public void Analyse(ReadOnlySpan<float> xRe, ReadOnlySpan<float> xIm, int stereoBands, Span<float> sRe, Span<float> sIm)
    {
        Filter[] filters = stereoBands == 34 ? Filters34 : Filters20;
        int split = stereoBands == 34 ? 5 : 3;
        int hybridOffset = stereoBands == 34 ? 27 : 7;
        sRe[..(Bands(stereoBands) * Slots)].Clear();
        sIm[..(Bands(stereoBands) * Slots)].Clear();
        int filter = 0;
        for (int p = 0; p < SplitBands; p++)
        {
            // The line holds x(−6..37): the previous frame's slots 26..31, then this frame's 38 input slots.
            historyRe.AsSpan(p * LookAhead, LookAhead).CopyTo(lineRe);
            historyIm.AsSpan(p * LookAhead, LookAhead).CopyTo(lineIm);
            xRe.Slice(p * InputStride, InputStride).CopyTo(lineRe.AsSpan(LookAhead));
            xIm.Slice(p * InputStride, InputStride).CopyTo(lineIm.AsSpan(LookAhead));
            // Keep slots 26..31 for the next frame, whichever grid runs now.
            lineRe.AsSpan(Slots, LookAhead).CopyTo(historyRe.AsSpan(p * LookAhead));
            lineIm.AsSpan(Slots, LookAhead).CopyTo(historyIm.AsSpan(p * LookAhead));
            if (p >= split) continue;
            for (; filter < filters.Length && filters[filter].Qmf == p; filter++) Convolve(filters[filter], sRe, sIm);
        }
        for (int k = split; k < 64; k++)
        {
            int target = (k + hybridOffset) * Slots;
            xRe.Slice(k * InputStride, Slots).CopyTo(sRe.Slice(target, Slots));
            xIm.Slice(k * InputStride, Slots).CopyTo(sIm.Slice(target, Slots));
        }
    }

    // s(n) += Σ_i G(i)·x(n + 6 − i) for n = 0..31; x(m) is line[m + 6]. Adding lets two filters share a hybrid band (s4, s5 of the 20 grid).
    private void Convolve(in Filter filter, Span<float> sRe, Span<float> sIm)
    {
        Span<float> outRe = sRe.Slice(filter.Target * Slots, Slots);
        Span<float> outIm = sIm.Slice(filter.Target * Slots, Slots);
        float[] gRe = filter.Re, gIm = filter.Im;
        for (int n = 0; n < Slots; n++)
        {
            float accRe = 0, accIm = 0;
            int top = n + 2 * Centre;
            for (int i = 0; i < Taps; i++)
            {
                float vr = lineRe[top - i], vi = lineIm[top - i];
                accRe += gRe[i] * vr - gIm[i] * vi;
                accIm += gRe[i] * vi + gIm[i] * vr;
            }
            outRe[n] += accRe;
            outIm[n] += accIm;
        }
    }

    /// <summary>The hybrid synthesis adders: QMF band k is the sum of its hybrid bands. Writes 64 × 32 band-major QMF samples.</summary>
    public static void Synthesise(ReadOnlySpan<float> sRe, ReadOnlySpan<float> sIm, int stereoBands, Span<float> xRe, Span<float> xIm)
    {
        xRe[..(64 * Slots)].Clear();
        xIm[..(64 * Slots)].Clear();
        int bands = Bands(stereoBands);
        for (int k = 0; k < bands; k++)
        {
            int qmf = QmfOf(k, stereoBands) * Slots;
            ReadOnlySpan<float> fromRe = sRe.Slice(k * Slots, Slots), fromIm = sIm.Slice(k * Slots, Slots);
            Span<float> toRe = xRe.Slice(qmf, Slots), toIm = xIm.Slice(qmf, Slots);
            for (int n = 0; n < Slots; n++)
            {
                toRe[n] += fromRe[n];
                toIm[n] += fromIm[n];
            }
        }
    }

    private static Filter TypeA(int qmf, int target, double[] g, int q, int count)
    {
        float[] re = new float[Taps], im = new float[Taps];
        for (int n = 0; n < Taps; n++)
        {
            double phase = 2 * Math.PI / count * (q + 0.5) * (n - Centre);
            re[n] = (float)(g[n] * Math.Cos(phase));
            im[n] = (float)(g[n] * Math.Sin(phase));
        }
        return new Filter(qmf, target, re, im);
    }

    private static Filter TypeB(int qmf, int target, double[] g, int q, int count)
    {
        float[] re = new float[Taps];
        for (int n = 0; n < Taps; n++) re[n] = (float)(g[n] * Math.Cos(2 * Math.PI / count * q * (n - Centre)));
        return new Filter(qmf, target, re, new float[Taps]);
    }

    private static Filter[] Build20()
    {
        int[] targets = [2, 3, 4, 5, 5, 4, 0, 1];
        List<Filter> filters = [];
        for (int q = 0; q < 8; q++) filters.Add(TypeA(0, targets[q], G20Q8, q, 8));
        filters.Add(TypeB(1, 7, G20Q2, 0, 2));
        filters.Add(TypeB(1, 6, G20Q2, 1, 2));
        filters.Add(TypeB(2, 8, G20Q2, 0, 2));
        filters.Add(TypeB(2, 9, G20Q2, 1, 2));
        return [.. filters];
    }

    private static Filter[] Build34()
    {
        List<Filter> filters = [];
        (int Count, double[] G, int First)[] splits = [(12, G34Q12, 0), (8, G34Q8, 12), (4, G34Q4, 20), (4, G34Q4, 24), (4, G34Q4, 28)];
        for (int p = 0; p < splits.Length; p++)
        {
            (int count, double[] g, int first) = splits[p];
            for (int q = 0; q < count; q++) filters.Add(TypeA(p, first + q, g, q, count));
        }
        return [.. filters];
    }
}
