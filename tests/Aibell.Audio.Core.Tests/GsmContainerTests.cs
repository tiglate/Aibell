using System.IO.Compression;

namespace Aibell.Audio.Core.Tests;

/// <summary>
/// GSM 06.10 in the plain 33-byte packing (raw .gsm and QuickTime 'agsm', tests/fixtures/generate-gsm.sh). The frames are those of the WAVE fixtures of
/// the same names, so they must decode to the same references (FFmpeg's decodes) sample for sample.
/// </summary>
public class GsmContainerTests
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

    // A raw stream of 4 minutes: sine_8k's first second (a pure 440 Hz tone), then its steady last two seconds over and over. The encoder carries a
    // steady tone in the long-term predictor, so a cold pre-roll never plays it right.
    private static byte[] LongTone()
    {
        byte[] sine = File.ReadAllBytes(FixturePath("sine_8k.gsm"));
        const int Second = 50 * Gsm610Frames.StandardBytes;
        byte[] steady = sine.AsSpan(Second, 2 * Second).ToArray();
        return [.. sine.AsSpan(0, Second), .. Enumerable.Repeat(steady, 4 * 60 / 2).SelectMany(f => f)];
    }

    private static float[] Window(IAudioDecoder decoder, long frame, int length)
    {
        float[] buffer = new float[length];
        Assert.That(decoder.Seek(frame), Is.True);
        Assert.That(decoder.Read(buffer, length), Is.EqualTo(length));
        return buffer;
    }

    [Test]
    public void Raw_SteadyTone_SeeksExactly_FromSavedStates()
    {
        byte[] tone = LongTone();
        using IAudioDecoder whole = GsmDecoders.OpenRaw(new MemoryStream(tone));
        float[] reference = DecodeAll(whole);
        const long Late = 230 * 8000L, Middle = 100 * 8000L;

        // Within three minutes of the start (or of a saved state) a seek decodes on from there.
        using IAudioDecoder fresh = GsmDecoders.OpenRaw(new MemoryStream(tone));
        Assert.That(Window(fresh, Middle, 4000), Is.EqualTo(reference.AsSpan((int)Middle, 4000).ToArray()));

        // A file (or a stream in memory) is scanned from the start in the background, so even the first seek, far past three minutes, is exact.
        using (IAudioDecoder scanned = GsmDecoders.OpenRaw(new MemoryStream(tone)))
            Assert.That(Window(scanned, Late, 4000), Is.EqualTo(reference.AsSpan((int)Late, 4000).ToArray()), "scanned in memory");
        string path = Path.Combine(Path.GetTempPath(), $"aibell-gsm-{Guid.NewGuid():N}.gsm");
        File.WriteAllBytes(path, tone);
        try
        {
            using IAudioDecoder file = GsmDecoders.OpenRaw(File.OpenRead(path));
            Assert.That(Window(file, Late, 4000), Is.EqualTo(reference.AsSpan((int)Late, 4000).ToArray()), "scanned through its own file handle");
        }
        finally
        {
            File.Delete(path);
        }

        // Another stream is not scanned: further on, only the cold pre-roll is left, and the tone stays some 30 dB off.
        using IAudioDecoder cold = GsmDecoders.OpenRaw(new BufferedStream(new MemoryStream(tone)));
        float[] guessed = Window(cold, Late, 4000);
        double signal = 0, error = 0;
        for (int i = 0; i < guessed.Length; i++)
        {
            signal += (double)reference[Late + i] * reference[Late + i];
            error += (double)(guessed[i] - reference[Late + i]) * (guessed[i] - reference[Late + i]);
        }
        Assert.That(10 * Math.Log10(signal / error), Is.LessThan(40));

        // Once played through, its saved states make every seek exact, backwards and forwards.
        while (cold.Read(new float[8000], 8000) > 0) { }
        Assert.That(cold.Seek(0), Is.True);
        DecodeAll(cold);
        foreach (long frame in new[] { Late, 12345L, Middle + 77, whole.TotalFrames - 4000 })
            Assert.That(Window(cold, frame, 4000), Is.EqualTo(reference.AsSpan((int)frame, 4000).ToArray()), $"frame {frame}");
    }

    // tone_8k.mov (one 33-byte frame per sample, all in one chunk) with LongTone's frames as its media data and no edit list.
    private static byte[] LongToneMov()
    {
        byte[] mov = File.ReadAllBytes(FixturePath("tone_8k.mov"));
        byte[] tone = LongTone();
        int mdat = mov.AsSpan().IndexOf("mdat"u8) - 4;
        int oldSize = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(mov.AsSpan(mdat));
        byte[] moov = mov[(mdat + oldSize)..];
        uint samples = (uint)(tone.Length / 33);
        void Set(string box, int offset, uint value) =>
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(moov.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(box)) + 4 + offset), value);
        Set("stts", 8, samples);
        Set("stsc", 12, samples);
        Set("stsz", 8, samples);
        "free"u8.CopyTo(moov.AsSpan(moov.AsSpan().IndexOf("edts"u8)));
        byte[] header = mov[..(mdat + 8)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(mdat), (uint)(8 + tone.Length));
        return [.. header, .. tone, .. moov];
    }

    [Test]
    public void Mp4_SteadyTone_FirstSeekIsExact()
    {
        byte[] file = LongToneMov();
        using IAudioDecoder whole = GsmDecoders.OpenMp4(new MemoryStream(file));
        float[] reference = DecodeAll(whole);
        const long Late = 230 * 8000L;
        Assert.That(reference, Has.Length.EqualTo(LongTone().Length / 33 * 160));
        float[] expected = reference.AsSpan((int)Late, 4000).ToArray();

        // The track's samples are scanned in the background (from memory, or through a handle of its own on a file), so the first seek is exact.
        using (IAudioDecoder scanned = GsmDecoders.OpenMp4(new MemoryStream(file)))
            Assert.That(Window(scanned, Late, 4000), Is.EqualTo(expected), "scanned in memory");
        string path = Path.Combine(Path.GetTempPath(), $"aibell-gsm-{Guid.NewGuid():N}.mov");
        File.WriteAllBytes(path, file);
        try
        {
            using IAudioDecoder local = GsmDecoders.OpenMp4(File.OpenRead(path));
            Assert.That(Window(local, Late, 4000), Is.EqualTo(expected), "scanned through its own file handle");
        }
        finally
        {
            File.Delete(path);
        }

        // Another stream is not scanned, and the cold pre-roll is off.
        using IAudioDecoder cold = GsmDecoders.OpenMp4(new BufferedStream(new MemoryStream(file)));
        Assert.That(Window(cold, Late, 4000), Is.Not.EqualTo(expected), "a cold pre-roll");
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
        decoder.Seek(1234);
        decoder.Read(buffer, 512);
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }
}
