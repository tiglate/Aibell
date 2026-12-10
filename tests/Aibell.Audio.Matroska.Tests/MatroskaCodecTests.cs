using Aibell.Audio.Aac;
using Aibell.Audio.Alac;
using Aibell.Audio.Flac;
using Aibell.Audio.Tta;
using Aibell.Audio.Mp3;
using Aibell.Audio.Wav;

namespace Aibell.Audio.Matroska.Tests;

/// <summary>
/// AAC, ALAC, FLAC, MPEG audio, PCM and ADPCM (A_MS/ACM) in Matroska: FFmpeg remuxes of existing fixtures (tests/fixtures/generate-matroska-codecs.sh) carry the source
/// files' packets, so they must decode exactly as the decoders of those files do. CodecDelay, DiscardPadding and the legacy AAC codec IDs are
/// made by <see cref="MatroskaBuilder"/> from the same frames.
/// </summary>
public class MatroskaCodecTests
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

    private static IAudioDecoder OpenSource(string name)
    {
        FileStream stream = File.OpenRead(Fixture(name));
        return Path.GetExtension(name) switch
        {
            ".m4a" when name.StartsWith("alac/", StringComparison.Ordinal) => AlacDecoder.Open(stream),
            ".m4a" => Mp4AacDecoder.Open(stream),
            ".flac" => FlacDecoder.Open(stream),
            ".tta" => TtaDecoder.Open(stream),
            ".mp2" or ".mp3" => Mp3Decoder.Open(stream),
            _ => WavDecoder.Open(stream)
        };
    }

    [TestCase("matroska-codecs/he_aac_ps.mka", "matroska-codecs/he_aac_ps.m4a")]
    // Channel configuration 0: the layout is the program config element of the CodecPrivate AudioSpecificConfig.
    [TestCase("aac-pce/surround_51.mka", "aac-pce/surround_51.m4a")]
    [TestCase("aac-pce/front_60.mka", "aac-pce/front_60.m4a")]
    [TestCase("matroska-codecs/flac_stereo.mka", "flac/s16_stereo_44k.flac")]
    [TestCase("matroska-codecs/flac_6ch.mka", "flac/s16_surround_48k.flac")]
    [TestCase("matroska-codecs/mp2_stereo.mka", "mp3-layer2/enc_32k_stereo_256k.mp2")]
    [TestCase("matroska-codecs/pcm_s16_mono.mka", "generated/fixture.wav")]
    [TestCase("matroska-codecs/pcm_s16be_mono.mka", "generated/fixture.wav")]
    [TestCase("matroska-codecs/pcm_u8_mono.mka", "generated/variants/pcm-u8-mono-8k.wav")]
    [TestCase("matroska-codecs/pcm_s24_stereo.mka", "generated/variants/pcm-s24-stereo-48k.wav")]
    [TestCase("matroska-codecs/pcm_s24be_stereo.mka", "generated/variants/pcm-s24-stereo-48k.wav")]
    [TestCase("matroska-codecs/pcm_f32_stereo.mka", "generated/variants/pcm-f32-stereo-44k.wav")]
    [TestCase("matroska-codecs/alac_stereo.mka", "alac/s16_stereo_44k.m4a")]
    [TestCase("matroska-codecs/alac_s24_stereo.mka", "alac/s24_stereo_96k.m4a")]
    [TestCase("matroska-codecs/alac_6ch.mka", "alac/s16_6ch_48k.m4a")]
    [TestCase("tta/stereo_44k_s16.mka", "tta/stereo_44k_s16.tta")]
    public void Decode_MatchesTheSourceFile(string matroska, string source)
    {
        using IAudioDecoder expected = OpenSource(source);
        using IAudioDecoder decoder = MatroskaDecoder.Open(File.OpenRead(Fixture(matroska)));
        Assert.That(decoder.SampleRate, Is.EqualTo(expected.SampleRate));
        Assert.That(decoder.Channels, Is.EqualTo(expected.Channels));
        Assert.That(decoder.TotalFrames, Is.EqualTo(expected.TotalFrames));
        Assert.That(DecodeAll(decoder, 777), Is.EqualTo(DecodeAll(expected)));
    }

    [TestCase("matroska-codecs/aac_stereo.mka", "matroska-codecs/aac_stereo.m4a")]
    [TestCase("matroska-codecs/aac_6ch.mka", "matroska-codecs/aac_6ch.m4a")]
    public void Aac_PlaysTheMp4AudioAndTheWholeLastBlock(string matroska, string source)
    {
        // The MP4 time-to-sample table shortens the last block to the source's length; the Matroska remux has no DiscardPadding to say so.
        using IAudioDecoder expected = OpenSource(source);
        using IAudioDecoder decoder = MatroskaDecoder.Open(File.OpenRead(Fixture(matroska)));
        Assert.That(decoder.SampleRate, Is.EqualTo(expected.SampleRate));
        Assert.That(decoder.Channels, Is.EqualTo(expected.Channels));
        Assert.That(decoder.TotalFrames % 1024, Is.Zero);
        Assert.That(decoder.TotalFrames - expected.TotalFrames, Is.InRange(1, 1023));
        float[] reference = DecodeAll(expected);
        Assert.That(DecodeAll(decoder, 777).AsSpan(0, reference.Length).ToArray(), Is.EqualTo(reference));
    }

    [TestCase("matroska-codecs/ima_stereo.mka", "adpcm/ima_stereo_22k.wav")]
    [TestCase("matroska-codecs/ms_adpcm_stereo.mka", "adpcm/ms_stereo_22k.wav")]
    [TestCase("matroska-codecs/gsm_mono.mka", "gsm/tone_8k.wav")]
    public void MsAcm_PlaysTheWavAudioAndTheWholeLastBlock(string matroska, string source)
    {
        // The WAV file's fact chunk shortens the last ADPCM block to the source's length; Matroska has no such count, so the whole block plays.
        using IAudioDecoder expected = OpenSource(source);
        using IAudioDecoder decoder = MatroskaDecoder.Open(File.OpenRead(Fixture(matroska)));
        Assert.That(decoder.SampleRate, Is.EqualTo(expected.SampleRate));
        Assert.That(decoder.Channels, Is.EqualTo(expected.Channels));
        Assert.That(decoder.TotalFrames - expected.TotalFrames, Is.InRange(0, 1017));
        float[] reference = DecodeAll(expected);
        float[] decoded = DecodeAll(decoder, 777);
        Assert.That(decoded, Has.Length.EqualTo(decoder.TotalFrames * decoder.Channels));
        Assert.That(decoded.AsSpan(0, reference.Length).ToArray(), Is.EqualTo(reference));
    }

    [TestCase("matroska-codecs/aac_stereo.mka")]
    [TestCase("matroska-codecs/flac_6ch.mka")]
    [TestCase("matroska-codecs/mp3_stereo.mka")]
    [TestCase("matroska-codecs/pcm_s24be_stereo.mka")]
    [TestCase("matroska-codecs/alac_6ch.mka")]
    [TestCase("matroska-codecs/ms_adpcm_stereo.mka")]
    [TestCase("matroska-codecs/gsm_mono.mka")]
    [TestCase("tta/stereo_44k_s16.mka")]
    public void Seek_LandsWhereTheWholeDecodeIs(string name)
    {
        float[] whole;
        using (IAudioDecoder first = MatroskaDecoder.Open(File.OpenRead(Fixture(name)))) whole = DecodeAll(first);
        using IAudioDecoder decoder = MatroskaDecoder.Open(File.OpenRead(Fixture(name)));
        int channels = decoder.Channels;
        long total = decoder.TotalFrames;
        Assert.That(whole, Has.Length.EqualTo(total * channels));
        float[] buffer = new float[600 * channels];
        foreach (long target in new long[] { total / 2, 1, total - 300, 4097, 0 })
        {
            Assert.That(decoder.Seek(target), Is.True, $"seek {target}");
            int got = decoder.Read(buffer, 600);
            Assert.That(got, Is.EqualTo((int)Math.Min(600, total - target)), $"seek {target}");
            Assert.That(buffer.AsSpan(0, got * channels).ToArray(), Is.EqualTo(whole.AsSpan((int)(target * channels), got * channels).ToArray()), $"seek {target}");
        }
    }

    [Test]
    public void Mp3_PlaysTheRemuxedFramesLessTheirDiscardPadding()
    {
        // The remux drops the LAME frame, so its gapless trim is gone; DiscardPadding (6394558 ns, 282 frames at 44.1 kHz) still cuts the end.
        using Mp3Decoder raw = Mp3Decoder.Open(File.OpenRead(Fixture("mp3/mpeg1_44k_stereo_128k.mp3")));
        using IAudioDecoder decoder = MatroskaDecoder.Open(File.OpenRead(Fixture("matroska-codecs/mp3_stereo.mka")));
        Assert.That(decoder.SampleRate, Is.EqualTo(44100));
        float[] decoded = DecodeAll(decoder);
        float[] trimmed = DecodeAll(raw);
        Assert.That(decoded, Has.Length.EqualTo(decoder.TotalFrames * 2));
        // The gapless decode of the MP3 file is the same audio from its encoder and decoder delay on.
        int skip = IndexOf(decoded, trimmed.AsSpan(0, 4096));
        Assert.That(skip, Is.GreaterThan(0));
        Assert.That(decoded.AsSpan(skip, Math.Min(trimmed.Length, decoded.Length - skip)).ToArray(), Is.EqualTo(trimmed.AsSpan(0, Math.Min(trimmed.Length, decoded.Length - skip)).ToArray()));
    }

    private static int IndexOf(float[] data, ReadOnlySpan<float> part)
    {
        for (int i = 0; i + part.Length <= data.Length; i += 2)
        {
            if (data.AsSpan(i, part.Length).SequenceEqual(part)) return i;
        }
        return -1;
    }

    private static (List<byte[]> Frames, byte[] Private) Frames(string name)
    {
        using FileStream stream = File.OpenRead(Fixture(name));
        MatroskaTrack track = MatroskaTrack.Read(stream);
        List<byte[]> frames = [];
        for (int i = 0; i < track.Offsets.Count; i++)
        {
            byte[] frame = new byte[track.Sizes[i]];
            stream.Seek(track.Offsets[i], SeekOrigin.Begin);
            stream.ReadExactly(frame);
            frames.Add(frame);
        }
        return (frames, track.Private);
    }

    [Test]
    public void Aac_CodecDelayAndDiscardPadding_TrimTheEnds()
    {
        (List<byte[]> frames, byte[] config) = Frames("matroska-codecs/aac_stereo.mka");
        float[] whole = DecodeAll(MatroskaDecoder.Open(File.OpenRead(Fixture("matroska-codecs/aac_stereo.mka"))));
        // 1024 and 500 frames at 44.1 kHz, in nanoseconds.
        byte[] file = new MatroskaBuilder { CodecId = "A_AAC", CodecPrivate = config, Frames = frames, CodecDelay = 23219955, EndPadding = 11337868, DocType = "matroska" }.Build();
        using IAudioDecoder decoder = MatroskaDecoder.Open(new MemoryStream(file));
        Assert.That(decoder.TotalFrames, Is.EqualTo(whole.Length / 2 - 1024 - 500));
        Assert.That(DecodeAll(decoder), Is.EqualTo(whole.AsSpan(2048, whole.Length - 2 * 1524).ToArray()));
    }

    [Test]
    public void Flac_CodecDelayAndDiscardPadding_TrimTheEnds()
    {
        (List<byte[]> frames, byte[] head) = Frames("matroska-codecs/flac_stereo.mka");
        float[] whole = DecodeAll(MatroskaDecoder.Open(File.OpenRead(Fixture("matroska-codecs/flac_stereo.mka"))));
        byte[] file = new MatroskaBuilder { CodecId = "A_FLAC", CodecPrivate = head, Frames = frames, CodecDelay = 10_000_000, EndPadding = 20_000_000, DocType = "matroska" }.Build();
        using IAudioDecoder decoder = MatroskaDecoder.Open(new MemoryStream(file));
        Assert.That(decoder.TotalFrames, Is.EqualTo(whole.Length / 2 - 441 - 882));
        Assert.That(DecodeAll(decoder), Is.EqualTo(whole.AsSpan(882, whole.Length - 2 * 1323).ToArray()));
    }

    [Test]
    public void Alac_CodecDelayAndDiscardPadding_TrimTheEnds()
    {
        (List<byte[]> frames, byte[] config) = Frames("matroska-codecs/alac_stereo.mka");
        float[] whole = DecodeAll(MatroskaDecoder.Open(File.OpenRead(Fixture("matroska-codecs/alac_stereo.mka"))));
        byte[] file = new MatroskaBuilder { CodecId = "A_ALAC", CodecPrivate = config, Frames = frames, CodecDelay = 10_000_000, EndPadding = 20_000_000, DocType = "matroska" }.Build();
        using IAudioDecoder decoder = MatroskaDecoder.Open(new MemoryStream(file));
        Assert.That(decoder.TotalFrames, Is.EqualTo(whole.Length / 2 - 441 - 882));
        Assert.That(DecodeAll(decoder), Is.EqualTo(whole.AsSpan(882, whole.Length - 2 * 1323).ToArray()));
    }

    [Test]
    public void MsAcm_AnOddSizedFormat_IsPaddedInTheWaveHeader()
    {
        (List<byte[]> frames, byte[] format) = Frames("matroska-codecs/ima_stereo.mka");
        byte[] odd = [.. format, 0x55];
        odd[16] = (byte)(format.Length - 17); // cbSize covers the extra byte.
        byte[] file = new MatroskaBuilder { CodecId = "A_MS/ACM", CodecPrivate = odd, Frames = frames, DocType = "matroska" }.Build();
        MatroskaTrack track = MatroskaTrack.Read(new MemoryStream(file));
        byte[] header = MatroskaDecoder.WaveHeader(track, [.. track.Sizes]);
        Assert.That(header, Has.Length.EqualTo(20 + odd.Length + 1 + 8));
        Assert.That(header.AsSpan(20 + odd.Length + 1, 4).ToArray(), Is.EqualTo("data"u8.ToArray()));
        Assert.That(BitConverter.ToUInt32(header, 24 + odd.Length + 1), Is.EqualTo((uint)frames.Sum(f => f.Length)));
        using IAudioDecoder decoder = MatroskaDecoder.Open(new MemoryStream(file));
        using IAudioDecoder expected = MatroskaDecoder.Open(File.OpenRead(Fixture("matroska-codecs/ima_stereo.mka")));
        Assert.That(DecodeAll(decoder), Is.EqualTo(DecodeAll(expected)));
    }

    [Test]
    public void MsAcm_AnUnknownFormatTag_IsNotSupported()
    {
        // WAVE_FORMAT_DOLBY_AC3_SPDIF (0x0092), which the WAV decoder does not play.
        byte[] format = [0x92, 0x00, 0x02, 0x00, 0x80, 0xBB, 0x00, 0x00, 0x00, 0xEE, 0x02, 0x00, 0x04, 0x00, 0x10, 0x00, 0x00, 0x00];
        byte[] file = new MatroskaBuilder { CodecId = "A_MS/ACM", CodecPrivate = format, Frames = [new byte[64]], DocType = "matroska" }.Build();
        Assert.Throws<NotSupportedException>(() => MatroskaDecoder.Open(new MemoryStream(file)));
    }

    [Test]
    public void LegacyAacCodecIds_RebuildTheConfiguration()
    {
        (List<byte[]> frames, byte[] config) = Frames("matroska-codecs/aac_stereo.mka");
        float[] whole = DecodeAll(MatroskaDecoder.Open(File.OpenRead(Fixture("matroska-codecs/aac_stereo.mka"))));
        foreach (string id in new[] { "A_AAC/MPEG4/LC", "A_AAC/MPEG2/LC" })
        {
            byte[] file = new MatroskaBuilder { CodecId = id, CodecPrivate = [], Frames = frames, SamplingFrequency = 44100, Channels = 2, DocType = "matroska" }.Build();
            using IAudioDecoder decoder = MatroskaDecoder.Open(new MemoryStream(file));
            Assert.That(DecodeAll(decoder), Is.EqualTo(whole), id);
        }
        Assert.That(config[..2], Is.EqualTo(new byte[] { 0x12, 0x10 }));
    }

    [Test]
    public void LegacyAacConfig_SpellsTheObjectTypeRateAndChannels()
    {
        static byte[] Config(string id, double rate, double output, int channels)
        {
            byte[] file = new MatroskaBuilder { CodecId = id, CodecPrivate = [], Frames = [[0]], SamplingFrequency = rate, OutputSamplingFrequency = output, Channels = channels, DocType = "matroska" }.Build();
            return MatroskaDecoder.LegacyAacConfig(MatroskaTrack.Read(new MemoryStream(file)));
        }
        Assert.That(Config("A_AAC/MPEG4/LC", 44100, 0, 2), Is.EqualTo(new byte[] { 0x12, 0x10 }));
        Assert.That(Config("A_AAC/MPEG2/MAIN", 48000, 0, 1), Is.EqualTo(new byte[] { 0x09, 0x88 }));
        // Object type 5, core 22050 Hz (7), two channels, extension 44100 Hz (4), then LC (2) and GASpecificConfig: 0x2B 0x92 0x08 0x00.
        Assert.That(Config("A_AAC/MPEG4/LC/SBR", 22050, 44100, 2), Is.EqualTo(new byte[] { 0x2B, 0x92, 0x08, 0x00 }));
        Assert.That(Config("A_AAC/MPEG4/LC/SBR", 24000, 0, 2), Is.EqualTo(new byte[] { 0x2B, 0x11, 0x88, 0x00 }));
        Assert.Throws<NotSupportedException>(() => Config("A_AAC/MPEG4/LC", 12345, 0, 2));
    }

    [Test]
    public void Open_AnUnknownCodec_IsNotSupported()
    {
        byte[] file = new MatroskaBuilder { CodecId = "A_AC3", CodecPrivate = [], Frames = [[1, 2, 3]], DocType = "matroska" }.Build();
        Assert.Throws<NotSupportedException>(() => MatroskaDecoder.Open(new MemoryStream(file)));
    }
}
