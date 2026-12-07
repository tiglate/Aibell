namespace Aibell.Audio.Aac;

/// <summary>
/// The SBR frequency band tables of one header (ISO/IEC 14496-3 4.6.18.3.2, p700-707), the patches (Fig 4.48, p726) and the limiter table
/// (Fig 4.41, p707), built into preallocated arrays: <see cref="TryBuild"/> allocates nothing, so a decoder keeps a staging and a live copy and
/// swaps them only when a block commits.
/// </summary>
/// <remarks>
/// <para>Three result layers (plan S3): (1) geometry — every table that could be computed, also when a later check fails; (2) the first failed
/// requirement (<see cref="Failure"/>), which decides usability; (3) conformance metadata (<see cref="SixPatches"/>, ISO's numPatches ≤ 5),
/// which never affects usability (Errata D9).</para>
/// <para>NINT is rounding to nearest with ties away from zero; INT truncates. Errata §5.2: vDk0/vDk1 are differences of rounded borders,
/// sorted before their cumulative sums; band counts are checked before any loop indexes with them.</para>
/// </remarks>
internal sealed class SbrFrequencyTables
{
    public const int MaxBands = 64;
    public const int MaxPatches = 6;
    public const int MaxNoiseBands = 5;

    public readonly int[] Master = new int[MaxBands + 1];
    public readonly int[] High = new int[MaxBands + 1];
    public readonly int[] Low = new int[MaxBands + 1];
    public readonly int[] Noise = new int[MaxNoiseBands + 1];
    public readonly int[] Limiter = new int[MaxBands + MaxPatches + 1];
    public readonly int[] PatchNumSubbands = new int[MaxPatches];
    public readonly int[] PatchStartSubband = new int[MaxPatches];
    public readonly int[] PatchBorders = new int[MaxPatches + 1];

    /// <summary>For high band k, the low band i with fTableLow(i) ≤ fTableHigh(k) &lt; fTableLow(i+1): a high-res row predicted from a low-res one.</summary>
    public readonly int[] LowIndexOfHigh = new int[MaxBands];

    /// <summary>For low band k, the high band i with fTableHigh(i) = fTableLow(k): a low-res row predicted from a high-res one (p710, Errata C7).</summary>
    public readonly int[] HighIndexOfLow = new int[MaxBands];

    // Per-destination maps of the HF stages, by absolute QMF band k (Errata C5, C11): "source chooses p; noise table (by destination k) chooses
    // bandwidth; limiter table (by destination k) groups gains".

    /// <summary>The source band p of destination k in [kx, kx+M) (Fig 4.48, p725), or −1 for bins of a discarded final patch (Errata C5).</summary>
    public readonly int[] SourceOf = new int[MaxBands];

    /// <summary>g(k): the noise band with fTableNoise(g) ≤ k &lt; fTableNoise(g+1) (p725, p727).</summary>
    public readonly int[] NoiseBandOf = new int[MaxBands];

    /// <summary>The fTableHigh band containing k.</summary>
    public readonly int[] HighBandOf = new int[MaxBands];

    /// <summary>The fTableLow band containing k.</summary>
    public readonly int[] LowBandOf = new int[MaxBands];

    /// <summary>k(m) of the limiter: the limiter band containing k (p730).</summary>
    public readonly int[] LimiterBandOf = new int[MaxBands];

    /// <summary>The sinusoid bin INT((fTableHigh(i) + fTableHigh(i+1)) / 2) of high band i (p727).</summary>
    public readonly int[] HarmonicBin = new int[MaxBands];
    private readonly int[] scratch0 = new int[MaxBands + 1];
    private readonly int[] scratch1 = new int[MaxBands + 1];
    private readonly int[] stopDk = new int[13];

    public int SampleRate { get; private set; }
    public int K0 { get; private set; }
    public int K2 { get; private set; }
    public int NMaster { get; private set; }
    public int NHigh { get; private set; }
    public int NLow { get; private set; }
    public int NQ { get; private set; }
    public int Kx { get; private set; }
    public int M { get; private set; }
    public int NumPatches { get; private set; }
    public int NL { get; private set; }
    public int LimiterBands { get; private set; }

