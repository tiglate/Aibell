using System.Buffers.Binary;
using System.IO.Compression;

namespace Aibell.Audio.Wav.Tests;

/// <summary>
/// GSM 6.10 in WAVE (0x0031) against FFmpeg's own decode of FFmpeg-encoded files (tests/fixtures/generate-gsm.sh). The codec is the bit-exact
/// fixed-point decoder of ETSI EN 300 961, so every sample must match; Microsoft's 65-byte packing has no written description and was worked
/// out against these references.
/// </summary>
public class WavGsmTests
{
    private TimeSpan scanWait;

    // A loaded machine must not make a seek miss the background scan of the seek points.
    [OneTimeSetUp]
    public void WaitForScans()
    {
        scanWait = Gsm610SeekPoints.ScanWait;
        Gsm610SeekPoints.ScanWait = TimeSpan.FromSeconds(60);
    }

    [OneTimeTearDown]
    public void RestoreScanWait() => Gsm610SeekPoints.ScanWait = scanWait;

    private static string FixturePath(string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", "gsm", name);

    private static short[] Reference(string file)
    {
        using GZipStream gzip = new(File.OpenRead(FixturePath(file + ".s16.gz")), CompressionMode.Decompress);
        using MemoryStream bytes = new();
        gzip.CopyTo(bytes);
        short[] samples = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes.ToArray(), 0, samples, 0, samples.Length * 2);
        return samples;
    }

    private static float[] DecodeAll(WavDecoder decoder, int chunk = 777)
    {
        List<float> all = [];
        float[] block = new float[chunk];
        int got;
        while ((got = decoder.Read(block, chunk)) > 0) all.AddRange(block.AsSpan(0, got).ToArray());
        return [.. all];
    }

    private static void AssertMatches(ReadOnlySpan<float> decoded, short[] reference, int offset = 0)
    {
        Assert.That(offset + decoded.Length, Is.LessThanOrEqualTo(reference.Length));
        for (int i = 0; i < decoded.Length; i++)
        {
            if (decoded[i] != reference[offset + i] / 32768f) Assert.Fail($"Sample {offset + i} is {decoded[i] * 32768} instead of {reference[offset + i]}");
        }
    }

