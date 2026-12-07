namespace Aibell.Audio.Aac;

/// <summary>What one channel frame of the HF stage did, for the statistics.</summary>
internal struct SbrHfReport
{
    public int HfChannels;
    public int BorderMismatches;
    public int UncoveredFrames;
    public int UncoveredSlots;

    /// <summary>Output channels whose synthesised frame was not finite and was flushed (the NaN guard).</summary>
    public int NanFlushes;

    /// <summary>The frame was rendered through parametric stereo.</summary>
    public bool PsRendered;

    /// <summary>Rendered without new ps_data: the installed frame was replayed (Errata D15).</summary>
    public bool PsAbsent;

    /// <summary>Rendered without new ps_data while the installed frame carries a grid change (whose reset is not repeated, P52).</summary>
    public bool PsAbsentAfterGridChange;

    /// <summary>Rendered with IPD/OPD phase cues.</summary>
    public bool PsPhase;

    /// <summary>Rendered on the 34-band grid.</summary>
    public bool PsGrid34;

    /// <summary>Rendered with mixing procedure Rb (ICC modes 3-5).</summary>
    public bool PsRb;
}

/// <summary>
/// The HF generator (4.6.18.6, p724-726) and the HF adjuster (4.6.18.7, p727-732) of one core channel, and the X assembly that feeds its
/// synthesis bank (4.6.18.5, p719-721). Every piece of state the next frame needs (Y′, bwArray′, invf′, G_Temp/Q_Temp, the noise and sine
/// phases, the previous attack, S′IndexMapped) lives here, with preallocated scratch, so channels are independent and a frame allocates nothing.
/// </summary>
/// <remarks>
/// <para>X_Low is the processor's 40-slot analysis buffer (32 bands, slots 0..7 = W′). X_High and Y use 40 slots of 64 bands with the same
/// slot index (l + t_HFAdj), so Y′ slots 34..39 of the previous frame are the overlap read for l &lt; lTemp.</para>
/// <para>Envelope arithmetic is in double (plan §3.1); subband samples are float. Gains are amplitude factors (Errata §10.2). ε0 is the float-path
/// 2^-23 (Errata D11).</para>
/// </remarks>
internal sealed class SbrHfChannel
{
    private const int Bands = SbrFrequencyTables.MaxBands;
    private const int LowBands = QmfAnalysis32.Bands;
    private const int Slots = 40;
    private const int FrameSlots = 32;
    private const int Offset = SbrConstants.HfAdjustmentOffset;
    private const int History = 4;
    private const int MaxSequence = History + Slots;

    private float[] highRe = new float[Slots * Bands];
    private float[] highIm = new float[Slots * Bands];
    private float[] yRe = new float[Slots * Bands];
    private float[] yIm = new float[Slots * Bands];
    private float[] previousYRe = new float[Slots * Bands];
    private float[] previousYIm = new float[Slots * Bands];

    private readonly double[] bandwidth = new double[SbrFrequencyTables.MaxNoiseBands];
    private readonly int[] previousInvf = new int[SbrFrequencyTables.MaxNoiseBands];
    private readonly double[] alpha0Re = new double[LowBands];
    private readonly double[] alpha0Im = new double[LowBands];
    private readonly double[] alpha1Re = new double[LowBands];
    private readonly double[] alpha1Im = new double[LowBands];

    // Per-envelope rows indexed by m = k − kx.
    private readonly double[] eOrig = new double[Bands];
    private readonly double[] qMapped = new double[Bands];
    private readonly double[] eCurr = new double[Bands];
    private readonly double[] gain = new double[Bands];
    private readonly double[] noiseLevel = new double[Bands];
    private readonly double[] sineLevel = new double[Bands];
    private readonly bool[] sineIndex = new bool[Bands];
    private readonly bool[] sineBand = new bool[Bands];

    // G_Temp and Q_Temp: 4 history columns then this frame's assembled slots, [column·64 + m] (P36).
    private readonly double[] gTemp = new double[MaxSequence * Bands];
    private readonly double[] qTemp = new double[MaxSequence * Bands];

