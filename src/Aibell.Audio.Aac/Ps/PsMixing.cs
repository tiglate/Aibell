namespace Aibell.Audio.Aac;

/// <summary>
/// Cue dequantisation, index mapping and the Ra/Rb mixing matrices of 8.6.4.6 (p1154-1159; Tables 8.25-8.28, 8.45, 8.46), read from the
/// page images.
/// </summary>
internal static class PsMixing
{
    // Table 8.25 (default IID grid, indices −7..7) and Table 8.26 (fine, −15..15), in dB.
    private static readonly double[] IidCoarse = [-25, -18, -14, -10, -7, -4, -2, 0, 2, 4, 7, 10, 14, 18, 25];

    private static readonly double[] IidFine =
    [
        -50, -45, -40, -35, -30, -25, -22, -19, -16, -13, -10, -8, -6, -4, -2, 0, 2, 4, 6, 8, 10, 13, 16, 19, 22, 25, 30, 35, 40, 45, 50,
    ];

    // Table 8.28.
    private static readonly double[] Icc = [1, 0.937, 0.84118, 0.60092, 0.36764, 0, -0.589, -1];

    /// <summary>The 20-band index pairs averaged into each of the 34 bands (Table 8.45); equal pairs copy.</summary>
    private static readonly (int A, int B)[] To34 =
    [
        (0, 0), (0, 1), (1, 1), (2, 2), (2, 3), (3, 3), (4, 4), (4, 4), (5, 5), (5, 5), (6, 6), (7, 7), (8, 8), (8, 8), (9, 9), (9, 9), (10, 10),
        (11, 11), (12, 12), (13, 13), (14, 14), (14, 14), (15, 15), (15, 15), (16, 16), (16, 16), (17, 17), (17, 17), (18, 18), (18, 18),
        (18, 18), (18, 18), (19, 19), (19, 19),
    ];

    public static double IidDb(int index, bool fine) => fine ? IidFine[index + 15] : IidCoarse[index + 7];

    public static double Rho(int index) => Icc[index];

    /// <summary>
    /// Maps <paramref name="count"/> coded indices onto <paramref name="target"/> (20 or 34) stereo bands: 10 → 20 by duplication, 20 → 34 by
    /// Table 8.45 with ANSI-C integer averaging (truncation toward zero, as C# <c>/</c>), 10 → 34 through 20.
    /// </summary>
    public static void MapIndices(ReadOnlySpan<int> source, int count, int target, Span<int> destination)
    {
        Span<int> twenty = stackalloc int[20];
        scoped ReadOnlySpan<int> from = source;
        if (count == 10)
        {
            for (int b = 0; b < 20; b++) twenty[b] = source[b / 2];
            from = twenty;
            count = 20;
        }
        if (count == target)
        {
            from[..target].CopyTo(destination);
            return;
        }
        // count 20, target 34 (a 34-count family always selects the 34 grid, Table 8.44).
        for (int b = 0; b < 34; b++) destination[b] = (from[To34[b].A] + from[To34[b].B]) / 2;
    }

    /// <summary>
    /// Expands <paramref name="count"/> coded phase indices (5, 11 or 17, Table 8.24) onto the phase positions of the stereo grid (11 for 20 bands,
    /// 17 for 34): as the IID mapping restricted to the phase range (8.6.4.6.1), positions without a coded source carry 0 (Review G21).
    /// </summary>
    public static void MapPhases(ReadOnlySpan<int> source, int count, int stereoBands, Span<int> destination)
    {
        if (count == 17)
        {
            source[..17].CopyTo(destination);
            return;
        }
        Span<int> twenty = stackalloc int[20];
        for (int b = 0; b < 20; b++) twenty[b] = count == 5 ? b < 10 ? source[b / 2] : 0 : b < count ? source[b] : 0;
        if (stereoBands == 34)
        {
            for (int b = 0; b < 17; b++) destination[b] = (twenty[To34[b].A] + twenty[To34[b].B]) / 2;
        }
        else twenty[..11].CopyTo(destination);
    }

