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
