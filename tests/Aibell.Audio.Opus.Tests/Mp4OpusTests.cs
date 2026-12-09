using Aibell.Audio.Opus;

namespace Aibell.Audio.Opus.Tests;

/// <summary>Opus in MP4: FFmpeg remuxes of Ogg Opus fixtures (tests/fixtures/generate-xiph-containers.sh) must decode exactly like the Ogg files.</summary>
public class Mp4OpusTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    internal static float[] DecodeAll(IAudioDecoder decoder, int block = 1000)
    {
        List<float> samples = [];
        float[] buffer = new float[block * decoder.Channels];
        int frames;
        while ((frames = decoder.Read(buffer, block)) > 0) samples.AddRange(buffer.AsSpan(0, frames * decoder.Channels).ToArray());
        return [.. samples];
    }

    [TestCase("xiph-containers/opus_stereo.mp4", "opus/hybrid_stereo_swb.opus")]
    [TestCase("xiph-containers/opus_mono.mp4", "opus/silk_mono_nb.opus")]
    [TestCase("xiph-containers/opus_6ch.mp4", "opus-surround/surround_6ch.opus")]
    [TestCase("xiph-containers/opus_long.mp4", "opus/long_48k.opus")]
    [TestCase("xiph-containers/opus_long_frag.mp4", "opus/long_48k.opus")]
    [TestCase("xiph-containers/opus_6ch_frag.mp4", "opus-surround/surround_6ch.opus")]
    public void Decode_MatchesTheOggFileExactly(string mp4, string ogg)
    {
        using OggOpusDecoder reference = OggOpusDecoder.Open(File.OpenRead(Fixture(ogg)));
        float[] expected = DecodeAll(reference);
        using IAudioDecoder decoder = Mp4OpusDecoder.Open(File.OpenRead(Fixture(mp4)));

        Assert.That((decoder.SampleRate, decoder.Channels, decoder.TotalFrames), Is.EqualTo((48000, reference.Channels, reference.TotalFrames)));
        Assert.That(DecodeAll(decoder, 777), Is.EqualTo(expected));
    }

    [TestCase("xiph-containers/opus_long.mp4")]
    [TestCase("xiph-containers/opus_long_frag.mp4")]
    public void Seek_LandsCloseToPlayingThrough(string file)
    {
        using IAudioDecoder decoder = Mp4OpusDecoder.Open(File.OpenRead(Fixture(file)));
        float[] all = DecodeAll(decoder);
        int frames = all.Length / 2;
        Assert.That(frames, Is.EqualTo(decoder.TotalFrames).And.GreaterThan(600_000));
        Random random = new(4);
        float[] block = new float[2 * 700];
        foreach (long target in new long[] { 0, 1, 100, 959, 960, 4096, 300_000, frames - 700, frames - 1 }.Concat(Enumerable.Range(0, 15).Select(_ => (long)random.Next(frames))))
        {
            Assert.That(decoder.Seek(target), Is.True, $"seek {target}");
            int got = decoder.Read(block, 700);
            Assert.That(got, Is.EqualTo((int)Math.Min(700, frames - target)), $"count at {target}");
            float[] expected = all.AsSpan((int)(target * 2), got * 2).ToArray();
            // The decoder restarts 160 ms before the target, so its state only has to be close (the bar the Ogg seek test sets).
            Assert.That(OpusFixtureTests.SnrDb(block.AsSpan(0, got * 2).ToArray(), expected), Is.GreaterThan(35), $"samples at {target}");
        }
        Assert.That(decoder.Seek(frames), Is.True);
        Assert.That(decoder.Read(block, 700), Is.Zero);
    }

    [Test]
    public void FragmentSamplesWithoutDurations_AreMeasuredFromTheirPackets()
    {
        // FFmpeg puts the fragments' sample duration in each 'tfhd' (flags 0x08, right after track_ID; 'trex' holds 0). Zeroing it leaves the
        // samples without a duration anywhere, so the decoder has to read each packet's TOC: the audio must not change. Only the end trim is
        // lost, since FFmpeg writes it as the last sample's shortened duration: the last packet then plays whole.
        byte[] file = File.ReadAllBytes(Fixture("xiph-containers/opus_6ch_frag.mp4"));
        int patched = 0;
        for (int at = file.AsSpan().IndexOf("tfhd"u8); at >= 0; at = file.AsSpan(at + 4).IndexOf("tfhd"u8) is var next and >= 0 ? at + 4 + next : -1)
        {
            Assert.That(file[at + 7] & 0x0B, Is.EqualTo(0x08), "tfhd flags");
            file.AsSpan(at + 12, 4).Clear();
            patched++;
        }
        Assert.That(patched, Is.GreaterThan(1));
        using OggOpusDecoder reference = OggOpusDecoder.Open(File.OpenRead(Fixture("opus-surround/surround_6ch.opus")));
        using IAudioDecoder decoder = Mp4OpusDecoder.Open(new MemoryStream(file));

        float[] expected = DecodeAll(reference);
        Assert.That(decoder.TotalFrames - reference.TotalFrames, Is.InRange(1, 959));
        Assert.That(DecodeAll(decoder).AsSpan(0, expected.Length).ToArray(), Is.EqualTo(expected));
    }

    [Test]
    public void Open_AnMp4WithoutOpus_IsNotSupported()
    {
        Assert.Throws<NotSupportedException>(() => Mp4OpusDecoder.Open(File.OpenRead(Fixture("aac.m4a"))));
    }
}
