namespace Aibell.Audio.Dsd.Tests;

public class DsdDecoderTests
{
    private static float[] DecodeAll(IAudioDecoder decoder)
    {
        List<float> all = [];
        float[] block = new float[decoder.Channels * 700];
        int got;
        while ((got = decoder.Read(block, 700)) > 0) all.AddRange(block.AsSpan(0, got * decoder.Channels).ToArray());
        return [.. all];
    }

    // Least-squares fit of a sine of known frequency to one channel, away from the edges: amplitude and the residual's level against it in dB.
    private static (double Amplitude, double SnrDb) Fit(float[] pcm, int channels, int channel, int rate, double frequency, int skip)
    {
        int frames = pcm.Length / channels;
        double ss = 0, sc = 0, cc = 0, xs = 0, xc = 0;
        for (int n = skip; n < frames - skip; n++)
        {
            double w = 2 * Math.PI * frequency * n / rate;
            double s = Math.Sin(w), co = Math.Cos(w), x = pcm[n * channels + channel];
            ss += s * s;
            sc += s * co;
            cc += co * co;
            xs += x * s;
            xc += x * co;
        }
        double det = ss * cc - sc * sc;
        double a = (xs * cc - xc * sc) / det, b = (xc * ss - xs * sc) / det;
        double signal = 0, noise = 0;
        for (int n = skip; n < frames - skip; n++)
        {
            double w = 2 * Math.PI * frequency * n / rate;
            double fit = a * Math.Sin(w) + b * Math.Cos(w);
            double e = pcm[n * channels + channel] - fit;
            signal += fit * fit;
            noise += e * e;
        }
        return (Math.Sqrt(a * a + b * b), 10 * Math.Log10(signal / noise));
    }

    private static readonly Func<int, double, double> TwoTones = (c, t) => c == 0 ? 0.5 * Math.Sin(2 * Math.PI * 1000 * t) : 0.25 * Math.Sin(2 * Math.PI * 3000 * t);

    [Test]
    public void Dsf_Dsd64_DecodesTheModulatedSignal()
    {
        byte[][] bits = DsdTestFiles.Modulate(DsdTestFiles.Dsd64, 2, DsdTestFiles.Dsd64 / 10, TwoTones);
        using DsfDecoder decoder = DsfDecoder.Open(new MemoryStream(DsdTestFiles.Dsf(DsdTestFiles.Dsd64, bits)));
        Assert.That((decoder.SampleRate, decoder.Channels, decoder.TotalFrames), Is.EqualTo((88200, 2, 8820L)));
        float[] pcm = DecodeAll(decoder);
        Assert.That(pcm, Has.Length.EqualTo(8820 * 2));
        (double left, double leftSnr) = Fit(pcm, 2, 0, 88200, 1000, 200);
        (double right, double rightSnr) = Fit(pcm, 2, 1, 88200, 3000, 200);
        TestContext.Out.WriteLine($"left {left:F4} at {leftSnr:F1} dB, right {right:F4} at {rightSnr:F1} dB");
        // The decimator passes the band below 0.3 × 88.2 kHz at unity gain; what remains is the modulator's shaped noise near the cut-off.
        Assert.That(left, Is.EqualTo(0.5).Within(0.005));
        Assert.That(right, Is.EqualTo(0.25).Within(0.005));
        Assert.That(leftSnr, Is.GreaterThan(40));
        Assert.That(rightSnr, Is.GreaterThan(35));
    }

    [Test]
    public void Dff_DecodesTheSameSamplesAsDsf()
    {
        byte[][] bits = DsdTestFiles.Modulate(DsdTestFiles.Dsd64, 2, 8 * 30000, TwoTones);
        using DsfDecoder dsf = DsfDecoder.Open(new MemoryStream(DsdTestFiles.Dsf(DsdTestFiles.Dsd64, bits)));
        using DsfDecoder eightBit = DsfDecoder.Open(new MemoryStream(DsdTestFiles.Dsf(DsdTestFiles.Dsd64, bits, eightBit: true, blockSize: 1000)));
        using DffDecoder dff = DffDecoder.Open(new MemoryStream(DsdTestFiles.Dff(DsdTestFiles.Dsd64, bits)));
        float[] expected = DecodeAll(dsf);
        Assert.That(DecodeAll(eightBit), Is.EqualTo(expected));
        Assert.That((dff.SampleRate, dff.Channels, dff.TotalFrames), Is.EqualTo((dsf.SampleRate, dsf.Channels, dsf.TotalFrames)));
        Assert.That(DecodeAll(dff), Is.EqualTo(expected));
    }

    [TestCase(10000)]
    [TestCase(18000)]
    [TestCase(20000)]
    public void Passband_IsFlatUpTo20kHz(double frequency)
    {
        // The low-pass cuts off at 0.3 × 88.2 kHz = 26.46 kHz; the audio band below 20 kHz passes within 0.1 dB.
        byte[][] bits = DsdTestFiles.Modulate(DsdTestFiles.Dsd64, 1, DsdTestFiles.Dsd64 / 20, (_, t) => 0.3 * Math.Sin(2 * Math.PI * frequency * t));
        using DsfDecoder decoder = DsfDecoder.Open(new MemoryStream(DsdTestFiles.Dsf(DsdTestFiles.Dsd64, bits)));
        (double amplitude, double snr) = Fit(DecodeAll(decoder), 1, 0, 88200, frequency, 200);
        TestContext.Out.WriteLine($"{frequency} Hz: {amplitude:F5} at {snr:F1} dB");
        Assert.That(amplitude, Is.EqualTo(0.3).Within(0.3 * 0.012));
    }

