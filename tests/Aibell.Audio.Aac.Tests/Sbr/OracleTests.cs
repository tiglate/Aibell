namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Our decoder against ffmpeg as a black box (plan §6.3). Calibration first (LC, and ffmpeg's float vs fixed decoders against each other), then
/// the S2 upsample-only HE path. Lags are asserted, not just searched: raw decoder outputs must line up at lag 0.
/// </summary>
[TestFixture]
[Category("Oracle")]
public sealed class OracleTests
{
    private static OracleHarness.Pcm DecodeOurs(string path, SbrHandling handling)
    {
        byte[] data = File.ReadAllBytes(path);
        AdtsFrameReader reader = new();
        data.CopyTo(reader.GetWriteBuffer());
        reader.Advance(data.Length);
        reader.Complete();
        AacDecoder decoder = new() { SbrHandling = handling };
        List<float> samples = [];
        int rate = 0, channels = 0;
        while (reader.TryRead(out AdtsHeader header, out _))
        {
            ReadOnlySpan<byte> frame = reader.LastFrame;
            int offset = header.HeaderLength;
            for (int block = 0; block < header.RawBlocks; block++)
            {
                decoder.DecodeBlock(frame, header, block, ref offset, out _);
                rate = decoder.OutputSampleRate;
                channels = decoder.OutputChannels;
                for (int n = 0; n < decoder.OutputFrameLength; n++)
                {
                    for (int c = 0; c < channels; c++) samples.Add(decoder.GetChannel(c)[n]);
                }
            }
        }
        return new OracleHarness.Pcm(rate, channels, [.. samples]);
    }

    private static async Task<(OracleHarness.Pcm Ours, OracleHarness.Pcm Float, OracleHarness.Pcm Fixed)> RunAsync(string path, SbrHandling handling)
    {
        Task<OracleHarness.Pcm[]> references = OracleHarness.DecodeAllAsync(path, "aac", "aac_fixed");
        OracleHarness.Pcm ours = await Task.Run(() => DecodeOurs(path, handling));
        OracleHarness.Pcm[] both = await references;
        return (ours, both[0], both[1]);
    }

    private static void Report(string name, OracleHarness.Pcm ours, OracleHarness.Pcm reference, int channel, int skip, out int lag, out double snr)
    {
        float[] a = reference.Channel(channel), b = ours.Channel(channel);
        lag = OracleHarness.Lag(a, b, 2048);
        snr = OracleHarness.SnrDb(a, b, lag, skip, b.Length - skip);
        TestContext.Out.WriteLine($"ORACLE {name} ch{channel}: rate {ours.Rate}/{reference.Rate} ch {ours.Channels}/{reference.Channels} frames {ours.Frames}/{reference.Frames} lag {lag} snr {snr:F1} dB");
    }

    [TestCase("aac/rate_24000_mono")]
    [TestCase("aac/ms_22k_stereo")]
    public async Task Calibration_LcAgainstFfmpeg(string name)
    {
        OracleHarness.RequireFfmpeg();
        (OracleHarness.Pcm ours, OracleHarness.Pcm floating, OracleHarness.Pcm fixedPoint) = await RunAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", name + ".aac"), SbrHandling.Reject);

        Report(name + " vs aac", ours, floating, 0, 0, out int lag, out double snr);
        Report(name + " aac_fixed vs aac", fixedPoint, floating, 0, 0, out int fixedLag, out double fixedSnr);
        Assert.That((ours.Rate, ours.Channels, ours.Frames), Is.EqualTo((floating.Rate, floating.Channels, floating.Frames)));
        Assert.That(lag, Is.Zero);
        Assert.That(fixedLag, Is.Zero);
        Assert.That(snr, Is.GreaterThan(120));
        Assert.That(fixedSnr, Is.GreaterThan(80));
    }

    [TestCase("implicit_24k_mono")]
    [TestCase("implicit_22k_stereo")]
    public async Task UpsampleOnly_AgainstFfmpeg(string name)
    {
        // Headerless SBR payloads: ffmpeg also produces the 2Fc upsample-only output (no HF without a header). Same rate, channels, length
        // and lag 0 (both carry the 962-sample SBR delay); the waveform is compared away from the first frame.
        OracleHarness.RequireFfmpeg();
        (OracleHarness.Pcm ours, OracleHarness.Pcm floating, _) = await RunAsync(HeSyntheticFixtures.FixturePath(name + ".aac"), SbrHandling.Decode);

        Assert.That((ours.Rate, ours.Channels, ours.Frames), Is.EqualTo((floating.Rate, floating.Channels, floating.Frames)));
        for (int c = 0; c < ours.Channels; c++)
        {
            Report(name, ours, floating, c, 2048, out int lag, out double snr);
            Assert.That(lag, Is.Zero);
            Assert.That(snr, Is.GreaterThan(120));
        }
    }
}
