using System.IO.Compression;
using Aibell.Audio.Aac;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// AAC Main prediction (ISO/IEC 13818-7 clause 13) on files made by FFmpeg's encoder (see tests/fixtures/generate-aac-main.sh), compared with
/// FFmpeg's decode, or faad2's where intensity stereo meets prediction (FFmpeg orders those tools differently from the spec there). The
/// references are development-time oracles only; the fixtures are synthetic signals generated for this repository.
/// </summary>
[TestFixture]
public sealed class MainPredictionTests
{
    private const int SampleRate = 44100;

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-main", name);

    private static (float[] Samples, int Channels, AacDecoder Decoder) Decode(string name, bool ignorePrediction = false)
    {
        byte[] data = File.ReadAllBytes(FixturePath(name + ".aac"));
        AdtsFrameReader reader = new();
        AacDecoder decoder = new() { IgnorePrediction = ignorePrediction };
        List<float> samples = [];
        int fed = 0;
        while (true)
        {
            if (fed < data.Length)
            {
                Span<byte> room = reader.GetWriteBuffer();
                int take = Math.Min(room.Length, data.Length - fed);
                data.AsSpan(fed, take).CopyTo(room);
                reader.Advance(take);
                fed += take;
                if (fed == data.Length) reader.Complete();
            }
            if (!reader.TryRead(out AdtsHeader header, out ReadOnlySpan<byte> payload))
            {
                if (fed == data.Length) break;
                continue;
            }
            decoder.Decode(header, payload);
            for (int n = 0; n < AacDecoder.FrameLength; n++)
            {
                for (int c = 0; c < decoder.Channels; c++) samples.Add(decoder.GetChannel(c)[n] * 32768f);
            }
        }
        return ([.. samples], decoder.Channels, decoder);
    }

    private static short[] Reference(string file)
    {
        using GZipStream gzip = new(File.OpenRead(FixturePath(file)), CompressionMode.Decompress);
        using MemoryStream bytes = new();
        gzip.CopyTo(bytes);
        byte[] raw = bytes.ToArray();
        short[] samples = new short[raw.Length / 2];
        Buffer.BlockCopy(raw, 0, samples, 0, raw.Length);
        return samples;
    }

    // Our decode against a reference, both aligned at the same sample; faad2 drops the first (silent) frame that FFmpeg and we output.
    private static double Snr(float[] ours, int channels, string name, int from = 0, int to = int.MaxValue)
    {
        bool faad = File.Exists(FixturePath(name + ".faad.pcm.gz"));
        short[] reference = Reference(name + (faad ? ".faad.pcm.gz" : ".pcm.gz"));
        int skip = faad ? AacDecoder.FrameLength * channels : 0;
        int end = Math.Min(Math.Min(to, reference.Length), ours.Length - skip);
        return ConformanceTests.SnrDb(ours[(skip + from)..(skip + end)], reference[from..end]);
    }

    [TestCase("main_ms")]
    [TestCase("main_mono")]
    [TestCase("main_stereo")]
    public void Decode_MatchesTheReference_AndTheErrorDoesNotGrow(string name)
    {
        (float[] samples, int channels, AacDecoder decoder) = Decode(name);
        int second = SampleRate * channels;

        Assert.That(decoder.Statistics.MainPredictedBands, Is.GreaterThan(0), "the stream uses prediction");
        Assert.That(Snr(samples, channels, name), Is.GreaterThan(70), "whole file");
        // Predictor state carries from frame to frame: a drift in its arithmetic would show as a worse match late in the file.
        Assert.That(Snr(samples, channels, name, 2 * second, 3 * second), Is.GreaterThan(70), "last second");
    }

    [Test]
    public void IgnoringPrediction_LosesTheMatch()
    {
        (float[] samples, int channels, _) = Decode("main_ms", ignorePrediction: true);

        Assert.That(Snr(samples, channels, "main_ms"), Is.LessThan(40), "the fixture relies on prediction, so the comparison above checks it");
    }

    [Test]
    public void IntensityStereoAndPrediction_FollowTheSpecOrder()
    {
        (_, _, AacDecoder decoder) = Decode("main_stereo");

        // Intensity bands of the right channel use the left channel's predicted values and update the right predictors (13818-7 12.2.4).
        // With FFmpeg's order (right predictors before intensity) this file matches faad2's decode only to about 49 dB; ours matches to 100.
        Assert.That(decoder.Statistics.IntensityBands, Is.GreaterThan(0));
        Assert.That(decoder.Statistics.MainPredictedBands, Is.GreaterThan(0));
    }

