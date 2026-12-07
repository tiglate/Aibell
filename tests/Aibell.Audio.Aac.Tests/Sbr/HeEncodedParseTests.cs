namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// S4 against an independent encoder (tests/fixtures/aac-he, made by generate-aac-he.sh with fdkaac): every SBR payload of every frame must
/// parse, decode and pass the range checks, and close its fill exactly (fewer than 8 bits left, Errata C2). Round trips through
/// <see cref="SbrStreamWriter"/> share the writer's reading of the syntax; these streams do not.
/// </summary>
[TestFixture]
public sealed class HeEncodedParseTests
{
    private static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", name + ".aac");

    internal static (AacDecoder Decoder, int Frames) DecodeAll(string name)
    {
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        int frames = 0;
        foreach (byte[] frame in HeStreams.Split(File.ReadAllBytes(Path(name))))
        {
            Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
            int offset = header.HeaderLength;
            Assert.That(decoder.DecodeBlock(frame, header, 0, ref offset, out _), Is.EqualTo(decoder.OutputFrameLength));
            frames++;
        }
        return (decoder, frames);
    }

    [TestCase("clicks_44k_stereo_coupled", 44100)]
    [TestCase("clicks_44k_mono", 44100)]
    [TestCase("noise_44k_stereo", 44100)]
    [TestCase("noise_44k_ps", 44100)]
    [TestCase("pan_44k_ps", 44100)]
    [TestCase("noise_44k_mono", 44100)]
    [TestCase("sweep_48k_stereo", 48000)]
    [TestCase("sweep_48k_mono", 48000)]
    [TestCase("tone_32k_mono", 32000)]
    public void EveryPayloadParses_WithExactClosure(string name, int rate)
    {
        (AacDecoder decoder, int frames) = DecodeAll(name);
        AacStatistics s = decoder.Statistics;

        Assert.That(decoder.OutputSampleRate, Is.EqualTo(rate));
        Assert.That((s.SbrDataFrames, s.SbrLooseEnds, s.SbrCrcErrors, s.SbrHistoryClears), Is.EqualTo(((long)frames, 0L, 0L, 0L)));
        foreach (SbrInvalidReason reason in Enum.GetValues<SbrInvalidReason>())
        {
            Assert.That(s.SbrInvalidFrames(reason), Is.Zero, reason.ToString());
        }
        Assert.That(s.SbrResets, Is.EqualTo(1), "fdkaac repeats one header");
        // PS1: the PS fixture's ps_data is parsed in its nested budget (Errata C2), so the exact closure above covers it too.
        Assert.That(s.PsIgnoredPayloads, Is.Zero);
        Assert.That(s.PsDataFrames, Is.EqualTo(name.EndsWith("_ps", StringComparison.Ordinal) ? frames : 0));
        // Every core channel gets HF in every frame: one for a mono core (PS included), two for a channel pair (S7).
        bool mono = !name.Contains("stereo", StringComparison.Ordinal);
        Assert.That(s.SbrHfChannelFrames, Is.EqualTo((mono ? 1 : 2) * frames));
        Assert.That((s.SbrUpsampleOnlyFrames, s.SbrElementIdentityChanges), Is.EqualTo((0L, 0L)));
        Assert.That(s.SbrCoupledFrames + s.SbrUncoupledCpeFrames, Is.EqualTo(mono ? 0 : frames));
        Assert.That((s.SbrBorderMismatches, s.SbrUncoveredHfFrames), Is.EqualTo((0L, 0L)));
    }

    [Test]
    public void TheFixturesCoverEveryGridClass_Coupling_SinusoidsAndCrossFrameDeltas()
    {
        long[] classes = new long[4];
        long coupled = 0, uncoupledPairs = 0, sinusoids = 0, crossFrame = 0;
        foreach (string name in new[] { "clicks_44k_stereo_coupled", "clicks_44k_mono", "noise_44k_stereo", "noise_44k_ps", "sweep_48k_stereo", "tone_32k_mono" })
        {
            AacStatistics s = DecodeAll(name).Decoder.Statistics;
            for (int c = 0; c < 4; c++) classes[c] += s.SbrGridClasses[c];
            coupled += s.SbrCoupledFrames;
            if (name == "noise_44k_stereo") uncoupledPairs += s.SbrDataFrames - s.SbrCoupledFrames;
            sinusoids += s.SbrSinusoidFrames;
            crossFrame += s.SbrCrossFrameDeltas;
        }

        Assert.That(classes, Has.All.GreaterThan(0), "FIXFIX/FIXVAR/VARFIX/VARVAR");
        Assert.That(new[] { coupled, uncoupledPairs, sinusoids, crossFrame }, Has.All.GreaterThan(0), "coupled, uncoupled pairs, sinusoids, cross-frame deltas");
    }
}
