using System.IO.Compression;

namespace Aibell.Audio.Aiff.Tests;

/// <summary>
/// GSM 06.10 in AIFF-C ('GSM ', the plain 33-byte frames; tests/fixtures/generate-gsm.sh). Its frames are those of gsm/tone_8k.wav, so it must decode
/// to that file's reference (FFmpeg's decode) sample for sample.
/// </summary>
public class AiffGsmTests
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

    // tone_8k.aifc's chunks around other frames: COMM's numSampleFrames, SSND's and FORM's sizes follow.
    private static byte[] Wrap(byte[] frames)
    {
        byte[] template = File.ReadAllBytes(FixturePath("tone_8k.aifc"));
        int ssnd = template.AsSpan().IndexOf("SSND"u8);
        byte[] file = [.. template.AsSpan(0, ssnd + 16), .. frames];
        int comm = file.AsSpan().IndexOf("COMM"u8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(comm + 10), (uint)(frames.Length / 33));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(ssnd + 4), (uint)(frames.Length + 8));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(4), (uint)(file.Length - 8));
        return file;
    }

    [Test]
    public void Gsm_SteadyTone_SeeksExactly()
    {
        // Four minutes of a pure tone (sine_8k.gsm's steady part repeated), which a cold pre-roll never plays right. The background scan saves
        // states ahead of playback, so even a first seek past three minutes is exact; without it (another kind of stream), the states saved while
        // playing do the same once played.
        byte[] sine = File.ReadAllBytes(FixturePath("sine_8k.gsm"));
        byte[] steady = sine.AsSpan(50 * 33, 100 * 33).ToArray();
        byte[] file = Wrap([.. sine.AsSpan(0, 50 * 33), .. Enumerable.Repeat(steady, 120).SelectMany(f => f)]);
        using AiffDecoder whole = AiffDecoder.Open(new MemoryStream(file));
        float[] reference = new float[whole.TotalFrames];
        Assert.That(whole.Read(reference, reference.Length), Is.EqualTo(reference.Length));

        float[] buffer = new float[8000];
        float[] window = new float[4000];
        long late = 230 * 8000L;
        using (AiffDecoder scanned = AiffDecoder.Open(new MemoryStream(file)))
        {
            Assert.That(scanned.Seek(late), Is.True);
            Assert.That(scanned.Read(window, 4000), Is.EqualTo(4000));
            Assert.That(window, Is.EqualTo(reference.AsSpan((int)late, 4000).ToArray()), "scanned in the background, the first seek is exact");
        }

        // A stream that is neither a file nor in memory is not scanned.
        using AiffDecoder decoder = AiffDecoder.Open(new BufferedStream(new MemoryStream(file)));
        Assert.That(decoder.Seek(late), Is.True);
        decoder.Read(window, 4000);
        Assert.That(window, Is.Not.EqualTo(reference.AsSpan((int)late, 4000).ToArray()), "a cold pre-roll");
        Assert.That(decoder.Seek(0), Is.True);
        while (decoder.Read(buffer, 8000) > 0) { }
        foreach (long frame in new[] { late, 100 * 8000L + 3, 5L, decoder.TotalFrames - 4000 })
        {
            Assert.That(decoder.Seek(frame), Is.True);
            Assert.That(decoder.Read(window, 4000), Is.EqualTo(4000));
            Assert.That(window, Is.EqualTo(reference.AsSpan((int)frame, 4000).ToArray()), $"frame {frame}");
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
