using System.Buffers.Binary;

namespace Aibell.Audio.Wma.Tests;

/// <summary>
/// The WMA Standard worked conformance fixtures of the specification's Annex B (tests/fixtures/wma-spec, from its WMA-Synthetic-Vectors.zip):
/// RIFF/WAVE-wrapped codec packets with the measured PCM, and the ASF rendition of the basis stream.
/// </summary>
public class SpecVectorTests
{
    internal static string FixturePath(string directory, string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", directory, name);

    /// <summary>Reads a RIFF/WAVE file whose fmt chunk is a WMA descriptor and whose data chunk is a run of codec packets.</summary>
    internal static (WmaFormat Format, byte[] Data) ReadRiff(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        WmaFormat? format = null;
        byte[]? data = null;
        int p = 12;
        while (p + 8 <= file.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(file, p, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(p + 4));
            if (id == "fmt ") format = WmaFormat.Parse(file.AsSpan(p + 8, size));
            if (id == "data") data = file.AsSpan(p + 8, size).ToArray();
            p += 8 + size + (size & 1);
        }
        return (format!, data!);
    }

    /// <summary>Decodes a run of codec packets the way the ASF reader feeds them, the final overlap drained.</summary>
    internal static float[][] DecodePackets(WmaFormat format, byte[] data)
    {
        WmaStandardDecoder decoder = new(format);
        List<float>[] all = new List<float>[format.Channels];
        for (int c = 0; c < all.Length; c++) all[c] = [];
        void Collect()
        {
            for (int c = 0; c < all.Length; c++) all[c].AddRange(decoder.Output[c].AsSpan(0, decoder.OutputFrames * decoder.FrameLength).ToArray());
        }
        for (int p = 0; p + format.BlockAlign <= data.Length; p += format.BlockAlign)
        {
            decoder.DecodePacket(data.AsSpan(p, format.BlockAlign));
            Collect();
        }
        if (decoder.Drain()) Collect();
        return [.. all.Select(list => list.ToArray())];
    }

    internal static float[] ReadF32(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        float[] samples = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
        return samples;
    }

    internal static float[] DecodeAll(IAudioDecoder decoder, int chunk = 1000)
    {
        List<float> all = [];
        float[] block = new float[decoder.Channels * chunk];
        int got;
        while ((got = decoder.Read(block, chunk)) > 0) all.AddRange(block.AsSpan(0, got * decoder.Channels).ToArray());
        return [.. all];
    }

    [TestCase("160")]
    [TestCase("161")]
    public void UncodedPacketsGiveSilence(string name)
    {
        (WmaFormat format, byte[] data) = ReadRiff(FixturePath("wma-spec", name + ".wav"));
        float[][] pcm = DecodePackets(format, data);
        float[] expected = ReadF32(FixturePath("wma-spec", name + ".f32le"));
        Assert.That(pcm, Has.Length.EqualTo(1));
        Assert.That(pcm[0], Is.EqualTo(expected));
    }

    [Test]
    public void BasisStreamMatchesTheMeasuredPcm()
    {
        (WmaFormat format, byte[] data) = ReadRiff(FixturePath("wma-spec", "std-basis.wav"));
        float[][] pcm = DecodePackets(format, data);
        float[] expected = ReadF32(FixturePath("wma-spec", "std-basis.f32le"));
        Assert.That(pcm[0], Has.Length.EqualTo(expected.Length));
        double peak = 0, error = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            peak = Math.Max(peak, Math.Abs(expected[i]));
            error = Math.Max(error, Math.Abs(pcm[0][i] - expected[i]));
        }
        Assert.That(peak, Is.EqualTo(2.54379e-7).Within(1e-11));
        // Annex B measured 5.1e-14 against the formula; single-precision synthesis stays well within 1e-6 of the peak.
        Assert.That(error, Is.LessThan(peak * 1e-6), $"max error {error:E3}");
    }

    [Test]
    public void AsfRenditionMatchesTheRiffOne()
    {
        (WmaFormat format, byte[] data) = ReadRiff(FixturePath("wma-spec", "std-basis.wav"));
        float[] riff = DecodePackets(format, data)[0];
        using WmaDecoder decoder = WmaDecoder.Open(File.OpenRead(FixturePath("wma-spec", "std-basis-asf.wma")));
        Assert.That(decoder.SampleRate, Is.EqualTo(44100));
        Assert.That(decoder.Channels, Is.EqualTo(1));
        float[] asf = DecodeAll(decoder);
        Assert.That(asf, Is.EqualTo(riff));
    }
}
