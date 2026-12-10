using System.IO.Compression;

namespace Aibell.Audio.Aiff.Tests;

/// <summary>
/// GSM 06.10 in AIFF-C ('GSM ', the plain 33-byte frames; tests/fixtures/generate-gsm.sh). Its frames are those of gsm/tone_8k.wav, so it must decode
/// to that file's reference (FFmpeg's decode) sample for sample.
/// </summary>
public class AiffGsmTests
{
    private static string FixturePath(string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", "gsm", name);

    private static short[] Reference()
    {
        using GZipStream gzip = new(File.OpenRead(FixturePath("tone_8k.wav.s16.gz")), CompressionMode.Decompress);
        using MemoryStream bytes = new();
        gzip.CopyTo(bytes);
        short[] samples = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes.ToArray(), 0, samples, 0, samples.Length * 2);
        return samples;
    }

    private static void AssertMatches(ReadOnlySpan<float> decoded, short[] reference, long offset = 0)
    {
        for (int i = 0; i < decoded.Length; i++)
        {
            if (decoded[i] != reference[offset + i] / 32768f) Assert.Fail($"Sample {offset + i} is {decoded[i] * 32768} instead of {reference[offset + i]}");
        }
    }

    [Test]
    public void Gsm_DecodesLikeTheWaveFile()
    {
        short[] reference = Reference();
        using AiffDecoder decoder = AiffDecoder.Open(File.OpenRead(FixturePath("tone_8k.aifc")));
        Assert.That((decoder.SampleRate, decoder.Channels, decoder.TotalFrames), Is.EqualTo((8000, 1, (long)reference.Length)));
        float[] samples = new float[reference.Length + 100];
        int got = 0, read;
        while ((read = decoder.Read(samples.AsSpan(got), 333)) > 0) got += read;
        Assert.That(got, Is.EqualTo(reference.Length));
        AssertMatches(samples.AsSpan(0, got), reference);
    }

    [Test]
    public void Gsm_SeeksAfterAPreRoll()
    {
        short[] reference = Reference();
        using AiffDecoder decoder = AiffDecoder.Open(File.OpenRead(FixturePath("tone_8k.aifc")));
        float[] buffer = new float[400];
        foreach (long frame in new long[] { 12000, 0, 161, 23000, 640 })
        {
            Assert.That(decoder.Seek(frame), Is.True);
            int got = decoder.Read(buffer, 400);
            Assert.That(got, Is.EqualTo((int)Math.Min(400, decoder.TotalFrames - frame)));
            AssertMatches(buffer.AsSpan(0, got), reference, frame);
        }
    }

    [Test]
    public void Gsm_Stereo_IsRefused()
    {
        byte[] file = File.ReadAllBytes(FixturePath("tone_8k.aifc"));
        int comm = file.AsSpan().IndexOf("COMM"u8) + 8;
        file[comm + 1] = 2;
        Assert.Throws<NotSupportedException>(() => AiffDecoder.Open(new MemoryStream(file)));
    }
}
