using System.IO.Compression;

namespace Aibell.Audio.Core.Tests;

/// <summary>
/// GSM 06.10 in the plain 33-byte packing (raw .gsm and QuickTime 'agsm', tests/fixtures/generate-gsm.sh). The frames are those of the WAVE fixtures of
/// the same names, so they must decode to the same references (FFmpeg's decodes) sample for sample.
/// </summary>
public class GsmContainerTests
{
    private static string FixturePath(string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", "gsm", name);

    private static short[] Reference(string wave)
    {
        using GZipStream gzip = new(File.OpenRead(FixturePath(wave + ".s16.gz")), CompressionMode.Decompress);
        using MemoryStream bytes = new();
        gzip.CopyTo(bytes);
        short[] samples = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes.ToArray(), 0, samples, 0, samples.Length * 2);
        return samples;
    }

    private static float[] DecodeAll(IAudioDecoder decoder)
    {
        List<float> all = [];
        float[] buffer = new float[777];
        int got;
        while ((got = decoder.Read(buffer, buffer.Length)) > 0) all.AddRange(buffer.AsSpan(0, got).ToArray());
        return [.. all];
    }

    private static void AssertMatches(ReadOnlySpan<float> decoded, short[] reference, long offset = 0)
    {
        for (int i = 0; i < decoded.Length; i++)
        {
            if (decoded[i] != reference[offset + i] / 32768f) Assert.Fail($"Sample {offset + i} is {decoded[i] * 32768} instead of {reference[offset + i]}");
        }
    }

    [Test]
    public void Raw_DecodesLikeTheWaveFile()
    {
        using IAudioDecoder decoder = GsmDecoders.OpenRaw(File.OpenRead(FixturePath("busy_8k.gsm")));
        short[] reference = Reference("busy_8k.wav");
        Assert.That((decoder.SampleRate, decoder.Channels, decoder.TotalFrames), Is.EqualTo((8000, 1, (long)reference.Length)));
        float[] samples = DecodeAll(decoder);
        Assert.That(samples, Has.Length.EqualTo(reference.Length));
        AssertMatches(samples, reference);
    }

    [Test]
    public void Raw_SeekToEveryFrame_LandsOnTheWholeDecode()
    {
        // busy_8k needs 80 frames of pre-roll before every target is sample-exact; the decoder takes 128.
        short[] reference = Reference("busy_8k.wav");
        using IAudioDecoder decoder = GsmDecoders.OpenRaw(File.OpenRead(FixturePath("busy_8k.gsm")));
        float[] buffer = new float[200];
        for (long frame = 0; frame < decoder.TotalFrames; frame += 160)
        {
            long target = Math.Min(frame + 37, decoder.TotalFrames - 1);
            Assert.That(decoder.Seek(target), Is.True);
            int got = decoder.Read(buffer, buffer.Length);
            Assert.That(got, Is.EqualTo((int)Math.Min(buffer.Length, decoder.TotalFrames - target)));
            AssertMatches(buffer.AsSpan(0, got), reference, target);
        }
    }

    [Test]
    public void Mp4_AgsmTrack_DecodesLikeTheWaveFile()
    {
        using IAudioDecoder decoder = GsmDecoders.OpenMp4(File.OpenRead(FixturePath("tone_8k.mov")));
        short[] reference = Reference("tone_8k.wav");
        Assert.That((decoder.SampleRate, decoder.Channels), Is.EqualTo((8000, 1)));
        float[] samples = DecodeAll(decoder);
        Assert.That(samples, Has.Length.EqualTo(reference.Length));
        AssertMatches(samples, reference);
        Assert.That(decoder.Seek(12000), Is.True);
        float[] buffer = new float[500];
        Assert.That(decoder.Read(buffer, 500), Is.EqualTo(500));
        AssertMatches(buffer, reference, 12000);
    }

    [Test]
    public void Raw_DamagedFrame_PlaysItsPacketAsSilence()
    {
        byte[] file = File.ReadAllBytes(FixturePath("busy_8k.gsm"));
        file[40 * Gsm610Frames.StandardBytes] = 0x00; // frame 40: no 0xD signature (packet 1, frames 25 to 49)
        using IAudioDecoder decoder = GsmDecoders.OpenRaw(new MemoryStream(file));
        float[] samples = DecodeAll(decoder);
        short[] reference = Reference("busy_8k.wav");
        Assert.That(samples, Has.Length.EqualTo(reference.Length));
        AssertMatches(samples.AsSpan(0, 25 * 160), reference);
        Assert.That(samples.AsSpan(25 * 160, 25 * 160).ToArray(), Is.All.Zero);
    }

    [Test]
    public void Raw_NeedsGsmFrames()
    {
        byte[] gsm = File.ReadAllBytes(FixturePath("busy_8k.gsm"));
        Assert.That(GsmDecoders.StartsWithRawFrames(gsm), Is.True);
        Assert.That(GsmDecoders.StartsWithRawFrames(gsm.AsSpan(1)), Is.False);
        Assert.That(GsmDecoders.StartsWithRawFrames(gsm.AsSpan(0, 33)), Is.False);
        Assert.Throws<InvalidDataException>(() => GsmDecoders.OpenRaw(new MemoryStream(new byte[100])));
        Assert.Throws<NotSupportedException>(() => GsmDecoders.OpenMp4(new MemoryStream(File.ReadAllBytes(FixturePath("busy_8k.gsm")))));
    }

    [Test]
    public void Decoding_AllocatesNothing()
    {
        using IAudioDecoder decoder = GsmDecoders.OpenRaw(new MemoryStream(File.ReadAllBytes(FixturePath("busy_8k.gsm"))));
        float[] buffer = new float[512];
        decoder.Read(buffer, 512);
        long before = GC.GetAllocatedBytesForCurrentThread();
        while (decoder.Read(buffer, 512) > 0) { }
        decoder.Seek(decoder.TotalFrames - 700);
        while (decoder.Read(buffer, 512) > 0) { }
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }
}
