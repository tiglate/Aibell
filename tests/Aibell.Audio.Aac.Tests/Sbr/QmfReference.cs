namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// The QMF banks of ISO/IEC 14496-3 Figures 4.42 (analysis, p716) and 4.43 (64-band synthesis, p717) written out step by step in double,
/// O(N²), as the oracle for the fast banks. Conventions: x[0] and v[0] are the newest values; analysis scale 2 and synthesis scale 1/64 as
/// printed; no extra phase (4.6.18.4.4).
/// </summary>
internal sealed class QmfReference
{
    private readonly double[] x = new double[320];
    private readonly double[] v = new double[1280];
    private readonly double[] v32 = new double[640];

    public void Analysis(ReadOnlySpan<float> input, double[] re, double[] im)
    {
        double[] c = SbrTables.QmfWindow;
        // 1. Shift the samples in x by 32 positions; the oldest 32 are discarded. New samples go to x[31] .. x[0] (x[0] newest).
        for (int n = 319; n >= 32; n--) x[n] = x[n - 32];
        for (int n = 31; n >= 0; n--) x[n] = input[31 - n];
        // 2. z(n) = x(n)·c(2n).
        double[] z = new double[320];
        for (int n = 0; n < 320; n++) z[n] = x[n] * c[2 * n];
        // 3. u(n) = Σ_{j=0}^{4} z(n + 64j).
        double[] u = new double[64];
        for (int n = 0; n < 64; n++)
        {
            for (int j = 0; j < 5; j++) u[n] += z[n + 64 * j];
        }
        // 4. W(k) = Σ_n 2·u(n)·exp(iπ(k + 0.5)(2n − 0.5)/64).
        for (int k = 0; k < 32; k++)
        {
            double sumRe = 0, sumIm = 0;
            for (int n = 0; n < 64; n++)
            {
                double angle = Math.PI * (k + 0.5) * (2 * n - 0.5) / 64;
                sumRe += 2 * u[n] * Math.Cos(angle);
                sumIm += 2 * u[n] * Math.Sin(angle);
            }
            re[k] = sumRe;
            im[k] = sumIm;
        }
    }

    /// <summary>Returns the 128 new v values as well, for the single-bin tests.</summary>
    public double[] Synthesis(ReadOnlySpan<double> re, ReadOnlySpan<double> im, double[] output)
    {
        double[] c = SbrTables.QmfWindow;
        // 1. Shift the samples in v by 128 positions.
        for (int n = 1279; n >= 128; n--) v[n] = v[n - 128];
        // 2. v(n) = Σ_k Re{X(k)/64 · exp(iπ(k + 0.5)(2n − 255)/128)}, 0 ≤ n < 128.
        double[] fresh = new double[128];
        for (int n = 0; n < 128; n++)
        {
            double sum = 0;
            for (int k = 0; k < 64; k++)
            {
                double angle = Math.PI * (k + 0.5) * (2 * n - 255) / 128;
                sum += (re[k] * Math.Cos(angle) - im[k] * Math.Sin(angle)) / 64;
            }
            v[n] = fresh[n] = sum;
        }
        // 3. g(128n + k) = v(256n + k), g(128n + 64 + k) = v(256n + 192 + k), 0 ≤ n ≤ 4, 0 ≤ k < 64.
        double[] g = new double[640];
        for (int n = 0; n < 5; n++)
        {
            for (int k = 0; k < 64; k++)
            {
                g[128 * n + k] = v[256 * n + k];
                g[128 * n + 64 + k] = v[256 * n + 192 + k];
            }
        }
        // 4. w(n) = g(n)·c(n); 5. output(k) = Σ_{n=0}^{9} w(64n + k).
        for (int k = 0; k < 64; k++)
        {
            double sum = 0;
            for (int n = 0; n < 10; n++) sum += g[64 * n + k] * c[64 * n + k];
            output[k] = sum;
        }
        return fresh;
    }

    /// <summary>The 32-band downsampled synthesis of Figure 4.44 (p718), step by step.</summary>
    public void Synthesis32(ReadOnlySpan<double> re, ReadOnlySpan<double> im, double[] output)
    {
        double[] c = SbrTables.QmfWindow;
        // 1. Shift the samples in v by 64 positions.
        for (int n = 639; n >= 64; n--) v32[n] = v32[n - 64];
        // 2. v(n) = Σ_{k<32} Re{X(k)/64 · exp(iπ(k + 0.5)(2n − 127.5)/64)}, 0 ≤ n < 64.
        for (int n = 0; n < 64; n++)
        {
            double sum = 0;
            for (int k = 0; k < 32; k++)
            {
                double angle = Math.PI * (k + 0.5) * (2 * n - 127.5) / 64;
                sum += (re[k] * Math.Cos(angle) - im[k] * Math.Sin(angle)) / 64;
            }
            v32[n] = sum;
        }
        // 3. g(64n + k) = v(128n + k), g(64n + 32 + k) = v(128n + 96 + k), 0 ≤ n ≤ 4, 0 ≤ k < 32.
        double[] g = new double[320];
        for (int n = 0; n < 5; n++)
        {
            for (int k = 0; k < 32; k++)
            {
                g[64 * n + k] = v32[128 * n + k];
                g[64 * n + 32 + k] = v32[128 * n + 96 + k];
            }
        }
        // 4. w(n) = g(n)·c(2n); 5. output(k) = Σ_{n=0}^{9} w(32n + k).
        for (int k = 0; k < 32; k++)
        {
            double sum = 0;
            for (int n = 0; n < 10; n++) sum += g[32 * n + k] * c[2 * (32 * n + k)];
            output[k] = sum;
        }
    }
}
