namespace Aibell.Audio.Dsd.Tests;

/// <summary>
/// DST (ISO/IEC 14496-3 Subpart 10) through <see cref="DstTestEncoder"/>: every frame must decode to exactly the DSD it was made from, for each
/// branch of the side-information syntax, and a DST DSDIFF file must play as the plain one does.
/// </summary>
public class DstTests
{
    private const int Dsd64Frame = 4704;

    private static byte[][] Signal(int rate, int channels, int frames, int seed = 0) =>
        DsdTestFiles.Modulate(rate, channels, (long)frames * rate / 75, (c, t) =>
            0.45 * Math.Sin(2 * Math.PI * (440 + 110 * c + seed) * t) + 0.04 * Math.Sin(2 * Math.PI * (9000 + 700 * c) * t));

    private static byte[][] Frame(byte[][] bits, int number, int frameLength) =>
        [.. bits.Select(channel => channel.AsSpan(number * frameLength, frameLength).ToArray())];

    private static byte[][] Decode(byte[] frame, int channels, int frameLength)
    {
        byte[][] output = [.. Enumerable.Range(0, channels).Select(_ => new byte[frameLength])];
        new DstFrameDecoder(channels, frameLength).Decode(frame, output);
        return output;
    }

    private static IEnumerable<TestCaseData> Variants()
    {
        yield return new TestCaseData(2, new DstEncoderOptions()).SetName("Stereo, one segment, direct coding");
        yield return new TestCaseData(2, new DstEncoderOptions { Order = 128 }).SetName("Order 128");
        yield return new TestCaseData(2, new DstEncoderOptions { Order = 1 }).SetName("Order 1");
        foreach (int method in new[] { 0, 1, 2 })
        {
            yield return new TestCaseData(2, new DstEncoderOptions { CoefficientMethod = method }).SetName($"CC_Method {method}");
            yield return new TestCaseData(2, new DstEncoderOptions { PtableMethod = method }).SetName($"PC_Method {method}");
        }
        yield return new TestCaseData(2, new DstEncoderOptions { PtableLength = 1 }).SetName("Ptable of one entry");
        yield return new TestCaseData(2, new DstEncoderOptions { PtableLength = 64, PtableMethod = 2, CoefficientMethod = 2 }).SetName("Ptable of 64");
        yield return new TestCaseData(2, new DstEncoderOptions { HalfProbability = c => c == 1 }).SetName("Half_Prob on one channel");
        yield return new TestCaseData(2, new DstEncoderOptions { FilterCuts = _ => [1200, 2400, 3600] }).SetName("Four shared segments");
        yield return new TestCaseData(2, new DstEncoderOptions { FilterCuts = _ => [1200, 2400], ShareAcrossChannels = true })
            .SetName("Same maps for all channels");
        yield return new TestCaseData(2, new DstEncoderOptions { FilterCuts = c => c == 0 ? [1000, 3000] : [] }).SetName("Per-channel segmentation");
        yield return new TestCaseData(2, new DstEncoderOptions { FilterCuts = _ => [2352], SeparateMapping = true }).SetName("Same segmentation, two maps");
        yield return new TestCaseData(2, new DstEncoderOptions
        {
            FilterCuts = _ => [2000],
            PtableCuts = c => c == 0 ? [4, 600, 1204, 1804, 2404, 3004, 3604] : [2352],
            HalfProbability = _ => true,
            CoefficientMethod = 1,
            PtableMethod = 0,
        }).SetName("Separate Ptable segmentation, eight segments");
        yield return new TestCaseData(6, new DstEncoderOptions { Order = 64, CoefficientMethod = 2, PtableMethod = 1, ShareAcrossChannels = true })
            .SetName("Six channels sharing filters");
        yield return new TestCaseData(6, new DstEncoderOptions { Order = 20, FilterCuts = c => c % 2 == 0 ? [2352] : [] }).SetName("Six channels, mixed");
        yield return new TestCaseData(1, new DstEncoderOptions { TrimTrailingZeros = false }).SetName("Mono, untrimmed code");
    }

    [TestCaseSource(nameof(Variants))]
    public void Frame_DecodesToTheDsdItWasMadeFrom(int channels, DstEncoderOptions options)
    {
        byte[][] plain = Frame(Signal(DsdTestFiles.Dsd64, channels, 1), 0, Dsd64Frame);
        byte[] frame = DstTestEncoder.Encode(plain, options);
        Assert.That(frame[0] & 0x80, Is.EqualTo(0x80), "Processing_Mode 1");
        // A one-tap filter or a one-entry Ptable barely predicts; the rest must compress.
        if (options.Order > 1 && options.PtableLength > 1) Assert.That(frame, Has.Length.LessThan(Dsd64Frame * channels * 3 / 4), "the frame is compressed");
        byte[][] decoded = Decode(frame, channels, Dsd64Frame);
        for (int c = 0; c < channels; c++) Assert.That(decoded[c], Is.EqualTo(plain[c]), $"channel {c}");
    }

