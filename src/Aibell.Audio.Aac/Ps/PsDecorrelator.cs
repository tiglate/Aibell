namespace Aibell.Audio.Aac;

/// <summary>
/// The PS decorrelator (8.6.4.5, p1148-1153): a three-link fractional-delay all-pass below NR_ALLPASS_BANDS, a 14- or 1-slot delay above, and
/// transient reduction from per-parameter-band power. All state is preallocated for the 91-band grid; nothing allocates per frame.
/// </summary>
internal sealed class PsDecorrelator
{
    private const int Slots = PsFrame.Slots;
    private const int MaxBands = PsHybrid.Bands34;
    private const int MaxParameterBands = 34;
    private const int Links = 3;
    private const int PreDelay = 2;
    private const int LongDelay = 14;

    // Per-grid filter coefficients: φ(k), Q(k, m) and a(m)·g(k).
    private readonly Grid grid20 = new(20);
    private readonly Grid grid34 = new(34);

    // State, band-major: the 2-slot pre-delay, the w history of each link (ring of its delay), the long delay (ring of 14).
    private readonly float[] preRe = new float[MaxBands * PreDelay], preIm = new float[MaxBands * PreDelay];
    private readonly float[][] linkRe = new float[Links][], linkIm = new float[Links][];
    private readonly float[] delayRe = new float[MaxBands * LongDelay], delayIm = new float[MaxBands * LongDelay];
    private readonly int[] linkPos = new int[Links];
    private int prePos;
    private int delayPos;

    // Transient detection state per parameter band.
    private readonly double[] peak = new double[MaxParameterBands];
    private readonly double[] smooth = new double[MaxParameterBands];
    private readonly double[] smoothDiff = new double[MaxParameterBands];
    private readonly double[] power = new double[MaxParameterBands * Slots];

    /// <summary>Off only in tests, to observe H_k alone.</summary>
    internal bool TransientReduction { get; set; } = true;

    /// <summary>G_TransientRatio(i, n) of the last frame, parameter-band-major (for tests).</summary>
    internal readonly float[] TransientGain = new float[MaxParameterBands * Slots];

    public PsDecorrelator()
    {
        for (int m = 0; m < Links; m++)
        {
            int d = PsTables.LinkDelay[m];
            linkRe[m] = new float[MaxBands * d];
            linkIm[m] = new float[MaxBands * d];
        }
    }

    private sealed class Grid
    {
        public readonly int Bands, AllpassBands, ShortDelayBand, ParameterBands;
        public readonly int[] Map;
        public readonly float[] PhiRe, PhiIm;
        public readonly float[][] QRe = new float[Links][], QIm = new float[Links][], Gain = new float[Links][];

        public Grid(int stereoBands)
        {
            bool wide = stereoBands == 34;
            Bands = PsHybrid.Bands(stereoBands);
            AllpassBands = wide ? 50 : 30;
            ShortDelayBand = wide ? 62 : 42;
            ParameterBands = wide ? 34 : 20;
            Map = wide ? PsTables.Band34 : PsTables.Band20;
            int cutoff = wide ? 32 : 10;
            PhiRe = new float[AllpassBands];
            PhiIm = new float[AllpassBands];
            for (int m = 0; m < Links; m++)
            {
                QRe[m] = new float[AllpassBands];
                QIm[m] = new float[AllpassBands];
                Gain[m] = new float[AllpassBands];
            }
            for (int k = 0; k < AllpassBands; k++)
            {
                double centre = PsTables.Centre(k, stereoBands);
                double phi = -Math.PI * PsTables.PhiFractionalDelay * centre;
                PhiRe[k] = (float)Math.Cos(phi);
                PhiIm[k] = (float)Math.Sin(phi);
                double slope = k > cutoff ? Math.Max(0, 1 - PsTables.DecaySlope * (k - cutoff)) : 1;
                for (int m = 0; m < Links; m++)
                {
                    double q = -Math.PI * PsTables.FractionalDelay[m] * centre;
                    QRe[m][k] = (float)Math.Cos(q);
                    QIm[m][k] = (float)Math.Sin(q);
                    Gain[m][k] = (float)(PsTables.LinkCoefficient[m] * slope);
                }
            }
        }
    }

    /// <summary>Zeroes every delay line and the transient detector (a fresh instance, a grid change, P49, P7).</summary>
    public void Reset()
    {
        Array.Clear(preRe);
        Array.Clear(preIm);
        for (int m = 0; m < Links; m++)
        {
            Array.Clear(linkRe[m]);
            Array.Clear(linkIm[m]);
        }
        Array.Clear(delayRe);
        Array.Clear(delayIm);
        Array.Clear(peak);
        Array.Clear(smooth);
        Array.Clear(smoothDiff);
    }

