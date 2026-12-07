namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// S3 at decoder level (docs/he-aac-sbr-plan.md §5 S3): sbr_header() parsing, the reset/limiter-only rules of p700 with the Errata C3
/// defaults, the diagnostic type-14 CRC (Errata D6), named failures for invalid, truncated and random payloads, and the PCM still being the
/// upsampled core until S5. Every payload carries a valid, flat sbr_data() for the tables in effect.
/// </summary>
[TestFixture]
public sealed class SbrHeaderStateTests
{
    private const string Mono = "rate_22050_mono";

    private static List<byte[]> WithFills(string name, Func<int, SbrInjector.Element> fill) =>
        SbrInjector.BeforeEnd(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac", name + ".aac")), i => [fill(i)]);

    private static (AacDecoder Decoder, List<float[][]> Pcm) Decode(IEnumerable<byte[]> frames)
    {
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        List<float[][]> pcm = [];
        foreach (byte[] frame in frames)
        {
            Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
            int offset = header.HeaderLength;
            Assert.That(decoder.DecodeBlock(frame, header, 0, ref offset, out _), Is.EqualTo(decoder.OutputFrameLength));
            float[][] block = new float[decoder.OutputChannels][];
            for (int c = 0; c < block.Length; c++) block[c] = decoder.GetChannel(c)[..decoder.OutputFrameLength].ToArray();
            pcm.Add(block);
        }
        return (decoder, pcm);
    }

    private static SbrHeader Base => SbrStreamWriter.Header(start: 5, stop: 9);

    /// <summary>A fill with <paramref name="header"/> (or none) and flat sbr_data() for the tables <paramref name="active"/> gives.</summary>
    private static SbrInjector.Element Payload(SbrHeader? header, SbrHeader active, int gridRate = 44100, bool pair = false, bool crc = false,
        bool flipCrc = false, bool extra1 = true, bool extra2 = true)
    {
        SbrFrequencyTables tables = SbrStreamWriter.Tables(gridRate, active);
        (int, int)[] data = SbrStreamWriter.Data(tables, active.AmpRes, SbrStreamWriter.Flat(tables), pair ? SbrStreamWriter.Flat(tables) : null);
        return SbrStreamWriter.Fill(header, data, crc, flipCrc, extra1: extra1, extra2: extra2);
    }

    [Test]
    public void RepeatedIdenticalHeaders_ResetOnce_AndThePcmEqualsASingleHeader()
    {
        // With HF on (S5) the PCM is no longer the upsampled core; a repeated header that resets nothing must leave it exactly as one header does.
        List<byte[]> frames = WithFills(Mono, _ => Payload(Base, Base));

        (AacDecoder decoder, List<float[][]> pcm) = Decode(frames);
        (_, List<float[][]> plain) = Decode(WithFills(Mono, i => Payload(i == 0 ? Base : null, Base)));

        AacStatistics s = decoder.Statistics;
        Assert.That((s.SbrHeaders, s.SbrResets, s.SbrLimiterRebuilds, s.SbrCrcErrors), Is.EqualTo(((long)frames.Count, 1L, 0L, 0L)));
        Assert.That((s.SbrInvalidFrames(SbrInvalidReason.AwaitingHeader), s.SbrDataFrames), Is.EqualTo((0L, (long)frames.Count)));
        Assert.That(pcm, Has.Count.EqualTo(plain.Count));
        for (int i = 0; i < pcm.Count; i++) Assert.That(pcm[i], Is.EqualTo(plain[i]), $"block {i}");
    }

    [Test]
    public void FramesBeforeTheFirstHeader_AreCountedAsAwaitingHeader()
    {
        List<byte[]> frames = WithFills(Mono, i => Payload(i < 3 ? null : Base, Base));

        AacStatistics s = Decode(frames).Decoder.Statistics;

        Assert.That(s.SbrInvalidFrames(SbrInvalidReason.AwaitingHeader), Is.EqualTo(3));
        Assert.That((s.SbrHeaders, s.SbrResets), Is.EqualTo(((long)frames.Count - 3, 1L)));
    }

    [Test]
    public void HeaderlessFramesAfterAHeader_KeepIt()
    {
        List<byte[]> frames = WithFills(Mono, i => Payload(i == 0 ? Base : null, Base));

        AacStatistics s = Decode(frames).Decoder.Statistics;

        Assert.That((s.SbrHeaders, s.SbrResets, s.SbrInvalidFrames(SbrInvalidReason.AwaitingHeader), s.SbrDataFrames), Is.EqualTo((1L, 1L, 0L, (long)frames.Count)));
    }

    private static readonly (string Field, Func<SbrHeader, SbrHeader> Change, bool Reset, bool Limiter)[] Changes =
    [
        ("start", h => h with { StartFreq = 6 }, true, false),
        ("stop", h => h with { StopFreq = 8 }, true, false),
        ("xover", h => h with { XoverBand = 1 }, true, false),
        ("freq_scale", h => h with { FreqScale = 1 }, true, false),
        ("alter_scale", h => h with { AlterScale = 0 }, true, false),
        ("noise_bands", h => h with { NoiseBands = 1 }, true, false),
        ("limiter_bands", h => h with { LimiterBands = 3 }, false, true),
        ("amp_res", h => h with { AmpRes = 1 }, false, false),
        ("limiter_gains", h => h with { LimiterGains = 0 }, false, false),
        ("interpol_freq", h => h with { InterpolFreq = 0 }, false, false),
        ("smoothing_mode", h => h with { SmoothingMode = 0 }, false, false),
    ];

    private static IEnumerable<TestCaseData> ChangeCases() => Changes.Select(c => new TestCaseData(c.Field).SetName($"HeaderChange_{c.Field}"));

    [TestCaseSource(nameof(ChangeCases))]
    public void ResetMatrix_OnlyTheSixResetFieldsReset_AndLimiterBandsRebuildsOnlyTheLimiter(string field)
    {
        (_, Func<SbrHeader, SbrHeader> change, bool reset, bool limiter) = Changes.Single(c => c.Field == field);
        SbrHeader changed = change(Base);
        List<byte[]> frames = WithFills(Mono, i => Payload(i < 2 ? Base : changed, i < 2 ? Base : changed));

        AacStatistics s = Decode(frames).Decoder.Statistics;

        Assert.That((s.SbrResets, s.SbrLimiterRebuilds), Is.EqualTo((reset ? 2L : 1L, limiter ? 1L : 0L)));
        Assert.That(Enum.GetValues<SbrInvalidReason>().Where(r => r != SbrInvalidReason.None).Sum(s.SbrInvalidFrames), Is.Zero);
    }

    [Test]
    public void OmittedExtraFields_FallBackToTheirDefaults_EvenAfterAHeaderThatSetThem()
    {
        // Errata C3: extra_1 = 0 means freq_scale 2, alter 1, noise 2 — a change from freq_scale 1, so a reset; extra_2 = 0 means limiter 2.
        SbrHeader custom = Base with { FreqScale = 1, LimiterBands = 3 };
        List<byte[]> frames = WithFills(Mono, i => Payload(custom, i < 2 ? custom : Base, extra1: i < 2, extra2: i < 4));

        AacStatistics s = Decode(frames).Decoder.Statistics;

        // Frame 2 resets (freq_scale back to 2, limiter 3 rides on it); frame 4 drops extra_2, so limiter 3 → 2 rebuilds only the limiter.
        Assert.That((s.SbrResets, s.SbrLimiterRebuilds), Is.EqualTo((2L, 1L)));
    }

    [Test]
    public void Crc_IsCheckedAndCountedButNeverRejectsTheFrame()
    {
        List<byte[]> good = WithFills(Mono, _ => Payload(Base, Base, crc: true));
        List<byte[]> bad = WithFills(Mono, i => Payload(Base, Base, crc: true, flipCrc: i % 2 == 1));

        AacStatistics sg = Decode(good).Decoder.Statistics;
        (AacDecoder decoder, List<float[][]> pcm) = Decode(bad);
        (_, List<float[][]> plain) = Decode(good);

        Assert.That((sg.SbrCrcErrors, sg.SbrResets, sg.SbrHeaders), Is.EqualTo((0L, 1L, (long)good.Count)));
        Assert.That(decoder.Statistics.SbrCrcErrors, Is.EqualTo(bad.Count / 2));
        Assert.That((decoder.Statistics.SbrResets, decoder.Statistics.SbrHeaders), Is.EqualTo((1L, (long)bad.Count)), "D6: diagnostic only");
        for (int i = 0; i < pcm.Count; i++) Assert.That(pcm[i], Is.EqualTo(plain[i]), $"block {i}");
    }

    [Test]
    public void AnInvalidHeader_IsNamed_AndTheElementWaitsForTheNextUsableHeader()
    {
        // The highest start with the lowest stop and the highest crossover fails a named requirement of 4.6.18.3.
        SbrHeader invalid = SbrStreamWriter.Header(start: 15, stop: 0, xover: 7);
        List<byte[]> frames = WithFills(Mono, i => Payload(i switch { 0 => Base, 1 => invalid, 2 or 3 => null, _ => Base }, Base));

        AacStatistics s = Decode(frames).Decoder.Statistics;

        long named = Enum.GetValues<SbrInvalidReason>()
            .Where(r => r is not (SbrInvalidReason.None or SbrInvalidReason.AwaitingHeader or SbrInvalidReason.Truncated)).Sum(s.SbrInvalidFrames);
        Assert.That(named, Is.EqualTo(1), "the invalid header names its requirement");
        Assert.That(s.SbrInvalidFrames(SbrInvalidReason.AwaitingHeader), Is.EqualTo(2), "frames 2 and 3 wait");
        Assert.That(s.SbrResets, Is.EqualTo(2), "frame 0, then frame 4 restores");
    }

    [Test]
    public void ATruncatedHeader_IsNamed_AndForgetsTheElementsHeader()
    {
        // One byte of fill holds the type nibble and four payload bits: the flag and three bits of the 1-bit amp_res + 4-bit start.
        SbrInjector.Element truncated = SbrInjector.Fill(13, [(1, 1), (0, 3)], 1);
        List<byte[]> frames = WithFills(Mono, i => i == 1 ? truncated : Payload(i == 0 ? Base : null, Base));

        AacStatistics s = Decode(frames).Decoder.Statistics;

        Assert.That(s.SbrInvalidFrames(SbrInvalidReason.Truncated), Is.EqualTo(1));
        Assert.That(s.SbrInvalidFrames(SbrInvalidReason.AwaitingHeader), Is.EqualTo(frames.Count - 2));
    }

    [Test]
    public void RandomPayloads_NeverThrow_AndKeepTheCoreOutput()
    {
        Random random = new(0x5b5);
        List<byte[]> frames = WithFills(Mono, i =>
        {
            int bytes = 1 + random.Next(20);
            int bits = 8 * bytes - 4;
            List<(int, int)> payload = [];
            for (int left = bits; left > 0; left -= Math.Min(left, 16)) payload.Add((random.Next(1 << Math.Min(left, 16)), Math.Min(left, 16)));
            return SbrInjector.Fill(i % 3 == 0 ? 14 : 13, [.. payload], bytes);
        });

        (AacDecoder decoder, List<float[][]> pcm) = Decode(frames);
        (_, List<float[][]> plain) = Decode(HeStreams.He(Mono));

        // No random payload of this seed passes every check, so no frame gets HF and the output stays the upsampled core.
        Assert.That((decoder.Statistics.ConcealedFrames, decoder.Statistics.SbrHfChannelFrames), Is.EqualTo((0L, 0L)));
        for (int i = 0; i < pcm.Count; i++) Assert.That(pcm[i], Is.EqualTo(plain[i]), $"block {i}");
    }

    [Test]
    public void ErrataTable7_SixPatches_AreAcceptedEndToEnd()
    {
        // A 16 kHz core runs the SBR grid at 32 kHz: the Errata Table 7 header (start 0, stop 10, freq_scale 0, alter 0) gives six patches.
        SbrHeader six = SbrStreamWriter.Header(start: 0, stop: 10, xover: 0, freqScale: 0, alterScale: 0);
        List<byte[]> frames = WithFills("rate_16000_mono", _ => Payload(six, six, gridRate: 32000));

        (AacDecoder decoder, List<float[][]> pcm) = Decode(frames);

        Assert.That((decoder.OutputSampleRate, decoder.Statistics.SbrResets, decoder.Statistics.SbrSixPatchHeaders), Is.EqualTo((32000, 1L, 1L)));
        Assert.That(pcm.All(b => b.All(c => c.All(float.IsFinite))), Is.True);
    }

    [Test]
    public void StereoPairs_ReadOneHeaderPerElement()
    {
        List<byte[]> frames = WithFills("ms_22k_stereo", _ => Payload(Base, Base, pair: true));

        AacStatistics s = Decode(frames).Decoder.Statistics;

        Assert.That((s.SbrHeaders, s.SbrResets, s.SbrDataFrames), Is.EqualTo(((long)frames.Count, 1L, (long)frames.Count)));
    }
}