    /// <summary>The first failed requirement of the last build, or <see cref="SbrInvalidReason.None"/>.</summary>
    public SbrInvalidReason Failure { get; private set; }

    /// <summary>Conformance only: six patches were built (accepted, Errata D9; ISO p713 allows five).</summary>
    public bool SixPatches => Failure == SbrInvalidReason.None && NumPatches == MaxPatches;

    /// <summary>For the exhaustive test: the smallest distance of any NINT argument to a tie (k + 0.5) on this thread.</summary>
    [ThreadStatic]
    internal static double MinimumTieDistance;

    internal static int Nint(double x)
    {
        double distance = Math.Abs(Math.Abs(x - Math.Truncate(x)) - 0.5);
        if (distance < MinimumTieDistance) MinimumTieDistance = distance;
        return (int)Math.Round(x, MidpointRounding.AwayFromZero);
    }

    /// <summary>The offset row of the k0 formula for an internal rate, or −1 for a rate outside the 12 of Errata D8.</summary>
    private static int OffsetRow(int fs) => fs switch
    {
        16000 => 0,
        22050 => 1,
        24000 => 2,
        32000 => 3,
        44100 or 48000 or 64000 => 4,
        88200 or 96000 or 128000 or 176400 or 192000 => 5,
        _ => -1
    };

    /// <summary>startMin and stopMin of the k0/k2 formulas (p701-702); at 64000 Hz the 5000/10000 rows apply (ISO-literal).</summary>
    internal static (int StartMin, int StopMin) Minimums(int fs) =>
        (Nint((fs < 32000 ? 3000 : fs < 64000 ? 4000 : 5000) * 128.0 / fs), Nint((fs < 32000 ? 6000 : fs < 64000 ? 8000 : 10000) * 128.0 / fs));

    /// <summary>The largest k2 − k0 (Errata Table 6, p713): 48 up to 32 kHz, 35 at 44.1 kHz, 32 from 48 kHz.</summary>
    public static int MaxMasterWidth(int fs) => fs <= 32000 ? 48 : fs == 44100 ? 35 : 32;

    /// <summary>
    /// Builds every table for internal rate <paramref name="fs"/> (= 2 × the core rate, whatever the output mode; Errata C4) and
    /// <paramref name="header"/>. Returns <see cref="Failure"/>; never throws.
    /// </summary>
    public SbrInvalidReason TryBuild(int fs, in SbrHeader header)
    {
        SampleRate = fs;
        K0 = K2 = NMaster = NHigh = NLow = NQ = Kx = M = NumPatches = NL = 0;
        Failure = Build(fs, header);
        return Failure;
    }

