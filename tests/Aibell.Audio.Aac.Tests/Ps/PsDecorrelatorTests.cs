using System.Numerics;

namespace Aibell.Audio.Aac.Tests;

/// <summary>PS2 step 2: the decorrelator (8.6.4.5) against a direct-form evaluation of H_k(z), and the transient attenuator.</summary>
[TestFixture]
public sealed class PsDecorrelatorTests
{
    private const int Slots = PsFrame.Slots;

    /// <summary>The impulse response of H_k(z) = z^−2·φ(k)·Π (Q z^−d − a g)/(1 − a g Q z^−d), by polynomial difference equations in double.</summary>
    private static Complex[] Reference(int k, int stereoBands, int length)
    {
        int cutoff = stereoBands == 34 ? 32 : 10;
        double centre = PsTables.Centre(k, stereoBands);
        double slope = k > cutoff ? Math.Max(0, 1 - 0.05 * (k - cutoff)) : 1;
        Complex[] numerator = [Complex.One], denominator = [Complex.One];
        double[] a = [0.65143905753106, 0.56471812200776, 0.48954165955695];
        int[] d = [3, 4, 5];
        double[] q = [0.43, 0.75, 0.347];
        for (int m = 0; m < 3; m++)
        {
            Complex qm = Complex.FromPolarCoordinates(1, -Math.PI * q[m] * centre);
            double ag = a[m] * slope;
            Complex[] num = new Complex[d[m] + 1], den = new Complex[d[m] + 1];
            num[0] = -ag;
            num[d[m]] = qm;
            den[0] = 1;
            den[d[m]] = -ag * qm;
            numerator = Multiply(numerator, num);
            denominator = Multiply(denominator, den);
        }
        Complex phi = Complex.FromPolarCoordinates(1, -Math.PI * 0.39 * centre);
        Complex[] y = new Complex[length];
        for (int n = 0; n < length; n++)
        {
            // x = phi·δ(n − 2)
            Complex acc = 0;
            int at = n - 2;
            if (at >= 0 && at < numerator.Length) acc += numerator[at] * phi;
            for (int j = 1; j < denominator.Length && j <= n; j++) acc -= denominator[j] * y[n - j];
            y[n] = acc;
        }
        return y;
    }

    private static Complex[] Multiply(Complex[] x, Complex[] y)
    {
        Complex[] r = new Complex[x.Length + y.Length - 1];
        for (int i = 0; i < x.Length; i++)
        {
            for (int j = 0; j < y.Length; j++) r[i + j] += x[i] * y[j];
        }
        return r;
    }

    private static Complex[] Response(int k, int stereoBands, int frames)
    {
        PsDecorrelator decorrelator = new() { TransientReduction = false };
        int bands = PsHybrid.Bands(stereoBands);
        float[] sRe = new float[bands * Slots], sIm = new float[bands * Slots], dRe = new float[bands * Slots], dIm = new float[bands * Slots];
        Complex[] y = new Complex[frames * Slots];
        for (int f = 0; f < frames; f++)
        {
            Array.Clear(sRe);
            if (f == 0) sRe[k * Slots] = 1;
            decorrelator.Process(sRe, sIm, stereoBands, dRe, dIm);
            for (int n = 0; n < Slots; n++) y[f * Slots + n] = new Complex(dRe[k * Slots + n], dIm[k * Slots + n]);
        }
        return y;
    }

    [TestCase(20, 0)]
    [TestCase(20, 9)]
    [TestCase(20, 15)]
    [TestCase(20, 29)]
    [TestCase(34, 0)]
    [TestCase(34, 11)]
    [TestCase(34, 40)]
    [TestCase(34, 49)]
    public void AllpassBands_MatchTheClosedForm(int stereoBands, int k)
    {
        Complex[] got = Response(k, stereoBands, 3);
        Complex[] want = Reference(k, stereoBands, got.Length);
        double worst = got.Zip(want, (g, w) => (g - w).Magnitude).Max();
        Assert.That(worst, Is.LessThan(1e-5));
        // An all-pass keeps the energy of the impulse (most of it within three frames for these decays).
        Assert.That(got.Sum(c => c.Magnitude * c.Magnitude), Is.EqualTo(1).Within(0.02));
    }

    [TestCase(20, 30, 14)]
    [TestCase(20, 41, 14)]
    [TestCase(20, 42, 1)]
    [TestCase(20, 70, 1)]
    [TestCase(34, 50, 14)]
    [TestCase(34, 61, 14)]
    [TestCase(34, 62, 1)]
    [TestCase(34, 90, 1)]
    public void UpperBands_AreAPureDelay(int stereoBands, int k, int delay)
    {
        Complex[] got = Response(k, stereoBands, 2);
        for (int n = 0; n < got.Length; n++) Assert.That(got[n].Real, Is.EqualTo(n == delay ? 1 : 0), $"n = {n}");
    }

    [Test]
    public void TransientRatio_IsOneForSteadyPower_AndDucksAfterADrop()
    {
        PsDecorrelator decorrelator = new();
        int bands = PsHybrid.Bands20;
        float[] sRe = new float[bands * Slots], sIm = new float[bands * Slots], dRe = new float[bands * Slots], dIm = new float[bands * Slots];
        Array.Fill(sRe, 1f);
        for (int f = 0; f < 3; f++) decorrelator.Process(sRe, sIm, 20, dRe, dIm);
        Assert.That(decorrelator.TransientGain.AsSpan(0, 20 * Slots).ToArray(), Is.All.EqualTo(1f), "steady power");

        // The power falls by 40 dB: the decaying peak outweighs the smoothed power, so the decorrelated path is attenuated.
        Array.Fill(sRe, 0.01f);
        decorrelator.Process(sRe, sIm, 20, dRe, dIm);
        float[] band = decorrelator.TransientGain.AsSpan(5 * Slots, Slots).ToArray();
        Assert.That(band[0], Is.EqualTo(1f), "the drop is not yet seen through the smoothing");
        Assert.That(band.Min(), Is.LessThan(0.5f));
    }

    [Test]
    public void PartialReset_ZeroesTheStateOfTheUpperBands()
    {
        PsDecorrelator decorrelator = new() { TransientReduction = false };
        int bands = PsHybrid.Bands34;
        float[] sRe = new float[bands * Slots], sIm = new float[bands * Slots], dRe = new float[bands * Slots], dIm = new float[bands * Slots];
        Array.Fill(sRe, 1f);
        decorrelator.Process(sRe, sIm, 34, dRe, dIm);
        decorrelator.ResetFrom(67, 34);
        Array.Clear(sRe);
        decorrelator.Process(sRe, sIm, 34, dRe, dIm);

        for (int k = 0; k < bands; k++)
        {
            double energy = 0;
            for (int n = 0; n < Slots; n++) energy += dRe[k * Slots + n] * dRe[k * Slots + n] + dIm[k * Slots + n] * dIm[k * Slots + n];
            if (k >= 67) Assert.That(energy, Is.Zero, $"k = {k}");
            else if (k is >= 50 and < 62 or < 40) Assert.That(energy, Is.GreaterThan(0), $"k = {k} keeps its tail");
        }
    }
}
