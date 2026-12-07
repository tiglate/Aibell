namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// S5 directed tests (docs/he-aac-sbr-plan.md §5 S5): the inverse filter and chirp (p724-725, Errata §9.3), E_Curr (Errata C11), the limiter
/// and boost in amplitude units (Errata §10.2, D11), and the frame state of the HF stage at decoder level: noise and sine phases (Errata C12),
/// uncovered slots (P35), the fallback freeze (Review G6), the previous attack (P32), chirp positions (P37) and sinusoid history (P38).
/// </summary>
[TestFixture]
public sealed class SbrHfTests
{
    private const int Bands = 32;
    private const string Mono = "rate_22050_mono";
    private const int GridRate = 44100;

    private static SbrHeader Base => SbrStreamWriter.Header(start: 5, stop: 9);

    // --- Inverse filtering (p724) ---

    private static (float[] Re, float[] Im) LowBuffer(int k, Func<int, (double Re, double Im)> sample)
    {
        float[] re = new float[40 * Bands], im = new float[40 * Bands];
        for (int s = 0; s < 40; s++)
        {
            (double r, double i) = sample(s);
            re[s * Bands + k] = (float)r;
            im[s * Bands + k] = (float)i;
        }
        return (re, im);
    }

    [Test]
    public void ComplexExponential_PredictsMinusTheRotation()
    {
        const double W = 0.7;
        (float[] re, float[] im) = LowBuffer(3, s => (100 * Math.Cos(W * s), 100 * Math.Sin(W * s)));

        SbrHfChannel.Predictor(re, im, 3, out double a0Re, out double a0Im, out double a1Re, out double a1Im);

        // x_n = e^{iω}·x_{n−1}: x_n + α0·x_{n−1} = 0 with α0 = −e^{iω}; the second coefficient is not needed.
        Assert.That(a0Re, Is.EqualTo(-Math.Cos(W)).Within(1e-4));
        Assert.That(a0Im, Is.EqualTo(-Math.Sin(W)).Within(1e-4));
        Assert.That(Math.Sqrt(a1Re * a1Re + a1Im * a1Im), Is.LessThan(1e-3));
    }

    [Test]
    public void Ar2Sequence_IsRecovered()
    {
        // x_n = 1.2·x_{n−1} − 0.5·x_{n−2} (complex, poles inside the unit circle): α0 = −1.2, α1 = 0.5.
        double[] xr = new double[40], xi = new double[40];
        (xr[0], xi[0], xr[1], xi[1]) = (1000, 300, 800, -500);
        for (int n = 2; n < 40; n++)
        {
            xr[n] = 1.2 * xr[n - 1] - 0.5 * xr[n - 2];
            xi[n] = 1.2 * xi[n - 1] - 0.5 * xi[n - 2];
        }
        (float[] re, float[] im) = LowBuffer(5, s => (xr[s], xi[s]));

        SbrHfChannel.Predictor(re, im, 5, out double a0Re, out double a0Im, out double a1Re, out double a1Im);

        Assert.That(new[] { a0Re, a0Im, a1Re, a1Im }, Is.EqualTo(new[] { -1.2, 0, 0.5, 0 }).Within(1e-3));
    }

    [Test]
    public void SilentBand_GivesZeroCoefficients()
    {
        SbrHfChannel.Predictor(new float[40 * Bands], new float[40 * Bands], 2, out double a0Re, out double a0Im, out double a1Re, out double a1Im);

        Assert.That(new[] { a0Re, a0Im, a1Re, a1Im }, Is.All.Zero);
    }

    [TestCase(4.0, true)]
    [TestCase(3.99, false)]
    public void ACoefficientReachingFour_ZeroesBoth(double r01, bool zeroed)
    {
        // φ11 = φ22 = 1, φ12 = φ02 = 0: d = 1, α1 = 0, α0 = −φ01. "Greater than or equal to 4" zeroes both (p724).
        SbrHfChannel.Coefficients(1, 1, r01, 0, 0, 0, 0, 0, out double a0Re, out _, out double a1Re, out _);

        Assert.That((a0Re, a1Re), Is.EqualTo(zeroed ? (0.0, 0.0) : (-r01, 0.0)));
    }

