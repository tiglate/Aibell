using System.Buffers.Binary;
using System.Security.Cryptography;
using Aibell.Audio.Tta;

namespace Aibell.Audio.Tta.Tests;

/// <summary>
/// The TTA1 decoder against the specification's conformance vectors (tests/fixtures/tta, from TTA-Synthetic-Vectors.zip) and against files made
/// by FFmpeg's TTA encoder from synthetic signals (generate-tta.sh), whose source PCM they must give back exactly.
/// </summary>
[TestFixture]
public sealed class TtaDecoderTests
{
    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", "tta", name);

    private static TtaDecoder Open(string file, string? password = null) => TtaDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath(file))), password);

    private static TtaDecoder Open(byte[] data, string? password = null) => TtaDecoder.Open(new MemoryStream(data), password);

    // Every sample back in integer form: the float output is exact for 16- to 24-bit values.
    private static int[] DecodeAll(TtaDecoder decoder)
    {
        List<int> samples = [];
        float[] buffer = new float[1000 * decoder.Channels];
        float unit = 1 << (decoder.Header.BitsPerSample - 1);
        int frames;
        while ((frames = decoder.Read(buffer, 1000)) > 0)
        {
            for (int i = 0; i < frames * decoder.Channels; i++) samples.Add((int)(buffer[i] * unit));
        }
        return [.. samples];
    }

    // The vectors' PCM: little-endian signed samples of D = 2 or 3 bytes.
    private static int[] ReadPcm(string file, int bits)
    {
        byte[] raw = File.ReadAllBytes(FixturePath(file));
        int width = (bits + 7) / 8;
        int[] samples = new int[raw.Length / width];
        for (int i = 0; i < samples.Length; i++)
        {
            int at = i * width;
            samples[i] = width == 2 ? BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(at)) : (raw[at] | raw[at + 1] << 8 | (sbyte)raw[at + 2] << 16);
        }
        return samples;
    }

    private static byte[] ToPcm(int[] samples, int bits)
    {
        int width = (bits + 7) / 8;
        byte[] raw = new byte[samples.Length * width];
        for (int i = 0; i < samples.Length; i++)
        {
            for (int b = 0; b < width; b++) raw[i * width + b] = (byte)(samples[i] >> (8 * b));
        }
        return raw;
    }

    [TestCase("mono16-impulse", 1, 16, 44100, 8)]
    [TestCase("stereo16-decorr", 2, 16, 44100, 64)]
    [TestCase("stereo24-extremes", 2, 24, 48000, 64)]
    [TestCase("mono20-container24", 1, 20, 48000, 48)]
    [TestCase("multich6-24bit", 6, 24, 96000, 32)]
    [TestCase("multiframe-8k", 1, 16, 8000, 9000)]
    public void SpecVectors_DecodeExactly(string name, int channels, int bits, int rate, int samples)
    {
        using TtaDecoder decoder = Open(name + ".tta");

        Assert.That((decoder.Channels, decoder.Header.BitsPerSample, decoder.SampleRate, decoder.TotalFrames), Is.EqualTo((channels, bits, rate, (long)samples)));
        Assert.That(DecodeAll(decoder), Is.EqualTo(ReadPcm(name + ".pcm", bits)));
        Assert.That(decoder.DamagedFrames, Is.Zero);
    }

    [Test]
    public void MonoImpulse_FollowsTheTraceOfAnnexB()
    {
        using TtaDecoder decoder = Open("mono16-impulse.tta");

        Assert.That(DecodeAll(decoder), Is.EqualTo(new[] { 0, 1000, -1000, 500, 500, -32768, 32767, 0 }));
        Assert.That(decoder.Header.FrameCount, Is.EqualTo(1));
    }

    [Test]
    public void LeadingId3v2Tag_IsSkipped()
    {
        using TtaDecoder decoder = Open("id3v2-mono16-impulse.tta");

        Assert.That(DecodeAll(decoder), Is.EqualTo(ReadPcm("mono16-impulse.pcm", 16)));
    }

    [Test]
    public void PasswordProtectedStream_NeedsItsPassword()
    {
        Assert.That(() => Open("encrypted-stereo16.tta"), Throws.TypeOf<AudioPasswordException>().With.Property(nameof(AudioPasswordException.WrongPassword)).False);

        using TtaDecoder right = Open("encrypted-stereo16.tta", "TTA1-SpecKey!");
        Assert.That(DecodeAll(right), Is.EqualTo(ReadPcm("encrypted-stereo16.pcm", 16)));
        Assert.That(right.DamagedFrames, Is.Zero);

        // A wrong password seeds other filter weights: the frames still parse (the CRC covers the coded bytes) but the samples come out wrong. This
        // vector's one 64-sample frame is too short for the open-time range check to catch "wrong" (TtaPasswordTests uses longer streams).
        using TtaDecoder wrong = Open("encrypted-stereo16.tta", "wrong");
        Assert.That(DecodeAll(wrong), Is.Not.EqualTo(ReadPcm("encrypted-stereo16.pcm", 16)));
    }

    [Test]
    public void Checksums_MatchTheSpecExamples()
    {
        Assert.That(TtaChecksums.Crc32("123456789"u8), Is.EqualTo(0xCBF43926u));
        Assert.That(TtaChecksums.NormalizePassword("TTA1-SpecKey!"), Is.EqualTo("TTA1-SpecKey!"u8.ToArray()));
        Assert.That(TtaChecksums.Crc64(TtaChecksums.NormalizePassword("TTA1-SpecKey!")), Is.EqualTo(0xD73274BFBCF301E3UL));
        Assert.That(TtaChecksums.SeedWeights("TTA1-SpecKey!"), Is.EqualTo(new[] { -29, 1, -13, -68, -65, 116, 50, -41 }));
        Assert.That(TtaChecksums.NormalizePassword("Café-π-2026"),
            Is.EqualTo(new byte[] { 0x43, 0x61, 0x66, 0x03, 0x29, 0x2D, 0x0F, 0x00, 0x2D, 0x32, 0x30, 0x32, 0x36 }));
        Assert.That(TtaChecksums.Crc64(TtaChecksums.NormalizePassword("Café-π-2026")), Is.EqualTo(0x72750401B90BE6A8UL));
        Assert.That(TtaChecksums.SeedWeights("Café-π-2026"), Is.EqualTo(new[] { -88, -26, 11, -71, 1, 4, 117, 114 }));
    }

    [TestCase("stereo_44k_s16")]
    [TestCase("surround_48k_s24")]
    public void FfmpegEncodes_GiveBackTheSourcePcm(string name)
    {
        using TtaDecoder decoder = Open(name + ".tta");
        byte[] pcm = ToPcm(DecodeAll(decoder), decoder.Header.BitsPerSample);

        Assert.That(decoder.Header.FrameCount, Is.GreaterThan(1));
        Assert.That(Convert.ToHexStringLower(SHA256.HashData(pcm)), Is.EqualTo(File.ReadAllText(FixturePath(name + ".pcm.sha256")).Trim()));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(8358)]
    [TestCase(8359)]
    [TestCase(8999)]
    [TestCase(9000)]
    public void Seek_LandsOnTheSameSamples(int target)
    {
        using TtaDecoder decoder = Open("multiframe-8k.tta");
        int[] expected = ReadPcm("multiframe-8k.pcm", 16);

        Assert.That(decoder.Seek(target), Is.True);
        Assert.That(DecodeAll(decoder), Is.EqualTo(expected[target..]));
    }

    [Test]
    public void DamagedSeekTable_PlaysFromTheStart_ButCannotSeek()
    {
        byte[] data = File.ReadAllBytes(FixturePath("multiframe-8k.tta"));
        data[TtaHeader.Length + 8] ^= 0xFF; // the seek table's CRC
        using TtaDecoder decoder = Open(data);

        Assert.That(decoder.CanSeek, Is.False);
        Assert.That(decoder.Seek(100), Is.False);
        Assert.That(DecodeAll(decoder), Is.EqualTo(ReadPcm("multiframe-8k.pcm", 16)));
        Assert.That(decoder.Seek(0), Is.True);
    }

    [Test]
    public void DamagedFrame_PlaysAsSilence_AndTheNextFrameDecodes()
    {
        byte[] data = File.ReadAllBytes(FixturePath("multiframe-8k.tta"));
        data[TtaHeader.Length + 12 + 100] ^= 0x10; // inside frame 0
        using TtaDecoder decoder = Open(data);
        int[] samples = DecodeAll(decoder);
        int[] expected = ReadPcm("multiframe-8k.pcm", 16);

        Assert.That(decoder.DamagedFrames, Is.EqualTo(1));
        Assert.That(samples.Length, Is.EqualTo(expected.Length));
        Assert.That(samples[..8359].All(s => s == 0), Is.True);
        Assert.That(samples[8359..], Is.EqualTo(expected[8359..]));
    }

    [Test]
    public void DamagedHeader_IsRefused()
    {
        byte[] data = File.ReadAllBytes(FixturePath("mono16-impulse.tta"));
        data[10] ^= 1;

        Assert.That(() => Open(data), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void TruncatedFile_IsDamage()
    {
        byte[] data = File.ReadAllBytes(FixturePath("multiframe-8k.tta"));
        using TtaDecoder decoder = Open(data[..^200]);

        Assert.That(() => DecodeAll(decoder), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void Decode_AllocatesNothingOnceOpen()
    {
        using TtaDecoder decoder = Open("stereo_44k_s16.tta");
        float[] buffer = new float[4096 * 2];
        decoder.Read(buffer, 4096);

        long before = GC.GetAllocatedBytesForCurrentThread();
        while (decoder.Read(buffer, 4096) > 0) { }
        decoder.Seek(50_000);
        decoder.Read(buffer, 4096);

        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(1024));
    }
}
