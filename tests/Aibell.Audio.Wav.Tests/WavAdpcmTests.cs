using System.Buffers.Binary;
using System.IO.Compression;

namespace Aibell.Audio.Wav.Tests;

/// <summary>
/// IMA ADPCM (0x0011) and Microsoft ADPCM (0x0002) against FFmpeg's own decode of FFmpeg-encoded files (tests/fixtures/generate-adpcm.sh).
/// ADPCM decoding is integer arithmetic, so every sample must match; the reference holds whole blocks, the decoder stops at the fact length.
/// </summary>
public class WavAdpcmTests
{
    private static string FixturePath(string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", "adpcm", name);

    internal static short[] Reference(string file)
    {
        using GZipStream gzip = new(File.OpenRead(FixturePath(file + ".s16.gz")), CompressionMode.Decompress);
        using MemoryStream bytes = new();
        gzip.CopyTo(bytes);
        short[] samples = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes.ToArray(), 0, samples, 0, samples.Length * 2);
        return samples;
    }

    internal static float[] DecodeAll(WavDecoder decoder, int chunk = 777)
    {
        List<float> all = [];
        float[] block = new float[decoder.Channels * chunk];
        int got;
        while ((got = decoder.Read(block, chunk)) > 0) all.AddRange(block.AsSpan(0, got * decoder.Channels).ToArray());
        return [.. all];
    }

    internal static void AssertMatches(float[] decoded, short[] reference, int offset = 0)
    {
        Assert.That(offset + decoded.Length, Is.LessThanOrEqualTo(reference.Length));
        for (int i = 0; i < decoded.Length; i++)
        {
            if (decoded[i] != reference[offset + i] / 32768f) Assert.Fail($"Sample {offset + i} is {decoded[i] * 32768} instead of {reference[offset + i]}");
        }
    }