    private SbrInvalidReason Build(int fs, in SbrHeader header)
    {
        int row = OffsetRow(fs);
        if (row < 0) return SbrInvalidReason.UnsupportedInternalRate;
        (int startMin, int stopMin) = Minimums(fs);
        int k0 = startMin + SbrConstants.StartOffsets[row][header.StartFreq];
        int k2;
        if (header.StopFreq < 14)
        {
            for (int p = 0; p <= 12; p++)
            {
                stopDk[p] = Nint(stopMin * Math.Pow(64.0 / stopMin, (p + 1) / 13.0)) - Nint(stopMin * Math.Pow(64.0 / stopMin, p / 13.0));
            }
            Array.Sort(stopDk);
            int sum = stopMin;
            for (int i = 0; i < header.StopFreq; i++) sum += stopDk[i];
            k2 = Math.Min(64, sum);
        }
        else k2 = Math.Min(64, (header.StopFreq == 14 ? 2 : 3) * k0);
        K0 = k0;
        K2 = k2;
        if (k2 <= k0) return SbrInvalidReason.StopNotAboveStart;

        SbrInvalidReason master = header.FreqScale == 0 ? BuildLinearMaster(k0, k2, header.AlterScale) : BuildLogMaster(k0, k2, header.FreqScale, header.AlterScale);
        if (master != SbrInvalidReason.None) return master;

        if (header.XoverBand >= NMaster) return SbrInvalidReason.CrossoverNotBelowMaster;
        NHigh = NMaster - header.XoverBand;
        NLow = NHigh / 2 + (NHigh - 2 * (NHigh / 2));
        for (int k = 0; k <= NHigh; k++) High[k] = Master[k + header.XoverBand];
        Kx = High[0];
        M = High[NHigh] - Kx;
        int odd = NHigh & 1;
        Low[0] = High[0];
        for (int k = 1; k <= NLow; k++) Low[k] = High[2 * k - odd];
        NQ = Math.Max(1, Nint(header.NoiseBands * Math.Log(k2 / (double)Kx) / Math.Log(2)));

        // Requirements that do not stop the geometry (p713-714), in a fixed order.
        SbrInvalidReason failure = SbrInvalidReason.None;
        if (k2 - k0 > MaxMasterWidth(fs)) failure = SbrInvalidReason.MasterTooWide;
        else if (Kx > 32) failure = SbrInvalidReason.StartTooHigh;
        else if (Kx + M > 64) failure = SbrInvalidReason.StopTooHigh;
        if (NQ > MaxNoiseBands) return failure == SbrInvalidReason.None ? SbrInvalidReason.TooManyNoiseBands : failure;
        int index = 0;
        Noise[0] = Low[0];
        for (int k = 1; k <= NQ; k++)
        {
            index += (NLow - index) / (NQ + 1 - k);
            Noise[k] = Low[index];
        }
        if (failure == SbrInvalidReason.None)
        {
            for (int k = 1; k <= NQ; k++)
            {
                if (Noise[k] <= Noise[k - 1]) failure = SbrInvalidReason.NoiseBandsNotIncreasing;
            }
        }

        SbrInvalidReason patches = BuildPatches(fs);
        if (patches != SbrInvalidReason.None) return failure == SbrInvalidReason.None ? patches : failure;
        BuildLimiter(header.LimiterBands);
        BuildIndexMaps();
        BuildHfMaps();
        return failure;
    }

    /// <summary>
    /// Tables given band by band, for directed tests of the delta decoding (Errata Table 9 uses tables no header produces). Patches and
    /// limiter are left empty.
    /// </summary>
    internal static SbrFrequencyTables FromBands(int[] high, int[] low, int[] noise)
    {
        SbrFrequencyTables tables = new();
        high.CopyTo(tables.High, 0);
        low.CopyTo(tables.Low, 0);
        noise.CopyTo(tables.Noise, 0);
        (tables.NHigh, tables.NLow, tables.NQ, tables.Kx, tables.M) = (high.Length - 1, low.Length - 1, noise.Length - 1, high[0], high[^1] - high[0]);
        tables.BuildIndexMaps();
        tables.BuildHfMaps();
        return tables;
    }

    // The two resolution maps of the time-direction delta decoding (p710), precomputed with the tables (Errata C7).
    private void BuildIndexMaps()
    {
        int i = 0;
        for (int k = 0; k < NHigh; k++)
        {
            while (i + 1 < NLow && Low[i + 1] <= High[k]) i++;
            LowIndexOfHigh[k] = i;
        }
        int h = 0;
        for (int k = 0; k < NLow; k++)
        {
            while (h < NHigh && High[h] < Low[k]) h++;
            HighIndexOfLow[k] = h;
        }
    }

    // The destination maps of the HF generator and adjuster (p725-730). Bins of a discarded final patch keep their noise, envelope and limiter
    // bands but have no source (Errata C5: M is not shrunk).
    private void BuildHfMaps()
    {
        Array.Fill(SourceOf, -1);
        int k = Kx;
        for (int i = 0; i < NumPatches; i++)
        {
            for (int x = 0; x < PatchNumSubbands[i] && k < MaxBands; x++, k++) SourceOf[k] = PatchStartSubband[i] + x;
        }
        int end = Math.Min(Kx + M, MaxBands);
        FillBands(Noise, NQ, NoiseBandOf, end);
        FillBands(High, NHigh, HighBandOf, end);
        FillBands(Low, NLow, LowBandOf, end);
        for (int i = 0; i < NHigh; i++) HarmonicBin[i] = (High[i + 1] + High[i]) / 2;
    }

