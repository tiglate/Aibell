namespace Aibell.Audio.Aac;

/// <summary>
/// The PS signal path for one frame (8.6.4, 8.A.3): hybrid analysis of the mono QMF matrix, decorrelation, per-envelope mixing matrices
/// interpolated slot by slot, and the hybrid adders for the left and right QMF matrices that feed the two synthesis banks.
/// </summary>
/// <remarks>
/// Interpolation follows Errata C15: the previous frame's final endpoint sits at slot −1 and every region uses the general formula; a
/// zero-width region processes no slots. A fresh or cleared instance starts from H = 0 (Errata D14). A grid change (Table 8.47) maps the
/// previous final h(b), rebuilds H on the new grid and clears the decorrelator, once, when the new grid is first rendered (P52). IPD/OPD are
/// not applied yet (PS2b): the matrices are real.
/// </remarks>
internal sealed class PsStereo
{
    private const int Slots = PsFrame.Slots;
    private const int MaxBands = PsHybrid.Bands34;
    private const int MaxParameters = 34;

    private readonly PsHybrid hybrid = new();
    private readonly PsDecorrelator decorrelator = new();
    private readonly float[] sRe = new float[MaxBands * Slots], sIm = new float[MaxBands * Slots];
    private readonly float[] dRe = new float[MaxBands * Slots], dIm = new float[MaxBands * Slots];
    private readonly float[] lRe = new float[MaxBands * Slots], lIm = new float[MaxBands * Slots];
    private readonly float[] rRe = new float[MaxBands * Slots], rIm = new float[MaxBands * Slots];

    // The last endpoint's coefficients per stereo band (h11, h12, h21, h22) and per hybrid band (H at slot −1 of the next frame).
    private readonly double[][] lastSmall = [new double[MaxParameters], new double[MaxParameters], new double[MaxParameters], new double[MaxParameters]];
    private readonly double[][] previous = [new double[MaxBands], new double[MaxBands], new double[MaxBands], new double[MaxBands]];
    private readonly double[][] endpoint = [new double[MaxBands], new double[MaxBands], new double[MaxBands], new double[MaxBands]];
    private readonly double[][] small = [new double[MaxParameters], new double[MaxParameters], new double[MaxParameters], new double[MaxParameters]];
    private readonly int[] iid = new int[MaxParameters];
    private readonly int[] icc = new int[MaxParameters];
    private readonly double[] scratch = new double[MaxParameters];
    private int bands = 20;

    /// <summary>Grid changes rendered (the P52 one-shot marker), for tests.</summary>
    internal int GridChanges { get; private set; }

    /// <summary>The decorrelator, for tests.</summary>
    internal PsDecorrelator Decorrelator => decorrelator;

    /// <summary>Clears every processing history (fresh start, rejection P49, seek P7); H restarts from zero (Errata D14).</summary>
    public void Reset()
    {
        hybrid.Reset();
        decorrelator.Reset();
        foreach (double[] row in lastSmall) Array.Clear(row);
        foreach (double[] row in previous) Array.Clear(row);
    }

    /// <summary>
    /// Renders one frame. <paramref name="xRe"/>/<paramref name="xIm"/>: 64 bands × <see cref="PsHybrid.InputStride"/> slots (look-ahead for
    /// bands 0..4); outputs: 64 × 32 band-major QMF samples per channel. <paramref name="highBand"/> is kx + M of SBR this frame (32 in fallback).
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
            for (int i = 0; i < 4; i++) Array.Copy(endpoint[i], previous[i], count);
        }
        for (int i = 0; i < 4; i++) Array.Copy(small[i], lastSmall[i], bands);

        PsHybrid.Synthesise(lRe, lIm, bands, leftRe, leftIm);
        PsHybrid.Synthesise(rRe, rIm, bands, rightRe, rightIm);
    }

    // h(b) for envelope e, then H(k) = h(b(k)) (the starred conjugation is a no-op on real matrices).
    private void Endpoint(PsFrame frame, int e, int[] map, int count)
    {
        Array.Clear(iid);
        Array.Clear(icc);
        if (frame.EnableIid) PsMixing.MapIndices(frame.Iid[e], frame.IidCount, bands, iid);
        if (frame.EnableIcc) PsMixing.MapIndices(frame.Icc[e], frame.IccCount, bands, icc);
        bool fine = frame.IidMode >= 3, rb = frame.IccMode >= 3;
        for (int b = 0; b < bands; b++)
        {
            (small[0][b], small[1][b], small[2][b], small[3][b]) = PsMixing.Matrix(PsMixing.IidDb(iid[b], fine), PsMixing.Rho(icc[b]), rb);
        }
        for (int k = 0; k < count; k++)
        {
            int b = PsTables.ParameterBand(map, k);
            for (int i = 0; i < 4; i++) endpoint[i][k] = small[i][b];
        }
    }

    // Region (start, end]: H(n) = H(start) + (n − start)·(H(end) − H(start))/(end − start); l = H11·s + H21·d, r = H12·s + H22·d.
    private void Mix(int start, int end, int count)
    {
        double width = end - start;
        for (int k = 0; k < count; k++)
        {
            double p11 = previous[0][k], p12 = previous[1][k], p21 = previous[2][k], p22 = previous[3][k];
            double d11 = (endpoint[0][k] - p11) / width, d12 = (endpoint[1][k] - p12) / width;
            double d21 = (endpoint[2][k] - p21) / width, d22 = (endpoint[3][k] - p22) / width;
            int row = k * Slots;
            for (int n = start + 1; n <= end; n++)
            {
                double t = n - start;
                float h11 = (float)(p11 + t * d11), h12 = (float)(p12 + t * d12), h21 = (float)(p21 + t * d21), h22 = (float)(p22 + t * d22);
                int at = row + n;
                float sr = sRe[at], si = sIm[at], dr = dRe[at], di = dIm[at];
                lRe[at] = h11 * sr + h21 * dr;
                lIm[at] = h11 * si + h21 * di;
                rRe[at] = h12 * sr + h22 * dr;
                rIm[at] = h12 * si + h22 * di;
            }
        }
    }

    // Table 8.47: map the previous final h(b) to the new grid, rebuild H(k, n−1) from it, zero the decorrelator; applied once (P52).
    private void ChangeGrid(int target)
    {
        for (int i = 0; i < 4; i++)
        {
            double[] row = lastSmall[i];
            Array.Copy(row, scratch, MaxParameters);
            for (int b = 0; b < target; b++) row[b] = target == 34 ? PsMixing.Map20To34(scratch, b) : PsMixing.Map34To20(scratch, b);
        }
        bands = target;
        int[] map = bands == 34 ? PsTables.Band34 : PsTables.Band20;
        int count = PsHybrid.Bands(bands);
        for (int k = 0; k < count; k++)
        {
            int b = PsTables.ParameterBand(map, k);
            for (int i = 0; i < 4; i++) previous[i][k] = lastSmall[i][b];
        }
        decorrelator.Reset();
        GridChanges++;
    }
}
