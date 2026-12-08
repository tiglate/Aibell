namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Our decoder against ffmpeg as a black box (plan §6.3). Calibration first (LC, and ffmpeg's float vs fixed decoders against each other), then
/// the S2 upsample-only HE path. Lags are asserted, not just searched: raw decoder outputs must line up at lag 0.
/// </summary>
[TestFixture]
[Category("Oracle")]
public sealed class OracleTests
{
    private static OracleHarness.Pcm DecodeOurs(string path, SbrHandling handling)
    {
        byte[] data = File.ReadAllBytes(path);
        AdtsFrameReader reader = new();
        data.CopyTo(reader.GetWriteBuffer());
        reader.Advance(data.Length);
        reader.Complete();
        AacDecoder decoder = new() { SbrHandling = handling };
        List<float> samples = [];
        int rate = 0, channels = 0;
        while (reader.TryRead(out AdtsHeader header, out _))
        {
            ReadOnlySpan<byte> frame = reader.LastFrame;
            int offset = header.HeaderLength;
            for (int block = 0; block < header.RawBlocks; block++)
            {
                decoder.DecodeBlock(frame, header, block, ref offset, out _);
                rate = decoder.OutputSampleRate;
                channels = decoder.OutputChannels;
                for (int n = 0; n < decoder.OutputFrameLength; n++)
                {
                    for (int c = 0; c < channels; c++) samples.Add(decoder.GetChannel(c)[n]);
                }
            }
        }
        return new OracleHarness.Pcm(rate, channels, [.. samples]);
    }

    private static async Task<(OracleHarness.Pcm Ours, OracleHarness.Pcm Float, OracleHarness.Pcm Fixed)> RunAsync(string path, SbrHandling handling)
    {
        Task<OracleHarness.Pcm[]> references = OracleHarness.DecodeAllAsync(path, "aac", "aac_fixed");
        OracleHarness.Pcm ours = await Task.Run(() => DecodeOurs(path, handling));
        OracleHarness.Pcm[] both = await references;
        return (ours, both[0], both[1]);
    }

    private static void Report(string name, OracleHarness.Pcm ours, OracleHarness.Pcm reference, int channel, int skip, out int lag, out double snr)
    {
        float[] a = reference.Channel(channel), b = ours.Channel(channel);
        lag = OracleHarness.Lag(a, b, 2048);
        snr = OracleHarness.SnrDb(a, b, lag, skip, b.Length - skip);
        TestContext.Out.WriteLine($"ORACLE {name} ch{channel}: rate {ours.Rate}/{reference.Rate} ch {ours.Channels}/{reference.Channels} frames {ours.Frames}/{reference.Frames} lag {lag} snr {snr:F1} dB");
    }

    [TestCase("aac/rate_24000_mono")]
    [TestCase("aac/rate_7350_mono")]
    [TestCase("aac/ms_22k_stereo")]
    public async Task Calibration_LcAgainstFfmpeg(string name)
    {
        OracleHarness.RequireFfmpeg();
        (OracleHarness.Pcm ours, OracleHarness.Pcm floating, OracleHarness.Pcm fixedPoint) = await RunAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", name + ".aac"), SbrHandling.Reject);

        Report(name + " vs aac", ours, floating, 0, 0, out int lag, out double snr);
        Report(name + " aac_fixed vs aac", fixedPoint, floating, 0, 0, out int fixedLag, out double fixedSnr);
        Assert.That((ours.Rate, ours.Channels, ours.Frames), Is.EqualTo((floating.Rate, floating.Channels, floating.Frames)));
        Assert.That(lag, Is.Zero);
        Assert.That(fixedLag, Is.Zero);
        Assert.That(snr, Is.GreaterThan(120));
        Assert.That(fixedSnr, Is.GreaterThan(80));
    }

    /// <summary>
    /// P43: a 7,350 Hz core with implicit SBR (a header in every payload) builds its SBR tables at 16,000 Hz (Table 4.82 maps 7,350 Hz to the 8,000 Hz
    /// tables) and outputs 14,700 Hz with real HF. Compared with ffmpeg's float decoder over the whole band and above the core Nyquist.
    /// </summary>
    [Test]
    public async Task Core7350_HeAgainstFfmpeg()
    {
        OracleHarness.RequireFfmpeg();
        string path = Path.Combine(Path.GetTempPath(), $"aibell-he7350-{Guid.NewGuid():N}.aac");
        File.WriteAllBytes(path, HeStreams.Join(HeStreams.He("rate_7350_mono")));
        try
        {
            (OracleHarness.Pcm ours, OracleHarness.Pcm floating, _) = await RunAsync(path, SbrHandling.Decode);
            Assert.That((ours.Rate, floating.Rate), Is.EqualTo((14700, 14700)));
            Assert.That((ours.Channels, ours.Frames), Is.EqualTo((floating.Channels, floating.Frames)));
            Report("he 7350", ours, floating, 0, 2048, out int lag, out double snr);
            Assert.That(lag, Is.Zero);
            Assert.That(snr, Is.GreaterThan(50));
            double cutoff = ours.Rate / 4.0 * 1.1;
            float[] reference = OracleHarness.HighPass(floating.Channel(0), floating.Rate, cutoff);
            float[] high = OracleHarness.HighPass(ours.Channel(0), ours.Rate, cutoff);
            double energy = 0;
            foreach (float v in high) energy += v * v;
            double level = 10 * Math.Log10(energy / high.Length + 1e-30);
            double highSnr = OracleHarness.SnrDb(reference, high, 0, 2048, high.Length - 2048);
            TestContext.Out.WriteLine($"ORACLE he 7350 HF band above {cutoff:F0} Hz: level {level:F1} dBFS, snr {highSnr:F1} dB");
            Assert.That(level, Is.GreaterThan(-80), "the HF band is generated");
            Assert.That(highSnr, Is.GreaterThan(50), "HF band");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("implicit_24k_mono")]
    [TestCase("implicit_22k_stereo")]
    public async Task UpsampleOnly_AgainstFfmpeg(string name)
    {
        // Headerless SBR payloads: ffmpeg also produces the 2Fc upsample-only output (no HF without a header). Same rate, channels, length
        // and lag 0 (both carry the 962-sample SBR delay); the waveform is compared away from the first frame.
        OracleHarness.RequireFfmpeg();
        (OracleHarness.Pcm ours, OracleHarness.Pcm floating, _) = await RunAsync(HeSyntheticFixtures.FixturePath(name + ".aac"), SbrHandling.Decode);

        Assert.That((ours.Rate, ours.Channels, ours.Frames), Is.EqualTo((floating.Rate, floating.Channels, floating.Frames)));
        for (int c = 0; c < ours.Channels; c++)
        {
            Report(name, ours, floating, c, 2048, out int lag, out double snr);
            Assert.That(lag, Is.Zero);
            Assert.That(snr, Is.GreaterThan(120));
        }
    }

    /// <summary>
    /// S5 gate (plan §6.3): mono HE with smoothing_mode 1 (every fdkaac header) against ffmpeg's float decoder: lag 0, full band ≥ min(50,
    /// spread − 6) dB with a 30 dB floor, where the spread is ffmpeg's fixed-point decoder against its float one. The band above the core
    /// Nyquist is also measured on its own (≥ 50 dB) so a missing HF band cannot hide under the core; a mono core gives L == R bit-exact.
    /// </summary>
    [TestCase("clicks_44k_mono")]
    [TestCase("tone_32k_mono")]
    [TestCase("noise_44k_mono")]
    [TestCase("sweep_48k_mono")]
    public async Task HfMono_AgainstFfmpeg(string name)
    {
        OracleHarness.RequireFfmpeg();
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", name + ".aac");
        (OracleHarness.Pcm ours, OracleHarness.Pcm floating, OracleHarness.Pcm fixedPoint) = await RunAsync(path, SbrHandling.Decode);

        Assert.That((ours.Rate, ours.Channels, ours.Frames), Is.EqualTo((floating.Rate, floating.Channels, floating.Frames)));
        Report(name + " aac_fixed vs aac", fixedPoint, floating, 0, 2048, out _, out double spread);
        for (int c = 0; c < ours.Channels; c++)
        {
            Report(name, ours, floating, c, 2048, out int lag, out double snr);
            Assert.That(lag, Is.Zero);
            Assert.That(snr, Is.GreaterThanOrEqualTo(Math.Max(30, Math.Min(50, spread - 6))));
        }
        Assert.That(ours.Channel(1), Is.EqualTo(ours.Channel(0)), "dual mono");
        double cutoff = ours.Rate / 4.0 * 1.1;
        float[] reference = OracleHarness.HighPass(floating.Channel(0), floating.Rate, cutoff);
        float[] high = OracleHarness.HighPass(ours.Channel(0), ours.Rate, cutoff);
        double energy = 0;
        foreach (float v in reference) energy += v * v;
        double level = 10 * Math.Log10(energy / reference.Length + 1e-30);
        double highSnr = OracleHarness.SnrDb(reference, high, 0, 2048, high.Length - 2048);
        TestContext.Out.WriteLine($"ORACLE {name} HF band above {cutoff:F0} Hz: level {level:F1} dBFS, snr {highSnr:F1} dB");
        if (level > -80) Assert.That(highSnr, Is.GreaterThanOrEqualTo(50), "HF band");
    }

    /// <summary>
    /// S5/S6 route 1 (plan §6.2): random but valid SBR payloads (every frame class, continuous borders, sinusoids, invf, both resolutions) on an
    /// LC core, decoded by us and by ffmpeg's float decoder as a black box. Covers what the fdkaac headers never set: smoothing_mode 0,
    /// interpol_freq 0, amp_res 1 and every limiter setting. Full band ≥ 50 dB at lag 0, and the band above the core Nyquist on its own.
    /// </summary>
    [TestCase("rate_22050_mono", 0, 1, 0, 2, 2, 11)]
    [TestCase("rate_22050_mono", 0, 0, 1, 0, 0, 12)]
    [TestCase("rate_22050_mono", 1, 0, 0, 3, 3, 13)]
    [TestCase("rate_24000_mono", 0, 1, 1, 1, 1, 14)]
    [TestCase("rate_24000_mono", 1, 1, 0, 2, 2, 15)]
    [TestCase("ms_22k_stereo", 0, 1, 0, 2, 2, 16, true)]
    [TestCase("ms_22k_stereo", 1, 0, 1, 1, 0, 17, true)]
    [TestCase("ms_22k_stereo", 0, 1, 1, 3, 1, 18, false)]
    public async Task SyntheticHf_AgainstFfmpeg(string core, int smoothing, int interpol, int ampRes, int limiterBands, int limiterGains, int seed,
        bool coupling = false)
    {
        OracleHarness.RequireFfmpeg();
        SbrHeader header = SbrStreamWriter.Header(start: 5, stop: 9, ampRes: ampRes, limiterBands: limiterBands) with
        {
            LimiterGains = limiterGains,
            InterpolFreq = interpol,
            SmoothingMode = smoothing
        };
        List<byte[]> frames = SyntheticSbr.Build(core, header, seed, coupling: coupling);
        string path = Path.Combine(Path.GetTempPath(), $"aibell-synthetic-sbr-{core}-{seed}-{Environment.ProcessId}.aac");
        await File.WriteAllBytesAsync(path, [.. frames.SelectMany(f => f)]);
        try
        {
            (OracleHarness.Pcm ours, OracleHarness.Pcm floating, OracleHarness.Pcm fixedPoint) = await RunAsync(path, SbrHandling.Decode);
            Assert.That((ours.Rate, ours.Channels, ours.Frames), Is.EqualTo((floating.Rate, floating.Channels, floating.Frames)));
            double cutoff = floating.Rate / 4.0 * 1.1;
            for (int c = 0; c < ours.Channels; c++)
            {
                Report(core + " synthetic aac_fixed vs aac", fixedPoint, floating, c, 2048, out _, out double spread);
                Report(core + " synthetic", ours, floating, c, 2048, out int lag, out double snr);
                float[] reference = OracleHarness.HighPass(floating.Channel(c), floating.Rate, cutoff);
                double highSnr = OracleHarness.SnrDb(reference, OracleHarness.HighPass(ours.Channel(c), ours.Rate, cutoff), 0, 2048, ours.Frames - 2048);
                double highSpread = OracleHarness.SnrDb(reference, OracleHarness.HighPass(fixedPoint.Channel(c), fixedPoint.Rate, cutoff), 0, 2048,
                    ours.Frames - 2048);
                TestContext.Out.WriteLine($"ORACLE {core} synthetic seed {seed} ch{c} HF band: snr {highSnr:F1} dB, fixed-point spread {highSpread:F1} dB");
                // Random envelopes reach gains the encoders never send, so float rounding in the reference spreads widely (its own fixed-point
                // decoder lands about as far away as we do, or further); the bars are §6.3's spread-relative ones, plus "within 3 dB of the spread".
                Assert.That(lag, Is.Zero);
                Assert.That(snr, Is.GreaterThanOrEqualTo(Math.Max(30, Math.Min(50, spread - 6))).And.GreaterThanOrEqualTo(spread - 3));
                Assert.That(highSnr, Is.GreaterThanOrEqualTo(Math.Max(30, Math.Min(50, highSpread - 6))).And.GreaterThanOrEqualTo(highSpread - 3));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// S7 gate: channel pairs, coupled (`clicks_44k_stereo_coupled`) and uncoupled (`noise_44k_stereo`, `sweep_48k_stereo`), against ffmpeg's
    /// float decoder per channel at lag 0, full band against the §6.3 bar and the band above the core Nyquist on its own.
    /// </summary>
    [TestCase("clicks_44k_stereo_coupled")]
    [TestCase("noise_44k_stereo")]
    [TestCase("sweep_48k_stereo")]
    public async Task HfStereo_AgainstFfmpeg(string name)
    {
        OracleHarness.RequireFfmpeg();
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", name + ".aac");
        (OracleHarness.Pcm ours, OracleHarness.Pcm floating, OracleHarness.Pcm fixedPoint) = await RunAsync(path, SbrHandling.Decode);

        Assert.That((ours.Rate, ours.Channels, ours.Frames), Is.EqualTo((floating.Rate, floating.Channels, floating.Frames)));
        double cutoff = ours.Rate / 4.0 * 1.1;
        for (int c = 0; c < ours.Channels; c++)
        {
            Report(name + " aac_fixed vs aac", fixedPoint, floating, c, 2048, out _, out double spread);
            Report(name, ours, floating, c, 2048, out int lag, out double snr);
            float[] reference = OracleHarness.HighPass(floating.Channel(c), floating.Rate, cutoff);
            double highSnr = OracleHarness.SnrDb(reference, OracleHarness.HighPass(ours.Channel(c), ours.Rate, cutoff), 0, 2048, ours.Frames - 2048);
            TestContext.Out.WriteLine($"ORACLE {name} ch{c} HF band above {cutoff:F0} Hz: snr {highSnr:F1} dB");
            Assert.That(lag, Is.Zero);
            Assert.That(snr, Is.GreaterThanOrEqualTo(Math.Max(30, Math.Min(50, spread - 6))));
            Assert.That(highSnr, Is.GreaterThanOrEqualTo(50));
        }
    }

    /// <summary>
    /// PS2a gate: parametric stereo (IID/ICC, no phase) from a panned mono-core fixture, against ffmpeg's float decoder per channel at lag 0,
    /// plus the left/right energy balance. ffmpeg is a black box here; its PS output is a reference, not a specification.
    /// </summary>
    [TestCase("pan_44k_ps")]
    [TestCase("noise_44k_ps")]
    public async Task ParametricStereo_AgainstFfmpeg(string name)
    {
        OracleHarness.RequireFfmpeg();
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", name + ".aac");
        (OracleHarness.Pcm ours, OracleHarness.Pcm floating, OracleHarness.Pcm fixedPoint) = await RunAsync(path, SbrHandling.Decode);

        Assert.That((ours.Rate, ours.Channels, ours.Frames), Is.EqualTo((floating.Rate, floating.Channels, floating.Frames)));
        for (int c = 0; c < 2; c++)
        {
            Report(name + " aac_fixed vs aac", fixedPoint, floating, c, 2048, out _, out double spread);
            Report(name, ours, floating, c, 2048, out int lag, out double snr);
            Assert.That(lag, Is.Zero);
            Assert.That(snr, Is.GreaterThanOrEqualTo(Math.Max(30, Math.Min(50, spread - 6))));
        }
        double Balance(OracleHarness.Pcm pcm)
        {
            double left = pcm.Channel(0).Skip(2048).Sum(x => (double)x * x), right = pcm.Channel(1).Skip(2048).Sum(x => (double)x * x);
            return 10 * Math.Log10(left / right);
        }
        TestContext.Out.WriteLine($"ORACLE {name} L/R balance ours {Balance(ours):F2} dB, ffmpeg {Balance(floating):F2} dB");
        Assert.That(Balance(ours), Is.EqualTo(Balance(floating)).Within(0.5));
    }

    /// <summary>
    /// PS2 route 1: random but valid ps_data() (Review §PS readiness) on an LC mono core, decoded by us and by ffmpeg's float decoder as a black
    /// box. Reaches what the fdkaac fixtures never set: IPD/OPD, the 34-band grid, Rb, variable borders, held frames, explicit phase off, grid
    /// changes (20, 34, 20, 34 every two frames; IID/ICC only, as ffmpeg departs from Table 8.47 with phase, see
    /// <see cref="GridChangeWithPhase_AgainstFfmpegAndFaad"/>) and omitted ps_data (Errata D15; the replayed frame keeps the envelope count of the frame before it, where ffmpeg departs from
    /// the replay, see <see cref="PsSynthetic"/>). Per channel at lag 0, against the spread-relative bars of §6.3.
    /// </summary>
    [TestCase("phase20", new[] { 1 }, new[] { 1 }, true, false, false, false, 21)]
    [TestCase("grid34", new[] { 2 }, new[] { 2 }, false, false, false, false, 22)]
    [TestCase("phase34", new[] { 2 }, new[] { 2 }, true, false, false, false, 23)]
    [TestCase("rb20fine", new[] { 4 }, new[] { 4 }, true, false, false, false, 24)]
    [TestCase("rb34fine", new[] { 5 }, new[] { 5 }, true, false, false, false, 25)]
    [TestCase("phase10", new[] { 0 }, new[] { 3 }, true, false, false, false, 26)]
    [TestCase("variable", new[] { 1 }, new[] { 1 }, true, true, false, false, 27)]
    [TestCase("held", new[] { 1 }, new[] { 4 }, true, false, true, false, 28)]
    [TestCase("phaseOff", new[] { 1 }, new[] { 1 }, true, false, false, true, 29)]
    [TestCase("gridChanges", new[] { 1, 2, 4, 5 }, new[] { 0, 5, 3, 1 }, false, true, true, false, 30, false, 2)]
    [TestCase("omitted", new[] { 1 }, new[] { 1 }, true, true, false, false, 31, true)]
    [TestCase("omitted34", new[] { 2, 1 }, new[] { 2, 4 }, true, false, true, false, 32, true)]
    public async Task SyntheticPs_AgainstFfmpeg(string name, int[] iidModes, int[] iccModes, bool phase, bool variable, bool held, bool phaseOff,
        int seed, bool omit = false, int modePeriod = 8)
    {
        OracleHarness.RequireFfmpeg();
        List<byte[]> frames = PsSynthetic.Build("rate_22050_mono",
            new PsSynthetic.Scenario(iidModes, iccModes, phase, variable, held, phaseOff, QuietLowPhase: true, Omit: omit, ModePeriod: modePeriod), seed);
        string path = Path.Combine(Path.GetTempPath(), $"aibell-synthetic-ps-{name}-{seed}-{Environment.ProcessId}.aac");
        await File.WriteAllBytesAsync(path, [.. frames.SelectMany(f => f)]);
        try
        {
            (OracleHarness.Pcm ours, OracleHarness.Pcm floating, OracleHarness.Pcm fixedPoint) = await RunAsync(path, SbrHandling.Decode);
            Assert.That((ours.Rate, ours.Channels, ours.Frames), Is.EqualTo((floating.Rate, floating.Channels, floating.Frames)));
            for (int c = 0; c < 2; c++)
            {
                Report($"ps {name} aac_fixed vs aac", fixedPoint, floating, c, 2048, out _, out double spread);
                Report($"ps {name}", ours, floating, c, 2048, out int lag, out double snr);
                Assert.That(lag, Is.Zero);
                Assert.That(snr, Is.GreaterThanOrEqualTo(Math.Max(30, Math.Min(50, spread - 6))));
            }
            Assert.That(ours.Channel(0), Is.Not.EqualTo(ours.Channel(1)), "stereo");
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Explicit phase off for one frame between phase frames (P55): the smoother pauses (the frame after matches the uninterrupted history), the
    /// off frame mixes with real coefficients from its first slot, and the imaginary endpoint is held for the next phase frame (measured in
    /// ffmpeg and faad alike). The twin drops the extension from frame 3's header instead: the last cues are held and the smoother steps, as
    /// ffmpeg does (adopted; faad's output there matches neither reading). Constant cues at position 2 only, so ffmpeg's low-position departure
    /// plays no part.
    /// </summary>
    [TestCase(0, 2, false)]
    [TestCase(2, 0, false)]
    [TestCase(3, 5, false)]
    [TestCase(0, 2, true)]
    [TestCase(3, 5, true)]
    public async Task ExplicitPhaseOff_AgainstFfmpeg(int ipd, int opd, bool missingExtension)
    {
        OracleHarness.RequireFfmpeg();
        string path = Path.Combine(Path.GetTempPath(), $"aibell-ps-off-{Environment.ProcessId}-{ipd}{opd}{missingExtension}.aac");
        // P55 twin: the header of frame 3 turns the extension off altogether instead of sending enable_ipdopd = 0 (the cues are held).
        PsWriter.Data Frame(int i) => i != 3 ? PhaseAt(2, ipd, opd) : missingExtension ? PhaseAt(2, ipd, opd) with { EnableExt = false } : PhaseAt(2, ipd, opd, enabled: false);
        await File.WriteAllBytesAsync(path, [.. PsSynthetic.Build("rate_22050_mono", Frame).SelectMany(f => f)]);
        try
        {
            (OracleHarness.Pcm ours, OracleHarness.Pcm floating, _) = await RunAsync(path, SbrHandling.Decode);
            for (int c = 0; c < 2; c++)
            {
                Report($"ps {(missingExtension ? "missing extension" : "explicit off")} ipd {ipd} opd {opd}", ours, floating, c, 2048, out int lag, out double snr);
                Assert.That(lag, Is.Zero);
                Assert.That(snr, Is.GreaterThanOrEqualTo(100));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Explicit phase off with a different envelope count than its neighbours: the next phase frame starts its imaginary parts from the last
    /// phase endpoint, as faad does (ffmpeg starts from a value kept per envelope index instead, 0 when no phase frame used that index; measured,
    /// not adopted). faad from the fourth frame on: 83-93 dB here (16-bit output, and its decorrelator rounding with ICC on), against about
    /// 40 dB for the per-index start, so the bar sits at 75 dB.
    /// </summary>
    [TestCase(3, 1)]
    [TestCase(1, 3)]
    [TestCase(3, 3)]
    [TestCase(2, 1)]
    public async Task ExplicitPhaseOff_EnvelopeCounts_AgainstFaad(int offEnvIdx, int onEnvIdx)
    {
        OracleHarness.RequireFaad();
        PsWriter.Data Make(int envIdx, bool enabled)
        {
            int n = PsWriter.NumEnv(0, envIdx);
            int[] phase = [0, 0, 2, 6, 0, 0, 0, 0, 0, 0, 0];
            return new PsWriter.Data(envIdx, Header: true, EnableIid: true, IidMode: 1, EnableIcc: true, IccMode: 1, EnableExt: true,
                Iid: [.. Enumerable.Range(0, n).Select(_ => PsWriter.Row(20, 3))], Icc: [.. Enumerable.Range(0, n).Select(_ => PsWriter.Row(20, 3))],
                Phase: new PsWriter.Phase(new bool[n], [.. Enumerable.Range(0, n).Select(_ => phase)], new bool[n],
                    [.. Enumerable.Range(0, n).Select(_ => phase)], enabled));
        }
        string path = Path.Combine(Path.GetTempPath(), $"aibell-ps-offenv-{Environment.ProcessId}-{offEnvIdx}{onEnvIdx}.aac");
        await File.WriteAllBytesAsync(path, [.. PsSynthetic.Build("rate_22050_mono", i => i == 3 ? Make(offEnvIdx, false) : Make(onEnvIdx, true))
            .SelectMany(f => f)]);
        try
        {
            OracleHarness.Pcm ours = DecodeOurs(path, SbrHandling.Decode), faad = await OracleHarness.DecodeFaadAsync(path);
            for (int c = 0; c < 2; c++)
            {
                double snr = OracleHarness.SnrDb(faad.Channel(c), ours.Channel(c), 2048, 8192, ours.Frames);
                TestContext.Out.WriteLine($"ORACLE ps explicit off env {offEnvIdx}->{onEnvIdx} ch{c}: faad snr {snr:F1} dB");
                Assert.That(snr, Is.GreaterThanOrEqualTo(75));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // One envelope, IID/ICC 0 on the 20 (mode 1) or 34 (mode 2) grid, the given IPD/OPD at one processing position and 0 elsewhere.
    private static PsWriter.Data PhaseAt(int position, int ipd, int opd, bool enabled = true, int mode = 1)
    {
        int count = mode == 2 ? 17 : 11;
        int[] Row(int value)
        {
            int[] coded = new int[count];
            coded[position] = value;
            if (position + 1 < count) coded[position + 1] = (8 - value) % 8;
            return coded;
        }
        PsWriter.Data data = PsSynthetic.Constant(mode, 0, mode, 0, 0, 0);
        return data with { Phase = data.Phase! with { Ipd = [Row(ipd)], Opd = [Row(opd)], Enable = enabled } };
    }

    /// <summary>
    /// The phase positions whose hybrid bands lie lowest in QMF bands 0-2 (20 grid: 0, 1, with the conjugated k = 0, 1; 34 grid: 0-2 with
    /// k = 9-11 conjugated, and 10). Here ffmpeg departs from 8.6.4.6.3.2 (measured: no per-band gain on the hybrid split reproduces it) while
    /// faad agrees with the text, so faad is the reference: from the fourth frame on (faad starts its phase history differently) at its 16-bit
    /// ceiling. ffmpeg's distance is logged only.
    /// </summary>
    [TestCase(1, 0)]
    [TestCase(1, 1)]
    [TestCase(2, 0)]
    [TestCase(2, 1)]
    [TestCase(2, 2)]
    [TestCase(2, 10)]
    public async Task LowPhasePositions_AgainstFaad(int mode, int position)
    {
        OracleHarness.RequireFaad();
        OracleHarness.RequireFfmpeg();
        string path = Path.Combine(Path.GetTempPath(), $"aibell-ps-low-{Environment.ProcessId}-{mode}-{position}.aac");
        await File.WriteAllBytesAsync(path, [.. PsSynthetic.Build("rate_22050_mono", _ => PhaseAt(position, 0, 2, mode: mode)).SelectMany(f => f)]);
        try
        {
            OracleHarness.Pcm ours = DecodeOurs(path, SbrHandling.Decode);
            OracleHarness.Pcm faad = await OracleHarness.DecodeFaadAsync(path);
            OracleHarness.Pcm floating = await OracleHarness.DecodeAsync(path, "aac");
            for (int c = 0; c < 2; c++)
            {
                float[] reference = faad.Channel(c), actual = ours.Channel(c);
                int lag = OracleHarness.Lag(reference, actual, 4096);
                // From the fourth AAC frame (8192 output samples) on: steady phase history in both.
                double snr = OracleHarness.SnrDb(reference, actual, lag, 8192 + Math.Max(0, lag), actual.Length);
                double ffmpeg = OracleHarness.SnrDb(floating.Channel(c), actual, 0, 8192, actual.Length);
                TestContext.Out.WriteLine($"ORACLE ps low position {position} mode {mode} ch{c}: faad lag {lag} snr {snr:F1} dB; ffmpeg {ffmpeg:F1} dB");
                Assert.That(lag, Is.EqualTo(2048));
                Assert.That(snr, Is.GreaterThanOrEqualTo(85));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A grid change with IPD/OPD (Table 8.47): the smoother history resets to 0 with the decorrelator. 20 to 34: ffmpeg keeps its history across
    /// the change (measured: 39 and 57 dB in the two frames after it), then matches from the third frame on. 34 to 20: ffmpeg stays about 15 dB
    /// off for good (some phase state from the 34-band grid persists; not adopted), while faad converges to ours at its 16-bit ceiling, checked on
    /// a core repeated four times, in the second copy (each restart perturbs both references).
    /// </summary>
    [Test]
    public async Task GridChangeWithPhase_AgainstFfmpegAndFaad()
    {
        OracleHarness.RequireFfmpeg();
        OracleHarness.RequireFaad();
        int[] parameters = [10, 20, 34];
        PsWriter.Data Make(int mode)
        {
            // Phase only above the low positions (ffmpeg departs there, see LowPhasePositions_AgainstFaad).
            int[] ipd = mode == 1 ? [0, 0, 0, 0, 3, 5, 2, 6, 1, 0, 0] : [0, 0, 0, 0, 3, 5, 2, 6, 1, 4, 0, 7, 2, 3, 1, 5, 6];
            int[] opd = [.. ipd.Select(v => v * 3 % 8)];
            return new PsWriter.Data(1, Header: true, EnableIid: true, IidMode: mode, EnableIcc: true, IccMode: mode, EnableExt: true,
                Iid: [PsWriter.Row(parameters[mode], 2)], Icc: [PsWriter.Row(parameters[mode], 1)],
                Phase: new PsWriter.Phase([false], [PsSynthetic.Deltas(ipd, 8)], [false], [PsSynthetic.Deltas(opd, 8)]));
        }
        byte[] core = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac", "rate_22050_mono.aac"));
        foreach ((int from, int to, byte[] source) in new[] { (1, 2, core), (2, 1, (byte[])[.. core, .. core, .. core, .. core]) })
        {
            string path = Path.Combine(Path.GetTempPath(), $"aibell-ps-grid-phase-{Environment.ProcessId}-{from}{to}.aac");
            await File.WriteAllBytesAsync(path, [.. SbrInjector.BeforeEnd(source, i => [PsDecoderTests.Payload(i == 0, [Make(i < 3 ? from : to)])]).SelectMany(f => f)]);
            try
            {
                OracleHarness.Pcm ours = DecodeOurs(path, SbrHandling.Decode);
                OracleHarness.Pcm reference = from == 1 ? await OracleHarness.DecodeAsync(path, "aac") : await OracleHarness.DecodeFaadAsync(path);
                for (int c = 0; c < 2; c++)
                {
                    // 20 to 34: ffmpeg from frame 5 (lag 0); 34 to 20: faad (one frame late) over frames 10-13.
                    double snr = from == 1
                        ? OracleHarness.SnrDb(reference.Channel(c), ours.Channel(c), 0, 5 * 2048, 7 * 2048)
                        : OracleHarness.SnrDb(reference.Channel(c), ours.Channel(c), 2048, 10 * 2048, 14 * 2048);
                    TestContext.Out.WriteLine($"ORACLE ps grid {from}->{to} with phase ch{c}: {(from == 1 ? "ffmpeg" : "faad")} snr {snr:F1} dB");
                    Assert.That(snr, Is.GreaterThanOrEqualTo(from == 1 ? 100 : 80));
                }
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    private static OracleHarness.Pcm DecodeMp4(string path)
    {
        using Mp4AacDecoder decoder = Mp4AacDecoder.Open(File.OpenRead(path), SbrHandling.Decode);
        float[] samples = new float[decoder.TotalFrames * decoder.Channels];
        int read = decoder.Read(samples, (int)decoder.TotalFrames);
        Assert.That(read, Is.EqualTo(decoder.TotalFrames));
        return new OracleHarness.Pcm(decoder.SampleRate, decoder.Channels, samples);
    }

    /// <summary>
    /// S9 gate: equal-rate (downsampled) SBR from fdkaac `-s 1` MP4s, decoded through the 32-band synthesis at the core rate, against ffmpeg's
    /// float decoder. ffmpeg leaves the decoder delay in (87 whole frames out), ours trims the 481-sample equal-rate delay and the edit list to the
    /// exact 2 s source, so the best lag must be exactly −481; the band above half the core Nyquist is measured on its own so the generated HF is
    /// seen.
    /// </summary>
    [TestCase("noise_44k_mono_downsampled")]
    [TestCase("clicks_48k_stereo_downsampled")]
    public async Task Downsampled_AgainstFfmpeg(string name)
    {
        OracleHarness.RequireFfmpeg();
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", name + ".m4a");
        Task<OracleHarness.Pcm[]> references = OracleHarness.DecodeAllAsync(path, "aac", "aac_fixed");
        OracleHarness.Pcm ours = await Task.Run(() => DecodeMp4(path));
        OracleHarness.Pcm[] both = await references;
        OracleHarness.Pcm floating = both[0], fixedPoint = both[1];

        TestContext.Out.WriteLine($"ORACLE {name}: ours {ours.Rate} Hz {ours.Channels} ch {ours.Frames} frames, ffmpeg {floating.Rate} Hz {floating.Channels} ch {floating.Frames} frames");
        Assert.That((ours.Rate, ours.Channels), Is.EqualTo((floating.Rate, floating.Channels)));
        Assert.That(ours.Frames, Is.EqualTo(2 * ours.Rate), "the trimmed presentation is the 2 s source");
        double cutoff = ours.Rate / 4.0 * 1.1;
        for (int c = 0; c < ours.Channels; c++)
        {
            Report(name + " aac_fixed vs aac", fixedPoint, floating, c, 2048, out _, out double spread);
            Report(name, ours, floating, c, 2048, out int lag, out double snr);
            float[] reference = OracleHarness.HighPass(floating.Channel(c), floating.Rate, cutoff);
            int end = Math.Min(ours.Frames, floating.Frames) - 2048;
            double highSnr = OracleHarness.SnrDb(reference, OracleHarness.HighPass(ours.Channel(c), ours.Rate, cutoff), lag, 2048, end);
            TestContext.Out.WriteLine($"ORACLE {name} ch{c} HF band above {cutoff:F0} Hz: snr {highSnr:F1} dB");
            Assert.That(lag, Is.EqualTo(-Mp4AacDecoder.DownsampledDelay));
            Assert.That(snr, Is.GreaterThanOrEqualTo(Math.Max(30, Math.Min(50, spread - 6))));
            Assert.That(highSnr, Is.GreaterThanOrEqualTo(50));
        }
    }
}