    [Test]
    public void ZeroPhi11_LeavesAlpha0Zero()
    {
        SbrHfChannel.Coefficients(0, 1, 1, 0, 0.5, 0, 0, 0, out double a0Re, out double a0Im, out _, out _);

        Assert.That((a0Re, a0Im), Is.EqualTo((0.0, 0.0)));
    }

    // --- Chirp factors (p724-725, Table 4.175) ---

    private static readonly double[,] Table4175 =
    {
        { 0.0, 0.6, 0.9, 0.98 },
        { 0.6, 0.75, 0.9, 0.98 },
        { 0.0, 0.75, 0.9, 0.98 },
        { 0.0, 0.75, 0.9, 0.98 }
    };

    [Test]
    public void EveryTable4175Transition_FromAZeroPreviousChirp_TakesTheRisingBranch()
    {
        for (int previous = 0; previous < 4; previous++)
        {
            for (int current = 0; current < 4; current++)
            {
                double expected = 0.90625 * Table4175[previous, current];
                Assert.That(SbrHfChannel.NextBandwidth(previous, current, 0), Is.EqualTo(expected).Within(1e-15), $"{previous}->{current}");
            }
        }
    }

    [Test]
    public void ErrataSection93_ChirpExample()
    {
        double first = SbrHfChannel.NextBandwidth(0, 1, 0);
        double second = SbrHfChannel.NextBandwidth(1, 0, first);

        Assert.That(first, Is.EqualTo(0.54375).Within(1e-15), "Off → Low from 0: 0.90625 × 0.6");
        Assert.That(second, Is.EqualTo(0.5947265625).Within(1e-15), "Low → Off keeps the pair-specific target 0.6");
    }

    [TestCase(0.0625, 0.015625)]
    [TestCase(0.06, 0.0)]
    public void FallingBranch_AndTheOneSixtyFourthThreshold(double previous, double expected)
    {
        // Intermediate → Off has target 0.0 < bw′: 0.75·0 + 0.25·bw′, then values below 1/64 are suppressed.
        Assert.That(SbrHfChannel.NextBandwidth(2, 0, previous), Is.EqualTo(expected).Within(1e-15));
    }

    [Test]
    public void StrongToLow_FallsWithTheThreeQuarterWeight()
    {
        Assert.That(SbrHfChannel.NextBandwidth(3, 1, 0.98), Is.EqualTo(0.75 * 0.75 + 0.25 * 0.98).Within(1e-15));
    }

    // --- E_Curr (p729, Errata C11) ---

    [TestCase(true, 4.0, 16.0)]
    [TestCase(false, 10.0, 10.0)]
    public void ErrataC11_CurrentEnergy(bool interpolate, double first, double second)
    {
        // One envelope band of two bins with constant |X| = 2 and 4 over slots RATE·t_E(l) + 2 … RATE·t_E(l+1) + 1.
        float[] re = new float[40 * 64], im = new float[40 * 64];
        for (int s = 2; s < 6; s++)
        {
            re[s * 64 + 10] = 2;
            im[s * 64 + 11] = 4;
        }
        double[] energy = new double[64];

        SbrHfChannel.Measure(re, im, interpolate, [10, 12], 1, 10, 2, 0, 4, energy);

        Assert.That(energy[..2], Is.EqualTo(new[] { first, second }));
    }

    // --- Limiter and boost (p730-731, Errata §10.2, D11) ---

    private static double[] Limit(double eOrig, double eCurr, double gain, double noise, double sine, bool attack = false, double limGain = 1.0,
        double eps0 = SbrConstants.Epsilon0)
    {
        double[] g = [gain], q = [noise], s = [sine];
        SbrHfChannel.Limit([eOrig], [eCurr], g, q, s, [10, 11], 1, 10, attack, limGain, eps0);
        return [g[0], q[0], s[0]];
    }

    [Test]
    public void LimiterEpsilon_ErrataD11()
    {
        double floating = Math.Sqrt((SbrConstants.Epsilon0 + 1e-8) / SbrConstants.Epsilon0);
        double iso = Math.Sqrt((SbrConstants.Epsilon0Iso + 1e-8) / SbrConstants.Epsilon0Iso);
        Assert.That(floating, Is.EqualTo(1.0411).Within(1e-4), "the float-path epsilon 2^-23");
        Assert.That(iso, Is.EqualTo(100.005).Within(1e-3), "ISO's printed 1e-12 (documentation only)");
        // The fixed-point path's ε ≈ 1e-5 would give ≈ 1.0005 (Errata D11); not shipped.

        // ΣE_OrigMapped = 1e-8, ΣE_Curr = 0: the gain clips to the bound, and the boost (no residual energy) uses the same epsilon.
        double[] limited = Limit(1e-8, 0, 1e9, 0, 0);
        Assert.That(limited[0], Is.EqualTo(floating * floating).Within(1e-9));
    }