    [Test]
    public void Frame_AtDsd128_UsesTheLongerFrame()
    {
        const int length = 9408;
        byte[][] plain = Frame(Signal(2 * DsdTestFiles.Dsd64, 2, 1), 0, length);
        byte[] frame = DstTestEncoder.Encode(plain, new DstEncoderOptions { FilterCuts = _ => [4704] });
        byte[][] decoded = Decode(frame, 2, length);
        Assert.That(decoded, Is.EqualTo(plain));
    }

    [Test]
    public void PlainFrame_CopiesTheInterleavedBytes()
    {
        byte[][] plain = Frame(Signal(DsdTestFiles.Dsd64, 3, 1), 0, Dsd64Frame);
        byte[] frame = DstTestEncoder.Encode(plain, new DstEncoderOptions { Plain = true });
        Assert.That(frame, Has.Length.EqualTo(1 + 3 * Dsd64Frame));
        Assert.That(Decode(frame, 3, Dsd64Frame), Is.EqualTo(plain));
    }

    [Test]
    public void DamagedSideInformation_IsRefused()
    {
        byte[][] plain = Frame(Signal(DsdTestFiles.Dsd64, 2, 1), 0, Dsd64Frame);
        byte[] frame = DstTestEncoder.Encode(plain, new DstEncoderOptions());
        Assert.That(() => Decode(frame[..3], 2, Dsd64Frame), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => Decode([0x00, 1, 2], 2, Dsd64Frame), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => Decode([], 2, Dsd64Frame), Throws.TypeOf<InvalidDataException>());
    }

    private static byte[] DstFile(byte[][] bits, int rate, Func<int, DstEncoderOptions> options, bool crc = true, bool index = true)
    {
        int frameLength = rate / 600;
        int count = bits[0].Length / frameLength;
        List<byte[]> frames = [];
        List<byte[][]> plain = [];
        for (int f = 0; f < count; f++)
        {
            plain.Add(Frame(bits, f, frameLength));
            frames.Add(DstTestEncoder.Encode(plain[^1], options(f)));
        }
        string[]? ids = bits.Length == 6 ? ["SLFT", "SRGT", "C   ", "LFE ", "LS  ", "RS  "] : null;
        return DsdTestFiles.DstDff(rate, bits.Length, frames, ids, crc ? plain : null, index);
    }

    private static float[] ReadAll(DffDecoder decoder)
    {
        float[] samples = new float[decoder.TotalFrames * decoder.Channels];
        Assert.That(decoder.Read(samples, (int)decoder.TotalFrames), Is.EqualTo(decoder.TotalFrames));
        return samples;
    }

    [TestCase(2, true, true)]
    [TestCase(6, false, false)]
    public void DstFile_PlaysAsThePlainFile(int channels, bool crc, bool index)
    {
        byte[][] bits = Signal(DsdTestFiles.Dsd64, channels, 4);
        // The third frame is plain (Processing_Mode 0), as an encoder writes a frame it cannot compress.
        byte[] file = DstFile(bits, DsdTestFiles.Dsd64, f => new DstEncoderOptions { Plain = f == 2, Order = 24, CoefficientMethod = f % 3 - 1 }, crc, index);
        string[]? ids = channels == 6 ? ["SLFT", "SRGT", "C   ", "LFE ", "LS  ", "RS  "] : null;
        using DffDecoder dst = DffDecoder.Open(new MemoryStream(file));
        using DffDecoder plain = DffDecoder.Open(new MemoryStream(DsdTestFiles.Dff(DsdTestFiles.Dsd64, bits, ids)));
        Assert.That((dst.SampleRate, dst.Channels, dst.TotalFrames), Is.EqualTo((plain.SampleRate, plain.Channels, plain.TotalFrames)));
        Assert.That(dst.TotalFrames, Is.EqualTo(4 * 88200 / 75));
        Assert.That(ReadAll(dst), Is.EqualTo(ReadAll(plain)));
    }

    [Test]
    public void DstFile_SeeksLikeThePlainFile()
    {
        byte[][] bits = Signal(DsdTestFiles.Dsd64, 2, 5);
        using DffDecoder dst = DffDecoder.Open(new MemoryStream(DstFile(bits, DsdTestFiles.Dsd64, _ => new DstEncoderOptions { Order = 16 })));
        using DffDecoder plain = DffDecoder.Open(new MemoryStream(DsdTestFiles.Dff(DsdTestFiles.Dsd64, bits)));
        float[] a = new float[2 * 500], b = new float[2 * 500];
        foreach (long target in new long[] { 3000, 1175, 0, 4704 * 4 / 32 - 3, 5000 })
        {
            Assert.That(dst.Seek(target), Is.True);
            Assert.That(plain.Seek(target), Is.True);
            int got = dst.Read(a, 500);
            Assert.That(plain.Read(b, 500), Is.EqualTo(got));
            Assert.That(a, Is.EqualTo(b), $"seek {target}");
        }
    }

