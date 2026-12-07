namespace Aibell.Audio.Aac;

/// <summary>PS constants and maps of 8.6.4.5-8.6.4.6 (Tables 8.39-8.43, 8.48, 8.49), transcribed from the page images.</summary>
internal static class PsTables
{
    /// <summary>
    /// b(k): the parameter (stereo) band of hybrid band k for the 10/20 grid (Table 8.48, p1160); negative values −(b + 1) mark the starred
    /// entries, whose matrix is conjugated (k = 0 → 1*, k = 1 → 0*).
    /// </summary>
    public static readonly int[] Band20 = Expand(
    [
        (0, -2), (1, -1), (2, 0), (3, 1), (4, 2), (5, 3), (6, 4), (7, 5), (8, 6), (9, 7), (10, 8), (11, 9), (12, 10), (13, 11), (14, 12), (15, 13),
        (16, 14), (18, 15), (21, 16), (25, 17), (30, 18), (42, 19),
    ], PsHybrid.Bands20);

    /// <summary>b(k) for the 34 grid (Table 8.49, p1161), with k = 9, 10, 11 → 2*, 1*, 0*. The non-monotonic entries are as printed.</summary>
    public static readonly int[] Band34 = Expand(
    [
        (0, 0), (1, 1), (2, 2), (3, 3), (4, 4), (5, 5), (6, 6), (8, 7), (9, -3), (10, -2), (11, -1), (12, 10), (14, 4), (15, 5), (16, 6), (17, 7),
        (18, 8), (19, 9), (20, 10), (21, 11), (22, 12), (23, 9), (24, 14), (25, 11), (26, 12), (27, 13), (28, 14), (29, 15), (30, 16), (31, 13),
        (32, 16), (33, 17), (34, 18), (35, 19), (36, 20), (37, 21), (38, 22), (40, 23), (42, 24), (44, 25), (46, 26), (48, 27), (51, 28),
        (54, 29), (57, 30), (60, 31), (64, 32), (68, 33),
    ], PsHybrid.Bands34);

    /// <summary>The parameter band of hybrid band <paramref name="k"/> (conjugation dropped).</summary>
    public static int ParameterBand(int[] map, int k) => map[k] < 0 ? -map[k] - 1 : map[k];

    public static bool Conjugated(int[] map, int k) => map[k] < 0;

    // Table 8.39: all-pass link coefficients and delays.
    public static ReadOnlySpan<double> LinkCoefficient => [0.65143905753106, 0.56471812200776, 0.48954165955695];
    public static ReadOnlySpan<int> LinkDelay => [3, 4, 5];

    // Table 8.42 and the constant q_φ.
    public static ReadOnlySpan<double> FractionalDelay => [0.43, 0.75, 0.347];
    public const double PhiFractionalDelay = 0.39;

    /// <summary>Table 8.43.</summary>
    public const double PeakDecay = 0.76592833836465;

    public const double DecaySlope = 0.05;
    public const double SmoothCoefficient = 0.25;
    public const double TransientImpact = 1.5;

    // Tables 8.40 / 8.41: f_center for the hybrid bands below the formula range.
    private static readonly double[] Centre20 = [-3 / 8.0, -1 / 8.0, 1 / 8.0, 3 / 8.0, 5 / 8.0, 7 / 8.0, 5 / 4.0, 7 / 4.0, 9 / 4.0, 11 / 4.0];

    private static readonly double[] Centre34 =
    [
        1 / 12.0, 3 / 12.0, 5 / 12.0, 7 / 12.0, 9 / 12.0, 11 / 12.0, 13 / 12.0, 15 / 12.0, 17 / 12.0, -5 / 12.0, -3 / 12.0, -1 / 12.0,
        17 / 8.0, 19 / 8.0, 5 / 8.0, 7 / 8.0, 9 / 8.0, 11 / 8.0, 13 / 8.0, 15 / 8.0, 9 / 4.0, 11 / 4.0, 13 / 4.0, 7 / 4.0, 17 / 4.0, 11 / 4.0,
        13 / 4.0, 15 / 4.0, 17 / 4.0, 19 / 4.0, 21 / 4.0, 15 / 4.0,
    ];

    /// <summary>f_center(k) (Tables 8.40/8.41, then k + ½ − 7 or k + ½ − 27).</summary>
    public static double Centre(int k, int stereoBands) => stereoBands == 34
        ? k < Centre34.Length ? Centre34[k] : k + 0.5 - 27
        : k < Centre20.Length ? Centre20[k] : k + 0.5 - 7;

    private static int[] Expand((int First, int Value)[] runs, int count)
    {
        int[] map = new int[count];
        for (int r = 0; r < runs.Length; r++)
        {
            int end = r + 1 < runs.Length ? runs[r + 1].First : count;
            for (int k = runs[r].First; k < end; k++) map[k] = runs[r].Value;
        }
        return map;
    }
}