    [Test]
    public void Boost_RatioImplyingTwo_UsesTheCap()
    {
        // E = 4, E_Curr = 1, G = 1 (below the bound 2): residual energy 1 → ratio 4 → boost 2 → capped at 1.584893192 (4 dB). Noise in an attack
        // envelope is left out of the residual but still boosted.
        double[] boosted = Limit(4, 1, 1, 0.5, 0, attack: true);

        Assert.That(boosted, Is.EqualTo(new[] { SbrConstants.BoostMax, 0.5 * SbrConstants.BoostMax, 0 }));
    }

    [Test]
    public void Boost_BelowTheCap()
    {
        double[] boosted = Limit(2.25, 1, 1, 0, 0);

        Assert.That(boosted[0], Is.EqualTo(1.5).Within(1e-6));
    }

    [Test]
    public void ClippedGain_ReducesItsNoiseProportionally_AndTheBoostSeesBoth()
    {
        // E = E_Curr = 1, limGain 1: bound 1. G = 4 → 1 and Q_M = 2 → 0.5; residual 1 + 0.25 → boost √(1/1.25).
        double[] limited = Limit(1, 1, 4, 2, 0);
        double boost = Math.Sqrt(1 / 1.25);

        Assert.That(limited[..2], Is.EqualTo(new[] { boost, 0.5 * boost }).Within(1e-6));
    }

    [Test]
    public void GainBound_IsCappedAtOneHundredThousand()
    {
        double[] limited = Limit(1e20, 0, 1e9, 0, 0);

        Assert.That(limited[0], Is.EqualTo(SbrConstants.GainMax * SbrConstants.BoostMax).Within(1e-6));
    }

    [Test]
    public void ZeroGain_KeepsItsNoise()
    {
        // Q_MLim = min(Q_M, Q_M·G_Max/G) with G = 0 is Q_M; no division by zero.
        double[] limited = Limit(1, 1, 0, 0.5, 0, attack: true);

        Assert.That(limited[1], Is.EqualTo(0.5 * SbrConstants.BoostMax));
    }

    [Test]
    public void Sinusoid_EntersTheResidual_AndItsNoiseDoesNot()
    {
        // E = 9, E_Curr = 1, G = 1, sine 2, noise 5 at the sinusoid bin: residual 1 + 4 (noise excluded) → boost √(9/5).
        double[] boosted = Limit(9, 1, 1, 5, 2);

        Assert.That(boosted[0], Is.EqualTo(Math.Sqrt(9 / 5.0)).Within(1e-6));
    }

    // --- Decoder-level state ---

    private static List<byte[]> Frames(int count, Func<int, SbrInjector.Element?> fill)
    {
        byte[] stream = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac", Mono + ".aac"));
        return [.. SbrInjector.BeforeEnd(stream, i => fill(i) is { } e ? [e] : []).Take(count)];
    }

    private static AacDecoder Run(IEnumerable<byte[]> frames, Action<int, AacDecoder>? after = null)
    {
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        int i = 0;
        foreach (byte[] frame in frames)
        {
            Step(decoder, frame);
            after?.Invoke(i++, decoder);
        }
        return decoder;
    }

    private static void Step(AacDecoder decoder, byte[] frame)
    {
        if (!AdtsHeader.TryParse(frame, out AdtsHeader header)) Assert.Fail("not an ADTS frame");
        int offset = header.HeaderLength;
        decoder.DecodeBlock(frame, header, 0, ref offset, out _);
    }

    private static SbrFrequencyTables Tables(SbrHeader? header = null) => SbrStreamWriter.Tables(GridRate, header ?? Base);

    private static SbrInjector.Element Fill(SbrHeader? header, SbrStreamWriter.Channel channel, SbrHeader? active = null) =>
        SbrStreamWriter.Fill(header, SbrStreamWriter.Data(Tables(active ?? header ?? Base), (active ?? header ?? Base).AmpRes, channel));