    [Test]
    public void AllToolsTogether_DecodeAndAreCounted()
    {
        (_, _, AacDecoder decoder) = Decode("main_pns");
        AacStatistics s = decoder.Statistics;

        Assert.That(s.MainPredictionFrames, Is.GreaterThan(0));
        Assert.That(s.MainPredictedBands, Is.GreaterThan(0));
        Assert.That(s.MainPredictorGroupResets, Is.GreaterThan(0));
        Assert.That(s.IntensityBands, Is.GreaterThan(0));
        Assert.That(s.NoiseBands, Is.GreaterThan(0));
        Assert.That(s.ShortChannels, Is.GreaterThan(0));
        Assert.That(s.MidSideBands, Is.GreaterThan(0));
    }

    [Test]
    public void PrerollBlocks_CoversAacMainPredictors()
    {
        (_, _, AacDecoder main) = Decode("main_ms");
        (_, _, AacDecoder lc) = ConformanceTestsDecoder("long_noise_48k_stereo");

        Assert.That(main.PrerollBlocks, Is.EqualTo(AacDecoder.MainPredictionPreroll));
        Assert.That(lc.PrerollBlocks, Is.EqualTo(1));
    }

    private static (float[], int, AacDecoder) ConformanceTestsDecoder(string name)
    {
        AacDecoder? captured = null;
        ConformanceTests.Decode(name, d => captured = d);
        return ([], 0, captured!);
    }

    private static Mp4AacDecoder OpenMp4(string name) => Mp4AacDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath(name + ".m4a"))));

    private static float[] ReadAll(Mp4AacDecoder decoder)
    {
        List<float> samples = [];
        float[] buffer = new float[1000 * decoder.Channels];
        int frames;
        while ((frames = decoder.Read(buffer, 1000)) > 0) samples.AddRange(buffer.AsSpan(0, frames * decoder.Channels).ToArray());
        return [.. samples];
    }

    [Test]
    public void Mp4_DecodesLikeTheAdtsStream()
    {
        using Mp4AacDecoder decoder = OpenMp4("main_ms");
        float[] mp4 = ReadAll(decoder);
        (float[] adts, int channels, _) = Decode("main_ms");
        // Remuxed from the ADTS file, the MP4 has no edit list, so both start at the same sample.

        Assert.That(decoder.Channels, Is.EqualTo(2));
        Assert.That(mp4, Is.EqualTo(adts.Select(x => x / 32768f).ToArray()));
    }

    [TestCase(30_000, true)]
    [TestCase(110_000, false)]
    public void Mp4Seek_LandsOnThePlayedSamples_ExactlyWithinThePreroll(int target, bool exact)
    {
        using Mp4AacDecoder decoder = OpenMp4("main_ms");
        float[] expected = ReadAll(decoder);
        float[] buffer = new float[2048 * 2];

        Assert.That(decoder.Seek(target), Is.True);
        Assert.That(decoder.Read(buffer, 2048), Is.EqualTo(2048));
        float[] wanted = expected[(target * 2)..((target + 2048) * 2)];
        if (exact)
        {
            Assert.That(buffer.SequenceEqual(wanted), Is.True, "the pre-roll reaches back to the first packet");
            return;
        }
        double signal = 0, error = 0;
        for (int i = 0; i < buffer.Length; i++)
        {
            signal += (double)wanted[i] * wanted[i];
            error += (double)(buffer[i] - wanted[i]) * (buffer[i] - wanted[i]);
        }
        // Past the pre-roll the predictors start from scratch and catch up as the encoder resets their groups (AacDecoder.PrerollBlocks).
        Assert.That(10 * Math.Log10(signal / error), Is.GreaterThan(60));
    }

    [Test]
    public void Decode_AllocatesNothingOnceOpen()
    {
        using Mp4AacDecoder decoder = OpenMp4("main_pns");
        float[] buffer = new float[4096 * 2];
        decoder.Read(buffer, 4096);

        long allocated = Allocations.Least(() =>
        {
            while (decoder.Read(buffer, 4096) > 0) { }
            decoder.Seek(100_000);
            decoder.Read(buffer, 4096);
            decoder.Seek(0);
        });

        Assert.That(allocated, Is.LessThan(1024));
    }
}