    private static void FillBands(int[] borders, int count, int[] map, int end)
    {
        int band = 0;
        for (int k = borders[0]; k < end; k++)
        {
            while (band + 1 < count && borders[band + 1] <= k) band++;
            map[k] = band;
        }
    }

    // Fig 4.39 (p703): bs_freq_scale = 0.
    private SbrInvalidReason BuildLinearMaster(int k0, int k2, int alterScale)
    {
        int dk = alterScale == 0 ? 1 : 2;
        // (k2 − k0) / 4 ties whenever k2 − k0 ≡ 2 (mod 4): ISO NINT rounds it away from zero (the only real tie of these tables).
        int numBands = alterScale == 0 ? 2 * ((k2 - k0) / 2) : 2 * (int)Math.Round((k2 - k0) / 4.0, MidpointRounding.AwayFromZero);
        if (numBands <= 0) return SbrInvalidReason.MasterBandsNotPositive;
        if (numBands > MaxBands) return SbrInvalidReason.BandDeltaNotPositive;
        int k2Diff = k2 - (k0 + numBands * dk);
        int[] vDk = scratch0;
        for (int k = 0; k < numBands; k++) vDk[k] = dk;
        int incr = k2Diff < 0 ? 1 : -1;
        int at = k2Diff < 0 ? 0 : numBands - 1;
        while (k2Diff != 0)
        {
            if ((uint)at >= (uint)numBands) return SbrInvalidReason.MasterBandsNotPositive;
            vDk[at] -= incr;
            at += incr;
            k2Diff += incr;
        }
        Master[0] = k0;
        for (int k = 1; k <= numBands; k++)
        {
            if (vDk[k - 1] <= 0) return SbrInvalidReason.BandDeltaNotPositive;
            Master[k] = Master[k - 1] + vDk[k - 1];
        }
        NMaster = numBands;
        return SbrInvalidReason.None;
    }

    // Fig 4.40 (p704): bs_freq_scale > 0.
    private SbrInvalidReason BuildLogMaster(int k0, int k2, int freqScale, int alterScale)
    {
        int bands = freqScale switch { 1 => 12, 2 => 10, _ => 8 };
        double warp = alterScale == 0 ? 1.0 : 1.3;
        // The literal threshold of the flowchart (the errata calls it approximate).
        bool twoRegions = k2 / (double)k0 > 2.2449;
        int k1 = twoRegions ? 2 * k0 : k2;
        int numBands0 = 2 * Nint(bands * Math.Log(k1 / (double)k0) / (2 * Math.Log(2)));
        if (numBands0 <= 0) return SbrInvalidReason.MasterBandsNotPositive;
        // The deltas add up to k1 − k0, so more bands than that would need a delta below 1.
        if (numBands0 > k1 - k0) return SbrInvalidReason.BandDeltaNotPositive;
        int[] vDk0 = scratch0;
        FillGeometricDeltas(vDk0, k0, k1, numBands0);
        Array.Sort(vDk0, 0, numBands0);
        if (vDk0[0] <= 0) return SbrInvalidReason.BandDeltaNotPositive;
        Master[0] = k0;
        for (int k = 1; k <= numBands0; k++) Master[k] = Master[k - 1] + vDk0[k - 1];
        if (!twoRegions)
        {
            NMaster = numBands0;
            return SbrInvalidReason.None;
        }

        int numBands1 = 2 * Nint(bands * Math.Log(k2 / (double)k1) / (2 * Math.Log(2) * warp));
        if (numBands1 <= 0) return SbrInvalidReason.MasterBandsNotPositive;
        if (numBands1 > k2 - k1 || numBands0 + numBands1 > MaxBands) return SbrInvalidReason.BandDeltaNotPositive;
        int[] vDk1 = scratch1;
        FillGeometricDeltas(vDk1, k1, k2, numBands1);
        int max0 = vDk0[numBands0 - 1];
        int min1 = int.MaxValue;
        for (int k = 0; k < numBands1; k++) min1 = Math.Min(min1, vDk1[k]);
        if (min1 < max0)
        {
            Array.Sort(vDk1, 0, numBands1);
            int change = max0 - vDk1[0];
            int cap = (vDk1[numBands1 - 1] - vDk1[0]) / 2;
            if (change > cap) change = cap;
            vDk1[0] += change;
            vDk1[numBands1 - 1] -= change;
        }
        Array.Sort(vDk1, 0, numBands1);
        if (vDk1[0] <= 0) return SbrInvalidReason.BandDeltaNotPositive;
        for (int k = 1; k <= numBands1; k++) Master[numBands0 + k] = Master[numBands0 + k - 1] + vDk1[k - 1];
        NMaster = numBands0 + numBands1;
        return SbrInvalidReason.None;
    }