    private static SbrStreamWriter.Channel Flat(SbrHeader? header = null, int[]? invf = null, bool[]? harmonics = null)
    {
        SbrStreamWriter.Channel flat = SbrStreamWriter.Flat(Tables(header));
        return flat with { Invf = invf ?? flat.Invf, Harmonics = harmonics };
    }

    private static int[] Invf(int mode, SbrHeader? header = null) => [.. Enumerable.Repeat(mode, Tables(header).NQ)];

    /// <summary>VARVAR, one envelope, borders [1, 16]: 30 assembled QMF slots starting at slot 2.</summary>
    private static SbrStreamWriter.Channel ThirtySlots(SbrHeader? header = null) =>
        Flat(header) with { Grid = new SbrStreamWriter.Grid(SbrFrameClass.VarVar, [0], VarBord0: 1, VarBord1: 0) };

    private static SbrHfChannel Hf(AacDecoder decoder) => decoder.SbrState!.Hf(0);

    [Test]
    public void NoiseAndSinePhases_AdvanceByTheAssembledSlots_AndUncoveredSlotsAreCounted()
    {
        int m = Tables().M;
        List<(int Noise, int Sine)> phases = [];
        AacDecoder decoder = Run(Frames(3, i => Fill(i == 0 ? Base : null, i == 0 ? ThirtySlots() : Flat())),
            (_, d) => phases.Add((Hf(d).IndexNoise, Hf(d).IndexSine)));

        // Frame 0 on a fresh element: f starts at m + 1 (indexNoise 0), 30 slots → 30·M; sine 30 mod 4 = 2. Then 32 slots per frame (Errata C12).
        Assert.That(phases, Is.EqualTo(new[] { (30 * m % 512, 2), ((30 + 32) * m % 512, 2), ((30 + 64) * m % 512, 2) }));
        AacStatistics s = decoder.Statistics;
        Assert.That((s.SbrHfChannelFrames, s.SbrUncoveredHfFrames, s.SbrUncoveredHfSlots, s.SbrUpsampleOnlyFrames), Is.EqualTo((3L, 1L, 2L, 0L)),
            "P35: slots 0..1 of frame 0 have no HF");
    }

    [Test]
    public void UncoveredLeadingSlots_AreZero()
    {
        Tables();
        AacDecoder decoder = Run(Frames(1, _ => Fill(Base, ThirtySlots())));
        SbrHfChannel hf = Hf(decoder);
        SbrFrequencyTables tables = decoder.SbrState!.Element(0).Tables;

        // Y slots 2..3 (output slots 0..1) are not assembled; slot 4 (output 2, RATE·t_E(0)) is.
        for (int s = 2; s < 4; s++)
        {
            for (int k = tables.Kx; k < tables.Kx + tables.M; k++) Assert.That((hf.YRe[s * 64 + k], hf.YIm[s * 64 + k]), Is.EqualTo((0f, 0f)));
        }
        bool any = false;
        for (int k = tables.Kx; k < tables.Kx + tables.M; k++) any |= hf.YRe[4 * 64 + k] != 0;
        Assert.That(any, Is.True);
    }

    [Test]
    public void FallbackFrames_FreezeThePhasesAndChirp_AndForgetThePreviousAttack()
    {
        // FIXVAR with no relative borders and pointer 1: l_A = L_E + 1 − 1 = L_E, so the frame ends on an attack (lAPrev = 0 next frame).
        SbrStreamWriter.Channel attack = Flat(invf: Invf(3)) with { Grid = new SbrStreamWriter.Grid(SbrFrameClass.FixVar, [0], Pointer: 1) };
        List<(int, int, double, bool)> states = [];
        Run(Frames(4, i => i switch
        {
            0 => Fill(Base, attack),
            1 or 2 => null,
            _ => Fill(null, Flat(invf: Invf(1)))
        }), (_, d) => states.Add((Hf(d).IndexNoise, Hf(d).IndexSine, Hf(d).Bandwidth[0], Hf(d).PreviousEndedOnAttack)));

        int m = Tables().M;
        double strong = 0.90625 * 0.98;
        Assert.That(states[0], Is.EqualTo((32 * m % 512, 0, strong, true)));
        Assert.That(states[1], Is.EqualTo((32 * m % 512, 0, strong, false)), "P32: a fallback forgets the attack; phases and chirp freeze (Review G6)");
        Assert.That(states[2], Is.EqualTo(states[1]));
        // A headerless restore (P28/P59 recovery) continues the frozen state: Strong → Low falls from the frozen 0.888125.
        Assert.That(states[3], Is.EqualTo((64 * m % 512, 0, 0.75 * 0.75 + 0.25 * strong, false)));
    }