    // S′IndexMapped by absolute QMF bin (P38).
    private bool[] previousSine = new bool[Bands];
    private bool[] currentSine = new bool[Bands];

    private int indexNoise;
    private int indexSine;
    private bool previousEndedOnAttack;

    // The previous frame as the X assembly sees it: crossover, width, overlap and the trailing border (start-up: no overlap).
    private int previousKx = LowBands;
    private int previousM;
    private int previousLTemp;
    private int previousTrailing = -1;

    // This frame's assembly: overlap from the previous frame, then the current crossover and width.
    private int overlap;
    private int overlapKx;
    private int overlapM;
    private int currentKx = LowBands;
    private int currentM;

    internal int IndexNoise => indexNoise;
    internal int IndexSine => indexSine;
    internal bool PreviousEndedOnAttack => previousEndedOnAttack;
    internal ReadOnlySpan<double> Bandwidth => bandwidth;
    internal ReadOnlySpan<float> YRe => yRe;
    internal ReadOnlySpan<float> YIm => yIm;
    internal ReadOnlySpan<float> HighRe => highRe;
    internal ReadOnlySpan<float> HighIm => highIm;

    /// <summary>The (G_Temp, Q_Temp) history column <paramref name="column"/> (0 oldest) at m, after the last HF frame.</summary>
    internal (double G, double Q) HistoryAt(int column, int m) => (gTemp[column * Bands + m], qTemp[column * Bands + m]);

    /// <summary>The previous frame's sinusoid flag at absolute QMF bin <paramref name="k"/> (P38).</summary>
    internal bool PreviousSineAt(int k) => previousSine[k];

    /// <summary>Clears every piece of decoder memory (a seek, P7): the next HF frame behaves as on a fresh element.</summary>
    public void Reset()
    {
        Array.Clear(previousYRe);
        Array.Clear(previousYIm);
        Array.Clear(yRe);
        Array.Clear(yIm);
        Array.Clear(bandwidth);
        Array.Clear(previousInvf);
        Array.Clear(gTemp);
        Array.Clear(qTemp);
        Array.Clear(previousSine);
        indexNoise = indexSine = 0;
        previousEndedOnAttack = false;
        previousKx = LowBands;
        previousM = previousLTemp = 0;
        previousTrailing = -1;
        overlap = overlapM = currentM = 0;
        overlapKx = currentKx = LowBands;
    }

    /// <summary>A loss of continuity (concealed or failed block): the sinusoid history no longer describes the previous frame (P38).</summary>
    public void InvalidateHistory() => Array.Clear(previousSine);

    /// <summary>
    /// A frame without HF for this channel (D2, Errata C10): crossover 32 and an empty generated range. The previous overlap still plays for
    /// l &lt; lTemp (P33), W′ stays unmasked (P34), and the phases, chirp, smoothing and sinusoid histories freeze (Review G6); the previous attack
    /// is forgotten (P32).
    /// </summary>
    public void Fallback()
    {
        BeginFrame();
        currentKx = LowBands;
        currentM = 0;
        previousKx = LowBands;
        previousM = 0;
        previousLTemp = 0;
        previousTrailing = -1;
        previousEndedOnAttack = false;
    }

    private void BeginFrame()
    {
        (yRe, previousYRe) = (previousYRe, yRe);
        (yIm, previousYIm) = (previousYIm, yIm);
        Array.Clear(yRe);
        Array.Clear(yIm);
        overlap = previousLTemp;
        overlapKx = previousKx;
        overlapM = previousM;
    }

