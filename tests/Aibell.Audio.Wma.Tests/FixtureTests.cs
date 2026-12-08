using System.IO.Compression;

namespace Aibell.Audio.Wma.Tests;

/// <summary>
/// FFmpeg-encoded (and two crafted) WMA 1 and WMA 2 files against FFmpeg's own decode (tests/fixtures/generate-wma.sh). The managed decoder works in floats and the
/// reference is 16-bit, so every sample must be within a little over one rounding step.
/// </summary>
public class FixtureTests
{
    private const float Tolerance = 1.5f / 32768;

    private static readonly string[] Names =
    [
        "v2_stereo_44k_128", "v2_stereo_44k_32_noise", "v1_stereo_44k_64", "v2_mono_22k_32", "v1_mono_32k_48_noise", "v2_mono_16k_24_noise",
        // Crafted (CraftedStreams.Fixtures): v1 without noise mode with a stepped envelope (D-v1-pointer), and variable blocks without the
        // reservoir, whose block lengths are sent only at the stream start (D-block-carry).
        "crafted_v1_mono_44k_diff", "crafted_v2_stereo_44k_var"
    ];

    private static WmaDecoder Open(string name) => WmaDecoder.Open(File.OpenRead(SpecVectorTests.FixturePath("wma", name + ".wma")));

    private static float[] Reference(string name)
    {
        using GZipStream gzip = new(File.OpenRead(SpecVectorTests.FixturePath("wma", name + ".s16.gz")), CompressionMode.Decompress);
        using MemoryStream bytes = new();
        gzip.CopyTo(bytes);
        byte[] raw = bytes.ToArray();
        float[] samples = new float[raw.Length / 2];
        for (int i = 0; i < samples.Length; i++) samples[i] = (short)(raw[2 * i] | raw[2 * i + 1] << 8) / 32768f;
        return samples;
    }

    private static void AssertClose(ReadOnlySpan<float> decoded, ReadOnlySpan<float> reference, string what)
    {
        for (int i = 0; i < decoded.Length; i++)
        {
            float expected = reference[i];
            float actual = Math.Clamp(decoded[i], -1f, 32767f / 32768);
            if (Math.Abs(actual - expected) > Tolerance) Assert.Fail($"{what}: sample {i} is {actual * 32768:F2} instead of {expected * 32768:F0}");
        }
    }

    [TestCaseSource(nameof(Names))]
    public void MatchesTheReferenceDecode(string name)
    {
        using WmaDecoder decoder = Open(name);
        float[] decoded = SpecVectorTests.DecodeAll(decoder, 777);
        float[] reference = Reference(name);
        Assert.That(decoded, Has.Length.EqualTo(reference.Length));
        AssertClose(decoded, reference, name);
    }

    [Test]
    public void ReportsTheStreamParameters()
    {
        using WmaDecoder stereo = Open("v2_stereo_44k_128");
        Assert.Multiple(() =>
        {
            Assert.That(stereo.SampleRate, Is.EqualTo(44100));
            Assert.That(stereo.Channels, Is.EqualTo(2));
            Assert.That(stereo.Format.Tag, Is.EqualTo(WmaFormat.TagStandardV2));
            Assert.That(stereo.TotalFrames, Is.InRange(44100 / 2 - 2048, 44100 / 2 + 2048));
        });
        using WmaDecoder mono = Open("v1_mono_32k_48_noise");
        Assert.Multiple(() =>
        {
            Assert.That(mono.SampleRate, Is.EqualTo(32000));
            Assert.That(mono.Channels, Is.EqualTo(1));
            Assert.That(mono.Format.Tag, Is.EqualTo(WmaFormat.TagStandardV1));
        });
    }

    [TestCase("v2_stereo_44k_128")]
    [TestCase("v1_stereo_44k_64")]
    [TestCase("v2_mono_22k_32")]
    [TestCase("crafted_v2_stereo_44k_var")]
    public void SeeksExactly(string name)
    {
        float[] reference = Reference(name);
        using WmaDecoder decoder = Open(name);
        int channels = decoder.Channels;
        float[] block = new float[3000 * channels];
        long length = reference.Length / channels;
        foreach (double fraction in new[] { 0.55, 0, 0.2, 0.9, 0.03, 0.4 })
        {
            long target = (long)(length * fraction);
            Assert.That(decoder.Seek(target), Is.True);
            int got = decoder.Read(block, 3000);
            int expected = (int)Math.Min(3000, reference.Length / channels - target);
            Assert.That(got, Is.EqualTo(expected), $"frames after seeking to {target}");
            AssertClose(block.AsSpan(0, got * channels), reference.AsSpan((int)target * channels), $"{name} after seeking to {target}");
        }
    }

    [Test]
    public void SeekingPastTheEndEndsTheStream()
    {
        using WmaDecoder decoder = Open("v2_mono_22k_32");
        Assert.That(decoder.Seek(10_000_000), Is.True);
        Assert.That(decoder.Read(new float[100], 100), Is.Zero);
        Assert.That(decoder.Seek(100), Is.True);
        Assert.That(decoder.Read(new float[100], 100), Is.EqualTo(100));
    }

    [Test]
    public void SniffsAsf()
    {
        byte[] head = File.ReadAllBytes(SpecVectorTests.FixturePath("wma", "v2_mono_22k_32.wma"))[..AudioSniffer.HeadLength];
        Assert.Multiple(() =>
        {
            Assert.That(WmaDecoder.Sniff(head), Is.True);
            Assert.That(AudioSniffer.Detect(head), Is.EqualTo(AudioContainer.Asf));
            Assert.That(WmaDecoder.Sniff("RIFF\0\0\0\0WAVE"u8), Is.False);
        });
    }
}