    [Test]
    public void RestoringHeader_RestartsTheNoisePhase_ButNotTheSinePhase()
    {
        // A header cut short drops HeaderSeen; the next header is a reset (indexNoise = 0), while indexSine is never cleared (p732).
        SbrInjector.Element truncated = SbrInjector.Fill(13, [(1, 1), (0, 3)], 1);
        List<(int, int)> phases = [];
        Run(Frames(3, i => i switch
        {
            0 => Fill(Base, ThirtySlots()),
            1 => truncated,
            _ => Fill(Base, Flat())
        }), (_, d) => phases.Add((Hf(d).IndexNoise, Hf(d).IndexSine)));

        int m = Tables().M;
        Assert.That(phases, Is.EqualTo(new[] { (30 * m % 512, 2), (30 * m % 512, 2), (32 * m % 512, 2) }));
    }

    [Test]
    public void ResetFillsTheSmoothingHistoryFromEnvelopeZero()
    {
        // P36: four history columns, seeded from G_LimBoost(m, 0) on reset and rolled every HF frame.
        AacDecoder decoder = Run(Frames(1, _ => Fill(Base, Flat())));
        SbrHfChannel hf = Hf(decoder);
        int m = decoder.SbrState!.Element(0).Tables.M;

        for (int i = 0; i < m; i++)
        {
            (double g, double q) = hf.HistoryAt(0, i);
            for (int c = 1; c < 4; c++) Assert.That(hf.HistoryAt(c, i), Is.EqualTo((g, q)), $"m {i} column {c}");
        }
    }

    [Test]
    public void ChirpPositionsLeavingTheNoiseGrid_AreCleared()
    {
        // P37 (Decision): a position leaving the active noise grid is cleared, so a returning one starts from Off/zero.
        SbrHeader wide = SbrStreamWriter.Header(start: 5, stop: 9, noiseBands: 3);
        SbrHeader narrow = SbrStreamWriter.Header(start: 5, stop: 9, noiseBands: 1);
        Assert.That((Tables(wide).NQ, Tables(narrow).NQ), Is.EqualTo((5, 2)), "headers giving NQ 5 and 2");
        List<double> position2 = [];
        Run(Frames(3, i => i switch
        {
            0 => Fill(wide, Flat(wide, invf: Invf(3, wide))),
            1 => Fill(narrow, Flat(narrow, invf: Invf(3, narrow))),
            _ => Fill(wide, Flat(wide, invf: Invf(1, wide)))
        }), (_, d) => position2.Add(Hf(d).Bandwidth[2]));

        Assert.That(position2, Is.EqualTo(new[] { 0.90625 * 0.98, 0, 0.54375 }).Within(1e-12));
    }

    [Test]
    public void SinusoidHistory_IsByAbsoluteBin_SurvivesAFallback_AndClearsOnReset()
    {
        SbrFrequencyTables tables = Tables();
        bool[] harmonics = new bool[tables.NHigh];
        harmonics[1] = true;
        int bin = (tables.High[1] + tables.High[2]) / 2;
        List<bool> flags = [];
        AacDecoder decoder = Run(Frames(2, i => i == 0 ? Fill(Base, Flat(harmonics: harmonics)) : null), (_, d) => flags.Add(Hf(d).PreviousSineAt(bin)));

        Assert.That(flags, Is.EqualTo(new[] { true, true }));
        decoder.Reset();
        Assert.That(Hf(decoder).PreviousSineAt(bin), Is.False);
    }

    /// <summary>VARVAR, one envelope, borders [0, 18]: the frame trails two time slots into the next one (lTemp = 2·18 − 32 = 4).</summary>
    private static SbrStreamWriter.Channel Trailing18() =>
        Flat() with { Grid = new SbrStreamWriter.Grid(SbrFrameClass.VarVar, [0], VarBord0: 0, VarBord1: 2) };

