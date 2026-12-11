namespace Aibell.Audio.Matroska.Tests;

/// <summary>
/// GSM 06.10 in Matroska (A_MS/ACM, 65-byte blocks) seeks from decoder states that a background scan of the track saves ahead of playback, so a
/// first seek far into a steady tone, which a cold pre-roll never plays right, is exact.
/// </summary>
public class MatroskaGsmSeekTests
{
    private const long Late = 230 * 8000L;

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

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    // Four minutes of a pure tone: sine_8k.gsm's first second, then its steady last two seconds over and over, as 65-byte blocks of two frames
    // each, with gsm_mono.mka's WAVEFORMATEX.
    private static byte[] LongTone()
    {
        byte[] sine = File.ReadAllBytes(Fixture("gsm/sine_8k.gsm"));
        byte[] steady = sine.AsSpan(50 * 33, 100 * 33).ToArray();
        byte[] blocks = Microsoft([.. sine.AsSpan(0, 50 * 33), .. Enumerable.Repeat(steady, 120).SelectMany(f => f)]);
        byte[] format;
        using (FileStream stream = File.OpenRead(Fixture("matroska-codecs/gsm_mono.mka"))) format = MatroskaTrack.Read(stream).Private;
        List<byte[]> frames = [.. Enumerable.Range(0, blocks.Length / 65).Select(i => blocks.AsSpan(i * 65, 65).ToArray())];
        return new MatroskaBuilder { CodecId = "A_MS/ACM", CodecPrivate = format, Frames = frames, DocType = "matroska" }.Build();
    }

    private static float[] Window(IAudioDecoder decoder, long frame)
    {
        float[] buffer = new float[4000];
        Assert.That(decoder.Seek(frame), Is.True);
        Assert.That(decoder.Read(buffer, buffer.Length), Is.EqualTo(buffer.Length));
        return buffer;
    }

    [Test]
    public void SteadyTone_FirstSeek_IsExact()
    {
        byte[] file = LongTone();
        float[] reference;
        using (IAudioDecoder whole = MatroskaDecoder.Open(new MemoryStream(file)))
        {
            reference = new float[whole.TotalFrames];
            Assert.That(whole.Read(reference, reference.Length), Is.EqualTo(reference.Length));
        }
        float[] expected = reference.AsSpan((int)Late, 4000).ToArray();

        using (IAudioDecoder scanned = MatroskaDecoder.Open(new MemoryStream(file)))
            Assert.That(Window(scanned, Late), Is.EqualTo(expected), "scanned in memory");
        string path = Path.Combine(Path.GetTempPath(), $"aibell-gsm-{Guid.NewGuid():N}.mka");
        File.WriteAllBytes(path, file);
        try
        {
            using IAudioDecoder local = MatroskaDecoder.Open(File.OpenRead(path));
            Assert.That(Window(local, Late), Is.EqualTo(expected), "scanned through its own file handle");
        }
        finally
        {
            File.Delete(path);
        }

        // A stream that is neither a file nor in memory is not scanned, and the cold pre-roll is off.
        using IAudioDecoder cold = MatroskaDecoder.Open(new BufferedStream(new MemoryStream(file)));
        Assert.That(Window(cold, Late), Is.Not.EqualTo(expected), "a cold pre-roll");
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
}