    // vDk(k) = NINT(a·(b/a)^((k+1)/n)) − NINT(a·(b/a)^(k/n)): differences of rounded borders, never the rounding of a difference (Errata §5.2).
    private static void FillGeometricDeltas(int[] deltas, int a, int b, int count)
    {
        double ratio = b / (double)a;
        int previous = Nint(a * Math.Pow(ratio, 0.0));
        for (int k = 0; k < count; k++)
        {
            int next = Nint(a * Math.Pow(ratio, (k + 1) / (double)count));
            deltas[k] = next - previous;
            previous = next;
        }
    }

    // Fig 4.48 (p726) with goalSb = NINT(2.048e6 / FsSBR) (D14). Six patches are accepted (Errata D9); a seventh pass fails TooManyPatches before it
    // writes anything, and a pass that can never progress fails PatchNoProgress instead of looping.
    private SbrInvalidReason BuildPatches(int fs)
    {
        int k0 = K0, kx = Kx, m = M;
        int msb = k0, usb = kx, numPatches = 0;
        int goalSb = Nint(2.048e6 / fs);
        int k;
        if (goalSb < kx + m)
        {
            k = 0;
            for (int i = 0; i <= NMaster && Master[i] < goalSb; i++) k = i + 1;
        }
        else k = NMaster;
        bool previousEmpty = false;
        int sb;
        do
        {
            if (numPatches == MaxPatches)
            {
                NumPatches = numPatches;
                return SbrInvalidReason.TooManyPatches;
            }
            int j = k;
            int odd;
            while (true)
            {
                sb = Master[j];
                odd = (sb - 2 + k0) % 2;
                if (sb <= k0 - 1 + msb - odd) break;
                if (--j < 0) return SbrInvalidReason.PatchNoProgress;
            }
            int width = Math.Max(sb - usb, 0);
            PatchNumSubbands[numPatches] = width;
            PatchStartSubband[numPatches] = k0 - odd - width;
            if (width > 0)
            {
                usb = sb;
                msb = sb;
                numPatches++;
                previousEmpty = false;
            }
            else
            {
                // A zero-width pass resets msb to kx and searches again; a second one in a row would repeat it forever.
                if (previousEmpty) return SbrInvalidReason.PatchNoProgress;
                msb = kx;
                previousEmpty = true;
            }
            if (Master[k] - sb < 3) k = NMaster;
        }
        while (sb != kx + m);
        if (numPatches == 0) return SbrInvalidReason.PatchNoProgress;
        // The final small patch is dropped (kx and M unchanged, Errata C5).
        if (PatchNumSubbands[numPatches - 1] < 3 && numPatches > 1) numPatches--;
        NumPatches = numPatches;
        PatchBorders[0] = kx;
        for (int p = 1; p <= numPatches; p++) PatchBorders[p] = PatchBorders[p - 1] + PatchNumSubbands[p - 1];
        return SbrInvalidReason.None;
    }

