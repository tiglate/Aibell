namespace Aibell.Audio.Aac;

/// <summary>
/// The PS signal path for one frame (8.6.4, 8.A.3): hybrid analysis of the mono QMF matrix, decorrelation, per-envelope mixing matrices
/// interpolated slot by slot, and the hybrid adders for the left and right QMF matrices that feed the two synthesis banks.
/// </summary>
/// <remarks>
/// Interpolation follows Errata C15: the previous frame's final endpoint sits at slot −1 and every region uses the general formula; a
/// zero-width region processes no slots. A fresh or cleared instance starts from H = 0 (Errata D14). A grid change (Table 8.47) maps the
/// previous final h(b), rebuilds H on the new grid and clears the decorrelator, once, when the new grid is first rendered (P52). IPD/OPD are
/// applied by rotating h11/h21 by φ1 = φ_opd and h12/h22 by φ2 = φ_opd − φ_ipd after smoothing (8.6.4.6.3.2).
/// </remarks>
internal sealed class PsStereo
{
    private const int Slots = PsFrame.Slots;
    private const int MaxBands = PsHybrid.Bands34;
    private const int MaxParameters = 34;
    private const int MaxPhase = 17;

    // Coefficient arrays hold h11, h12, h21, h22 real parts at 0..3 and imaginary parts at 4..7.
    private const int Coefficients = 8;

    private readonly PsHybrid hybrid = new();
    private readonly PsDecorrelator decorrelator = new();
    private readonly float[] sRe = new float[MaxBands * Slots], sIm = new float[MaxBands * Slots];
    private readonly float[] dRe = new float[MaxBands * Slots], dIm = new float[MaxBands * Slots];
    private readonly float[] lRe = new float[MaxBands * Slots], lIm = new float[MaxBands * Slots];
    private readonly float[] rRe = new float[MaxBands * Slots], rIm = new float[MaxBands * Slots];

    // The last endpoint's coefficients per stereo band (h, for a grid change) and per hybrid band (H at slot −1 of the next frame).
    private readonly double[][] lastSmall = Rows(MaxParameters);
    private readonly double[][] previous = Rows(MaxBands);
    private readonly double[][] endpoint = Rows(MaxBands);
    private readonly double[][] small = Rows(MaxParameters);
    private readonly int[] iid = new int[MaxParameters];
    private readonly int[] icc = new int[MaxParameters];
    private readonly double[] scratch = new double[MaxParameters];

    // The IPD/OPD smoother (8.6.4.6.3.2, Errata D16): the indices at the last two endpoints per processing position, oldest first.
    private readonly int[] ipdOlder = new int[MaxPhase], ipdOld = new int[MaxPhase];
    private readonly int[] opdOlder = new int[MaxPhase], opdOld = new int[MaxPhase];
    private readonly int[] ipd = new int[MaxPhase], opd = new int[MaxPhase];
    private readonly double[] phi1 = new double[MaxParameters], phi2 = new double[MaxParameters];

    // The imaginary endpoint rows held across a frame without phase cues.
    private readonly double[][] heldImaginary = [new double[MaxBands], new double[MaxBands], new double[MaxBands], new double[MaxBands]];
    private readonly double[][] heldSmall = [new double[MaxParameters], new double[MaxParameters], new double[MaxParameters], new double[MaxParameters]];
    private int bands = 20;

    private static double[][] Rows(int length)
    {
        double[][] rows = new double[Coefficients][];
        for (int i = 0; i < Coefficients; i++) rows[i] = new double[length];
        return rows;
    }



    /// <summary>Grid changes rendered (the P52 one-shot marker), for tests.</summary>
    internal int GridChanges { get; private set; }

    /// <summary>Endpoints evaluated with phase cues (smoother steps), for tests and statistics.</summary>
    internal long PhaseEndpoints { get; private set; }

    /// <summary>The decorrelator, for tests.</summary>
    internal PsDecorrelator Decorrelator => decorrelator;

    /// <summary>φ1(b) = φ_opd and φ2(b) = φ_opd − φ_ipd of the last evaluated endpoint, for tests.</summary>
    internal ReadOnlySpan<double> Phi1 => phi1;

    internal ReadOnlySpan<double> Phi2 => phi2;

    /// <summary>H at the last endpoint for hybrid band <paramref name="k"/>: coefficient 0..3 = H11, H12, H21, H22 real, 4..7 imaginary (tests).</summary>
    internal double H(int coefficient, int k) => previous[coefficient][k];

    /// <summary>Clears every processing history (fresh start, rejection P49, seek P7); H restarts from zero (Errata D14).</summary>
    public void Reset()
    {
        hybrid.Reset();
        decorrelator.Reset();
        foreach (double[] row in lastSmall) Array.Clear(row);
        foreach (double[] row in previous) Array.Clear(row);
        ClearSmoother();
    }