    private static (float[] Re, float[] Im) ComposeHf(SbrHfChannel hf, int l)
    {
        float[] re = new float[64], im = new float[64];
        hf.Compose(l, new float[40 * Bands], new float[40 * Bands], re, im);
        return (re, im);
    }

    [Test]
    public void PreviousTrailingBorder_SuppliesTheFirstSlots_FromYPrime()
    {
        // Errata C9 / p721: frame N trails to t_E = 18, so output slots 0..3 of N+1 read Y′(k, l + t_HFAdj + 32) = N's slots 34..37 exactly,
        // and slot 4 onwards the current Y at l + t_HFAdj. A t_E(0) of 0 after a trailing 18 is counted, not discarded.
        float[] previousRe = [], previousIm = [];
        AacDecoder decoder = Run(Frames(2, i => Fill(i == 0 ? Base : null, i == 0 ? Trailing18() : Flat())), (i, d) =>
        {
            if (i == 0) (previousRe, previousIm) = (Hf(d).YRe.ToArray(), Hf(d).YIm.ToArray());
        });
        SbrHfChannel hf = Hf(decoder);
        SbrFrequencyTables tables = decoder.SbrState!.Element(0).Tables;
        int kx = tables.Kx, end = kx + tables.M;

        for (int l = 0; l < 6; l++)
        {
            (float[] re, float[] im) = ComposeHf(hf, l);
            bool overlap = l < 4;
            int slot = overlap ? l + 2 + 32 : l + 2;
            ReadOnlySpan<float> sourceRe = overlap ? previousRe : hf.YRe, sourceIm = overlap ? previousIm : hf.YIm;
            for (int k = kx; k < end; k++)
            {
                Assert.That((re[k], im[k]), Is.EqualTo((sourceRe[slot * 64 + k], sourceIm[slot * 64 + k])), $"slot {l} band {k}");
            }
            Assert.That(re[end..], Is.All.Zero);
        }
        Assert.That(previousRe.AsSpan(34 * 64 + kx, tables.M).ToArray(), Has.Some.Not.Zero, "N carries HF into its overlap slots");
        Assert.That(decoder.Statistics.SbrBorderMismatches, Is.EqualTo(1));
    }

    [Test]
    public void FirstFallbackFrame_KeepsThePreviousOverlap_AndTheSecondHasNoHf()
    {
        // P33: frame N trails to 18; N+1 has no SBR payload → slots 0..3 keep N's Y′, then pure QMF; N+2 replays nothing.
        float[] previousRe = [];
        List<(float[] Re, float[] Im)[]> composed = [];
        Run(Frames(3, i => i == 0 ? Fill(Base, Trailing18()) : null), (i, d) =>
        {
            if (i == 0) previousRe = Hf(d).YRe.ToArray();
            else composed.Add([.. Enumerable.Range(0, 32).Select(l => ComposeHf(Hf(d), l))]);
        });
        SbrFrequencyTables tables = Tables();
        int kx = tables.Kx, end = kx + tables.M;

        for (int l = 0; l < 4; l++)
        {
            Assert.That(composed[0][l].Re[kx..end], Is.EqualTo(previousRe.AsSpan((l + 34) * 64 + kx, tables.M).ToArray()), $"slot {l}");
        }
        for (int l = 4; l < 32; l++) Assert.That(composed[0][l].Re[32..], Is.All.Zero, $"slot {l}");
        Assert.That(composed[1].SelectMany(x => x.Re[32..]), Is.All.Zero, "the second fallback frame has no HF");
    }

    [Test]
    public void ConcealedFrame_RunsNoHf_AndFreezesTheHfState()
    {
        // D11(b): a concealed frame is zero core → X_Low below 32 → synthesis. The last frame's committed data must not be replayed on it.
        AacDecoder decoder = Run(Frames(2, i => Fill(i == 0 ? Base : null, Flat(invf: Invf(3)))));
        SbrHfChannel hf = Hf(decoder);
        (int, int, double) before = (hf.IndexNoise, hf.IndexSine, hf.Bandwidth[0]);
        long hfFrames = decoder.Statistics.SbrHfChannelFrames;

        decoder.Conceal(1);

        Assert.That(decoder.Statistics.SbrHfChannelFrames, Is.EqualTo(hfFrames));
        Assert.That((hf.IndexNoise, hf.IndexSine, hf.Bandwidth[0]), Is.EqualTo(before));
    }