    /// <summary>
    /// The partial reset of 8.A.3 (p1166): zeroes the filter state of hybrid bands <paramref name="from"/> and up, which carry no SBR output.
    /// </summary>
    public void ResetFrom(int from, int stereoBands)
    {
        int bands = PsHybrid.Bands(stereoBands);
        if (from >= bands) return;
        from = Math.Max(0, from);
        preRe.AsSpan(from * PreDelay, (bands - from) * PreDelay).Clear();
        preIm.AsSpan(from * PreDelay, (bands - from) * PreDelay).Clear();
        for (int m = 0; m < Links; m++)
        {
            int d = PsTables.LinkDelay[m];
            linkRe[m].AsSpan(from * d, (bands - from) * d).Clear();
            linkIm[m].AsSpan(from * d, (bands - from) * d).Clear();
        }
        delayRe.AsSpan(from * LongDelay, (bands - from) * LongDelay).Clear();
        delayIm.AsSpan(from * LongDelay, (bands - from) * LongDelay).Clear();
    }

    /// <summary>d_k(n) = G_TransientRatioMapped(k, n)·(H_k ∗ s_k)(n) for one frame of 32 slots (band-major, <see cref="PsHybrid.Slots"/> per band).</summary>
    public void Process(ReadOnlySpan<float> sRe, ReadOnlySpan<float> sIm, int stereoBands, Span<float> dRe, Span<float> dIm)
    {
        Grid g = stereoBands == 34 ? grid34 : grid20;
        if (TransientReduction) Transients(sRe, sIm, g);
        else TransientGain.AsSpan().Fill(1f);
        for (int n = 0; n < Slots; n++)
        {
            int pre = prePos;
            for (int k = 0; k < g.Bands; k++)
            {
                int at = k * Slots + n;
                float xr = sRe[at], xi = sIm[at];
                float yr, yi;
                if (k < g.AllpassBands)
                {
                    // z^−2 then φ: the delayed sample leaves the 2-slot ring as the new one enters.
                    int p = k * PreDelay + pre;
                    float dr = preRe[p], di = preIm[p];
                    preRe[p] = xr;
                    preIm[p] = xi;
                    yr = dr * g.PhiRe[k] - di * g.PhiIm[k];
                    yi = dr * g.PhiIm[k] + di * g.PhiRe[k];
                    // Each link: w(n) = x(n) + a·g·Q·w(n − d); y(n) = Q·w(n − d) − a·g·w(n).
                    for (int m = 0; m < Links; m++)
                    {
                        int d = PsTables.LinkDelay[m];
                        int slot = k * d + linkPos[m];
                        float or = linkRe[m][slot], oi = linkIm[m][slot];
                        float qr = g.QRe[m][k], qi = g.QIm[m][k], a = g.Gain[m][k];
                        float qwr = qr * or - qi * oi, qwi = qr * oi + qi * or;
                        float wr = yr + a * qwr, wi = yi + a * qwi;
                        linkRe[m][slot] = wr;
                        linkIm[m][slot] = wi;
                        yr = qwr - a * wr;
                        yi = qwi - a * wi;
                    }
                }
                else
                {
                    int length = k < g.ShortDelayBand ? LongDelay : 1;
                    int p = k * LongDelay + (length == 1 ? 0 : delayPos);
                    yr = delayRe[p];
                    yi = delayIm[p];
                    delayRe[p] = xr;
                    delayIm[p] = xi;
                }
                float gain = TransientGain[PsTables.ParameterBand(g.Map, k) * Slots + n];
                dRe[at] = gain * yr;
                dIm[at] = gain * yi;
            }
            prePos = (prePos + 1) % PreDelay;
            for (int m = 0; m < Links; m++) linkPos[m] = (linkPos[m] + 1) % PsTables.LinkDelay[m];
            delayPos = (delayPos + 1) % LongDelay;
        }
    }

    // 8.6.4.5.3: P(i, n) per parameter band, peak decay, one-pole smoothing, and the attenuator γ·smoothed(peak − P) vs smoothed P.
    private void Transients(ReadOnlySpan<float> sRe, ReadOnlySpan<float> sIm, Grid g)
    {
        Array.Clear(power);
        for (int k = 0; k < g.Bands; k++)
        {
            int row = PsTables.ParameterBand(g.Map, k) * Slots;
            for (int n = 0; n < Slots; n++)
            {
                float r = sRe[k * Slots + n], i = sIm[k * Slots + n];
                power[row + n] += r * r + i * i;
            }
        }
        const double a = PsTables.SmoothCoefficient;
        for (int i = 0; i < g.ParameterBands; i++)
        {
            for (int n = 0; n < Slots; n++)
            {
                double p = power[i * Slots + n];
                double decayed = PsTables.PeakDecay * peak[i];
                peak[i] = decayed < p ? p : decayed;
                smooth[i] = a * p + (1 - a) * smooth[i];
                smoothDiff[i] = a * (peak[i] - p) + (1 - a) * smoothDiff[i];
                double impact = PsTables.TransientImpact * smoothDiff[i];
                TransientGain[i * Slots + n] = impact > smooth[i] ? (float)(smooth[i] / impact) : 1f;
            }
        }
    }
}
