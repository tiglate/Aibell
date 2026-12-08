using Aibell.Audio.Aac;

namespace Aibell.Audio.Aac.Tests;

[TestFixture]
public sealed class InspectorTests
{
    [Test]
    public void Sniff_RecognizesTheContainersAndRejectsMp3()
    {
        Assert.That(AacStreamInspector.Sniff(File.ReadAllBytes(ConformanceTests.FixturePath("ms_22k_stereo.aac"))), Is.EqualTo(AacContainer.Adts));
        Assert.That(AacStreamInspector.Sniff(File.ReadAllBytes(ConformanceTests.FixturePath("ms_22k_stereo.ts"))), Is.EqualTo(AacContainer.MpegTs));
        Assert.That(AacStreamInspector.Sniff("\0\0\0 ftypisom\0\0\0\0isomiso2"u8), Is.EqualTo(AacContainer.Mp4));
        byte[] frames = [.. Enumerable.Range(0, 20).SelectMany(_ => new byte[] { 0xff, 0xfb, 0x90, 0x64 }.Concat(new byte[413]))];
        Assert.That(AacStreamInspector.Sniff(frames), Is.EqualTo(AacContainer.Unknown));
        Assert.That(AacStreamInspector.Sniff([]), Is.EqualTo(AacContainer.Unknown));
    }

    [Test]
    public void Sniff_AcceptsAStreamThatStartsMidFrameAndAnId3Prefix()
    {
        byte[] data = File.ReadAllBytes(ConformanceTests.FixturePath("long_sweep_44k_stereo.aac"));
        Assert.That(AacStreamInspector.Sniff(data.AsSpan(77)), Is.EqualTo(AacContainer.Adts));
        byte[] tagged = [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 10, .. new byte[10], .. data];
        Assert.That(AacStreamInspector.Sniff(tagged), Is.EqualTo(AacContainer.Adts));
    }

    [Test]
    public void Inspect_ReportsAProfileAndNoSbrForLcStreams()
    {
        AacStreamInfo adts = AacStreamInspector.Inspect(File.ReadAllBytes(ConformanceTests.FixturePath("ms_22k_stereo.aac")));
        Assert.That((adts.Container, adts.ObjectType, adts.SampleRate, adts.Channels, adts.Sbr, adts.IsDecodable), Is.EqualTo((AacContainer.Adts, 2, 22050, 2, (bool?)false, true)));
        Assert.That(adts.ToString(), Does.Contain("AAC-LC"));
        AacStreamInfo ts = AacStreamInspector.Inspect(File.ReadAllBytes(ConformanceTests.FixturePath("ms_22k_stereo.ts")));
        Assert.That((ts.Container, ts.SampleRate, ts.Sbr, ts.IsDecodable), Is.EqualTo((AacContainer.MpegTs, 22050, (bool?)false, true)));
    }

    [Test]
    public void Inspect_FlagsSbrFromTheFillElementEvenWhenTheHeaderSaysLc()
    {
        byte[] stream = [.. Enumerable.Range(0, 6).SelectMany(_ => AacTestData.FillFrame(13, samplingIndex: 6))];
        AacStreamInfo info = AacStreamInspector.Inspect(stream);
        Assert.That(info.Sbr, Is.True);
        Assert.That(info.IsDecodable, Is.True, "HE-AAC is decoded by the managed decoder");
        Assert.That((info.OutputSampleRate, info.OutputChannels), Is.EqualTo((2 * info.SampleRate, info.Channels == 1 ? 2 : info.Channels)));
        Assert.That(info.ToString(), Does.Contain("SBR").And.Contain("→"));
    }

    [Test]
    public void Inspect_LabelsParametricStereoAsHeAacV2()
    {
        AacStreamInfo v2 = AacStreamInspector.Inspect(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", "pan_44k_ps.aac")));
        Assert.That((v2.Sbr, v2.Ps, v2.Channels, v2.OutputChannels, v2.IsDecodable), Is.EqualTo(((bool?)true, true, 1, 2, true)));
        Assert.That(v2.ToString(), Does.Contain("HE-AAC v2"));

        // Joined mid-stream: the first SBR header (and so the first parsable ps_data) arrives only in the sixth frame.
        List<byte[]> late = PsDecoderTests.Inject("rate_22050_mono", i => [PsDecoderTests.Payload(i == 5, [PsSynthetic.Constant(1, 2, 1, 1, 1, 2)])]);
        AacStreamInfo joined = AacStreamInspector.Inspect([.. late.SelectMany(f => f)]);
        Assert.That((joined.Sbr, joined.Ps), Is.EqualTo(((bool?)true, true)), "read on past the first four frames to the SBR header");

        AacStreamInfo v1 = AacStreamInspector.Inspect(HeStreams.Join(HeStreams.He("rate_24000_mono")));
        Assert.That((v1.Sbr, v1.Ps), Is.EqualTo(((bool?)true, false)));
        Assert.That(v1.ToString(), Does.Contain("(HE-AAC)").And.Not.Contain("v2"));
    }

    [Test]
    public void Inspect_HeStreamWithADamagedCore_IsNotDecodable()
    {
        List<byte[]> he = HeStreams.He("rate_24000_mono");
        int k = HeStreams.FirstLongSce(he, 0);
        Assume.That(k, Is.LessThan(4), "the damaged frame must be among the inspected ones");
        AacStreamInfo info = AacStreamInspector.Inspect(HeStreams.Join(he.Select((f, i) => i == k ? HeStreams.DamageMaxSfb(f) : f)));
        Assert.That(info.Sbr, Is.True);
        Assert.That(info.Problem, Is.Not.Null);
        Assert.That(info.IsDecodable, Is.False);
        Assert.That(AacStreamInspector.Inspect(HeStreams.Join(he)).IsDecodable, Is.True, "the same stream undamaged");
    }

    [Test]
    public void Inspect_ReportsOtherTransportCodecs()
    {
        List<byte[]> frames = [AacTestData.Frame(30), AacTestData.Frame(30), AacTestData.Frame(30)];
        Assert.That(AacStreamInspector.Inspect(TestMpegTs.Mux(frames, stream: 0x03)).Codec, Is.EqualTo("MP3"));
        Assert.That(AacStreamInspector.Inspect(TestMpegTs.Mux(frames, stream: 0x81)).Codec, Is.EqualTo("AC-3"));
    }

    [Test]
    public void Decoder_DecodesSbrByDefault_RejectsOrDecodesTheCoreWhenAsked()
    {
        byte[] frame = AacTestData.FillFrame(13);
        Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
        Assert.That(new AacDecoder().SbrHandling, Is.EqualTo(SbrHandling.Decode));
        Assert.That(() => new AacDecoder().Decode(header, frame.AsSpan(7)), Throws.Nothing);
        AacDecoder strict = new() { SbrHandling = SbrHandling.Reject };
        Assert.Throws<AacUnsupportedException>(() => strict.Decode(header, frame.AsSpan(7)));
        Assert.That(strict.SbrSignaled, Is.True);
        AacDecoder lenient = new() { SbrHandling = SbrHandling.CoreOnly };
        Assert.That(lenient.Decode(header, frame.AsSpan(7)), Is.EqualTo(1024));
        // A plain fill element is fine.
        byte[] plain = AacTestData.FillFrame(0);
        Assert.That(AdtsHeader.TryParse(plain, out AdtsHeader plainHeader), Is.True);
        Assert.That(new AacDecoder().Decode(plainHeader, plain.AsSpan(7)), Is.EqualTo(1024));
    }
}