    /// <summary>
    /// One HF frame: X_Low masking, inverse filtering and patching into X_High, then the envelope adjustment into Y. <paramref name="reset"/> is
    /// the reset flag of p731-732 (a header reset since the last HF frame).
    /// </summary>
    public void Run(float[] lowRe, float[] lowIm, SbrFrequencyTables tables, in SbrHeader header, SbrChannel data, bool reset, ref SbrHfReport report)
    {
        BeginFrame();
        SbrGrid grid = data.Grid;
        int kx = tables.Kx, m = tables.M;
        int first = SbrConstants.Rate * grid.Borders[0];
        int last = SbrConstants.Rate * grid.Borders[grid.NumEnvelopes];

        // X_Low slots 0..7 are W′ masked by k′x (p720); slots 8..39 need no mask since only bands below kx are read.
        if (previousKx < LowBands)
        {
            for (int s = 0; s < SbrConstants.HfGenerationOffset; s++)
            {
                lowRe.AsSpan(s * LowBands + previousKx, LowBands - previousKx).Clear();
                lowIm.AsSpan(s * LowBands + previousKx, LowBands - previousKx).Clear();
            }
        }

        report.HfChannels++;
        if (previousTrailing >= 0 && grid.Borders[0] != previousTrailing - FrameSlots / SbrConstants.Rate) report.BorderMismatches++;
        if (first > overlap)
        {
            report.UncoveredFrames++;
            report.UncoveredSlots += first - overlap;
        }

        UpdateBandwidth(tables, data);
        Predict(lowRe, lowIm, tables.K0);
        Generate(lowRe, lowIm, tables, first, last);
        Adjust(tables, header, data, reset, first);

        currentKx = kx;
        currentM = m;
        previousKx = kx;
        previousM = m;
        previousTrailing = grid.Borders[grid.NumEnvelopes];
        previousLTemp = Math.Max(last - FrameSlots, 0);
        previousEndedOnAttack = grid.LA == grid.NumEnvelopes;
    }

    /// <summary>The highest band X carries this frame, over the overlap and current assemblies (kx + M; 32 on the fallback path), for PS (8.A.3).</summary>
    public int HighBand => Math.Max(currentKx + currentM, overlap > 0 ? overlapKx + overlapM : 0);

    /// <summary>
    /// X(k, l) for output slot <paramref name="l"/> (p721): the previous Y′ over the overlap l &lt; lTemp with the previous crossover and width
    /// (Errata C9), then X_Low below the current crossover, Y inside [kx, kx+M) and zero above.
    /// </summary>
    public void Compose(int l, float[] lowRe, float[] lowIm, Span<float> xRe, Span<float> xIm)
    {
        int kx, end;
        float[] re, im;
        int at;
        if (l < overlap)
        {
            (kx, end, re, im, at) = (overlapKx, overlapKx + overlapM, previousYRe, previousYIm, (l + Offset + FrameSlots) * Bands);
        }
        else
        {
            (kx, end, re, im, at) = (currentKx, currentKx + currentM, yRe, yIm, (l + Offset) * Bands);
        }
        int low = (l + Offset) * LowBands;
        lowRe.AsSpan(low, kx).CopyTo(xRe);
        lowIm.AsSpan(low, kx).CopyTo(xIm);
        re.AsSpan(at + kx, end - kx).CopyTo(xRe[kx..]);
        im.AsSpan(at + kx, end - kx).CopyTo(xIm[kx..]);
        xRe[end..].Clear();
        xIm[end..].Clear();
    }

    // The chirp factors (p724-725, Table 4.175). Positions leaving the noise grid are cleared, so a returning one starts Off/zero (P37).
    private void UpdateBandwidth(SbrFrequencyTables tables, SbrChannel data)
    {
        int nq = tables.NQ;
        for (int i = 0; i < nq; i++)
        {
            int invf = data.InvfMode[i];
            bandwidth[i] = NextBandwidth(previousInvf[i], invf, bandwidth[i]);
            previousInvf[i] = invf;
        }
        for (int i = nq; i < bandwidth.Length; i++)
        {
            bandwidth[i] = 0;
            previousInvf[i] = 0;
        }
    }

