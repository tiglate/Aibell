namespace Aibell.Audio.Aac.Tests;

/// <summary>PS2 step 1: the hybrid filterbank (8.6.4.3, Figures 8.20-8.23), centred on SBR's look-ahead slots (8.A.3).</summary>
[TestFixture]
public sealed class PsHybridTests
{
    private const int Slots = PsHybrid.Slots;
    private const int Stride = PsHybrid.InputStride;

    /// <summary>A continuous complex signal per QMF band, cut into frames of 32 slots plus the 6-slot look-ahead (bands 0..4 only).</summary>
    private static (float[] Re, float[] Im) Frame(Func<int, int, (double Re, double Im)> signal, int frame)
    {
        float[] re = new float[64 * Stride], im = new float[64 * Stride];
        for (int k = 0; k < 64; k++)
        {
            int slots = k < PsHybrid.SplitBands ? Stride : Slots;
            for (int n = 0; n < slots; n++)
            {
                (double r, double i) = signal(k, frame * Slots + n);
                re[k * Stride + n] = (float)r;
                im[k * Stride + n] = (float)i;
            }
        }
        return (re, im);
    }

    private static (double, double) Noise(int k, int t)
    {
        // A deterministic pseudo-random value per (band, time).
        uint h = (uint)(k * 73856093) ^ (uint)(t * 19349663);
        h ^= h >> 13;
        h *= 0x5bd1e995;
        h ^= h >> 15;
        return ((h & 0xffff) / 32768.0 - 1, (h >> 16) / 32768.0 - 1);
    }

    [TestCase(20, 20)]
    [TestCase(34, 34)]
    [TestCase(20, 34)]
    [TestCase(34, 20)]
    public void AnalysisThenAdders_RestoresEveryQmfBandExactly_AcrossFramesAndGridChanges(int first, int second)
    {
        PsHybrid hybrid = new();
        float[] sRe = new float[PsHybrid.Bands34 * Slots], sIm = new float[PsHybrid.Bands34 * Slots];
        float[] yRe = new float[64 * Slots], yIm = new float[64 * Slots];
        for (int frame = 0; frame < 4; frame++)
        {
            int grid = frame < 2 ? first : second;
            (float[] xRe, float[] xIm) = Frame(Noise, frame);
            hybrid.Analyse(xRe, xIm, grid, sRe, sIm);
            PsHybrid.Synthesise(sRe, sIm, grid, yRe, yIm);
            if (frame == 0) continue; // the first frame starts from a zero history
            double worst = 0;
            for (int k = 0; k < 64; k++)
            {
                for (int n = 0; n < Slots; n++)
                {
                    worst = Math.Max(worst, Math.Abs(yRe[k * Slots + n] - xRe[k * Stride + n]));
                    worst = Math.Max(worst, Math.Abs(yIm[k * Slots + n] - xIm[k * Stride + n]));
                }
            }
            Assert.That(worst, Is.LessThan(1e-5), $"frame {frame}, grid {grid}");
        }
    }

    [TestCase(34, PsHybrid.Bands34)]
    [TestCase(20, PsHybrid.Bands20)]
    [TestCase(10, PsHybrid.Bands20)]
    public void HybridBandCounts(int stereoBands, int bands)
    {
        Assert.That(PsHybrid.Bands(stereoBands), Is.EqualTo(bands));
        Assert.That(PsHybrid.QmfOf(bands - 1, stereoBands), Is.EqualTo(63));
    }

    /// <summary>Energy per hybrid band in the second frame for a complex tone of angular frequency <paramref name="omega"/> in QMF band <paramref name="qmf"/>.</summary>
    private static double[] ToneEnergy(int qmf, double omega, int grid)
    {
        PsHybrid hybrid = new();
        float[] sRe = new float[PsHybrid.Bands34 * Slots], sIm = new float[PsHybrid.Bands34 * Slots];
        double[] energy = new double[PsHybrid.Bands(grid)];
        for (int frame = 0; frame < 2; frame++)
        {
            (float[] xRe, float[] xIm) = Frame((k, t) => k == qmf ? (Math.Cos(omega * t), Math.Sin(omega * t)) : (0, 0), frame);
            hybrid.Analyse(xRe, xIm, grid, sRe, sIm);
        }
        for (int k = 0; k < energy.Length; k++)
        {
            for (int n = 0; n < Slots; n++) energy[k] += sRe[k * Slots + n] * sRe[k * Slots + n] + sIm[k * Slots + n] * sIm[k * Slots + n];
        }
        return energy;
    }

    // Figure 8.20: QMF 0's Type A filter q is centred at 2π(q + ½)/8, so q = 0 (π/8) → s2, q = 1 → s3, q = 2 and q = 5 → s4, q = 3 and q = 4 → s5,
    // q = 6 (−3π/8) → s0, q = 7 (−π/8) → s1; QMF 1's Type B pair: q = 0 (around 0) → s7, q = 1 (around π) → s6.
    [TestCase(0, 1.0 / 8, 2)]
    [TestCase(0, 3.0 / 8, 3)]
    [TestCase(0, 5.0 / 8, 4)]
    [TestCase(0, -5.0 / 8, 4)]
    [TestCase(0, 7.0 / 8, 5)]
    [TestCase(0, -3.0 / 8, 0)]
    [TestCase(0, -1.0 / 8, 1)]
    [TestCase(1, 0.0, 7)]
    [TestCase(1, 1.0, 6)]
    [TestCase(2, 0.0, 8)]
    [TestCase(2, 1.0, 9)]
    [TestCase(3, 0.3, 10)]
    public void Grid20_ToneLandsInTheFigure8_20Band(int qmf, double omegaOverPi, int expected)
    {
        double[] energy = ToneEnergy(qmf, omegaOverPi * Math.PI, 20);
        int peak = Array.IndexOf(energy, energy.Max());
        Assert.That(peak, Is.EqualTo(expected));
        Assert.That(energy[peak] / energy.Sum(), Is.GreaterThan(0.9));
    }

    // Figure 8.22: QMF p's Type A filters q = 0..Q−1 feed consecutive hybrid bands; q is centred at 2π(q + ½)/Q.
    [TestCase(0, 12, 0)]
    [TestCase(0, 12, 5)]
    [TestCase(0, 12, 11)]
    [TestCase(1, 8, 3)]
    [TestCase(2, 4, 1)]
    [TestCase(4, 4, 3)]
    public void Grid34_ToneLandsInItsSubSubband(int qmf, int count, int q)
    {
        int[] first = [0, 12, 20, 24, 28];
        double omega = 2 * Math.PI * (q + 0.5) / count;
        double[] energy = ToneEnergy(qmf, omega, 34);
        Assert.That(Array.IndexOf(energy, energy.Max()), Is.EqualTo(first[qmf] + q));
    }
}
