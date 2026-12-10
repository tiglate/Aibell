using System.IO.Compression;
using Aibell.Audio.Aac;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// AAC LTP (ISO/IEC 14496-3 4.6.7) on the synthetic streams of <see cref="LtpSyntheticFixtures"/> (tests/fixtures/aac-ltp), compared with
/// FFmpeg's decode of the same bytes (a black-box reference; see generate-aac-ltp.sh for why not faad2's).
/// </summary>
[TestFixture]
public sealed class LtpTests
{
    private static string FixturePath(string name) => Path.Combine(LtpSyntheticFixtures.Directory, name);

    private static short[] Reference(string name)
    {
        using GZipStream gzip = new(File.OpenRead(FixturePath(name + ".pcm.gz")), CompressionMode.Decompress);
        using MemoryStream bytes = new();
        gzip.CopyTo(bytes);
        byte[] raw = bytes.ToArray();
        short[] samples = new short[raw.Length / 2];
        Buffer.BlockCopy(raw, 0, samples, 0, raw.Length);
        return samples;
    }

    private static (float[] Samples, AacStatistics Statistics) Decode(string name, bool ignore = false)
    {
        byte[] data = LtpSyntheticFixtures.Build(name);
        AdtsFrameReader reader = new();
        data.CopyTo(reader.GetWriteBuffer());
        reader.Advance(data.Length);
        reader.Complete();
        AacDecoder decoder = new() { IgnoreLongTermPrediction = ignore };
        List<float> samples = [];
        while (reader.TryRead(out AdtsHeader header, out ReadOnlySpan<byte> payload))
        {
            decoder.Decode(header, payload);
            for (int n = 0; n < AacDecoder.FrameLength; n++)
            {
                for (int c = 0; c < decoder.Channels; c++) samples.Add(decoder.GetChannel(c)[n] * 32768f);
            }
        }
        return ([.. samples], decoder.Statistics);
    }

    private static string[] Names() => LtpSyntheticFixtures.Names;

    [TestCaseSource(nameof(Names))]
    public void CommittedStream_IsWhatTheGeneratorWrites(string name)
    {
        Assert.That(File.ReadAllBytes(FixturePath(name + ".aac")), Is.EqualTo(LtpSyntheticFixtures.Build(name)));
    }

    [TestCaseSource(nameof(Names))]
    public void Decode_MatchesFfmpeg(string name)
    {
        (float[] samples, AacStatistics statistics) = Decode(name);
        short[] reference = Reference(name);

        Assert.That(statistics.LtpFrames, Is.GreaterThan(0));
        Assert.That(statistics.LtpPredictedBands, Is.GreaterThan(0));
        Assert.That(samples.Length, Is.EqualTo(reference.Length));
        // Bit-exact at 16 bits but for rare rounding ties of float arithmetic (measured: one block of one stream at 69 dB).
        Assert.That(ConformanceTests.SnrDb(samples, reference), Is.GreaterThan(80));
    }

    [TestCaseSource(nameof(Names))]
    public void IgnoringThePrediction_LosesTheMatch(string name)
    {
        (float[] samples, _) = Decode(name, ignore: true);

        Assert.That(ConformanceTests.SnrDb(samples, Reference(name)), Is.LessThan(20));
    }

    [Test]
    public void Statistics_CountTheToolsEachStreamUses()
    {
        Assert.That(Decode("ltp_tns").Statistics.TnsChannels, Is.GreaterThan(0));
        Assert.That(Decode("ltp_stereo").Statistics.MidSideBands, Is.GreaterThan(0));
        AacStatistics windows = Decode("ltp_windows").Statistics;
        Assert.That(windows.StartChannels, Is.GreaterThan(0));
        Assert.That(windows.StopChannels, Is.GreaterThan(0));
        Assert.That(windows.KaiserBesselChannels, Is.GreaterThan(0));
    }

    [Test]
    public void Mdct_IsTheSpecFormula()
    {
        // A fresh filterbank windows an only-long block with the sine window on both halves (shape 0 before and now). The spec's analysis is
        // X[k] = 2 Σ z[n] cos(2π/N (n + n0)(k + 1/2)), N = 2048, n0 = (N/2 + 1)/2, here at the decoder's spectral scale (32768 per unit).
        Filterbank bank = new(new Imdct(1024), new Imdct(128));
        Random random = new(5);
        float[] time = [.. Enumerable.Range(0, 2048).Select(_ => (float)(random.NextDouble() - 0.5))];
        float[] fast = new float[1024];
        bank.Forward(time, WindowSequence.OnlyLong, 0, fast);

        double worst = 0, peak = 0;
        for (int k = 0; k < 1024; k++)
        {
            double sum = 0;
            for (int n = 0; n < 2048; n++) sum += time[n] * Math.Sin(Math.PI * (n + 0.5) / 2048) * Math.Cos(2 * Math.PI / 2048 * (n + 512.5) * (k + 0.5));
            double expected = 2 * 32768 * sum;
            worst = Math.Max(worst, Math.Abs(expected - fast[k]));
            peak = Math.Max(peak, Math.Abs(expected));
        }
        Assert.That(worst / peak, Is.LessThan(1e-4));
    }