    /// <summary>bwArray(i) from bs_invf_mode′, bs_invf_mode and bwArray′ (p724-725, Table 4.175): direction-dependent smoothing, then 1/64 suppression.</summary>
    internal static double NextBandwidth(int previousInvf, int invf, double previous)
    {
        double target = SbrConstants.NewBandwidth[previousInvf * 4 + invf];
        double temp = target < previous ? 0.75 * target + 0.25 * previous : 0.90625 * target + 0.09375 * previous;
        return temp < 0.015625 ? 0 : temp;
    }

    /// <summary>
    /// α0(k), α1(k) by the covariance method (p724) over n = 0..37 of X_Low(k, n − i + t_HFAdj), for every k &lt; k0 (all sources lie below k0).
    /// </summary>
    private void Predict(float[] lowRe, float[] lowIm, int k0)
    {
        for (int k = 0; k < k0; k++) Predictor(lowRe, lowIm, k, out alpha0Re[k], out alpha0Im[k], out alpha1Re[k], out alpha1Im[k]);
    }

    /// <summary>α0 and α1 of band <paramref name="k"/> of a 40-slot, 32-band X_Low buffer (p724).</summary>
    internal static void Predictor(float[] lowRe, float[] lowIm, int k, out double a0Re, out double a0Im, out double a1Re, out double a1Im)
    {
        const int Terms = FrameSlots + 6;
        // x_s = X_Low(k, s): φ(i, j) = Σ_n x_{n+2−i}·conj(x_{n+2−j}).
        double r11 = 0, r22 = 0, r01Re = 0, r01Im = 0, r02Re = 0, r02Im = 0, r12Re = 0, r12Im = 0;
        for (int n = 0; n < Terms; n++)
        {
            double aRe = lowRe[(n + 2) * LowBands + k], aIm = lowIm[(n + 2) * LowBands + k];
            double bRe = lowRe[(n + 1) * LowBands + k], bIm = lowIm[(n + 1) * LowBands + k];
            double cRe = lowRe[n * LowBands + k], cIm = lowIm[n * LowBands + k];
            r11 += bRe * bRe + bIm * bIm;
            r22 += cRe * cRe + cIm * cIm;
            r01Re += aRe * bRe + aIm * bIm;
            r01Im += aIm * bRe - aRe * bIm;
            r02Re += aRe * cRe + aIm * cIm;
            r02Im += aIm * cRe - aRe * cIm;
            r12Re += bRe * cRe + bIm * cIm;
            r12Im += bIm * cRe - bRe * cIm;
        }
        Coefficients(r11, r22, r01Re, r01Im, r02Re, r02Im, r12Re, r12Im, out a0Re, out a0Im, out a1Re, out a1Im);
    }

    /// <summary>α0 and α1 from the covariance elements (p724), both zeroed when either magnitude reaches 4.</summary>
    internal static void Coefficients(double r11, double r22, double r01Re, double r01Im, double r02Re, double r02Im, double r12Re, double r12Im,
        out double a0Re, out double a0Im, out double a1Re, out double a1Im)
    {
        double d = r22 * r11 - (r12Re * r12Re + r12Im * r12Im) / (1 + SbrConstants.EpsilonInverse);
        a1Re = a1Im = 0;
        if (d != 0)
        {
            // (φ01·φ12 − φ02·φ11) / d
            a1Re = (r01Re * r12Re - r01Im * r12Im - r02Re * r11) / d;
            a1Im = (r01Re * r12Im + r01Im * r12Re - r02Im * r11) / d;
        }
        a0Re = a0Im = 0;
        if (r11 != 0)
        {
            // −(φ01 + α1·conj(φ12)) / φ11
            a0Re = -(r01Re + a1Re * r12Re + a1Im * r12Im) / r11;
            a0Im = -(r01Im + a1Im * r12Re - a1Re * r12Im) / r11;
        }
        if (a0Re * a0Re + a0Im * a0Im >= 16 || a1Re * a1Re + a1Im * a1Im >= 16) a0Re = a0Im = a1Re = a1Im = 0;
    }

