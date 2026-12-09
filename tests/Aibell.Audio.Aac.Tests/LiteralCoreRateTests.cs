namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Revised Errata D3 (2026-12-07): a core rate given by the 24-bit escape that equals one of the twelve indexed rates of ISO/IEC 14496-3
/// Table 4.82 decodes exactly like its index. Each pair wraps the same AUs in two MP4 files whose ASCs differ only in how the core rate is
/// written, and both must give the same PCM, rate, channel count and length.
/// </summary>
public class LiteralCoreRateTests
{
    private static readonly int[] Rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000];

    private static (Mp4AacDecoder Decoder, float[] Pcm) Decode(List<byte[]> frames, byte[] asc, uint timescale, uint delta)
    {
        byte[] file = new Mp4Builder { Frames = frames, Asc = asc, MediaTimescale = timescale, SampleDelta = delta }.Build();
        Mp4AacDecoder decoder = Mp4AacDecoder.Open(new MemoryStream(file));
        List<float> pcm = [];
        float[] buffer = new float[1024 * decoder.Channels];
        int got;
        while ((got = decoder.Read(buffer, 1024)) > 0) pcm.AddRange(buffer.AsSpan(0, got * decoder.Channels).ToArray());
        return (decoder, [.. pcm]);
    }

    private static void AssertPair(List<byte[]> frames, byte[] indexed, byte[] literal, uint timescale, uint delta, int rate, int channels, int samplesPerAu, int delay = 0)
    {
        Assert.That(AudioSpecificConfig.Parse(literal, literal.Length * 8).LiteralCoreRate, Is.True);
        Assert.That(AudioSpecificConfig.Parse(indexed, indexed.Length * 8).LiteralCoreRate, Is.False);
        (Mp4AacDecoder a, float[] pcmA) = Decode(frames, indexed, timescale, delta);
        (Mp4AacDecoder b, float[] pcmB) = Decode(frames, literal, timescale, delta);
        using (a)
        using (b)
        {
            Assert.That((a.SampleRate, a.Channels), Is.EqualTo((rate, channels)));
            Assert.That((b.SampleRate, b.Channels, b.TotalFrames), Is.EqualTo((a.SampleRate, a.Channels, a.TotalFrames)));
            // Without an edit list the presented length is whole AUs of the output frame length less the decoder delay trimmed once (d = 962
            // for dual-rate SBR), so it also pins the frame duration.
            Assert.That(a.TotalFrames, Is.EqualTo((long)frames.Count * samplesPerAu - delay));
            Assert.That(pcmB, Is.EqualTo(pcmA));
            Assert.That(pcmA, Has.Length.EqualTo(a.TotalFrames * channels));
        }
    }

    private static List<byte[]> HeFixture(string name) =>
        HeStreams.Split(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", name + ".aac")));

    [TestCaseSource(nameof(Rates))]
    public void AacLc_LiteralRateDecodesLikeItsIndex(int rate)
    {
        List<byte[]> frames = HeStreams.Lc($"rate_{rate}_mono");
        int index = SamplingRates.ToIndex(rate);
        byte[] indexed = AacTestData.Pack([(2, 5), (index, 4), (1, 4), (0, 3)]);
        byte[] literal = AacTestData.Pack([(2, 5), (15, 4), (rate, 24), (1, 4), (0, 3)]);
        AssertPair(frames, indexed, literal, (uint)rate, 1024, rate, 1, 1024);
    }

    [Test]
    public void HeAac_LeadingForm_LiteralCoreDecodesLikeItsIndex()
    {
        // fdkaac HE-AAC v1, 22.05 kHz mono core, dual-rate SBR to 44.1 kHz: 2048 samples per AU. A mono SBR core is presented as stereo (D15, P25).
        List<byte[]> frames = HeFixture("noise_44k_mono");
        byte[] indexed = AacTestData.Pack([(5, 5), (7, 4), (1, 4), (4, 4), (2, 5), (0, 3)]);
        byte[] literal = AacTestData.Pack([(5, 5), (15, 4), (22050, 24), (1, 4), (4, 4), (2, 5), (0, 3)]);
        AssertPair(frames, indexed, literal, 44100, 2048, 44100, 2, 2048, 962);
    }

    [Test]
    public void HeAac_TailForm_LiteralCoreDecodesLikeItsIndex()
    {
        List<byte[]> frames = HeFixture("noise_44k_mono");
        byte[] indexed = AacTestData.Pack([(2, 5), (7, 4), (1, 4), (0, 3), (0x2B7, 11), (5, 5), (1, 1), (4, 4)]);
        byte[] literal = AacTestData.Pack([(2, 5), (15, 4), (22050, 24), (1, 4), (0, 3), (0x2B7, 11), (5, 5), (1, 1), (4, 4)]);
        AssertPair(frames, indexed, literal, 44100, 2048, 44100, 2, 2048, 962);
    }

    [Test]
    public void HeAacV2_LiteralCoreDecodesLikeItsIndex()
    {
        // fdkaac HE-AAC v2: a mono core rendered as stereo by parametric stereo.
        List<byte[]> frames = HeFixture("pan_44k_ps");
        byte[] indexed = AacTestData.Pack([(29, 5), (7, 4), (1, 4), (4, 4), (2, 5), (0, 3)]);
        byte[] literal = AacTestData.Pack([(29, 5), (15, 4), (22050, 24), (1, 4), (4, 4), (2, 5), (0, 3)]);
        AssertPair(frames, indexed, literal, 44100, 2048, 44100, 2, 2048, 962);
    }

    [Test]
    public void HeAac_LiteralExtensionToo_DecodesLikeTheIndexedForm()
    {
        List<byte[]> frames = HeFixture("noise_44k_mono");
        byte[] indexed = AacTestData.Pack([(5, 5), (7, 4), (1, 4), (4, 4), (2, 5), (0, 3)]);
        byte[] literal = AacTestData.Pack([(5, 5), (15, 4), (22050, 24), (1, 4), (15, 4), (44100, 24), (2, 5), (0, 3)]);
        AssertPair(frames, indexed, literal, 44100, 2048, 44100, 2, 2048, 962);
    }

    [Test]
    public void Literal7350_DecodesLikeIndex12()
    {
        List<byte[]> frames = HeStreams.Lc("rate_7350_mono");
        byte[] indexed = AacTestData.Pack([(2, 5), (12, 4), (1, 4), (0, 3)]);
        byte[] literal = AacTestData.Pack([(2, 5), (15, 4), (7350, 24), (1, 4), (0, 3)]);
        AssertPair(frames, indexed, literal, 7350, 1024, 7350, 1, 1024);
    }

    /// <summary>
    /// A literal rate with no index is the actual rate (ISO 4.5.1.1): the core decodes with the tables of the Table 4.82 range it falls in, so the
    /// samples are those of that table rate's index, while the decoder reports and times them at the literal rate.
    /// </summary>
    [TestCase(23999, 24000)]
    [TestCase(44000, 44100)]
    [TestCase(7999, 8000)]
    [TestCase(100000, 96000)]
    [TestCase(192000, 96000)]
    public void NonIndexedLiteral_KeepsItsRateAndUsesTheTablesOfItsRange(int rate, int tableRate)
    {
        List<byte[]> frames = HeStreams.Lc($"rate_{tableRate}_mono");
        byte[] indexed = AacTestData.Pack([(2, 5), (SamplingRates.ToIndex(tableRate), 4), (1, 4), (0, 3)]);
        byte[] literal = AacTestData.Pack([(2, 5), (15, 4), (rate, 24), (1, 4), (0, 3)]);
        AudioSpecificConfig config = AudioSpecificConfig.Parse(literal, literal.Length * 8);
        Assert.That((config.SampleRate, config.SamplingIndex, config.LiteralCoreRate), Is.EqualTo((rate, SamplingRates.ToIndex(tableRate), true)));
        (Mp4AacDecoder a, float[] pcmA) = Decode(frames, indexed, (uint)tableRate, 1024);
        (Mp4AacDecoder b, float[] pcmB) = Decode(frames, literal, (uint)rate, 1024);
        using (a)
        using (b)
        {
            Assert.That(b.SampleRate, Is.EqualTo(rate));
            Assert.That(b.TotalFrames, Is.EqualTo(a.TotalFrames));
            Assert.That(pcmB, Is.EqualTo(pcmA));
        }
    }

    /// <summary>
    /// HE-AAC on a 22,049 Hz core: the SBR tables are those of the 22,050 Hz range (grid 44,100 Hz), so the samples match the indexed stream, and the
    /// output runs at twice the actual core rate. The extension rate must be the core rate or twice it (P40), measured on the actual rate.
    /// </summary>
    [Test]
    public void HeAac_NonIndexedLiteralCore_OutputsTwiceTheActualRate()
    {
        List<byte[]> frames = HeFixture("noise_44k_mono");
        byte[] indexed = AacTestData.Pack([(5, 5), (7, 4), (1, 4), (4, 4), (2, 5), (0, 3)]);
        byte[] literal = AacTestData.Pack([(5, 5), (15, 4), (22049, 24), (1, 4), (15, 4), (44098, 24), (2, 5), (0, 3)]);
        (Mp4AacDecoder a, float[] pcmA) = Decode(frames, indexed, 44100, 2048);
        (Mp4AacDecoder b, float[] pcmB) = Decode(frames, literal, 44098, 2048);
        using (a)
        using (b)
        {
            Assert.That((a.SampleRate, b.SampleRate), Is.EqualTo((44100, 44098)));
            Assert.That((b.Channels, b.TotalFrames), Is.EqualTo((a.Channels, a.TotalFrames)));
            Assert.That(pcmB, Is.EqualTo(pcmA));
        }
        byte[] nominalExtension = AacTestData.Pack([(5, 5), (15, 4), (22049, 24), (1, 4), (4, 4), (2, 5), (0, 3)]);
        Assert.That(() => AudioSpecificConfig.Parse(nominalExtension), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void ZeroOrTruncatedLiteral_IsDamaged()
    {
        Assert.That(() => AudioSpecificConfig.Parse(AacTestData.Pack([(2, 5), (15, 4), (0, 24), (1, 4), (0, 3)])), Throws.TypeOf<InvalidDataException>());
        // Index 15 followed by only 7 of the 24 bits.
        Assert.That(() => AudioSpecificConfig.Parse([0x17, 0x90]), Throws.TypeOf<InvalidDataException>());
        (byte[] bytes, int bits) = (AacTestData.Pack([(2, 5), (15, 4), (24000, 24)]), 5 + 4 + 20);
        Assert.That(() => AudioSpecificConfig.Parse(bytes, bits), Throws.TypeOf<InvalidDataException>());
    }
}