    private void ClearSmoother()
    {
        Array.Clear(ipdOlder);
        Array.Clear(ipdOld);
        Array.Clear(opdOlder);
        Array.Clear(opdOld);
    }

    /// <summary>
    /// Renders one frame. <paramref name="xRe"/>/<paramref name="xIm"/>: 64 bands × <see cref="PsHybrid.InputStride"/> slots (look-ahead for
    /// bands 0..4); outputs: 64 × 32 band-major QMF samples per channel. <paramref name="highBand"/> is kx + M of SBR this frame (32 in fallback).
    /// A frame without new ps_data renders the committed frame again (Errata D15, Review G16): its regions replay and each endpoint is
    /// re-evaluated, so the phase smoother steps as on a transmitted frame (measured in ffmpeg; Errata D16 re-evaluates held indices alike).
    /// </summary>
    public void Process(ReadOnlySpan<float> xRe, ReadOnlySpan<float> xIm, PsFrame frame, int highBand, Span<float> leftRe, Span<float> leftIm,
        Span<float> rightRe, Span<float> rightIm)
    {
        // Every slot is written: an active frame always ends on slot 31 (a synthetic tail envelope, Errata C13).
        System.Diagnostics.Debug.Assert(frame.Envelopes > 0 && frame.Borders[frame.Envelopes - 1] == Slots - 1);
        if (frame.StereoBands != bands) ChangeGrid(frame.StereoBands);
        int count = PsHybrid.Bands(bands);
        hybrid.Analyse(xRe, xIm, bands, sRe, sIm);
        // 8.A.3: bands above the highest SBR band carry nothing; their decorrelator state is zeroed each frame.
        decorrelator.ResetFrom(highBand + (bands == 34 ? 27 : 7), bands);
        decorrelator.Process(sRe, sIm, bands, dRe, dIm);

        int[] map = bands == 34 ? PsTables.Band34 : PsTables.Band20;
        // Phase off (explicit or a missing extension, P55): the frame mixes with real coefficients from its first slot, and the imaginary
        // endpoint of the last phase frame is kept for the next one (measured in two independent decoders; ISO interpolates H to the real
        // endpoint instead).
        bool real = !frame.EnableIpdOpd;
        if (real)
        {
            for (int i = 4; i < Coefficients; i++)
            {
                Array.Copy(previous[i], heldImaginary[i - 4], count);
                Array.Copy(lastSmall[i], heldSmall[i - 4], bands);
                Array.Clear(previous[i], 0, count);
            }
        }
        int start = -1;
        for (int e = 0; e < frame.Envelopes; e++)
        {
            Endpoint(frame, e, map, count);
            int end = frame.Borders[e];
            if (end > start)
            {
                Mix(start, end, count);
                start = end;
            }
            for (int i = 0; i < Coefficients; i++) Array.Copy(endpoint[i], previous[i], count);
        }
        for (int i = 0; i < Coefficients; i++) Array.Copy(small[i], lastSmall[i], bands);
        if (real)
        {
            for (int i = 4; i < Coefficients; i++)
            {
                Array.Copy(heldImaginary[i - 4], previous[i], count);
                Array.Copy(heldSmall[i - 4], lastSmall[i], bands);
            }
        }

        PsHybrid.Synthesise(lRe, lIm, bands, leftRe, leftIm);
        PsHybrid.Synthesise(rRe, rIm, bands, rightRe, rightIm);
    }

    // h(b) for envelope e with its phase rotation, then H(k) = h(b(k)), conjugated at the starred k (Tables 8.48/8.49).
    private void Endpoint(PsFrame frame, int e, int[] map, int count)
    {
        Array.Clear(iid);
        Array.Clear(icc);
        if (frame.EnableIid) PsMixing.MapIndices(frame.Iid[e], frame.IidCount, bands, iid);
        if (frame.EnableIcc) PsMixing.MapIndices(frame.Icc[e], frame.IccCount, bands, icc);
        Phases(frame, e);
        bool fine = frame.IidMode >= 3, rb = frame.IccMode >= 3;
        for (int b = 0; b < bands; b++)
        {
            (double h11, double h12, double h21, double h22) = PsMixing.Matrix(PsMixing.IidDb(iid[b], fine), PsMixing.Rho(icc[b]), rb);
            double c1 = Math.Cos(phi1[b]), s1 = Math.Sin(phi1[b]), c2 = Math.Cos(phi2[b]), s2 = Math.Sin(phi2[b]);
            small[0][b] = h11 * c1;
            small[4][b] = h11 * s1;
            small[1][b] = h12 * c2;
            small[5][b] = h12 * s2;
            small[2][b] = h21 * c1;
            small[6][b] = h21 * s1;
            small[3][b] = h22 * c2;
            small[7][b] = h22 * s2;
        }
        Expand(map, count, small, endpoint);
    }