    // X_High(k, l + 2) for RATE·t_E(0) ≤ l < RATE·t_E(L_E) (p725). Source chooses p; noise table (by destination k) chooses bandwidth; limiter
    // table (by destination k) groups gains (Errata C5, §9.3). Bins of a discarded final patch are zero.
    private void Generate(float[] lowRe, float[] lowIm, SbrFrequencyTables tables, int first, int last)
    {
        int kx = tables.Kx, end = kx + tables.M;
        for (int k = kx; k < end; k++)
        {
            int p = tables.SourceOf[k];
            if (p < 0)
            {
                for (int l = first; l < last; l++) highRe[(l + Offset) * Bands + k] = highIm[(l + Offset) * Bands + k] = 0;
                continue;
            }
            double bw = bandwidth[tables.NoiseBandOf[k]];
            double b0Re = bw * alpha0Re[p], b0Im = bw * alpha0Im[p];
            double bw2 = bw * bw;
            double b1Re = bw2 * alpha1Re[p], b1Im = bw2 * alpha1Im[p];
            for (int l = first; l < last; l++)
            {
                int s = l + Offset;
                double xRe = lowRe[s * LowBands + p], xIm = lowIm[s * LowBands + p];
                double x1Re = lowRe[(s - 1) * LowBands + p], x1Im = lowIm[(s - 1) * LowBands + p];
                double x2Re = lowRe[(s - 2) * LowBands + p], x2Im = lowIm[(s - 2) * LowBands + p];
                highRe[s * Bands + k] = (float)(xRe + b0Re * x1Re - b0Im * x1Im + b1Re * x2Re - b1Im * x2Im);
                highIm[s * Bands + k] = (float)(xIm + b0Re * x1Im + b0Im * x1Re + b1Re * x2Im + b1Im * x2Re);
            }
        }
    }

    // The HF adjuster (p727-732): mapping, E_Curr, levels and gain, limiter, boost, then smoothing and assembly into Y, envelope by envelope.
    private void Adjust(SbrFrequencyTables tables, in SbrHeader header, SbrChannel data, bool reset, int first)
    {
        SbrGrid grid = data.Grid;
        int kx = tables.Kx, m = tables.M, le = grid.NumEnvelopes, la = grid.LA;
        int laPrevious = previousEndedOnAttack ? 0 : -1;
        // h_SL = 4 when bs_smoothing_mode = 0 (p731, Errata C12); the history is kept either way (P36).
        int hsl = header.SmoothingMode == 0 ? History : 0;
        double limGain = SbrConstants.LimiterGain[header.LimiterGains];
        // The reset flag restarts the noise sequence (p732); indexSine is never cleared.
        if (reset) indexNoise = 0;
        Array.Clear(currentSine);

        for (int l = 0; l < le; l++)
        {
            bool attack = l == la || l == laPrevious;
            int start = SbrConstants.Rate * grid.Borders[l], stop = SbrConstants.Rate * grid.Borders[l + 1];
            bool high = grid.FreqRes[l] != 0;
            int[] bandOf = high ? tables.HighBandOf : tables.LowBandOf;
            int[] borders = high ? tables.High : tables.Low;
            int bands = high ? tables.NHigh : tables.NLow;
            int noiseFloor = grid.NumNoiseFloors == 2 && grid.Borders[l] >= grid.NoiseBorders[1] ? 1 : 0;

            Map(tables, data, l, la, bandOf, noiseFloor);
            Flag(borders, bands, kx);
            Measure(highRe, highIm, header.InterpolFreq != 0, borders, bands, kx, m, start, stop, eCurr);

            // Levels and gain (p729, Errata §10.2: amplitude factors).
            double delta = attack ? 0 : 1;
            for (int i = 0; i < m; i++)
            {
                double e = eOrig[i], q = qMapped[i];
                noiseLevel[i] = Math.Sqrt(e * q / (1 + q));
                sineLevel[i] = sineIndex[i] ? Math.Sqrt(e / (1 + q)) : 0;
                double denominator = SbrConstants.Epsilon + eCurr[i];
                gain[i] = sineBand[i] ? Math.Sqrt(e * q / (denominator * (1 + q))) : Math.Sqrt(e / (denominator * (1 + delta * q)));
            }
            Limit(eOrig, eCurr, gain, noiseLevel, sineLevel, tables.Limiter, tables.NL, kx, attack, limGain, SbrConstants.Epsilon0);

            // Smoothing columns (P36): history, then one column per assembled slot.
            if (reset && l == 0)
            {
                for (int c = 0; c < History; c++)
                {
                    gain.AsSpan(0, m).CopyTo(gTemp.AsSpan(c * Bands, m));
                    noiseLevel.AsSpan(0, m).CopyTo(qTemp.AsSpan(c * Bands, m));
                }
            }
            Assemble(kx, m, l, start, stop, first, attack, hsl);
        }

        // Roll the history: the last 4 assembled columns become the next frame's first 4.
        int columns = SbrConstants.Rate * (grid.Borders[le] - grid.Borders[0]);
        Array.Copy(gTemp, columns * Bands, gTemp, 0, History * Bands);
        Array.Copy(qTemp, columns * Bands, qTemp, 0, History * Bands);

        int slots = columns;
        indexNoise = (indexNoise + slots * m) % 512;
        indexSine = (indexSine + slots) % 4;
        (previousSine, currentSine) = (currentSine, previousSine);
    }

