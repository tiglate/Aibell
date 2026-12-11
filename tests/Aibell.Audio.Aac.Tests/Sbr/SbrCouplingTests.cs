namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// SBR on independently switched coupling channels (plan D9, Errata C2 Table 5). No encoder writes coupling channels with SBR, so the streams
/// are synthetic. SBR is linear in what it adds per element (its own analysis, HF from its own data, synthesis) and the CCE is mixed in after
/// SBR (4.5.2.8.2.2), so a block of an SCE and an independent CCE must decode to the SCE stream plus the CCE played as an SCE with its fill.
/// </summary>
[TestFixture]
public sealed class SbrCouplingTests
{
    private const int Frames = 10;
    private const int GridRate = 2 * 44100;
    private static readonly SbrHeader Header = SbrStreamWriter.Header(start: 7, stop: 5);

    [Test]
    public void IndependentCce_OnAnSce_IsTheSceWithItsOwnSbrAdded()
    {
        SbrFrequencyTables tables = SbrStreamWriter.Tables(GridRate, Header);
        SbrInjector.Element sceFill = Fill(tables, 44, 6);
        SbrInjector.Element cceFill = Fill(tables, 30, 12);

        (float[][] mixed, AacStatistics statistics) = Decode(1, frame =>
        {
            SyntheticStream block = new();
            block.SingleChannel(0, 150, 30, SyntheticStream.Spectrum(10 + frame));
            Put(block, sceFill);
            block.Coupling(0, independent: true, [new(false, 0)], domain: 0, signedGains: false, scale: 0, globalGain: 146, maxSfb: 24,
                coefficients: SyntheticStream.Spectrum(40 + frame, 24), gains: []);
            Put(block, cceFill);
            return block;
        });
        (float[][] sce, _) = Decode(1, frame => Single(10 + frame, 150, 30, 40, sceFill));
        (float[][] cce, _) = Decode(1, frame => Single(40 + frame, 146, 24, 24, cceFill));

        Assert.That(mixed, Has.Length.EqualTo(2), "a mono core plays as dual mono");
        Assert.That(MaxDifference(mixed[0], Sum(sce[0], cce[0], 1f)), Is.LessThan(1e-5f));
        Assert.That(mixed[1], Is.EqualTo(mixed[0]), "both outputs of the SCE take the coupling channel (P27)");
        Assert.That(statistics.SbrCceElements, Is.EqualTo(Frames));
        Assert.That(statistics.SbrDataFrames, Is.EqualTo(2 * Frames), "the CCE's fill is read with the single-channel syntax");
        Assert.That(Energy(cce[0], 1024), Is.GreaterThan(1e-6), "the coupling channel is audible");
    }

    [Test]
    public void IndependentCce_WithGains_ReachesOnlyItsTargets()
    {
        SbrFrequencyTables tables = SbrStreamWriter.Tables(GridRate, Header);
        SbrInjector.Element sceFill = Fill(tables, 44, 6);
        SbrInjector.Element pairFill = SbrStreamWriter.Fill(Header, SbrStreamWriter.Data(tables, Header.AmpRes,
            SbrStreamWriter.Flat(tables, 40, 8), SbrStreamWriter.Flat(tables, 36, 10)));
        SbrInjector.Element cceFill = Fill(tables, 30, 12);

        SyntheticStream Core(int frame)
        {
            SyntheticStream block = new();
            block.SingleChannel(0, 150, 30, SyntheticStream.Spectrum(10 + frame));
            Put(block, sceFill);
            block.ChannelPair(0, 146, SyntheticStream.Spectrum(20 + frame), 148, SyntheticStream.Spectrum(30 + frame), 30);
            Put(block, pairFill);
            return block;
        }

        // The SCE at list 0 (gain 1), the left channel of the pair at list 1 with a common gain.
        (float[][] mixed, _) = Decode(3, frame =>
        {
            SyntheticStream block = Core(frame);
            block.Coupling(0, independent: true, [new(false, 0), new(true, 0, Left: true, Right: false)], domain: 0, signedGains: false, scale: 0,
                globalGain: 146, maxSfb: 24, coefficients: SyntheticStream.Spectrum(40 + frame, 24), gains: [[-3]]);
            Put(block, cceFill);
            return block;
        });
        (float[][] plain, _) = Decode(3, Core);
        (float[][] cce, _) = Decode(1, frame => Single(40 + frame, 146, 24, 24, cceFill));

        Assert.That(MaxDifference(mixed[0], Sum(plain[0], cce[0], 1f)), Is.LessThan(1e-5f), "centre: list 0");
        float gain = Projection(Difference(mixed[1], plain[1]), cce[0]);
        Assert.That(MaxDifference(mixed[1], Sum(plain[1], cce[0], gain)), Is.LessThan(1e-5f), "left: one gain over the frame");
        // The core-rate gain: cc_scale^−gain with scale 0 (2^(1/8)) and the common gain element −3 (AacDecoder.CouplingExponentSign).
        Assert.That(gain, Is.EqualTo(Math.Pow(2, 3.0 / 8)).Within(1e-4), "left: the list's own gain, as at the core rate");
        Assert.That(mixed[2], Is.EqualTo(plain[2]), "right: not a target");
    }