    private static long FactLength(byte[] file)
    {
        int at = file.AsSpan().IndexOf("fact"u8);
        return BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(at + 8));
    }

    [TestCase("ima_stereo_22k.wav", 2, 22050)]
    [TestCase("ima_mono_11k.wav", 1, 11025)]
    [TestCase("ima_loud_8k.wav", 1, 8000)]
    [TestCase("ms_stereo_22k.wav", 2, 22050)]
    [TestCase("ms_mono_11k.wav", 1, 11025)]
    [TestCase("ms_loud_8k.wav", 1, 8000)]
    public void Decoding_MatchesTheReferenceSampleForSample(string name, int channels, int rate)
    {
        byte[] file = File.ReadAllBytes(FixturePath(name));
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(file));
        Assert.That((decoder.Channels, decoder.SampleRate, decoder.TotalFrames), Is.EqualTo((channels, rate, FactLength(file))));
        float[] pcm = DecodeAll(decoder);
        Assert.That(pcm, Has.Length.EqualTo(decoder.TotalFrames * channels));
        AssertMatches(pcm, Reference(name));
    }

    [TestCase("ima_stereo_22k.wav")]
    [TestCase("ms_mono_11k.wav")]
    public void Seek_IsExactInsideAndAcrossBlocks(string name)
    {
        short[] reference = Reference(name);
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath(name))));
        int channels = decoder.Channels;
        float[] buffer = new float[300 * channels];
        foreach (long frame in new long[] { 0, 1, 505, 1016, 1017, 1018, 2500, decoder.TotalFrames - 10, 3 })
        {
            Assert.That(decoder.Seek(frame), Is.True);
            int got = decoder.Read(buffer, 300);
            Assert.That(got, Is.EqualTo((int)Math.Min(300, decoder.TotalFrames - frame)), $"frame {frame}");
            AssertMatches(buffer[..(got * channels)], reference, (int)frame * channels);
        }
        Assert.That(decoder.Seek(decoder.TotalFrames + 50), Is.True);
        Assert.That(decoder.Read(buffer, 300), Is.Zero);
    }

    [TestCase("ima_stereo_22k.wav")]
    [TestCase("ms_stereo_22k.wav")]
    public void ForwardOnlyStream_DecodesTheSame(string name)
    {
        byte[] file = File.ReadAllBytes(FixturePath(name));
        using WavDecoder forward = WavDecoder.Open(new ForwardOnlyStream(file));
        Assert.That(forward.Seek(10), Is.False);
        AssertMatches(DecodeAll(forward, 1000), Reference(name));
    }

    [Test]
    public void WithoutAFactChunk_TheLastBlockIsPlayedWhole()
    {
        byte[] file = File.ReadAllBytes(FixturePath("ima_mono_11k.wav"));
        int at = file.AsSpan().IndexOf("fact"u8);
        "junk"u8.CopyTo(file.AsSpan(at));
        short[] reference = Reference("ima_mono_11k.wav");
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(file));
        Assert.That(decoder.TotalFrames, Is.EqualTo(reference.Length));
        AssertMatches(DecodeAll(decoder), reference);
    }

    [Test]
    public void ACutFile_EndsAtItsLastWholeSample()
    {
        byte[] file = File.ReadAllBytes(FixturePath("ms_mono_11k.wav"));
        // Keep the header, 3 blocks of 256 bytes and 100 bytes of the fourth: 2 + (100 − 7) · 2 = 188 frames of it.
        int data = file.AsSpan().IndexOf("data"u8) + 8;
        byte[] cut = file[..(data + 3 * 256 + 100)];
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(cut));
        int perBlock = (256 - 7) * 2 + 2;
        Assert.That(decoder.TotalFrames, Is.EqualTo(3 * perBlock + 188));
        float[] pcm = DecodeAll(decoder);
        Assert.That(pcm, Has.Length.EqualTo(3 * perBlock + 188));
        AssertMatches(pcm, Reference("ms_mono_11k.wav"));
    }

    [Test]
    public void ImaBlock_DecodesByTheStepTable()
    {
        // One mono block of 8 bytes: first sample 1000 with step index 0, then codes 7, 7, 0, 8, 15, 4, 1, 2 (low nibble first).
        byte[] block = [0xE8, 0x03, 0, 0, 0x77, 0x80, 0x4F, 0x21];
        byte[] file = Adpcm(0x11, 1, 8, block, extension: [9, 0]);
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(file));
        float[] pcm = DecodeAll(decoder);
        // This layout rounds the difference once, ((2·code + 1)·step) >> 3: step 7, code 7 adds 105 >> 3 = 13, index 8 (step 16); code 7 adds
        // 240 >> 3 = 30, index 16 (34); code 0 adds 34 >> 3 = 4, index 15 (31); code 8 subtracts 31 >> 3 = 3, index 14 (28); code 15 subtracts
        // 420 >> 3 = 52, index 22 (60); code 4 adds 540 >> 3 = 67, index 24 (73); code 1 adds 219 >> 3 = 27, index 23 (66); code 2 adds 330 >> 3 = 41.
        short[] expected = [1000, 1013, 1043, 1047, 1044, 992, 1059, 1086, 1127];
        Assert.That(pcm.Select(v => (short)(v * 32768)), Is.EqualTo(expected));
    }

    [Test]
    public void MsBlock_UsesTheCoefficientsOfTheFormatChunk()
    {
        // Mono block: predictor 1 (512, −256), delta 16, sample1 100, sample2 90, then codes 1 and −1 (0x1F).
        byte[] block = [1, 16, 0, 100, 0, 90, 0, 0x1F];
        byte[] extension = [4, 0, 2, 0, 0, 1, 0, 0, 0, 2, 0, 0xFF];
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(Adpcm(2, 1, 8, block, extension)));
        // 90 and 100 come out first; then (100·512 − 90·256) >> 8 = 110, + 1·16 → 126, delta stays 16 (230·16 >> 8 = 14 → 16);
        // then (126·512 − 100·256) >> 8 = 152, − 16 → 136.
        Assert.That(DecodeAll(decoder).Select(v => (short)(v * 32768)), Is.EqualTo(new short[] { 90, 100, 126, 136 }));
    }

    [Test]
    public void DamagedOrUnsupportedAdpcm_IsRefusedClearly()
    {
        byte[] block = [0, 0, 89, 0, 0x11, 0x11, 0x11, 0x11];
        using (WavDecoder decoder = WavDecoder.Open(new MemoryStream(Adpcm(0x11, 1, 8, block, extension: [9, 0]))))
            Assert.Throws<InvalidDataException>(() => decoder.Read(new float[16], 16));
        Assert.Throws<InvalidDataException>(() => WavDecoder.Open(new MemoryStream(Adpcm(0x11, 1, 8, block, extension: [10, 0]))));
        Assert.Throws<InvalidDataException>(() => WavDecoder.Open(new MemoryStream(Adpcm(0x11, 1, 2, block[..2], extension: []))));
        Assert.Throws<NotSupportedException>(() => WavDecoder.Open(new MemoryStream(Adpcm(0x11, 1, 8, block, extension: [9, 0], bits: 3))));
        byte[] ms = [7, 16, 0, 0, 0, 0, 0, 0];
        using (WavDecoder decoder = WavDecoder.Open(new MemoryStream(Adpcm(2, 1, 8, ms, extension: [4, 0, 1, 0, 0, 1, 0, 0]))))
            Assert.Throws<InvalidDataException>(() => decoder.Read(new float[16], 16));
    }

    [Test]
    public void Decoding_AllocatesNothing()
    {
        using WavDecoder decoder = WavDecoder.Open(new MemoryStream(File.ReadAllBytes(FixturePath("ms_stereo_22k.wav"))));
        float[] buffer = new float[2 * 512];
        decoder.Read(buffer, 512);
        long before = GC.GetAllocatedBytesForCurrentThread();
        while (decoder.Read(buffer, 512) > 0) { }
        decoder.Seek(100);
        decoder.Read(buffer, 512);
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    // A WAVE file with a 4-bit ADPCM format: blockAlign is the whole data here, so the data is one block.
    private static byte[] Adpcm(ushort tag, int channels, int align, byte[] data, byte[] extension, int bits = 4)
    {
        using MemoryStream output = new();
        using BinaryWriter w = new(output);
        w.Write("RIFF"u8);
        w.Write(0u);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write((uint)(18 + extension.Length));
        w.Write(tag);
        w.Write((ushort)channels);
        w.Write(8000u);
        w.Write(4000u);
        w.Write((ushort)align);
        w.Write((ushort)bits);
        w.Write((ushort)extension.Length);
        w.Write(extension);
        w.Write("data"u8);
        w.Write((uint)data.Length);
        w.Write(data);
        byte[] bytes = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)(bytes.Length - 8));
        return bytes;
    }

    private sealed class ForwardOnlyStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => base.Position; set => throw new NotSupportedException(); }

        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }
}