    // E_OrigMapped, Q_Mapped and S_IndexMapped of envelope l (p727-728, Errata C11).
    private void Map(SbrFrequencyTables tables, SbrChannel data, int l, int la, int[] bandOf, int noiseFloor)
    {
        int kx = tables.Kx, m = tables.M;
        int envelopeRow = l * SbrChannel.Stride, noiseRow = noiseFloor * SbrChannel.NoiseStride;
        bool lastEnvelope = l == data.Grid.NumEnvelopes - 1;
        for (int i = 0; i < m; i++)
        {
            int k = i + kx;
            eOrig[i] = data.EnvelopeOrig[envelopeRow + bandOf[k]];
            qMapped[i] = data.NoiseOrig[noiseRow + tables.NoiseBandOf[k]];
            int hb = tables.HighBandOf[k];
            bool flagged = data.AddHarmonic[hb] && k == tables.HarmonicBin[hb] && (l >= la || previousSine[k]);
            sineIndex[i] = flagged;
            if (lastEnvelope) currentSine[k] = flagged;
        }
    }

    // S_Mapped (δS): every bin of an envelope band holding a flagged sinusoid bin (p728).
    private void Flag(int[] borders, int bands, int kx)
    {
        for (int b = 0; b < bands; b++)
        {
            int lo = borders[b] - kx, hi = borders[b + 1] - kx;
            bool any = false;
            for (int i = lo; i < hi; i++) any |= sineIndex[i];
            for (int i = lo; i < hi; i++) sineBand[i] = any;
        }
    }

    // E_Curr over slots RATE·t_E(l) + 2 … RATE·t_E(l+1) + 1 (p729): per bin, or jointly over the envelope band (Errata C11).
    internal static void Measure(float[] highRe, float[] highIm, bool interpolate, int[] borders, int bands, int kx, int m, int start, int stop, double[] eCurr)
    {
        for (int i = 0; i < m; i++)
        {
            double sum = 0;
            int k = i + kx;
            for (int s = start + Offset; s < stop + Offset; s++)
            {
                double re = highRe[s * Bands + k], im = highIm[s * Bands + k];
                sum += re * re + im * im;
            }
            eCurr[i] = sum;
        }
        double span = stop - start;
        if (interpolate)
        {
            for (int i = 0; i < m; i++) eCurr[i] /= span;
            return;
        }
        for (int b = 0; b < bands; b++)
        {
            int lo = borders[b] - kx, hi = borders[b + 1] - kx;
            double sum = 0;
            for (int i = lo; i < hi; i++) sum += eCurr[i];
            double mean = sum / (span * (hi - lo));
            for (int i = lo; i < hi; i++) eCurr[i] = mean;
        }
    }

