namespace Aibell.Audio.Aac;

/// <summary>
/// Hand-entered SBR constants of ISO/IEC 14496-3:2009 subclause 4.6.18, each with its page. Arrays are <c>static readonly</c> (a
/// <c>ReadOnlySpan&lt;T&gt;</c> collection literal of a non-byte type allocates in Debug builds).
/// </summary>
internal static class SbrConstants
{
    /// <summary>ε, the (1 + C) term of the noise and sinusoid level formulas (4.6.18.2.5, p222).</summary>
    public const double Epsilon = 1.0;

    /// <summary>NOISE_FLOOR_OFFSET (4.6.18.2.5, p222).</summary>
    public const int NoiseFloorOffset = 6;

    /// <summary>RATE, QMF subband samples per time slot (4.6.18.2.5, p222).</summary>
    public const int Rate = 2;

    /// <summary>t_HFGen, the HF generator look-back in QMF slots (4.6.18.6, p720).</summary>
    public const int HfGenerationOffset = 8;

    /// <summary>t_HFAdj, the HF adjuster offset in QMF slots (4.6.18.6, p720).</summary>
    public const int HfAdjustmentOffset = 2;

    /// <summary>ε_Inv, the covariance-method regularisation of the inverse filter (4.6.18.6.2, p724).</summary>
    public const double EpsilonInverse = 1e-6;

    /// <summary>
    /// ε0 of the limiter and boost (4.6.18.7.5, p730) as the examined decoder's float path uses it (Errata D11): 2^-23, the single-precision
    /// machine epsilon. Not <see cref="float.Epsilon"/> (the smallest denormal).
    /// </summary>
    public const double Epsilon0 = 1.1920929e-7;

    /// <summary>ε0 as ISO prints it (p730); kept only for the conformance note (Errata D11).</summary>
    public const double Epsilon0Iso = 1e-12;

    /// <summary>G_BoostMax, the cap on the boost factor (4.6.18.7.5, p731).</summary>
    public const double BoostMax = 1.584893192;

    /// <summary>The cap on G_Max (4.6.18.7.5, p730): 10^5.</summary>
    public const double GainMax = 1e5;

    /// <summary>panOffset[bs_amp_res] for coupled envelope and noise data (4.6.18.2.6, p223).</summary>
    public static readonly int[] PanOffset = [24, 12];

    /// <summary>limGain[bs_limiter_gains] (4.6.18.7.5, p730).</summary>
    public static readonly double[] LimiterGain = [0.70795, 1.0, 1.41254, 1e10];

    /// <summary>limiterBandsPerOctave[bs_limiter_bands - 1] (4.6.18.3.5, p706).</summary>
    public static readonly double[] LimiterBandsPerOctave = [1.2, 2, 3];

    /// <summary>h_Smooth, the gain and noise smoothing filter (4.6.18.7.6, p731).</summary>
    public static readonly double[] SmoothingFilter = [0.33333333333333, 0.30150283239582, 0.21816949906249, 0.11516383427084, 0.03183050093751];

    /// <summary>φ_Re,sin and φ_Im,sin, the sinusoid phase sequence (4.6.18.7.6, p732).</summary>
    public static readonly float[] SinePhaseRe = [1, 0, -1, 0];

    /// <inheritdoc cref="SinePhaseRe"/>
    public static readonly float[] SinePhaseIm = [0, 1, 0, -1];

    /// <summary>
    /// newBw[bs_invf_mode′ * 4 + bs_invf_mode] (Table 4.175, p725): row = the previous frame's mode, column = the current one
    /// (Off, Low, Intermediate, Strong).
    /// </summary>
    public static readonly double[] NewBandwidth =
    [
        0.0, 0.6, 0.9, 0.98,
        0.6, 0.75, 0.9, 0.98,
        0.0, 0.75, 0.9, 0.98,
        0.0, 0.75, 0.9, 0.98
    ];

    /// <summary>Largest absolute value of each SBR codebook (Table 4.A.78, p825), in <see cref="SbrCodebooks"/> order.</summary>
    public static readonly int[] CodebookLav = [60, 60, 24, 24, 31, 31, 12, 12, 31, 12];

    /// <summary>
    /// The 12 internal SBR rates the frequency tables accept (Errata D8; P43 maps a supported nominal core rate onto them). The Table 4.82
    /// nominal mapping is only a documentation constant for an ISO mode.
    /// </summary>
    public static readonly int[] InternalRates = [16000, 22050, 24000, 32000, 44100, 48000, 64000, 88200, 96000, 128000, 176400, 192000];

    /// <summary>
    /// offset(bs_start_freq) rows of the k0 formula (4.6.18.3.2, p701): FsSBR = 16000, 22050, 24000, 32000, 44100..64000, above 64000.
    /// </summary>
    public static readonly sbyte[][] StartOffsets =
    [
        [-8, -7, -6, -5, -4, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7],
        [-5, -4, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13],
        [-5, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 16],
        [-6, -4, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 16],
        [-4, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 16, 20],
        [-2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 16, 20, 24]
    ];

    // Header defaults applied when bs_header_extra_1/2 is 0 (Tables 4.105-4.111, p589-590; Note 3; Errata C3).
    public const int DefaultFreqScale = 2;
    public const int DefaultAlterScale = 1;
    public const int DefaultNoiseBands = 2;
    public const int DefaultLimiterBands = 2;
    public const int DefaultLimiterGains = 2;
    public const int DefaultInterpolFreq = 1;
    public const int DefaultSmoothingMode = 1;
}
