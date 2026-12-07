namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// The fast QMF banks against <see cref="QmfReference"/> (Figures 4.42/4.43), their scale, the analysis→synthesis delay and allocation.
/// Conventions: x[0] / v[0] newest, analysis ×2, synthesis ×1/64, ±1-scale floats.
/// </summary>
[TestFixture]
public sealed class QmfTests
{
    private static float[] Noise(int count, int seed)
    {
        Random random = new(seed);
        float[] samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            // Box-Muller, σ = 1.
            double u1 = 1 - random.NextDouble(), u2 = random.NextDouble();
            samples[i] = (float)(Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2));
        }
        return samples;
    }

    private static double RelativeError(List<double> reference, List<float> actual)
    {
        double rms = 0, worst = 0;
        for (int i = 0; i < reference.Count; i++)
        {
            rms += reference[i] * reference[i];
            worst = Math.Max(worst, Math.Abs(reference[i] - actual[i]));
        }
        rms = Math.Sqrt(rms / reference.Count);
        return rms == 0 ? worst : worst / rms;
    }

    [Test]
    public void Analysis_MatchesTheReference_WithStateCarried()
    {
        float[] input = Noise(32 * 48, 1);
        QmfAnalysis32 fast = new();
        QmfReference reference = new();
        List<double> expected = [];
        List<float> actual = [];
        float[] re = new float[32], im = new float[32];
        double[] rre = new double[32], rim = new double[32];
        for (int slot = 0; slot < 48; slot++)
        {
            fast.Process(input.AsSpan(slot * 32, 32), re, im);
            reference.Analysis(input.AsSpan(slot * 32, 32), rre, rim);
            expected.AddRange(rre);
            expected.AddRange(rim);
            actual.AddRange(re);
            actual.AddRange(im);
        }

        Assert.That(RelativeError(expected, actual), Is.LessThanOrEqualTo(1e-5));
    }

    [Test]
    public void Synthesis_MatchesTheReference_WithStateCarried()
    {
        float[] values = Noise(128 * 48, 2);
        QmfSynthesis64 fast = new();
        QmfReference reference = new();
        List<double> expected = [];
        List<float> actual = [];
        float[] output = new float[64];
        double[] referenceOutput = new double[64];
        for (int slot = 0; slot < 48; slot++)
        {
            ReadOnlySpan<float> re = values.AsSpan(slot * 128, 64), im = values.AsSpan(slot * 128 + 64, 64);
            fast.Process(re, im, output);
            reference.Synthesis([.. re.ToArray().Select(v => (double)v)], [.. im.ToArray().Select(v => (double)v)], referenceOutput);
            expected.AddRange(referenceOutput);
            actual.AddRange(output);
        }

        Assert.That(RelativeError(expected, actual), Is.LessThanOrEqualTo(1e-5));
    }

    [Test]
    public void Analysis_Impulse_MatchesAtEveryInputPhase([Range(0, 31)] int phase)
    {
        QmfAnalysis32 fast = new();
        QmfReference reference = new();
        float[] slotInput = new float[32];
        float[] re = new float[32], im = new float[32];
        double[] rre = new double[32], rim = new double[32];
        List<double> expected = [];
        List<float> actual = [];
        for (int slot = 0; slot < 12; slot++)
        {
            Array.Clear(slotInput);
            if (slot == 1) slotInput[phase] = 1;
            fast.Process(slotInput, re, im);
            reference.Analysis(slotInput, rre, rim);
            expected.AddRange(rre);
            expected.AddRange(rim);
            actual.AddRange(re);
            actual.AddRange(im);
        }

        Assert.That(RelativeError(expected, actual), Is.LessThanOrEqualTo(1e-5));
    }

    [Test]
    public void Synthesis_SingleBin_MatchesForEveryBandAndBothParts([Range(0, 63)] int band)
    {
        foreach (bool imaginary in new[] { false, true })
        {
            QmfSynthesis64 fast = new();
            QmfReference reference = new();
            float[] re = new float[64], im = new float[64], output = new float[64];
            double[] rre = new double[64], rim = new double[64], referenceOutput = new double[64];
            List<double> expected = [];
            List<float> actual = [];
            for (int slot = 0; slot < 12; slot++)
            {
                Array.Clear(re);
                Array.Clear(im);
                Array.Clear(rre);
                Array.Clear(rim);
                if (slot == 0)
                {
                    if (imaginary) { im[band] = 1; rim[band] = 1; }
                    else { re[band] = 1; rre[band] = 1; }
                }
                fast.Process(re, im, output);
                reference.Synthesis(rre, rim, referenceOutput);
                expected.AddRange(referenceOutput);
                actual.AddRange(output);
            }

            Assert.That(RelativeError(expected, actual), Is.LessThanOrEqualTo(1e-5), imaginary ? "X[k] = i" : "X[k] = 1");
        }
    }

    [TestCase(0)]
    [TestCase(5)]
    [TestCase(17)]
    [TestCase(31)]
    public void Analysis_BandCentreCosine_HasPower2048(int band)
    {
        QmfAnalysis32 bank = new();
        float[] slotInput = new float[32];
        float[] re = new float[32], im = new float[32];
        double power = 0;
        int measured = 0;
        for (int slot = 0; slot < 60; slot++)
        {
            for (int i = 0; i < 32; i++) slotInput[i] = (float)Math.Cos(Math.PI * (band + 0.5) * (slot * 32 + i) / 32);
            bank.Process(slotInput, re, im);
            if (slot < 20) continue;
            power += re[band] * re[band] + im[band] * im[band];
            measured++;
        }

        Assert.That(power / measured, Is.EqualTo(2048).Within(1).Percent);
    }

    [Test]
    public void Analysis_WhiteNoise_HasTheAnalyticMeanPower()
    {
        // E|W_k|² = 4σ²Σ c[2n]² over the all-band mean (per-band estimates spread too much to assert one by one).
        double analytic = 0;
        for (int n = 0; n < 320; n++) analytic += 4 * SbrTables.QmfWindow[2 * n] * SbrTables.QmfWindow[2 * n];
        Assert.That(analytic, Is.EqualTo(128).Within(1e-3));
        const int slots = 12000;
        float[] input = Noise(32 * slots, 3);
        QmfAnalysis32 bank = new();
        float[] re = new float[32], im = new float[32];
        double power = 0;
        for (int slot = 0; slot < slots; slot++)
        {
            bank.Process(input.AsSpan(slot * 32, 32), re, im);
            if (slot < 10) continue;
            for (int k = 0; k < 32; k++) power += re[k] * re[k] + im[k] * im[k];
        }

        Assert.That(power / ((slots - 10) * 32), Is.EqualTo(analytic).Within(2).Percent);
    }

    [TestCase(300)]
    [TestCase(1000)]
    [TestCase(3000)]
    [TestCase(7000)]
    [TestCase(10000)]
    public void UpsampleOnly_RoundTrip_IsTheIdealUpsampleDelayed578(int frequency)
    {
        const double rate = 22050;
        const int slots = 120;
        const int delay = 578;
        QmfAnalysis32 analysis = new();
        QmfSynthesis64 synthesis = new();
        float[] slotInput = new float[32];
        float[] re = new float[64], im = new float[64], output = new float[64];
        double[] produced = new double[slots * 64];
        double omega = 2 * Math.PI * frequency / rate;
        for (int slot = 0; slot < slots; slot++)
        {
            for (int i = 0; i < 32; i++) slotInput[i] = (float)Math.Sin(omega * (slot * 32 + i));
            analysis.Process(slotInput, re.AsSpan(0, 32), im.AsSpan(0, 32));
            synthesis.Process(re, im, output);
            for (int i = 0; i < 64; i++) produced[slot * 64 + i] = output[i];
        }
        // The upsampled sine at the output rate, delayed by 578 output samples; measured after both histories have filled.
        double cross = 0, energy = 0;
        int start = 2 * 1280 + delay;
        for (int m = start; m < produced.Length; m++)
        {
            double ideal = Math.Sin(omega * (m - delay) / 2);
            cross += produced[m] * ideal;
            energy += ideal * ideal;
        }
        double gain = cross / energy;
        double signal = 0, error = 0;
        for (int m = start; m < produced.Length; m++)
        {
            double ideal = gain * Math.Sin(omega * (m - delay) / 2);
            signal += ideal * ideal;
            error += (produced[m] - ideal) * (produced[m] - ideal);
        }

        Assert.That(Math.Abs(gain - 1), Is.LessThanOrEqualTo(3e-3), "gain");
        Assert.That(10 * Math.Log10(signal / error), Is.GreaterThanOrEqualTo(60), "SNR dB");
    }

    [Test]
    public void Banks_DoNotAllocatePerSlot()
    {
        QmfAnalysis32 analysis = new();
        QmfSynthesis64 synthesis = new();
        float[] input = Noise(32, 4);
        float[] re = new float[64], im = new float[64], output = new float[64];
        analysis.Process(input, re, im);
        synthesis.Process(re, im, output);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int slot = 0; slot < 1000; slot++)
        {
            analysis.Process(input, re, im);
            synthesis.Process(re, im, output);
        }

        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    [Test]
    public void Reset_ClearsTheHistory()
    {
        QmfAnalysis32 analysis = new();
        QmfSynthesis64 synthesis = new();
        float[] input = Noise(32, 5);
        float[] re = new float[64], im = new float[64], output = new float[64];
        for (int i = 0; i < 7; i++)
        {
            analysis.Process(input, re, im);
            synthesis.Process(re, im, output);
        }
        analysis.Reset();
        synthesis.Reset();
        analysis.Process(new float[32], re, im);
        synthesis.Process(new float[64], new float[64], output);

        Assert.That(re.Take(32).Concat(im.Take(32)).Concat(output), Is.All.Zero);
    }

    [Test]
    public void Synthesis32_MatchesTheReference_WithStateCarried()
    {
        float[] values = Noise(64 * 48, 3);
        QmfSynthesis32 fast = new();
        QmfReference reference = new();
        List<double> expected = [];
        List<float> actual = [];
        float[] output = new float[32];
        double[] referenceOutput = new double[32];
        for (int slot = 0; slot < 48; slot++)
        {
            ReadOnlySpan<float> re = values.AsSpan(slot * 64, 32), im = values.AsSpan(slot * 64 + 32, 32);
            fast.Process(re, im, output);
            reference.Synthesis32([.. re.ToArray().Select(v => (double)v)], [.. im.ToArray().Select(v => (double)v)], referenceOutput);
            expected.AddRange(referenceOutput);
            actual.AddRange(output);
        }

        Assert.That(RelativeError(expected, actual), Is.LessThanOrEqualTo(1e-5));
    }

    [TestCase(300)]
    [TestCase(1000)]
    [TestCase(3000)]
    [TestCase(7000)]
    public void QmfSynthesis32_UnityGainAndDelay(int frequency)
    {
        // Analysis → 32-band synthesis at the same rate: the input delayed by exactly 289 samples (Table 1.27's 481 = 289 + 6 slots × 32),
        // with gain 1 from the printed factors alone.
        const double rate = 44100;
        const int slots = 120;
        const int delay = 289;
        QmfAnalysis32 analysis = new();
        QmfSynthesis32 synthesis = new();
        float[] slotInput = new float[32], re = new float[32], im = new float[32], output = new float[32];
        double[] produced = new double[slots * 32];
        double omega = 2 * Math.PI * frequency / rate;
        for (int slot = 0; slot < slots; slot++)
        {
            for (int i = 0; i < 32; i++) slotInput[i] = (float)Math.Sin(omega * (slot * 32 + i));
            analysis.Process(slotInput, re, im);
            synthesis.Process(re, im, output);
            for (int i = 0; i < 32; i++) produced[slot * 32 + i] = output[i];
        }
        double cross = 0, energy = 0;
        int start = 2 * 640 + delay;
        for (int m = start; m < produced.Length; m++)
        {
            double ideal = Math.Sin(omega * (m - delay));
            cross += produced[m] * ideal;
            energy += ideal * ideal;
        }
        double gain = cross / energy;
        double signal = 0, error = 0;
        for (int m = start; m < produced.Length; m++)
        {
            double ideal = gain * Math.Sin(omega * (m - delay));
            signal += ideal * ideal;
            error += (produced[m] - ideal) * (produced[m] - ideal);
        }

        Assert.That(Math.Abs(gain - 1), Is.LessThanOrEqualTo(3e-3), "gain");
        Assert.That(10 * Math.Log10(signal / error), Is.GreaterThanOrEqualTo(60), "SNR dB");
    }
}