    /// <summary>
    /// Rebuilds only the limiter table (Fig 4.41, p707) for <paramref name="limiterBands"/>: a header that changes nothing but bs_limiter_bands
    /// (Errata C3). Needs a successful build.
    /// </summary>
    public void BuildLimiter(int limiterBands)
    {
        LimiterBands = limiterBands;
        int[] lim = Limiter;
        if (limiterBands == 0)
        {
            lim[0] = Low[0];
            lim[1] = Low[NLow];
            NL = 1;
            FillLimiterMap();
            return;
        }
        double perOctave = SbrConstants.LimiterBandsPerOctave[limiterBands - 1];
        // Concatenate fTableLow and the interior patch borders, sort, then remove close borders; duplicates fall in the equal-borders branch.
        for (int k = 0; k <= NLow; k++) lim[k] = Low[k];
        for (int k = 1; k < NumPatches; k++) lim[NLow + k] = PatchBorders[k];
        int nrLim = NLow + NumPatches - 1;
        Array.Sort(lim, 0, nrLim + 1);
        int at = 1;
        while (at <= nrLim)
        {
            double octaves = Math.Log2(lim[at] / (double)lim[at - 1]);
            if (octaves * perOctave >= 0.49)
            {
                at++;
                continue;
            }
            int remove;
            if (lim[at] == lim[at - 1] || !IsPatchBorder(lim[at])) remove = at;
            else if (!IsPatchBorder(lim[at - 1])) remove = at - 1;
            else
            {
                at++;
                continue;
            }
            Array.Copy(lim, remove + 1, lim, remove, nrLim - remove);
            nrLim--;
        }
        NL = nrLim;
        FillLimiterMap();
    }

    private void FillLimiterMap()
    {
        if (NL > 0) FillBands(Limiter, NL, LimiterBandOf, Math.Min(Kx + M, MaxBands));
    }

    /// <summary>
    /// A border Fig 4.41 must keep: a patch border, or the top of fTableLow. The top is a patch border unless Fig 4.48 discarded a final
    /// patch narrower than three bins; Errata C5 still adjusts those uncovered bins, so they need a limiter band and the top stays.
    /// </summary>
    private bool IsPatchBorder(int value)
    {
        if (value == Low[NLow]) return true;
        for (int p = 0; p <= NumPatches; p++)
        {
            if (PatchBorders[p] == value) return true;
        }
        return false;
    }

    /// <summary>Copies every table and value of <paramref name="other"/> (commit of a staged build).</summary>
    public void CopyFrom(SbrFrequencyTables other)
    {
        other.Master.CopyTo(Master, 0);
        other.High.CopyTo(High, 0);
        other.Low.CopyTo(Low, 0);
        other.Noise.CopyTo(Noise, 0);
        other.Limiter.CopyTo(Limiter, 0);
        other.PatchNumSubbands.CopyTo(PatchNumSubbands, 0);
        other.PatchStartSubband.CopyTo(PatchStartSubband, 0);
        other.PatchBorders.CopyTo(PatchBorders, 0);
        other.LowIndexOfHigh.CopyTo(LowIndexOfHigh, 0);
        other.HighIndexOfLow.CopyTo(HighIndexOfLow, 0);
        other.SourceOf.CopyTo(SourceOf, 0);
        other.NoiseBandOf.CopyTo(NoiseBandOf, 0);
        other.HighBandOf.CopyTo(HighBandOf, 0);
        other.LowBandOf.CopyTo(LowBandOf, 0);
        other.LimiterBandOf.CopyTo(LimiterBandOf, 0);
        other.HarmonicBin.CopyTo(HarmonicBin, 0);
        (SampleRate, K0, K2, NMaster, NHigh, NLow, NQ) = (other.SampleRate, other.K0, other.K2, other.NMaster, other.NHigh, other.NLow, other.NQ);
        (Kx, M, NumPatches, NL, LimiterBands, Failure) = (other.Kx, other.M, other.NumPatches, other.NL, other.LimiterBands, other.Failure);
    }
}