    [Test]
    public void DamagedFrame_IsSilentAndTheNextPlays()
    {
        byte[][] bits = Signal(DsdTestFiles.Dsd64, 2, 3);
        List<byte[]> frames = [.. Enumerable.Range(0, 3).Select(f => DstTestEncoder.Encode(Frame(bits, f, Dsd64Frame), new DstEncoderOptions { Order = 16 }))];
        frames[1] = frames[1][..5];
        byte[][] expected = [.. bits.Select(c => (byte[])c.Clone())];
        foreach (byte[] channel in expected) Array.Fill(channel, (byte)0x69, Dsd64Frame, Dsd64Frame);
        using DffDecoder dst = DffDecoder.Open(new MemoryStream(DsdTestFiles.DstDff(DsdTestFiles.Dsd64, 2, frames)));
        using DffDecoder plain = DffDecoder.Open(new MemoryStream(DsdTestFiles.Dff(DsdTestFiles.Dsd64, expected)));
        Assert.That(ReadAll(dst), Is.EqualTo(ReadAll(plain)));
    }

    [Test]
    public void DstAtAnotherRate_IsRefused()
    {
        byte[] frame = [0x00, .. new byte[2 * 5120]];
        Assert.That(() => DffDecoder.Open(new MemoryStream(DsdTestFiles.DstDff(3072000, 2, [frame]))), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void DstWithoutFrames_IsRefused()
    {
        Assert.That(() => DffDecoder.Open(new MemoryStream(DsdTestFiles.DstDff(DsdTestFiles.Dsd64, 2, []))), Throws.TypeOf<InvalidDataException>());
    }

    /// <summary>
    /// Writes DST and plain DSDIFF files of the same signal to AIBELL_DST_DUMP, for checking against another decoder (ffmpeg, as a black box):
    /// both must decode to the same PCM. Checked during development with ffmpeg 6.1.1-3ubuntu5: identical for one segment per channel (direct and Rice-coded
    /// filters and Ptables, Half_Prob, six channels at order 128). ffmpeg refuses several segments per channel ("not yet implemented") and reads a
    /// Processing_Mode 0 frame differently from Table 10.3, so those files differ there; this decoder follows the standard. A real SACD
    /// excerpt (5 channels, 5697 frames, one segment each) decodes to the same DSD as ffmpeg's, bit for bit (see <see cref="RealFileTests"/>).
    /// </summary>
    [Test]
    [Explicit("Writes files for a manual cross-check.")]
    public void Dump()
    {
        string? folder = Environment.GetEnvironmentVariable("AIBELL_DST_DUMP");
        if (folder is null) Assert.Ignore("AIBELL_DST_DUMP is not set.");
        foreach ((string name, int channels, Func<int, DstEncoderOptions> options) in new (string, int, Func<int, DstEncoderOptions>)[]
        {
            ("stereo_plain_header", 2, _ => new DstEncoderOptions()),
            ("filter_segments", 2, _ => new DstEncoderOptions { FilterCuts = _ => [1200, 2400] }),
            ("filter_segments_shared", 2, _ => new DstEncoderOptions { FilterCuts = _ => [1200, 2400], ShareAcrossChannels = true }),
            ("per_channel_segments", 2, _ => new DstEncoderOptions { FilterCuts = c => c == 0 ? [1000, 3000] : [] }),
            ("ptable_segments", 2, _ => new DstEncoderOptions { PtableCuts = c => c == 0 ? [4, 600] : [2352] }),
            ("separate_mapping", 2, _ => new DstEncoderOptions { FilterCuts = _ => [2352], SeparateMapping = true }),
            ("half_probability", 2, _ => new DstEncoderOptions { HalfProbability = c => c == 0 }),
            ("coefficient_methods", 2, f => new DstEncoderOptions { CoefficientMethod = f % 3, PtableMethod = (f + 1) % 3 }),
            ("mixed_plain", 2, f => new DstEncoderOptions { Plain = f == 3 }),
            ("six_channels", 6, f => new DstEncoderOptions { Order = 128, ShareAcrossChannels = true, CoefficientMethod = 2, PtableMethod = 2, PtableLength = 64 }),
        })
        {
            byte[][] bits = Signal(DsdTestFiles.Dsd64, channels, 6);
            string[]? ids = channels == 6 ? ["SLFT", "SRGT", "C   ", "LFE ", "LS  ", "RS  "] : null;
            File.WriteAllBytes(Path.Combine(folder, name + "_dst.dff"), DstFile(bits, DsdTestFiles.Dsd64, options));
            File.WriteAllBytes(Path.Combine(folder, name + "_plain.dff"), DsdTestFiles.Dff(DsdTestFiles.Dsd64, bits, ids));
        }
    }
}