    [Test]
    public void IndependentCce_WithoutAFill_TakesTheFallbackPath()
    {
        SbrFrequencyTables tables = SbrStreamWriter.Tables(GridRate, Header);
        SbrInjector.Element sceFill = Fill(tables, 44, 6);
        SbrInjector.Element cceFill = Fill(tables, 30, 12);

        SyntheticStream Block(int frame, bool cceData)
        {
            SyntheticStream block = new();
            block.SingleChannel(0, 150, 30, SyntheticStream.Spectrum(10 + frame));
            Put(block, sceFill);
            block.Coupling(0, independent: true, [new(false, 0)], domain: 0, signedGains: false, scale: 0, globalGain: 146, maxSfb: 24,
                coefficients: SyntheticStream.Spectrum(40 + frame, 24), gains: []);
            if (cceData) Put(block, cceFill);
            return block;
        }

        (float[][] withData, _) = Decode(1, frame => Block(frame, true));
        (float[][] fallback, AacStatistics statistics) = Decode(1, frame => Block(frame, false));
        (float[][] sce, _) = Decode(1, frame => Single(10 + frame, 150, 30, 40, sceFill));

        Assert.That(statistics.SbrCceElements, Is.EqualTo(Frames), "not refused (Errata D7 fallback)");
        float[] cceAlone = Difference(fallback[0], sce[0]);
        float[] cceWithHf = Difference(withData[0], sce[0]);
        Assert.That(Energy(cceAlone, 1024), Is.GreaterThan(1e-6), "the core band still plays");
        Assert.That(MaxDifference(cceAlone, cceWithHf), Is.GreaterThan(1e-3f), "without the HF its data would give");
        // Above the core's Nyquist frequency the fallback path carries nothing but the QMF banks' aliasing.
        double high = Energy(OracleHarness.HighPass(cceAlone, 88200, 22050 * 1.1), 1024);
        double highWithData = Energy(OracleHarness.HighPass(cceWithHf, 88200, 22050 * 1.1), 1024);
        Assert.That(high, Is.LessThan(highWithData / 1000), "no high band of its own");
    }