    // Table 8.31: index·π/4, as unit phasors.
    private static readonly double[] PhaseCos = [.. Enumerable.Range(0, 8).Select(i => Math.Cos(i * Math.PI / 4))];
    private static readonly double[] PhaseSin = [.. Enumerable.Range(0, 8).Select(i => Math.Sin(i * Math.PI / 4))];

    /// <summary>∠{¼·e^(jφ(e−1)) + ½·e^(jφ(e)) + e^(jφ(e+1))} on Table 8.31 indices (8.6.4.6.3.2, Errata D16).</summary>
    public static double Smooth(int older, int old, int current) => Math.Atan2(
        0.25 * PhaseSin[older] + 0.5 * PhaseSin[old] + PhaseSin[current],
        0.25 * PhaseCos[older] + 0.5 * PhaseCos[old] + PhaseCos[current]);

    /// <summary>Table 8.45 on coefficients (grid change 20 → 34, Table 8.47): h substituted for idx.</summary>
    public static double Map20To34(ReadOnlySpan<double> h, int b) => (h[To34[b].A] + h[To34[b].B]) / 2;

    /// <summary>Table 8.46 on coefficients (grid change 34 → 20).</summary>
    public static double Map34To20(ReadOnlySpan<double> h, int b) => b switch
    {
        0 => (2 * h[0] + h[1]) / 3,
        1 => (h[1] + 2 * h[2]) / 3,
        2 => (2 * h[3] + h[4]) / 3,
        3 => (h[4] + 2 * h[5]) / 3,
        4 => (h[6] + h[7]) / 2,
        5 => (h[8] + h[9]) / 2,
        6 => h[10],
        7 => h[11],
        8 => (h[12] + h[13]) / 2,
        9 => (h[14] + h[15]) / 2,
        10 => h[16],
        11 => h[17],
        12 => h[18],
        13 => h[19],
        14 => (h[20] + h[21]) / 2,
        15 => (h[22] + h[23]) / 2,
        16 => (h[24] + h[25]) / 2,
        17 => (h[26] + h[27]) / 2,
        18 => (h[28] + h[29] + h[30] + h[31]) / 4,
        _ => (h[32] + h[33]) / 2,
    };

    /// <summary>
    /// h11, h12, h21, h22 for one stereo band (8.6.4.6.2): c = 10^(IID/20); Ra from α = ½·arccos ρ and β = α(c1 − c2)/√2, or Rb with ρ clamped to
    /// 0.05, α = ½·arctan(2cρ/(c² − 1)) (π/4 at c = 1) reduced modulo π/2, μ and γ.
    /// </summary>
    public static (double H11, double H12, double H21, double H22) Matrix(double iidDb, double rho, bool rb)
    {
        double c = Math.Pow(10, iidDb / 20);
        if (!rb)
        {
            double norm = Math.Sqrt(1 + c * c);
            double c1 = Math.Sqrt(2) / norm, c2 = Math.Sqrt(2) * c / norm;
            double alpha = 0.5 * Math.Acos(rho);
            double beta = alpha * (c1 - c2) / Math.Sqrt(2);
            return (Math.Cos(alpha + beta) * c2, Math.Cos(beta - alpha) * c1, Math.Sin(alpha + beta) * c2, Math.Sin(beta - alpha) * c1);
        }
        rho = Math.Max(rho, 0.05);
        double a = c != 1 ? 0.5 * Math.Atan(2 * c * rho / (c * c - 1)) : Math.PI / 4;
        a -= Math.Floor(a / (Math.PI / 2)) * (Math.PI / 2);
        double sum = c + 1 / c;
        double mu = 1 + (4 * rho * rho - 4) / (sum * sum);
        double root = Math.Sqrt(mu);
        double gamma = Math.Atan(Math.Sqrt((1 - root) / (1 + root)));
        double s2 = Math.Sqrt(2);
        return (s2 * Math.Cos(a) * Math.Cos(gamma), s2 * Math.Sin(a) * Math.Cos(gamma), -s2 * Math.Sin(a) * Math.Sin(gamma), s2 * Math.Cos(a) * Math.Sin(gamma));
    }
}
