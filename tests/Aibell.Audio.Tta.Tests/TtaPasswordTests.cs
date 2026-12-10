namespace Aibell.Audio.Tta.Tests;

/// <summary>
/// Password-protected TTA streams made by <see cref="TtaTestEncoder"/>, since FFmpeg's encoder cannot make them. FFmpeg's decoder (a black box)
/// plays tta/protected_utf8.tta with its password to the same PCM; it keys non-ASCII passwords by their raw UTF-8 bytes, not the spec's Table 7.
/// </summary>
public sealed class TtaPasswordTests
{
    // The fixture's password: non-ASCII, so its UTF-8 bytes and its Table 7 key differ.
    public const string FixturePassword = "Café-π";

    private static string FixturePath(string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", "tta", name);

    /// <summary>The fixture's PCM: one second of a 440 Hz tone on the left and 660 Hz on the right, at 44.1 kHz.</summary>
    public static short[] FixtureSignal()
    {
        short[] pcm = new short[2 * 44100];
        for (int t = 0; t < 44100; t++)
        {
            pcm[2 * t] = (short)Math.Round(9000 * Math.Sin(2 * Math.PI * 440 * t / 44100));
            pcm[2 * t + 1] = (short)Math.Round(7000 * Math.Sin(2 * Math.PI * 660 * t / 44100));
        }
        return pcm;
    }

    private static short[] Signal(int frames)
    {
        Random random = new(3);
        short[] pcm = new short[2 * frames];
        for (int t = 0; t < frames; t++)
        {
            for (int c = 0; c < 2; c++)
            {
                double value = 9000 * Math.Sin(2 * Math.PI * (220 + 110 * c) * t / 44100) + 3000 * Math.Sin(2 * Math.PI * 1234 * t / 44100) + random.Next(-2000, 2000);
                pcm[2 * t + c] = (short)value;
            }
        }
        return pcm;
    }

    private static short[] Decode(TtaDecoder decoder)
    {
        float[] samples = new float[decoder.TotalFrames * decoder.Channels];
        int got = decoder.Read(samples, (int)decoder.TotalFrames);
        Assert.That(got, Is.EqualTo(decoder.TotalFrames));
        return [.. samples.Select(value => (short)(value * 32768))];
    }

    [Test]
    public void RightPassword_PlaysExactly()
    {
        short[] pcm = Signal(2 * 44100);
        byte[] file = TtaTestEncoder.Encode(pcm, 2, 44100, "s3cret-Key");
        using TtaDecoder decoder = TtaDecoder.Open(new MemoryStream(file), "s3cret-Key");
        Assert.That(decoder.Header.Format, Is.EqualTo(2));
        Assert.That(Decode(decoder), Is.EqualTo(pcm));
        Assert.That(decoder.DamagedFrames, Is.Zero);
    }

    [Test]
    public void NoPassword_AsksForOne()
    {
        byte[] file = TtaTestEncoder.Encode(Signal(4410), 2, 44100, "s3cret-Key");
        AudioPasswordException? missing = Assert.Throws<AudioPasswordException>(() => TtaDecoder.Open(new MemoryStream(file)));
        Assert.That(missing!.WrongPassword, Is.False);
    }

    [Test]
    public void WrongPasswords_AreTold()
    {
        byte[] file = TtaTestEncoder.Encode(Signal(44100), 2, 44100, "s3cret-Key");
        Random random = new(1);
        List<string> passwords = ["", "s3cret-key", "s3cret-Key ", "S3cret-Key", "password"];
        for (int i = 0; i < 300; i++) passwords.Add(new string([.. Enumerable.Range(0, random.Next(1, 14)).Select(_ => (char)random.Next(33, 127))]));
        foreach (string password in passwords)
        {
            AudioPasswordException? wrong = Assert.Throws<AudioPasswordException>(() => TtaDecoder.Open(new MemoryStream(file), password), password);
            Assert.That(wrong!.WrongPassword, Is.True);
        }
    }

    [Test]
    public void NonAsciiPassword_OpensTable7AndUtf8Keys()
    {
        short[] pcm = Signal(44100);
        byte[] table7 = TtaTestEncoder.Encode(pcm, 2, 44100, "Café-π-2026");
        byte[] utf8 = TtaTestEncoder.Encode(pcm, 2, 44100, TtaChecksums.SeedWeights("Café-π-2026"u8.ToArray()));
        foreach (byte[] file in new[] { table7, utf8 })
        {
            using TtaDecoder decoder = TtaDecoder.Open(new MemoryStream(file), "Café-π-2026");
            Assert.That(Decode(decoder), Is.EqualTo(pcm));
        }
        Assert.Throws<AudioPasswordException>(() => TtaDecoder.Open(new MemoryStream(utf8), "Cafe-π-2026"));
    }

    [Test]
    public void ProtectedFixture_PlaysWithItsPassword()
    {
        byte[] file = File.ReadAllBytes(FixturePath("protected_utf8.tta"));
        using TtaDecoder decoder = TtaDecoder.Open(new MemoryStream(file), FixturePassword);
        Assert.That(Decode(decoder), Is.EqualTo(FixtureSignal()));
        Assert.Throws<AudioPasswordException>(() => TtaDecoder.Open(new MemoryStream(file), "Cafe-pi"));
    }

    /// <summary>Writes tests/fixtures/tta/protected_utf8.tta (keyed by the password's UTF-8 bytes, as FFmpeg reads it); run by hand.</summary>
    [Test]
    [Explicit("Writes a fixture")]
    public void WriteProtectedFixture()
    {
        byte[] file = TtaTestEncoder.Encode(FixtureSignal(), 2, 44100, TtaChecksums.SeedWeights(System.Text.Encoding.UTF8.GetBytes(FixturePassword)));
        string directory = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "../../../../fixtures/tta"));
        File.WriteAllBytes(Path.Combine(directory, "protected_utf8.tta"), file);
    }
}
