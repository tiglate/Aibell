namespace Aibell.Audio;

/// <summary>
/// The IMA ADPCM step decoder of the Interactive Multimedia Association's "Recommended Practices for Enhancing Digital Audio Compatibility in
/// Multimedia Systems" (revision 3.00, 1992): a 4-bit code moves a 16-bit predictor by a step from an 89-entry table, and the step index adapts.
/// Shared by the Microsoft IMA ADPCM WAVE layout (format tag 0x0011) and Apple's 'ima4' AIFF-C packets, which differ in how they frame it and in
/// how the step difference is rounded: <see cref="Decode"/> sums shifted steps as the recommended practice does (step/8 + step + step/2 + step/4,
/// each rounded down), <see cref="DecodeExact"/> rounds ((2·code + 1)·step)/8 once. The two differ by a few units; each layout uses the one the
/// reference decoder uses for it (tested sample for sample against it).
/// </summary>
public struct ImaAdpcm
{
    private static readonly short[] Steps =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157,
        173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707,
        1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    ];

    private static readonly sbyte[] IndexChanges = [-1, -1, -1, -1, 2, 4, 6, 8];

    /// <summary>The last decoded sample.</summary>
    public int Predictor { readonly get; private set; }

    /// <summary>The step index, 0 to 88.</summary>
    public int StepIndex { readonly get; private set; }

    public ImaAdpcm(int predictor, int stepIndex)
    {
        Predictor = predictor;
        StepIndex = Math.Clamp(stepIndex, 0, Steps.Length - 1);
    }

    /// <summary>Decodes one 4-bit code (bit 3 is the sign) with the shifted-sum difference and returns the new 16-bit sample.</summary>
    public short Decode(int code)
    {
        int step = Steps[StepIndex];
        int difference = step >> 3;
        if ((code & 4) != 0) difference += step;
        if ((code & 2) != 0) difference += step >> 1;
        if ((code & 1) != 0) difference += step >> 2;
        return Apply(code, difference);
    }

    /// <summary>Decodes one 4-bit code (bit 3 is the sign) with the once-rounded difference and returns the new 16-bit sample.</summary>
    public short DecodeExact(int code) => Apply(code, (2 * (code & 7) + 1) * Steps[StepIndex] >> 3);

    private short Apply(int code, int difference)
    {
        Predictor = Math.Clamp((code & 8) != 0 ? Predictor - difference : Predictor + difference, short.MinValue, short.MaxValue);
        StepIndex = Math.Clamp(StepIndex + IndexChanges[code & 7], 0, Steps.Length - 1);
        return (short)Predictor;
    }
}
