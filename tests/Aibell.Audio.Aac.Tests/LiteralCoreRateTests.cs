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

    [TestCase(23999)]
    [TestCase(44000)]
    [TestCase(7350)]
    [TestCase(192000)]
    public void NonIndexedOrDeferredLiteral_IsStillRefused(int rate)
    {
        byte[] lc = AacTestData.Pack([(2, 5), (15, 4), (rate, 24), (1, 4), (0, 3)]);
        byte[] he = AacTestData.Pack([(5, 5), (15, 4), (rate, 24), (1, 4), (3, 4), (2, 5), (0, 3)]);
        Assert.That(() => AudioSpecificConfig.Parse(lc), Throws.TypeOf<NotSupportedException>().With.Message.Contain(rate == 7350 ? "7,350" : $"{rate} Hz"));
        Assert.That(() => AudioSpecificConfig.Parse(he), Throws.TypeOf<NotSupportedException>());
        byte[] file = new Mp4Builder { Frames = HeStreams.Lc("rate_24000_mono"), Asc = lc, MediaTimescale = 24000 }.Build();
        Assert.That(() => Mp4AacDecoder.Open(new MemoryStream(file)), Throws.TypeOf<NotSupportedException>());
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
