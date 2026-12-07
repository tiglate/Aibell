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