    [Test]
    public void ErrataC5_Table7PatchMap_IsByDestination()
    {
        // FsSBR 32000, start 0, stop 10, xover 0, linear, alter 0, noise_bands 2: six patches; destinations 50..54 take sources 4..8 and
        // 10..49 take 2 + ((k − 10) mod 8). The bandwidth of 50..54 comes from the destination's noise band, 4 (sources 4..8 lie in none).
        SbrFrequencyTables tables = SbrStreamWriter.Tables(32000, SbrStreamWriter.Header(start: 0, stop: 10, freqScale: 0, alterScale: 0));

        Assert.That((tables.Kx, tables.M, tables.NQ), Is.EqualTo((10, 45, 5)));
        Assert.That(tables.Noise[..6], Is.EqualTo(new[] { 10, 18, 26, 34, 44, 55 }));
        for (int k = 10; k < 50; k++) Assert.That(tables.SourceOf[k], Is.EqualTo(2 + (k - 10) % 8), $"k {k}");
        for (int k = 50; k < 55; k++) Assert.That((tables.SourceOf[k], tables.NoiseBandOf[k]), Is.EqualTo((k - 46, 4)), $"k {k}");
    }

    [Test]
    public void ErrataC5_DiscardedPatchBins_HaveNoSourceButKeepTheirBands()
    {
        // §5.3 header (48000, start 4, stop 14, linear, alter 0): patch [2,12) → [12,22); the 2-bin patch for 22..23 is discarded.
        SbrFrequencyTables tables = SbrStreamWriter.Tables(48000, SbrStreamWriter.Header(start: 4, stop: 14, freqScale: 0, alterScale: 0));

        Assert.That((tables.Kx, tables.M, tables.NumPatches), Is.EqualTo((12, 12, 1)));
        for (int k = 12; k < 22; k++) Assert.That(tables.SourceOf[k], Is.EqualTo(k - 10), $"k {k}");
        Assert.That(tables.SourceOf[22..24], Is.EqualTo(new[] { -1, -1 }));
        int topLimiter = tables.NL - 1, topNoise = tables.NQ - 1;
        Assert.That(tables.Limiter[tables.NL], Is.EqualTo(24));
        Assert.That(tables.LimiterBandOf[22..24], Is.EqualTo(new[] { topLimiter, topLimiter }));
        Assert.That(tables.NoiseBandOf[22..24], Is.EqualTo(new[] { topNoise, topNoise }));
    }