    [TestCase(2, 176400)]
    [TestCase(4, 352800)]
    public void HigherRates_GiveProportionallyHigherPcmRates(int multiple, int expected)
    {
        int rate = DsdTestFiles.Dsd64 * multiple;
        byte[][] bits = DsdTestFiles.Modulate(rate, 1, rate / 20, (_, t) => 0.4 * Math.Sin(2 * Math.PI * 5000 * t));
        using DsfDecoder decoder = DsfDecoder.Open(new MemoryStream(DsdTestFiles.Dsf(rate, bits)));
        Assert.That(decoder.SampleRate, Is.EqualTo(expected));
        (double amplitude, double snr) = Fit(DecodeAll(decoder), 1, 0, expected, 5000, 300);
        Assert.That(amplitude, Is.EqualTo(0.4).Within(0.004));
        Assert.That(snr, Is.GreaterThan(40));
    }

    [Test]
    public void Seeking_GivesTheSamplesOfAPlainDecode()
    {
        byte[][] bits = DsdTestFiles.Modulate(DsdTestFiles.Dsd64, 2, 8 * 40000, TwoTones);
        byte[] file = DsdTestFiles.Dsf(DsdTestFiles.Dsd64, bits);
        using DsfDecoder decoder = DsfDecoder.Open(new MemoryStream(file));
        float[] all = DecodeAll(decoder);
        foreach (long target in new long[] { 0, 1, 37, 1000, 4095, 9999 })
        {
            Assert.That(decoder.Seek(target), Is.True);
            float[] block = new float[2 * 300];
            int got = decoder.Read(block, 300);
            int expected = (int)Math.Min(300, decoder.TotalFrames - target);
            Assert.That(got, Is.EqualTo(expected));
            Assert.That(block.AsSpan(0, got * 2).ToArray(), Is.EqualTo(all.AsSpan((int)target * 2, got * 2).ToArray()), $"target {target}");
        }
        Assert.That(decoder.Seek(decoder.TotalFrames + 5), Is.True);
        Assert.That(decoder.Read(new float[20], 10), Is.Zero);
    }

    [Test]
    public void SilencePattern_DecodesToSilence()
    {
        byte[][] bits = [Enumerable.Repeat(DsdDecoder.Silence, 20000).ToArray()];
        using DffDecoder decoder = DffDecoder.Open(new MemoryStream(DsdTestFiles.Dff(DsdTestFiles.Dsd64, bits, ["C   "])));
        Assert.That(DecodeAll(decoder), Has.All.InRange(-1e-5f, 1e-5f));
    }

    [Test]
    public void Dff_PutsChannelsInWaveOrder()
    {
        // File order: centre, right, left; WAVE order: left, right, centre.
        byte[][] bits = DsdTestFiles.Modulate(DsdTestFiles.Dsd64, 3, 8 * 20000, (c, t) => 0.3 * Math.Sin(2 * Math.PI * (c + 1) * 1000 * t));
        using DffDecoder decoder = DffDecoder.Open(new MemoryStream(DsdTestFiles.Dff(DsdTestFiles.Dsd64, bits, ["C   ", "MRGT", "MLFT"])));
        float[] pcm = DecodeAll(decoder);
        Assert.That(Fit(pcm, 3, 0, 88200, 3000, 200).Amplitude, Is.EqualTo(0.3).Within(0.005), "left is the file's third channel");
        Assert.That(Fit(pcm, 3, 1, 88200, 2000, 200).Amplitude, Is.EqualTo(0.3).Within(0.005), "right");
        Assert.That(Fit(pcm, 3, 2, 88200, 1000, 200).Amplitude, Is.EqualTo(0.3).Within(0.005), "centre");
    }

    [Test]
    public void Dst_IsRefused()
    {
        byte[][] bits = [new byte[1000]];
        Assert.That(() => DffDecoder.Open(new MemoryStream(DsdTestFiles.Dff(DsdTestFiles.Dsd64, bits, ["C   "], "DST "))), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void Sniff_RecognisesBothFormats()
    {
        byte[][] bits = [new byte[100]];
        Assert.That(DsfDecoder.Sniff(DsdTestFiles.Dsf(DsdTestFiles.Dsd64, bits)), Is.True);
        Assert.That(DffDecoder.Sniff(DsdTestFiles.Dff(DsdTestFiles.Dsd64, bits)), Is.True);
        Assert.That(DsfDecoder.Sniff(DsdTestFiles.Dff(DsdTestFiles.Dsd64, bits)), Is.False);
        Assert.That(AudioSniffer.Detect(DsdTestFiles.Dsf(DsdTestFiles.Dsd64, bits)), Is.EqualTo(AudioContainer.Dsf));
        Assert.That(AudioSniffer.Detect(DsdTestFiles.Dff(DsdTestFiles.Dsd64, bits)), Is.EqualTo(AudioContainer.Dff));
    }

    [Test]
    public void TruncatedDsf_PlaysItsWholeBlocks()
    {
        byte[][] bits = DsdTestFiles.Modulate(DsdTestFiles.Dsd64, 2, 8 * 4096 * 3, TwoTones);
        byte[] file = DsdTestFiles.Dsf(DsdTestFiles.Dsd64, bits);
        byte[] cut = file[..(file.Length - 4096 - 100)];
        using DsfDecoder decoder = DsfDecoder.Open(new MemoryStream(cut));
        Assert.That(decoder.TotalFrames, Is.EqualTo(2 * 4096 * 8 / 32));
        Assert.That(DecodeAll(decoder), Has.Length.EqualTo(2 * decoder.TotalFrames));
    }
}