    // FFmpeg (as a black box; it needs a PCE before it accepts coupling) mixes an independent CCE after SBR too. The old core-rate mix, where
    // the CCE took the HF of its target, was 9-12 dB from it on the targets; this path is 84-90 dB from it, and 134 dB without the CCE.
    [Test]
    public async Task IndependentCce_AgainstFfmpeg()
    {
        OracleHarness.RequireFfmpeg();
        SbrFrequencyTables tables = SbrStreamWriter.Tables(GridRate, Header);
        SbrInjector.Element sceFill = Fill(tables, 44, 6);
        SbrInjector.Element pairFill = SbrStreamWriter.Fill(Header, SbrStreamWriter.Data(tables, Header.AmpRes,
            SbrStreamWriter.Flat(tables, 40, 8), SbrStreamWriter.Flat(tables, 36, 10)));
        SbrInjector.Element cceFill = Fill(tables, 30, 12);
        const int frames = 40;
        using MemoryStream file = new();
        AacDecoder decoder = new();
        List<float>[] ours = [[], [], []];
        for (int frame = 0; frame < frames; frame++)
        {
            SyntheticStream block = new();
            block.ProgramConfig(independentCoupling: true);
            block.SingleChannel(0, 150, 30, SyntheticStream.Spectrum(10 + frame));
            Put(block, sceFill);
            block.ChannelPair(0, 146, SyntheticStream.Spectrum(20 + frame), 148, SyntheticStream.Spectrum(30 + frame), 30);
            Put(block, pairFill);
            block.Coupling(0, independent: true, [new(false, 0), new(true, 0, Left: true, Right: false)], domain: 0, signedGains: false, scale: 0,
                globalGain: 150, maxSfb: 24, coefficients: SyntheticStream.Spectrum(40 + frame, 24), gains: [[-3]]);
            Put(block, cceFill);
            block.End();
            byte[] raw = block.ToBytes();
            file.Write(SyntheticStream.AdtsFrame(0, raw));
            decoder.Decode(2, SyntheticStream.SamplingIndex, 0, raw);
            for (int c = 0; c < 3; c++) ours[c].AddRange(decoder.GetChannel(c).ToArray());
        }
        Assert.That(decoder.Statistics.SbrCceElements, Is.EqualTo(frames));
        string path = Path.Combine(Path.GetTempPath(), $"aibell-cce-sbr-{Guid.NewGuid():N}.aac");
        File.WriteAllBytes(path, file.ToArray());
        try
        {
            OracleHarness.Pcm reference = await OracleHarness.DecodeAsync(path, "aac");
            Assert.That((reference.Rate, reference.Channels), Is.EqualTo((88200, 3)));
            // Ours is centre, left, right (the program's order); FFmpeg's 3.0 is left, right, centre.
            int[] theirs = [2, 0, 1];
            for (int c = 0; c < 3; c++)
            {
                float[] expected = [.. Enumerable.Range(0, reference.Samples.Length / 3).Select(i => reference.Samples[i * 3 + theirs[c]])];
                float[] actual = [.. ours[c]];
                double snr = OracleHarness.SnrDb(expected, actual, 0, 8192, actual.Length - 8192);
                Assert.That(snr, Is.GreaterThan(c == 2 ? 120 : 75), $"channel {c}");
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A concealed (lost) frame drains the coupling channel's own QMF banks into its target like the target's own, so the stream around it is
    // still the SCE stream plus the CCE played as an SCE, each with the same frame concealed.
    [Test]
    public void IndependentCce_AcrossAConcealedFrame_DrainsLikeAChannel()
    {
        SbrFrequencyTables tables = SbrStreamWriter.Tables(GridRate, Header);
        SbrInjector.Element sceFill = Fill(tables, 44, 6);
        SbrInjector.Element cceFill = Fill(tables, 30, 12);
        const int lost = 4;

        (float[][] mixed, _) = Decode(1, frame =>
        {
            SyntheticStream block = new();
            block.SingleChannel(0, 150, 30, SyntheticStream.Spectrum(10 + frame));
            Put(block, sceFill);
            block.Coupling(0, independent: true, [new(false, 0)], domain: 0, signedGains: false, scale: 0, globalGain: 146, maxSfb: 24,
                coefficients: SyntheticStream.Spectrum(40 + frame, 24), gains: []);
            Put(block, cceFill);
            return block;
        }, lost);
        (float[][] sce, _) = Decode(1, frame => Single(10 + frame, 150, 30, 40, sceFill), lost);
        (float[][] cce, _) = Decode(1, frame => Single(40 + frame, 146, 24, 24, cceFill), lost);

        float[] concealedFrame = cce[0].AsSpan(lost * 2048, 2048).ToArray();
        Assert.That(concealedFrame.Max(Math.Abs), Is.GreaterThan(1e-4f), "the QMF tail plays in the lost frame");
        Assert.That(MaxDifference(mixed[0], Sum(sce[0], cce[0], 1f)), Is.LessThan(1e-5f));
    }

    // AAC LTP predicts from the core output, which includes an independent CCE mixed in at the core rate. Mixed in after SBR instead, the CCE
    // must still be in the history, as when SBR is not decoded.
    [Test]
    public void IndependentCce_IsInTheLtpHistory_WithSbr()
    {
        SbrFrequencyTables tables = SbrStreamWriter.Tables(GridRate, Header);
        SbrInjector.Element sceFill = Fill(tables, 44, 6);
        SbrInjector.Element cceFill = Fill(tables, 30, 12);
        SyntheticStream.Ltp ltp = new(Lag: 700, Coefficient: 5, Used: band => band < 20);
        AacDecoder decoded = new() { SbrHandling = SbrHandling.Decode };
        AacDecoder core = new() { SbrHandling = SbrHandling.CoreOnly };
        for (int frame = 0; frame < Frames; frame++)
        {
            SyntheticStream block = new();
            block.Add(0, 3); block.Add(0, 4);
            block.IndividualChannelStream(150, 30, SyntheticStream.Spectrum(10 + frame), ltp: frame > 1 ? ltp : null, ltpStream: true);
            Put(block, sceFill);
            block.Coupling(0, independent: true, [new(false, 0)], domain: 0, signedGains: false, scale: 0, globalGain: 146, maxSfb: 24,
                coefficients: SyntheticStream.Spectrum(40 + frame, 24), gains: []);
            Put(block, cceFill);
            block.End();
            byte[] payload = block.ToBytes();
            decoded.Decode(4, SyntheticStream.SamplingIndex, 1, payload);
            core.Decode(4, SyntheticStream.SamplingIndex, 1, payload);
            Assert.That(decoded.OutputFrameLength, Is.EqualTo(2048), "SBR runs");
            Assert.That(decoded.LongTermHistory(0).ToArray(), Is.EqualTo(core.LongTermHistory(0).ToArray()), $"frame {frame}");
        }
        Assert.That(decoded.Statistics.SbrCceElements, Is.EqualTo(Frames));
    }

    private static SbrInjector.Element Fill(SbrFrequencyTables tables, int envelope, int noise) =>
        SbrStreamWriter.Fill(Header, SbrStreamWriter.Data(tables, Header.AmpRes, SbrStreamWriter.Flat(tables, envelope, noise)));

    private static SyntheticStream Single(int seed, int globalGain, int maxSfb, int bandLimit, SbrInjector.Element fill)
    {
        SyntheticStream block = new();
        block.SingleChannel(0, globalGain, maxSfb, SyntheticStream.Spectrum(seed, bandLimit));
        Put(block, fill);
        return block;
    }

    private static void Put(SyntheticStream block, SbrInjector.Element element)
    {
        foreach ((int value, int bits) in element.Fields) block.Add(value, bits);
    }

    // Raw blocks at 44,100 Hz with the given channel configuration; SBR activates implicitly on the first fill.
    private static (float[][] Channels, AacStatistics Statistics) Decode(int channelConfiguration, Func<int, SyntheticStream> build, int concealed = -1)
    {
        AacDecoder decoder = new();
        List<float>[]? channels = null;
        for (int frame = 0; frame < Frames; frame++)
        {
            SyntheticStream block = build(frame);
            block.End();
            if (frame == concealed) decoder.Conceal(channelConfiguration);
            else decoder.Decode(2, SyntheticStream.SamplingIndex, channelConfiguration, block.ToBytes());
            channels ??= [.. Enumerable.Range(0, decoder.OutputChannels).Select(_ => new List<float>())];
            Assert.That(decoder.OutputFrameLength, Is.EqualTo(2048), "SBR runs");
            for (int c = 0; c < channels.Length; c++) channels[c].AddRange(decoder.GetChannel(c).ToArray());
        }
        return ([.. channels!.Select(c => c.ToArray())], decoder.Statistics);
    }

    private static float[] Sum(float[] a, float[] b, float gain) => [.. a.Select((x, i) => x + gain * b[i])];

    private static float[] Difference(float[] a, float[] b) => [.. a.Select((x, i) => x - b[i])];

    private static float MaxDifference(float[] a, float[] b) => a.Select((x, i) => Math.Abs(x - b[i])).Max();

    private static float Projection(float[] a, float[] b) => (float)(a.Select((x, i) => (double)x * b[i]).Sum() / b.Select(x => (double)x * x).Sum());

    private static double Energy(float[] samples, int skip) => samples.Skip(skip).Select(x => (double)x * x).Average();
}