    [Test]
    public void HeDecode_IsFarFasterThanRealTime_AndAllocatesNothingPerFrame()
    {
        // R7: the HF stage keeps every buffer per channel; a steady HE stream allocates nothing and decodes in a small fraction of real time.
        List<byte[]> frames = HeStreams.Split(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", "noise_44k_mono.aac")));
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        void Pass()
        {
            foreach (byte[] frame in frames) Step(decoder, frame);
        }
        Pass();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Pass();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        const int Rounds = 10;
        for (int round = 0; round < Rounds; round++) Pass();
        double ratio = watch.Elapsed.TotalSeconds / (Rounds * frames.Count * 2048.0 / 44100);
        TestContext.Out.WriteLine($"HE mono decode: {ratio:P2} of real time, {allocated} bytes allocated per pass");

        Assert.That(allocated, Is.LessThan(1024));
        Assert.That(ratio, Is.LessThan(0.1));
    }

    [Test]
    public void SmoothingFilter_StepResponse()
    {
        // G_Filt(i) = Σ_j G_Temp(i − j + 4)·h(j), j = 0 newest (weight 1/3): a step from 0 to 1 rises 1/3, 0.635, 0.853, 0.968, 1.
        double[] temp = new double[9 * 64];
        for (int c = 4; c < 9; c++) temp[c * 64] = 1;
        double[] response = [.. Enumerable.Range(4, 5).Select(c => SbrHfChannel.Smooth(temp, c * 64))];
        double[] h = SbrConstants.SmoothingFilter;

        Assert.That(response, Is.EqualTo(new[] { h[0], h[0] + h[1], h[0] + h[1] + h[2], h[0] + h[1] + h[2] + h[3], h.Sum() }).Within(1e-15));
        Assert.That(h.Sum(), Is.EqualTo(1).Within(1e-13));
    }

    [Test]
    public void SeekThenHeaderlessPayload_StaysUpsampleOnly_UntilAHeader()
    {
        // P7, Review G8: Reset() forgets the header; a headerless payload is parsed but not applied, and the next header refills the smoothing
        // history from envelope 0.
        SbrHeader smoothing = Base with { SmoothingMode = 0 };
        AacDecoder decoder = Run(Frames(2, _ => Fill(smoothing, Flat(smoothing))));
        decoder.Reset();
        List<byte[]> more = Frames(4, i => Fill(i < 2 ? null : smoothing, Flat(smoothing)));
        long hf = decoder.Statistics.SbrHfChannelFrames;
        foreach (byte[] frame in more.Take(2)) Step(decoder, frame);
        Assert.That((decoder.Statistics.SbrHfChannelFrames, decoder.Statistics.SbrInvalidFrames(SbrInvalidReason.AwaitingHeader)), Is.EqualTo((hf, 2L)));

        Step(decoder, more[2]);
        SbrHfChannel state = Hf(decoder);
        int m = decoder.SbrState!.Element(0).Tables.M;
        Assert.That(decoder.Statistics.SbrHfChannelFrames, Is.EqualTo(hf + 1));
        for (int i = 0; i < m; i++)
        {
            for (int c = 1; c < 4; c++) Assert.That(state.HistoryAt(c, i), Is.EqualTo(state.HistoryAt(0, i)), $"m {i}");
        }
    }

    [Test]
    public void AnotherKindOfElementAtTheSlot_ResetsTheElementAndItsHf()
    {
        // P61: history is keyed to the slot and the element kind; a pair taking a single element's slot starts over (no header, no rows, no HF
        // history), while the same kind keeps everything.
        AacDecoder decoder = Run(Frames(2, i => Fill(i == 0 ? Base : null, ThirtySlots())));
        SbrProcessor sbr = decoder.SbrState!;
        Assume.That(Hf(decoder).IndexSine, Is.Not.Zero);

        Assert.That(sbr.Claim(0, OwnerKind.Single), Is.False);
        Assert.That((sbr.Element(0).HeaderSeen, Hf(decoder).IndexSine), Is.EqualTo((true, Hf(decoder).IndexSine)));
        Assert.That(sbr.Claim(0, OwnerKind.Pair), Is.True);
        Assert.That((sbr.Element(0).HeaderSeen, sbr.Element(0).Channels[0].EnvelopeRowValid, Hf(decoder).IndexSine, Hf(decoder).IndexNoise),
            Is.EqualTo((false, false, 0, 0)));
    }

    [Test]
    public void CouplingSwitches_KeepHfOn_AndAreCounted()
    {
        // P29: a pair may switch between coupled and independent coding from frame to frame; with frequency-coded data every frame is accepted
        // and both channels keep HF.
        byte[] stream = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac", "ms_22k_stereo.aac"));
        SbrFrequencyTables tables = Tables();
        SbrStreamWriter.Channel flat = SbrStreamWriter.Flat(tables);
        SbrStreamWriter.Channel balance = SbrStreamWriter.Flat(tables, envelopeStart: 12, noiseStart: 6);
        List<byte[]> frames = SbrInjector.BeforeEnd(stream, i =>
            [SbrStreamWriter.Fill(i == 0 ? Base : null, SbrStreamWriter.Data(tables, 0, flat, i % 2 == 0 ? flat : balance, coupling: i % 2 == 1))]);
        AacDecoder decoder = Run(frames);
        AacStatistics s = decoder.Statistics;

        Assert.That(s.SbrHfChannelFrames, Is.EqualTo(2L * frames.Count));
        Assert.That((s.SbrCouplingSwitchFrames, s.SbrCoupledFrames, s.SbrUncoupledCpeFrames), Is.EqualTo(((long)frames.Count - 1, frames.Count / 2L, (frames.Count + 1) / 2L)));
        foreach (SbrInvalidReason reason in Enum.GetValues<SbrInvalidReason>()) Assert.That(s.SbrInvalidFrames(reason), Is.Zero, reason.ToString());
    }
}
