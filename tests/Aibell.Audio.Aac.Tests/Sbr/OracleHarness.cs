using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Runs external reference decoders as black boxes (plan §6.2: ffmpeg's float <c>aac</c> and fixed-point <c>aac_fixed</c>; nothing from them
/// is included in the repository) and compares their PCM with ours: lag by cross-correlation, then SNR at that lag (plan §6.3). Decoders run
/// as concurrent processes, and their output is read asynchronously, so a comparison costs the slowest decoder, not the sum.
/// </summary>
internal static partial class OracleHarness
{
    internal sealed record Pcm(int Rate, int Channels, float[] Samples)
    {
        public int Frames => Samples.Length / Channels;

        public float[] Channel(int channel)
        {
            float[] result = new float[Frames];
            for (int n = 0; n < result.Length; n++) result[n] = Samples[n * Channels + channel];
            return result;
        }
    }

    private static readonly Lazy<bool> FfmpegAvailable = new(() =>
    {
        try
        {
            using Process process = Process.Start(new ProcessStartInfo("ffmpeg", "-hide_banner -version") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            process.WaitForExit(10000);
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    });

    internal static void RequireFfmpeg()
    {
        if (!FfmpegAvailable.Value) Assert.Ignore("ffmpeg is not installed; the oracle comparison is skipped.");
    }

    private static readonly Lazy<bool> FaadAvailable = new(() =>
    {
        try
        {
            using Process process = Process.Start(new ProcessStartInfo("gst-inspect-1.0", "faad") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit(10000);
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    });

    /// <summary>A second, independent reference for the cases where ffmpeg departs from the text: faad through GStreamer, as a black box.</summary>
    internal static void RequireFaad()
    {
        if (!FaadAvailable.Value) Assert.Ignore("GStreamer's faad element is not installed; the second-reference comparison is skipped.");
    }

    /// <summary>
    /// Decodes an ADTS file with faad (16-bit output, so about 90 dB is its ceiling) to interleaved stereo float. Its output starts one AAC frame
    /// later than ffmpeg's; callers align by lag.
    /// </summary>
    internal static async Task<Pcm> DecodeFaadAsync(string path, CancellationToken cancellation = default)
    {
        ProcessStartInfo info = new("gst-launch-1.0") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in new[]
                 {
                     "-q", "filesrc", $"location={path}", "!", "aacparse", "!", "faad", "!", "audioconvert", "!",
                     "audio/x-raw,format=F32LE,layout=interleaved,channels=2", "!", "fdsink", "fd=1"
                 })
        {
            info.ArgumentList.Add(argument);
        }
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("gst-launch-1.0 did not start.");
        using MemoryStream output = new();
        Task copy = process.StandardOutput.BaseStream.CopyToAsync(output, cancellation);
        Task<string> errors = process.StandardError.ReadToEndAsync(cancellation);
        await Task.WhenAll(copy, errors, process.WaitForExitAsync(cancellation)).ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException($"faad failed: {errors.Result}");
        return new Pcm(0, 2, MemoryMarshal.Cast<byte, float>(output.ToArray()).ToArray());
    }

    [GeneratedRegex(@"Output #0.*?Audio: pcm_f32le[^,]*, (\d+) Hz, (mono|stereo|(\d+) channels|(\d)\.(\d))", RegexOptions.Singleline)]
    private static partial Regex OutputFormat();

    /// <summary>Decodes <paramref name="path"/> with ffmpeg's decoder <paramref name="codec"/> (no resampling, no remixing) to float PCM.</summary>
    internal static async Task<Pcm> DecodeAsync(string path, string codec, CancellationToken cancellation = default)
    {
        ProcessStartInfo info = new("ffmpeg")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (string argument in new[] { "-hide_banner", "-nostdin", "-c:a", codec, "-i", path, "-map", "0:a:0", "-f", "f32le", "pipe:1" }) info.ArgumentList.Add(argument);
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg did not start.");
        using MemoryStream output = new();
        Task copy = process.StandardOutput.BaseStream.CopyToAsync(output, cancellation);
        Task<string> errors = process.StandardError.ReadToEndAsync(cancellation);
        await Task.WhenAll(copy, errors, process.WaitForExitAsync(cancellation)).ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException($"ffmpeg ({codec}) failed: {errors.Result}");
        Match format = OutputFormat().Match(errors.Result);
        if (!format.Success) throw new InvalidOperationException("ffmpeg did not report its output format.");
        int rate = int.Parse(format.Groups[1].Value, CultureInfo.InvariantCulture);
        // A named layout such as 3.0 or 5.1 counts its full-range and LFE channels.
        int channels = format.Groups[2].Value switch
        {
            "mono" => 1,
            "stereo" => 2,
            _ when format.Groups[3].Success => int.Parse(format.Groups[3].Value, CultureInfo.InvariantCulture),
            _ => int.Parse(format.Groups[4].Value, CultureInfo.InvariantCulture) + int.Parse(format.Groups[5].Value, CultureInfo.InvariantCulture)
        };
        float[] samples = MemoryMarshal.Cast<byte, float>(output.ToArray()).ToArray();
        return new Pcm(rate, channels, samples);
    }

    /// <summary>Runs every decoder in <paramref name="codecs"/> on <paramref name="path"/> at once.</summary>
    internal static async Task<Pcm[]> DecodeAllAsync(string path, params string[] codecs) =>
        await Task.WhenAll(codecs.Select(codec => DecodeAsync(path, codec))).ConfigureAwait(false);

    /// <summary>The lag (in samples, within ±<paramref name="range"/>) at which <paramref name="actual"/> best matches <paramref name="reference"/>.</summary>
    internal static int Lag(float[] reference, float[] actual, int range)
    {
        int best = 0;
        double bestScore = double.NegativeInfinity;
        int length = Math.Min(reference.Length, actual.Length);
        // Every candidate lag is independent: score them in parallel (each a dot product over the whole signal).
        object gate = new();
        Parallel.For(-range, range + 1, () => (Lag: 0, Score: double.NegativeInfinity), (lag, _, local) =>
        {
            double sum = 0;
            for (int n = Math.Max(0, lag); n < Math.Min(length, length + lag); n++) sum += (double)reference[n - lag] * actual[n];
            return sum > local.Score ? (lag, sum) : local;
        }, local =>
        {
            lock (gate)
            {
                if (local.Score > bestScore || local.Score == bestScore && Math.Abs(local.Lag) < Math.Abs(best))
                {
                    bestScore = local.Score;
                    best = local.Lag;
                }
            }
        });
        return best;
    }

    /// <summary>SNR in dB of <paramref name="actual"/> against <paramref name="reference"/> delayed by <paramref name="lag"/>, over [from, to) of actual.</summary>
    internal static double SnrDb(float[] reference, float[] actual, int lag, int from, int to)
    {
        double signal = 0, noise = 0;
        for (int n = Math.Max(from, lag); n < Math.Min(to, Math.Min(actual.Length, reference.Length + lag)); n++)
        {
            double r = reference[n - lag];
            signal += r * r;
            noise += (actual[n] - r) * (actual[n] - r);
        }
        return noise == 0 ? double.PositiveInfinity : 10 * Math.Log10(signal / noise);
    }

    /// <summary>
    /// An 8th-order Butterworth high-pass (four RBJ biquads) of <paramref name="signal"/> at <paramref name="cutoff"/> Hz: isolates the SBR band
    /// above the core Nyquist so its SNR is measured on its own, not drowned by the core.
    /// </summary>
    internal static float[] HighPass(float[] signal, int rate, double cutoff)
    {
        double[] qs = [0.50979558, 0.60134489, 0.89997622, 2.5629154];
        double[] x = Array.ConvertAll(signal, v => (double)v);
        foreach (double q in qs)
        {
            double w = 2 * Math.PI * cutoff / rate, alpha = Math.Sin(w) / (2 * q), cos = Math.Cos(w);
            double a0 = 1 + alpha;
            double b0 = (1 + cos) / 2 / a0, b1 = -(1 + cos) / a0, b2 = (1 + cos) / 2 / a0, a1 = -2 * cos / a0, a2 = (1 - alpha) / a0;
            double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
            for (int n = 0; n < x.Length; n++)
            {
                double y = b0 * x[n] + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
                (x2, x1, y2, y1) = (x1, x[n], y1, y);
                x[n] = y;
            }
        }
        return Array.ConvertAll(x, v => (float)v);
    }
}