    [Test]
    public void Mdct_ThenTheFilterbank_GivesTheSignalBack()
    {
        // Time-domain aliasing cancellation: the MDCT of two overlapping blocks, synthesised and overlap-added, returns the middle block.
        Filterbank analysis = new(new Imdct(1024), new Imdct(128));
        Filterbank synthesis = new(new Imdct(1024), new Imdct(128));
        Random random = new(9);
        float[] signal = [.. Enumerable.Range(0, 3072).Select(_ => (float)(random.NextDouble() - 0.5))];
        float[] spectrum = new float[1024];
        float[] output = new float[1024];
        analysis.Forward(signal.AsSpan(0, 2048), WindowSequence.OnlyLong, 0, spectrum);
        synthesis.Process(spectrum, WindowSequence.OnlyLong, 0, output);
        analysis.Forward(signal.AsSpan(1024, 2048), WindowSequence.OnlyLong, 0, spectrum);
        synthesis.Process(spectrum, WindowSequence.OnlyLong, 0, output);

        for (int n = 0; n < 1024; n++) Assert.That(output[n], Is.EqualTo(signal[1024 + n]).Within(1e-4), $"sample {n}");
    }

    [Test]
    public void Mp4_DecodesLikeTheAdtsStream()
    {
        using Mp4AacDecoder decoder = Mp4AacDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath("ltp_stereo.m4a"))));
        List<float> mp4 = [];
        float[] buffer = new float[1000 * 2];
        int frames;
        while ((frames = decoder.Read(buffer, 1000)) > 0) mp4.AddRange(buffer.AsSpan(0, frames * 2).ToArray());
        (float[] adts, _) = Decode("ltp_stereo");

        Assert.That(mp4.ToArray(), Is.EqualTo(adts.Select(x => x / 32768f).ToArray()));
    }

    [Test]
    public void Mp4Seek_PrerollsTheLtpHistory()
    {
        using Mp4AacDecoder decoder = Mp4AacDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath("ltp_stereo.m4a"))));
        List<float> all = [];
        float[] buffer = new float[1024 * 2];
        int frames;
        while ((frames = decoder.Read(buffer, 1024)) > 0) all.AddRange(buffer.AsSpan(0, frames * 2).ToArray());
        float[] expected = [.. all];
        int target = 44 * 1024;

        Assert.That(decoder.Seek(target), Is.True);
        Assert.That(decoder.Read(buffer, 1024), Is.EqualTo(1024));
        double signal = 0, error = 0;
        for (int i = 0; i < buffer.Length; i++)
        {
            double want = expected[target * 2 + i];
            signal += want * want;
            error += (buffer[i] - want) * (buffer[i] - want);
        }
        // The LTP history is rebuilt from silence over the pre-roll: its error is small, not zero (AacDecoder.PrerollBlocks).
        Assert.That(10 * Math.Log10(signal / error), Is.GreaterThan(60));
    }

    [Test]
    public void Decode_AllocatesNothingOnceOpen()
    {
        using Mp4AacDecoder decoder = Mp4AacDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath("ltp_stereo.m4a"))));
        float[] buffer = new float[4096 * 2];
        decoder.Read(buffer, 4096);

        long allocated = Allocations.Least(() =>
        {
            while (decoder.Read(buffer, 4096) > 0) { }
            decoder.Seek(40 * 1024);
            decoder.Read(buffer, 4096);
            decoder.Seek(0);
        });

        Assert.That(allocated, Is.LessThan(1024));
    }

    [Test]
    public void Writer_ExplicitGenerate()
    {
        if (Environment.GetEnvironmentVariable("AIBELL_WRITE_SYNTHETIC") != "1") Assert.Ignore("Set AIBELL_WRITE_SYNTHETIC=1 to rewrite tests/fixtures/aac-ltp.");
        string target = Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "fixtures", "aac-ltp");
        Directory.CreateDirectory(target);
        foreach (string name in LtpSyntheticFixtures.Names) File.WriteAllBytes(Path.Combine(target, name + ".aac"), LtpSyntheticFixtures.Build(name));
    }
}