    // H(k) = h(b(k)), or its conjugate at the starred k.
    private static void Expand(int[] map, int count, double[][] from, double[][] to)
    {
        for (int k = 0; k < count; k++)
        {
            int b = PsTables.ParameterBand(map, k);
            double sign = PsTables.Conjugated(map, k) ? -1 : 1;
            for (int i = 0; i < 4; i++)
            {
                to[i][k] = from[i][b];
                to[i + 4][k] = sign * from[i + 4][b];
            }
        }
    }

    // φ1, φ2 per stereo band for envelope e. With phase enabled, the coded row is expanded onto the grid's phase positions and smoothed with
    // the last two endpoints' indices (weights 1/4, 1/2, 1, oldest to newest), which then shift; positions above the phase range carry 0.
    // Phase disabled (explicit or a missing extension, P55): phases 0 and the smoother pauses.
    private void Phases(PsFrame frame, int e)
    {
        Array.Clear(phi1);
        Array.Clear(phi2);
        if (!frame.EnableIpdOpd) return;
        int positions = bands == 34 ? 17 : 11;
        PsMixing.MapPhases(frame.Ipd[e], frame.PhaseParameters, bands, ipd);
        PsMixing.MapPhases(frame.Opd[e], frame.PhaseParameters, bands, opd);
        for (int b = 0; b < positions; b++)
        {
            double opdAngle = PsMixing.Smooth(opdOlder[b], opdOld[b], opd[b]);
            double ipdAngle = PsMixing.Smooth(ipdOlder[b], ipdOld[b], ipd[b]);
            phi1[b] = opdAngle;
            phi2[b] = opdAngle - ipdAngle;
            ipdOlder[b] = ipdOld[b];
            ipdOld[b] = ipd[b];
            opdOlder[b] = opdOld[b];
            opdOld[b] = opd[b];
        }
        PhaseEndpoints++;
    }

    // Region (start, end]: H(n) = H(start) + (n − start)·(H(end) − H(start))/(end − start), complex; l = H11·s + H21·d, r = H12·s + H22·d.
    private void Mix(int start, int end, int count)
    {
        double width = end - start;
        Span<double> p = stackalloc double[Coefficients];
        Span<double> step = stackalloc double[Coefficients];
        for (int k = 0; k < count; k++)
        {
            for (int i = 0; i < Coefficients; i++)
            {
                p[i] = previous[i][k];
                step[i] = (endpoint[i][k] - p[i]) / width;
            }
            bool complex = p[4] != 0 || p[5] != 0 || p[6] != 0 || p[7] != 0 || step[4] != 0 || step[5] != 0 || step[6] != 0 || step[7] != 0;
            int row = k * Slots;
            for (int n = start + 1; n <= end; n++)
            {
                double t = n - start;
                float a11 = (float)(p[0] + t * step[0]), a12 = (float)(p[1] + t * step[1]);
                float a21 = (float)(p[2] + t * step[2]), a22 = (float)(p[3] + t * step[3]);
                int at = row + n;
                float sr = sRe[at], si = sIm[at], dr = dRe[at], di = dIm[at];
                if (!complex)
                {
                    lRe[at] = a11 * sr + a21 * dr;
                    lIm[at] = a11 * si + a21 * di;
                    rRe[at] = a12 * sr + a22 * dr;
                    rIm[at] = a12 * si + a22 * di;
                    continue;
                }
                float b11 = (float)(p[4] + t * step[4]), b12 = (float)(p[5] + t * step[5]);
                float b21 = (float)(p[6] + t * step[6]), b22 = (float)(p[7] + t * step[7]);
                lRe[at] = a11 * sr - b11 * si + a21 * dr - b21 * di;
                lIm[at] = a11 * si + b11 * sr + a21 * di + b21 * dr;
                rRe[at] = a12 * sr - b12 * si + a22 * dr - b22 * di;
                rIm[at] = a12 * si + b12 * sr + a22 * di + b22 * dr;
            }
        }
    }

    // Table 8.47: map the previous final h(b) to the new grid (complex averaging), rebuild H(k, n−1) from it, zero the decorrelator and the
    // IPD/OPD smoother; applied once (P52).
    private void ChangeGrid(int target)
    {
        for (int i = 0; i < Coefficients; i++)
        {
            double[] row = lastSmall[i];
            Array.Copy(row, scratch, MaxParameters);
            for (int b = 0; b < target; b++) row[b] = target == 34 ? PsMixing.Map20To34(scratch, b) : PsMixing.Map34To20(scratch, b);
        }
        bands = target;
        Expand(bands == 34 ? PsTables.Band34 : PsTables.Band20, PsHybrid.Bands(bands), lastSmall, previous);
        decorrelator.Reset();
        ClearSmoother();
        GridChanges++;
    }
}
