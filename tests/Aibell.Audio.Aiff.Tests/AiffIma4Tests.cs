using System.Buffers.Binary;
using System.IO.Compression;

namespace Aibell.Audio.Aiff.Tests;

/// <summary>
/// Apple IMA 4:1 ('ima4') in AIFF-C against FFmpeg's own decode of FFmpeg-encoded files (tests/fixtures/generate-adpcm.sh): every sample must
/// match, as ADPCM decoding is integer arithmetic.
/// </summary>
public class AiffIma4Tests
{
    private static string FixturePath(string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", "adpcm", name);

    private static short[] Reference(string file)
    {
        using GZipStream gzip = new(File.OpenRead(FixturePath(file + ".s16.gz")), CompressionMode.Decompress);
        using MemoryStream bytes = new();
        gzip.CopyTo(bytes);
        short[] samples = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes.ToArray(), 0, samples, 0, samples.Length * 2);
        return samples;
    }

    private static float[] DecodeAll(AiffDecoder decoder, int chunk = 777)
    {
        List<float> all = [];
        float[] block = new float[decoder.Channels * chunk];
        int got;
        while ((got = decoder.Read(block, chunk)) > 0) all.AddRange(block.AsSpan(0, got * decoder.Channels).ToArray());
        return [.. all];
    }

    private static void AssertMatches(float[] decoded, short[] reference, int offset = 0)
    {
        Assert.That(offset + decoded.Length, Is.LessThanOrEqualTo(reference.Length));
        for (int i = 0; i < decoded.Length; i++)
        {
            if (decoded[i] != reference[offset + i] / 32768f) Assert.Fail($"Sample {offset + i} is {decoded[i] * 32768} instead of {reference[offset + i]}");
        }
    }

    [TestCase("ima4_stereo_22k.aifc", 2, 22050)]
    [TestCase("ima4_mono_11k.aifc", 1, 11025)]
    [TestCase("ima4_loud_8k.aifc", 1, 8000)]
    public void Decoding_MatchesTheReferenceSampleForSample(string name, int channels, int rate)
    {
        byte[] file = File.ReadAllBytes(FixturePath(name));
        using AiffDecoder decoder = AiffDecoder.Open(new MemoryStream(file));
        // COMM counts packets for ima4: 64 frames each.
        uint packets = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(file.AsSpan().IndexOf("COMM"u8) + 10));
        short[] reference = Reference(name);
        Assert.That((decoder.Channels, decoder.SampleRate, decoder.TotalFrames), Is.EqualTo((channels, rate, packets * 64L)));
        Assert.That(decoder.TotalFrames * channels, Is.EqualTo(reference.Length));
        AssertMatches(DecodeAll(decoder), reference);
    }

    [Test]
    public void Seek_LandsOnTheFrame_AndStaysCloseToTheUninterruptedDecode()
    {
        short[] reference = Reference("ima4_stereo_22k.aifc");
        byte[] file = File.ReadAllBytes(FixturePath("ima4_stereo_22k.aifc"));
        using AiffDecoder decoder = AiffDecoder.Open(new MemoryStream(file));
        using AiffDecoder fromPacket = AiffDecoder.Open(new MemoryStream(file));
        float[] buffer = new float[2 * 200], packet = new float[2 * 264];
        foreach (long frame in new long[] { 0, 1, 63, 64, 65, 1000, decoder.TotalFrames - 5, 7 })
        {
            Assert.That(decoder.Seek(frame), Is.True);
            int got = decoder.Read(buffer, 200);
            Assert.That(got, Is.EqualTo((int)Math.Min(200, decoder.TotalFrames - frame)), $"frame {frame}");
            // Exact position: the same samples as reading from the start of its packet.
            long start = frame / 64 * 64;
            fromPacket.Seek(start);
            int whole = fromPacket.Read(packet, (int)(frame - start) + got);
            Assert.That(buffer[..(got * 2)], Is.EqualTo(packet[(int)((frame - start) * 2)..(whole * 2)]), $"frame {frame}");
            // A seek starts from the packet header (low seven predictor bits dropped), as the reference decoder does after a seek.
            for (int i = 0; i < got * 2; i++)
                Assert.That(Math.Abs(buffer[i] * 32768 - reference[frame * 2 + i]), Is.LessThan(1024), $"frame {frame}, sample {i}");
        }
        Assert.That(decoder.Seek(0), Is.True);
        AssertMatches(DecodeAll(decoder), reference);
    }

    [Test]
    public void APacket_DecodesByTheStepTable()
    {
        // Header word 0x0385: predictor 0x0380 = 896 (top nine bits), step index 5 (step 12).
        byte[] packet = new byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(packet, 0x0380 | 5);
        packet[2] = 0x87; // codes 7, then 8
        byte[] file = AiffBuilder.Build(1, 8000, 16, packet, compression: "ima4", numSampleFrames: 1);
        using AiffDecoder decoder = AiffDecoder.Open(new MemoryStream(file));
        float[] pcm = DecodeAll(decoder);
        Assert.That(pcm, Has.Length.EqualTo(64));
        // Step 12: code 7 adds 1 + 12 + 6 + 3 = 22 → 918, index 13 (step 25); code 8 subtracts 25 >> 3 = 3 → 915, index 12 (23); then code 0 adds
        // 23 >> 3 = 2 → 917, index 11 (21); code 0 again adds 21 >> 3 = 2 → 919.
        Assert.That(pcm.Take(4).Select(v => (short)(v * 32768)), Is.EqualTo(new short[] { 918, 915, 917, 919 }));
    }

    [Test]
    public void ABadStepIndex_IsDamagedData()
    {
        byte[] packet = new byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(packet, 89);
        using AiffDecoder decoder = AiffDecoder.Open(new MemoryStream(AiffBuilder.Build(1, 8000, 16, packet, compression: "ima4", numSampleFrames: 1)));
        Assert.Throws<InvalidDataException>(() => decoder.Read(new float[64], 64));
    }
}
