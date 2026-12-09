namespace Aibell.Audio.Dsd.Tests;

/// <summary>
/// Real DSD files stay out of the repository. Point AIBELL_DSD_DIR at a folder of .dsf and .dff files to decode each one in full: its length
/// must match the header, every sample must be finite, and a seek must give the samples of a plain decode.
/// </summary>
public class RealFileTests
{
    private static IEnumerable<string> Files()
    {
        string? folder = Environment.GetEnvironmentVariable("AIBELL_DSD_DIR");
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder).Where(f => f.EndsWith(".dsf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dff", StringComparison.OrdinalIgnoreCase)).Order();
    }

    [Test]
    public void EveryFile_DecodesInFullAndSeeks()
    {
        List<string> files = [.. Files()];
        if (files.Count == 0) Assert.Ignore("Set AIBELL_DSD_DIR to a folder of DSD files to run this test.");
        foreach (string path in files)
        {
            using Stream stream = File.OpenRead(path);
            using DsdDecoder decoder = path.EndsWith(".dsf", StringComparison.OrdinalIgnoreCase) ? DsfDecoder.Open(stream) : DffDecoder.Open(stream);
            float[] block = new float[decoder.Channels * 4096];
            long frames = 0;
            float[] middle = new float[decoder.Channels * 64];
            long target = decoder.TotalFrames / 2;
            int got;
            while ((got = decoder.Read(block, 4096)) > 0)
            {
                for (int i = 0; i < got * decoder.Channels; i++) Assert.That(float.IsFinite(block[i]), Is.True, path);
                if (target >= frames && target + 64 <= frames + got) Array.Copy(block, (target - frames) * decoder.Channels, middle, 0, middle.Length);
                frames += got;
            }
            TestContext.Out.WriteLine($"{Path.GetFileName(path)}: {decoder.Channels} ch, {decoder.DsdRate} Hz → {decoder.SampleRate} Hz, {frames} frames");
            Assert.That(frames, Is.EqualTo(decoder.TotalFrames), path);
            Assert.That(decoder.Seek(target), Is.True);
            float[] again = new float[middle.Length];
            Assert.That(decoder.Read(again, 64), Is.EqualTo(64));
            Assert.That(again, Is.EqualTo(middle), path);
        }
    }
}
