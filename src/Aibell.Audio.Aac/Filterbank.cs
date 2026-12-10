namespace Aibell.Audio.Aac;

/// <summary>Per-channel IMDCT, windowing and overlap-add (ISO/IEC 14496-3 subclause 4.6.11).</summary>
internal sealed class Filterbank
{
    private const int Long = 1024;
    private const int Short = 128;
    private const float LongScale = 2f / 2048f / 32768f;
    private const float ShortScale = 2f / 256f / 32768f;

    private static readonly float[][] LongWindows = [Windows.Sine(2048), Windows.KaiserBesselDerived(2048, 4)];
    private static readonly float[][] ShortWindows = [Windows.Sine(256), Windows.KaiserBesselDerived(256, 6)];

    private readonly Imdct longTransform;
    private readonly Imdct shortTransform;
    private readonly float[] frame = new float[2 * Long];
    private readonly float[] block = new float[2 * Short];
    private readonly float[] overlap = new float[Long];
    private int previousShape;

    public Filterbank(Imdct longTransform, Imdct shortTransform)
    {
        this.longTransform = longTransform;
        this.shortTransform = shortTransform;
    }

    public void Reset()
    {
        Array.Clear(overlap);
        previousShape = 0;
    }

    /// <summary>The windowed, still aliased second half of the last IMDCT, waiting for the next block's overlap-add (full scale ±1).</summary>
    public ReadOnlySpan<float> Overlap => overlap;

    /// <summary>
    /// The MDCT (ISO/IEC 14496-3 4.6.11.3 analysis, X[k] = 2 Σ z[n] cos(2π/N (n + n0)(k + 1/2))) of 2048 time samples at full scale ±1, windowed
    /// as the next <see cref="Process"/> call with <paramref name="sequence"/> and <paramref name="shape"/> would window them, into 1024 values at
    /// the spectral scale the decoder dequantizes to. Long sequences only (AAC LTP, 4.6.7.3).
    /// </summary>
    public void Forward(ReadOnlySpan<float> time, WindowSequence sequence, int shape, Span<float> spectrum)
    {
        float[] leftLong = LongWindows[previousShape], rightLong = LongWindows[shape];
        float[] shortLeft = ShortWindows[previousShape], shortRight = ShortWindows[shape];
        Span<float> z = frame;
        time[..(2 * Long)].CopyTo(z);
        switch (sequence)
        {
            case WindowSequence.OnlyLong:
                for (int n = 0; n < Long; n++) z[n] *= leftLong[n];
                for (int n = Long; n < 2 * Long; n++) z[n] *= rightLong[n];
                break;
            case WindowSequence.LongStart:
                for (int n = 0; n < Long; n++) z[n] *= leftLong[n];
                for (int n = 1472; n < 1600; n++) z[n] *= shortRight[Short + n - 1472];
                z[1600..].Clear();
                break;
            case WindowSequence.LongStop:
                z[..448].Clear();
                for (int n = 448; n < 576; n++) z[n] *= shortLeft[n - 448];
                for (int n = Long; n < 2 * Long; n++) z[n] *= rightLong[n];
                break;
            default:
                throw new ArgumentException("The MDCT is only taken of long windows.", nameof(sequence));
        }
        // Fold the four quarters (a, b, c, d) into (−c_r − d, a − b_r), whose DCT-IV is the MDCT with n0 = (N/2 + 1)/2.
        const int half = Long / 2;
        Span<float> folded = stackalloc float[Long];
        for (int n = 0; n < half; n++)
        {
            folded[n] = -z[3 * half - 1 - n] - z[3 * half + n];
            folded[half + n] = z[n] - z[Long - 1 - n];
        }
        longTransform.Dct4(folded, spectrum);
        // 2 Σ ... at the decoder's integer spectral scale (the IMDCT divides by 32768).
        for (int k = 0; k < Long; k++) spectrum[k] *= 2f * 32768f;
    }

    /// <summary>Turns 1024 spectral values into 1024 output samples (float, full scale ±1).</summary>
    public void Process(ReadOnlySpan<float> spectrum, WindowSequence sequence, int shape, Span<float> output)
    {
        float[] leftLong = LongWindows[previousShape], rightLong = LongWindows[shape];
        if (sequence == WindowSequence.EightShort)
        {
            Array.Clear(frame);
            float[] leftFirst = ShortWindows[previousShape], current = ShortWindows[shape];
            for (int w = 0; w < 8; w++)
            {
                shortTransform.Transform(spectrum.Slice(w * Short, Short), block, ShortScale);
                float[] left = w == 0 ? leftFirst : current;
                int at = 448 + w * Short;
                for (int n = 0; n < Short; n++) frame[at + n] += block[n] * left[n];
                for (int n = Short; n < 2 * Short; n++) frame[at + n] += block[n] * current[n];
            }
        }
        else
        {
            longTransform.Transform(spectrum, frame, LongScale);
            float[] shortLeft = ShortWindows[previousShape], shortRight = ShortWindows[shape];
            switch (sequence)
            {
                case WindowSequence.OnlyLong:
                    for (int n = 0; n < Long; n++) frame[n] *= leftLong[n];
                    for (int n = Long; n < 2 * Long; n++) frame[n] *= rightLong[n];
                    break;
                case WindowSequence.LongStart:
                    for (int n = 0; n < Long; n++) frame[n] *= leftLong[n];
                    for (int n = 1472; n < 1600; n++) frame[n] *= shortRight[Short + n - 1472];
                    Array.Clear(frame, 1600, 2 * Long - 1600);
                    break;
                default: // LongStop
                    Array.Clear(frame, 0, 448);
                    for (int n = 448; n < 576; n++) frame[n] *= shortLeft[n - 448];
                    for (int n = Long; n < 2 * Long; n++) frame[n] *= rightLong[n];
                    break;
            }
        }
        for (int n = 0; n < Long; n++)
        {
            output[n] = overlap[n] + frame[n];
            overlap[n] = frame[Long + n];
        }
        previousShape = shape;
    }
}
