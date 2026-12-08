namespace Aibell.Audio.Wma.Tests;

/// <summary>
/// Local comparison against a black-box reference decode: every <c>name.wma</c> in the directory named by AIBELL_WMA_COMPARE_DIR is decoded and
/// compared with <c>name.f32</c> (interleaved 32-bit float PCM, for example from ffmpeg). Skipped when the variable is not set; the files are not
/// part of the repository.
/// </summary>
public class ReferenceComparisonTests
{
    private static IEnumerable<string> Files()
    {
        string? directory = Environment.GetEnvironmentVariable("AIBELL_WMA_COMPARE_DIR");
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) yield break;
        foreach (string file in Directory.GetFiles(directory, "*.wma").Order())
        {
            if (File.Exists(Path.ChangeExtension(file, ".f32"))) yield return file;
        }
    }

    [TestCaseSource(nameof(Files))]
    public void MatchesTheReference(string file)
    {
        float[] reference = SpecVectorTests.ReadF32(Path.ChangeExtension(file, ".f32"));
        using WmaDecoder decoder = WmaDecoder.Open(File.OpenRead(file));
        float[] decoded = SpecVectorTests.DecodeAll(decoder);
        int channels = decoder.Channels;
        double peak = 0, error = 0, sum = 0, signal = 0;
        int length = Math.Min(decoded.Length, reference.Length);
        for (int i = 0; i < length; i++)
        {
            double e = Math.Abs(decoded[i] - reference[i]);
            error = Math.Max(error, e);
            sum += e * e;
            signal += (double)reference[i] * reference[i];
            peak = Math.Max(peak, Math.Abs(reference[i]));
        }
        double rms = Math.Sqrt(sum / Math.Max(1, length));
        double snr = 10 * Math.Log10(signal / Math.Max(sum, 1e-30));
        TestContext.Out.WriteLine($"{Path.GetFileName(file)}: options 0x{decoder.Format.Options:X4}, {decoded.Length / channels} vs {reference.Length / channels} frames, " +
            $"E_peak {error:E2}, E_rms {rms:E2}, SNR {snr:F1} dB, reference peak {peak:F3}");
        Assert.That(decoded.Length, Is.EqualTo(reference.Length));
        Assert.That(error, Is.LessThan(1e-3));

        // Seeking: a window after each target against the reference.
        long frames = reference.Length / channels;
        float[] block = new float[2500 * channels];
        foreach (double fraction in new[] { 0.5, 0.1, 0.77, 0, 0.33 })
        {
            long target = (long)(frames * fraction);
            Assert.That(decoder.Seek(target), Is.True);
            int got = decoder.Read(block, 2500);
            Assert.That(got, Is.EqualTo((int)Math.Min(2500, frames - target)), $"frames after seeking to {target}");
            // Noise substitution draws from a running sequence whose position a seek cannot recover, so compare the error energy.
            double squares = 0;
            for (int i = 0; i < got * channels; i++) squares += Math.Pow(block[i] - reference[target * channels + i], 2);
            Assert.That(Math.Sqrt(squares / Math.Max(1, got * channels)), Is.LessThan(3e-3), $"after seeking to {target}");
        }
    }
}
