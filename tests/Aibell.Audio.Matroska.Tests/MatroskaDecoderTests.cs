using Aibell.Audio.Opus;
using Aibell.Audio.Vorbis;

namespace Aibell.Audio.Matroska.Tests;

/// <summary>
/// FFmpeg remuxes of Ogg fixtures (tests/fixtures/generate-xiph-containers.sh) carry the same packets as the Ogg files, so they must decode exactly
/// like the Ogg decoders; the shapes FFmpeg does not write are made by <see cref="MatroskaBuilder"/> from the same frames.
/// </summary>
public class MatroskaDecoderTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static float[] DecodeAll(IAudioDecoder decoder, int block = 1000)
    {
        List<float> samples = [];
        float[] buffer = new float[block * decoder.Channels];
        int frames;
        while ((frames = decoder.Read(buffer, block)) > 0) samples.AddRange(buffer.AsSpan(0, frames * decoder.Channels).ToArray());
        return [.. samples];
    }

    private static IAudioDecoder OpenOgg(string name) =>
        name.EndsWith(".opus", StringComparison.Ordinal) ? OggOpusDecoder.Open(File.OpenRead(Fixture(name))) : VorbisDecoder.Open(File.OpenRead(Fixture(name)));

    private static double SnrDb(ReadOnlySpan<float> actual, ReadOnlySpan<float> expected)
    {
        double signal = 0, noise = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            signal += (double)expected[i] * expected[i];
            double d = actual[i] - expected[i];
            noise += d * d;
        }
        return noise == 0 ? 200 : 10 * Math.Log10(signal / noise);
    }

    [TestCase("xiph-containers/opus_stereo.webm", "opus/hybrid_stereo_swb.opus")]
    [TestCase("xiph-containers/opus_stereo.mka", "opus/hybrid_stereo_swb.opus")]
    [TestCase("xiph-containers/opus_6ch.mka", "opus-surround/surround_6ch.opus")]
    [TestCase("xiph-containers/opus_long.webm", "opus/long_48k.opus")]
    [TestCase("xiph-containers/vorbis_stereo.webm", "vorbis/stereo_44k_q3.ogg")]
    [TestCase("xiph-containers/vorbis_stereo.mka", "vorbis/stereo_44k_q3.ogg")]
    [TestCase("xiph-containers/vorbis_6ch.mka", "vorbis/surround_48k_q4.ogg")]
    public void Decode_MatchesTheOggFileExactly(string matroska, string ogg)
    {
        using IAudioDecoder reference = OpenOgg(ogg);
        float[] expected = DecodeAll(reference);
        using IAudioDecoder decoder = MatroskaDecoder.Open(File.OpenRead(Fixture(matroska)));

        Assert.That((decoder.SampleRate, decoder.Channels, decoder.TotalFrames), Is.EqualTo((reference.SampleRate, reference.Channels, reference.TotalFrames)));
        Assert.That(DecodeAll(decoder, 777), Is.EqualTo(expected));
    }

    [TestCase("xiph-containers/vorbis_stereo.webm")]
    [TestCase("xiph-containers/vorbis_6ch.mka")]
    public void Seek_Vorbis_IsExact(string name)
    {
        using IAudioDecoder whole = MatroskaDecoder.Open(File.OpenRead(Fixture(name)));
        float[] expected = DecodeAll(whole);
        using IAudioDecoder decoder = MatroskaDecoder.Open(File.OpenRead(Fixture(name)));
        int channels = decoder.Channels;
        float[] buffer = new float[700 * channels];
        foreach (long target in new long[] { 0, 1, 127, 128, 1000, 5000, 12000, whole.TotalFrames - 700, whole.TotalFrames - 1, 3 })
        {
            Assert.That(decoder.Seek(target), Is.True);
            int read = decoder.Read(buffer, 700);
            Assert.That(read, Is.EqualTo((int)Math.Min(700, whole.TotalFrames - target)));
            Assert.That(buffer.AsSpan(0, read * channels).ToArray(), Is.EqualTo(expected.AsSpan((int)target * channels, read * channels).ToArray()), $"seek to {target}");
        }
        Assert.That(decoder.Seek(whole.TotalFrames), Is.True);
        Assert.That(decoder.Read(buffer, 700), Is.Zero);
        Assert.That(decoder.Seek(whole.TotalFrames + 1), Is.False);
    }

    [Test]
    public void Seek_Opus_LandsCloseToPlayingThrough()
    {
        using IAudioDecoder whole = MatroskaDecoder.Open(File.OpenRead(Fixture("xiph-containers/opus_long.webm")));
        float[] all = DecodeAll(whole);
        using IAudioDecoder decoder = MatroskaDecoder.Open(File.OpenRead(Fixture("xiph-containers/opus_long.webm")));
        Random random = new(4);
        float[] block = new float[2 * 700];
        foreach (long target in new long[] { 0, 1, 959, 960, 300_000, whole.TotalFrames - 1 }.Concat(Enumerable.Range(0, 15).Select(_ => (long)random.Next((int)whole.TotalFrames))))
        {
            Assert.That(decoder.Seek(target), Is.True);
            int got = decoder.Read(block, 700);
            Assert.That(got, Is.EqualTo((int)Math.Min(700, whole.TotalFrames - target)));
            Assert.That(SnrDb(block.AsSpan(0, got * 2), all.AsSpan((int)target * 2, got * 2)), Is.GreaterThan(35), $"seek to {target}");
        }
    }

    // The frames and private data of an FFmpeg-made file, to rewrap.
    private static (MatroskaTrack Track, List<byte[]> Frames) Frames(string name)
    {
        byte[] file = File.ReadAllBytes(Fixture(name));
        MatroskaTrack track = MatroskaTrack.Read(new MemoryStream(file));
        List<byte[]> frames = [.. track.Offsets.Select((offset, i) => file.AsSpan((int)offset, track.Sizes[i]).ToArray())];
        return (track, frames);
    }

    private static float[] DecodeBytes(byte[] file) => DecodeAll(MatroskaDecoder.Open(new MemoryStream(file)));

    [TestCase(Lacing.Xiph, false, false)]
    [TestCase(Lacing.Ebml, false, false)]
    [TestCase(Lacing.Fixed, false, false)]
    [TestCase(Lacing.None, true, false)]
    [TestCase(Lacing.None, false, true)]
    [TestCase(Lacing.Xiph, true, true)]
    public void Rewrapped_DecodesLikeTheOriginal(Lacing lacing, bool blockGroups, bool unknownSizes)
    {
        foreach (string name in new[] { "xiph-containers/opus_stereo.webm", "xiph-containers/vorbis_stereo.webm" })
        {
            (MatroskaTrack track, List<byte[]> frames) = Frames(name);
            float[] expected = DecodeAll(MatroskaDecoder.Open(File.OpenRead(Fixture(name))));
            byte[] file = new MatroskaBuilder
            {
                CodecId = track.CodecId,
                CodecPrivate = track.Private,
                Frames = frames,
                CodecDelay = track.CodecDelayNanoseconds,
                EndPadding = track.EndPaddingNanoseconds,
                Lacing = lacing,
                BlockGroups = blockGroups,
                UnknownSizes = unknownSizes
            }.Build();
            Assert.That(DecodeBytes(file), Is.EqualTo(expected), name);
        }
    }

    [Test]
    public void Rewrapped_FixedLacing_ReallyLacesFrames()
    {
        // The CELT stream has frames of equal size, so the fixed-size lace test above is not only single frames.
        (MatroskaTrack _, List<byte[]> frames) = Frames("xiph-containers/opus_long.webm");
        Assert.That(frames.Zip(frames.Skip(1)).Count(p => p.First.Length == p.Second.Length), Is.GreaterThan(10));
        (MatroskaTrack track, List<byte[]> all) = Frames("xiph-containers/opus_long.webm");
        byte[] file = new MatroskaBuilder { CodecId = track.CodecId, CodecPrivate = track.Private, Frames = all, EndPadding = track.EndPaddingNanoseconds, Lacing = Lacing.Fixed }.Build();
        Assert.That(DecodeBytes(file), Is.EqualTo(DecodeAll(MatroskaDecoder.Open(File.OpenRead(Fixture("xiph-containers/opus_long.webm"))))));
    }

    [Test]
    public void HeaderStripping_PutsTheStrippedBytesBack()
    {
        (MatroskaTrack track, List<byte[]> frames) = Frames("xiph-containers/opus_long.webm");
        byte toc = frames[0][0];
        Assume.That(frames.All(f => f[0] == toc), "every frame of this stream has the same TOC byte");
        byte[] file = new MatroskaBuilder
        {
            CodecId = track.CodecId,
            CodecPrivate = track.Private,
            Frames = frames,
            EndPadding = track.EndPaddingNanoseconds,
            StrippedPrefix = [toc]
        }.Build();
        Assert.That(DecodeBytes(file), Is.EqualTo(DecodeAll(MatroskaDecoder.Open(File.OpenRead(Fixture("xiph-containers/opus_long.webm"))))));
    }

    [Test]
    public void EncryptedTrack_IsRefused()
    {
        (MatroskaTrack track, List<byte[]> frames) = Frames("xiph-containers/opus_stereo.webm");
        byte[] file = new MatroskaBuilder { CodecId = track.CodecId, CodecPrivate = track.Private, Frames = frames, Encrypted = true }.Build();
        Assert.Throws<NotSupportedException>(() => MatroskaDecoder.Open(new MemoryStream(file)));
    }

    [Test]
    public void OtherCodecsAndOtherFiles_AreRefused()
    {
        (MatroskaTrack track, List<byte[]> frames) = Frames("xiph-containers/opus_stereo.webm");
        byte[] flac = new MatroskaBuilder { CodecId = "A_FLAC", CodecPrivate = track.Private, Frames = frames }.Build();
        Assert.Throws<NotSupportedException>(() => MatroskaDecoder.Open(new MemoryStream(flac)));
        Assert.Throws<NotSupportedException>(() => MatroskaDecoder.Open(File.OpenRead(Fixture("opus/long_48k.opus"))));
        Assert.That(MatroskaDecoder.Sniff(File.ReadAllBytes(Fixture("xiph-containers/opus_stereo.mka"))), Is.True);
        Assert.That(MatroskaDecoder.Sniff(File.ReadAllBytes(Fixture("opus/long_48k.opus"))), Is.False);
    }

    [Test]
    public void CutOffFile_PlaysTheFramesThatArrived()
    {
        byte[] file = File.ReadAllBytes(Fixture("xiph-containers/vorbis_stereo.webm"));
        float[] whole = DecodeBytes(file);
        using IAudioDecoder cut = MatroskaDecoder.Open(new MemoryStream(file, 0, file.Length * 2 / 3));
        float[] samples = DecodeAll(cut);
        Assert.That(samples.Length, Is.GreaterThan(0).And.LessThan(whole.Length));
        Assert.That(samples, Is.EqualTo(whole.AsSpan(0, samples.Length).ToArray()));
    }
}