    // The limiter and boost per limiter band over destination bins (p730-731, Errata C5, §10.2, D11).
    internal static void Limit(double[] eOrig, double[] eCurr, double[] gain, double[] noiseLevel, double[] sineLevel, int[] lim, int nl, int kx,
        bool attack, double limGain, double eps0)
    {
        for (int band = 0; band < nl; band++)
        {
            int lo = lim[band] - kx, hi = lim[band + 1] - kx;
            double sumOrig = 0, sumCurr = 0;
            for (int i = lo; i < hi; i++)
            {
                sumOrig += eOrig[i];
                sumCurr += eCurr[i];
            }
            double max = Math.Min(Math.Sqrt((eps0 + sumOrig) / (eps0 + sumCurr)) * limGain, SbrConstants.GainMax);
            double residual = 0;
            for (int i = lo; i < hi; i++)
            {
                double g = gain[i];
                if (g > max)
                {
                    noiseLevel[i] *= max / g;
                    g = max;
                }
                gain[i] = g;
                double s = sineLevel[i];
                residual += eCurr[i] * g * g + s * s;
                if (s == 0 && !attack) residual += noiseLevel[i] * noiseLevel[i];
            }
            double boost = Math.Min(Math.Sqrt((eps0 + sumOrig) / (eps0 + residual)), SbrConstants.BoostMax);
            for (int i = lo; i < hi; i++)
            {
                gain[i] *= boost;
                noiseLevel[i] *= boost;
                sineLevel[i] *= boost;
            }
        }
    }

    /// <summary>Σ_{j=0}^{4} temp(column − j)·h_Smooth(j) at <paramref name="at"/> = column·64 + m (p731): j = 0 is the newest column.</summary>
    internal static double Smooth(double[] temp, int at)
    {
        double[] h = SbrConstants.SmoothingFilter;
        return temp[at] * h[0] + temp[at - Bands] * h[1] + temp[at - 2 * Bands] * h[2] + temp[at - 3 * Bands] * h[3] + temp[at - 4 * Bands] * h[4];
    }

    // G_Filt, Q_Filt, noise and sinusoids into Y for the slots of envelope l (p731-732, Errata C12).
    private void Assemble(int kx, int m, int l, int start, int stop, int first, bool attack, int hsl)
    {
        double[] noiseRe = SbrTables.NoiseRe, noiseIm = SbrTables.NoiseIm;
        bool filter = hsl != 0 && !attack;
        double sign = ((kx & 1) == 0) ? 1 : -1;
        for (int i = start; i < stop; i++)
        {
            int column = History + i - first;
            int at = column * Bands;
            gain.AsSpan(0, m).CopyTo(gTemp.AsSpan(at, m));
            noiseLevel.AsSpan(0, m).CopyTo(qTemp.AsSpan(at, m));
            int s = (i + Offset) * Bands + kx;
            int fNoise = indexNoise + (i - first) * m;
            int fSine = (indexSine + i - first) & 3;
            double phiRe = SbrConstants.SinePhaseRe[fSine], phiIm = SbrConstants.SinePhaseIm[fSine];
            double parity = sign;
            for (int j = 0; j < m; j++, parity = -parity)
            {
                double g, q;
                if (filter)
                {
                    g = Smooth(gTemp, at + j);
                    q = Smooth(qTemp, at + j);
                }
                else
                {
                    g = gain[j];
                    q = noiseLevel[j];
                }
                double sine = sineLevel[j];
                if (attack || sine != 0) q = 0;
                double re = g * highRe[s + j], im = g * highIm[s + j];
                int f = (fNoise + j + 1) & 511;
                re += q * noiseRe[f] + sine * phiRe;
                im += q * noiseIm[f] + sine * parity * phiIm;
                yRe[s + j] = (float)re;
                yIm[s + j] = (float)im;
            }
        }
    }
}