    [TestCase("tone_8k.wav")]
    [TestCase("loud_8k.wav")]
    [TestCase("quiet_8k.wav")]
    [TestCase("busy_8k.wav")]
    public void Decoding_MatchesTheReferenceSampleForSample(string name)
    {
        byte[] file = File.ReadAllBytes(FixturePath(name));
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(file));
        int at = file.AsSpan().IndexOf("fact"u8);
        Assert.That((decoder.Channels, decoder.SampleRate, decoder.TotalFrames), Is.EqualTo((1, 8000, (long)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(at + 8)))));
        float[] pcm = DecodeAll(decoder);
        Assert.That(pcm, Has.Length.EqualTo(decoder.TotalFrames));
        AssertMatches(pcm, Reference(name));
        // The 13-bit output: the three low bits are always 0.
        Assert.That(pcm.All(v => ((int)(v * 32768) & 7) == 0), Is.True);
    }

    [Test]
    public void Seek_DecodesAPreRollAndLandsOnTheWholeDecode()
    {
        short[] reference = Reference("tone_8k.wav");
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath("tone_8k.wav"))));
        float[] buffer = new float[400];
        foreach (long frame in new long[] { 12000, 0, 1, 319, 320, 5000, decoder.TotalFrames - 10, 640, 17 })
        {
            Assert.That(decoder.Seek(frame), Is.True);
            int got = decoder.Read(buffer, 400);
            Assert.That(got, Is.EqualTo((int)Math.Min(400, decoder.TotalFrames - frame)), $"frame {frame}");
            AssertMatches(buffer.AsSpan(0, got), reference, (int)frame);
        }
    }

    [Test]
    public void Seek_ToEveryBlock_OfLoudMusic_LandsOnTheWholeDecode()
    {
        // busy_8k needs 40 blocks of pre-roll before every seek target is sample-exact (4, the first choice, left 224 of 250 targets wrong).
        short[] reference = Reference("busy_8k.wav");
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath("busy_8k.wav"))));
        float[] buffer = new float[320];
        for (long frame = 0; frame < decoder.TotalFrames; frame += 320)
        {
            Assert.That(decoder.Seek(frame), Is.True);
            int got = decoder.Read(buffer, 320);
            AssertMatches(buffer.AsSpan(0, got), reference, (int)frame);
        }
    }

    [Test]
    public void Seek_InALongFile_IsExact()
    {
        // Four minutes of a pure tone: sine_8k.gsm's first second, then its steady last two seconds over and over, repacked two frames to a
        // 65-byte block. The encoder carries the tone in the long-term predictor, so a cold pre-roll never plays it right. The background scan
        // saves states ahead of playback, so even a first seek past three minutes is exact; a stream it cannot scan relies on the states saved
        // while playing, which make every seek exact once the file has played.
        byte[] template = File.ReadAllBytes(FixturePath("loud_8k.wav"));
        int data = template.AsSpan().IndexOf("data"u8);
        byte[] sine = File.ReadAllBytes(FixturePath("sine_8k.gsm"));
        byte[] steady = sine.AsSpan(50 * 33, 100 * 33).ToArray();
        byte[] body = Microsoft([.. sine.AsSpan(0, 50 * 33), .. Enumerable.Repeat(steady, 120).SelectMany(f => f)]);
        byte[] file = [.. template.AsSpan(0, data + 8), .. body];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(data + 4), (uint)body.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)(file.Length - 8));
        int fact = file.AsSpan(0, data).IndexOf("fact"u8);
        if (fact >= 0) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(fact + 8), (uint)(body.Length / 65 * 320));

        using WavDecoder whole = WavDecoder.Open(new MemoryStream(file));
        float[] reference = new float[whole.TotalFrames];
        Assert.That(whole.Read(reference, reference.Length), Is.EqualTo(reference.Length));
        float[] buffer = new float[8000];
        float[] window = new float[4000];
        using (WavDecoder scanned = WavDecoder.Open(new MemoryStream(file)))
        {
            Assert.That(scanned.Seek(230 * 8000L), Is.True);
            Assert.That(scanned.Read(window, 4000), Is.EqualTo(4000));
            Assert.That(window, Is.EqualTo(reference.AsSpan(230 * 8000, 4000).ToArray()), "scanned in the background, the first seek is exact");
        }

        // A stream that is neither a file nor in memory is not scanned.
        using WavDecoder decoder = WavDecoder.Open(new BufferedStream(new MemoryStream(file)));
        Assert.That(decoder.Seek(230 * 8000L), Is.True);
        decoder.Read(window, 4000);
        Assert.That(window, Is.Not.EqualTo(reference.AsSpan(230 * 8000, 4000).ToArray()), "a cold pre-roll");
        Assert.That(decoder.Seek(0), Is.True);
        while (decoder.Read(buffer, 8000) > 0) { }
        foreach (long frame in new[] { 230 * 8000L + 11, 100 * 8000L, 321L, decoder.TotalFrames - 4000 })
        {
            Assert.That(decoder.Seek(frame), Is.True);
            Assert.That(decoder.Read(window, 4000), Is.EqualTo(4000));
            Assert.That(window, Is.EqualTo(reference.AsSpan((int)frame, 4000).ToArray()), $"frame {frame}");
        }
    }

    // Plain 33-byte frames in Microsoft's packing: each frame's parameters LSB first, the second frame of a block from bit 260 (the inverse of
    // Gsm610Frames.UnpackMicrosoft).
    private static byte[] Microsoft(byte[] plain)
    {
        int frames = plain.Length / 33 / 2 * 2;
        byte[] packed = new byte[frames / 2 * 65];
        short[] parameters = new short[Gsm610Decoder.Parameters];
        for (int f = 0; f < frames; f++)
        {
            Assert.That(Gsm610Frames.UnpackStandard(plain.AsSpan(f * 33, 33), parameters), Is.True);
            int bit = f / 2 * 65 * 8 + f % 2 * 260;
            for (int p = 0; p < parameters.Length; p++)
            {
                for (int j = 0; j < Gsm610Decoder.ParameterBits[p]; j++, bit++) packed[bit >> 3] |= (byte)((parameters[p] >> j & 1) << (bit & 7));
            }
        }
        return packed;
    }

    [Test]
    public void UnsupportedLayouts_AreRefused()
    {
        byte[] file = File.ReadAllBytes(FixturePath("quiet_8k.wav"));
        int format = file.AsSpan().IndexOf("fmt "u8) + 8;
        byte[] stereo = (byte[])file.Clone();
        stereo[format + 2] = 2;
        Assert.Throws<NotSupportedException>(() => WavDecoder.Open(new MemoryStream(stereo)));
        byte[] align = (byte[])file.Clone();
        align[format + 12] = 33;
        Assert.Throws<NotSupportedException>(() => WavDecoder.Open(new MemoryStream(align)));
    }

    [Test]
    public void Decoding_AllocatesNothing()
    {
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath("tone_8k.wav"))));
        float[] buffer = new float[512];
        decoder.Read(buffer, 512);
        long before = GC.GetAllocatedBytesForCurrentThread();
        while (decoder.Read(buffer, 512) > 0) { }
        decoder.Seek(1000);
        decoder.Read(buffer, 512);
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);

        // A seek far into a file decodes and drops the whole pre-roll (64 blocks, 20480 samples) without allocating either.
        using WavDecoder busy = WavDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath("busy_8k.wav"))));
        busy.Read(buffer, 512);
        before = GC.GetAllocatedBytesForCurrentThread();
        busy.Seek(busy.TotalFrames - 700);
        while (busy.Read(buffer, 512) > 0) { }
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }
}
