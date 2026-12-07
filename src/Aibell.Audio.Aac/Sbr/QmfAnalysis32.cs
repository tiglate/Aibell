using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Aibell.Audio.Aac;

/// <summary>
/// The 32-band complex QMF analysis bank of ISO/IEC 14496-3 subclause 4.6.18.4.1 (p714, Figure 4.42 p716), one 32-sample time slot per call.
/// </summary>
/// <remarks>
/// <para>Conventions (shared with <see cref="QmfSynthesis64"/> and the test reference): x[0] is the newest sample; the scale factor 2 of
/// step 3 lives in the kernel; the bank works on ±1-scale floats (the 16-bit scale is applied by the SBR processor only).</para>
/// <para>Fast form: the 64×32 complex modulation of step 3 is a precomputed kernel applied as a SIMD matrix product (2048 multiply-adds per
/// part), exact to float rounding; no FFT pre/post twiddles. The 320-sample history is a mirrored ring, so the shift of step 1 copies
/// nothing. Nothing allocates per call.</para>
/// </remarks>
internal sealed class QmfAnalysis32
{
    public const int Bands = 32;
    private const int History = 320;
    private const int Taps = 64;

    // c[2n] for n < 320 (step 2).
    private static readonly float[] Window = BuildWindow();

    // 2 · e^{iπ(k+0.5)(2n−0.5)/64}, laid out [n * 32 + k] (step 3).
    private static readonly float[] KernelRe = new float[Taps * Bands];
    private static readonly float[] KernelIm = new float[Taps * Bands];

    private readonly float[] ring = new float[2 * History];
    private readonly float[] u = new float[Taps];
    private int head;

    static QmfAnalysis32()
    {
        // Vector<float> is 4, 8 or 16 lanes on every supported target: two vectors divide 32.
        if (Bands % (2 * Vector<float>.Count) != 0) throw new PlatformNotSupportedException("The QMF bank needs a SIMD width that divides 16.");
        for (int n = 0; n < Taps; n++)
        {
            for (int k = 0; k < Bands; k++)
            {
                double angle = Math.PI * (k + 0.5) * (2 * n - 0.5) / 64;
                KernelRe[n * Bands + k] = (float)(2 * Math.Cos(angle));
                KernelIm[n * Bands + k] = (float)(2 * Math.Sin(angle));
            }
        }
    }

    public void Reset()
    {
        Array.Clear(ring);
        head = 0;
    }

    /// <summary>Consumes 32 time-domain samples (oldest first) and writes the 32 complex subband samples W[k] of this slot.</summary>
    public void Process(ReadOnlySpan<float> input, Span<float> re, Span<float> im)
    {
        if (input.Length < Bands || re.Length < Bands || im.Length < Bands) throw new ArgumentException("The QMF buffers are too small.");

        // Step 1: shift by 32 and put the new samples in reverse order at x[0..31], mirrored so x[0..319] stays contiguous.
        head = head == 0 ? History - Bands : head - Bands;
        ref float ringRef = ref MemoryMarshal.GetArrayDataReference(ring);
        ref float x = ref Unsafe.Add(ref ringRef, head);
        ref float mirror = ref Unsafe.Add(ref ringRef, head + History);
        for (int i = 0; i < Bands; i++) Unsafe.Add(ref x, i) = Unsafe.Add(ref mirror, i) = input[Bands - 1 - i];

        // Step 2 and the sum of step 3: u[n] = Σ_j x[n + 64j]·c[2(n + 64j)] (SIMD across n).
        int width = Vector<float>.Count;
        ref float windowRef = ref MemoryMarshal.GetArrayDataReference(Window);
        ref float uRef = ref MemoryMarshal.GetArrayDataReference(u);
        for (int n = 0; n < Taps; n += width)
        {
            Vector<float> sum = Vector.LoadUnsafe(ref x, (nuint)n) * Vector.LoadUnsafe(ref windowRef, (nuint)n);
            for (int j = 1; j < 5; j++)
                sum = Vector.FusedMultiplyAdd(Vector.LoadUnsafe(ref x, (nuint)(n + 64 * j)), Vector.LoadUnsafe(ref windowRef, (nuint)(n + 64 * j)), sum);
            sum.StoreUnsafe(ref uRef, (nuint)n);
        }

        // Step 3: W[k] = Σ_n u[n]·2e^{iπ(k+0.5)(2n−0.5)/64}; the 32 bands of both parts are 2·32/width accumulators kept in registers.
        ref float krRef = ref MemoryMarshal.GetArrayDataReference(KernelRe);
        ref float kiRef = ref MemoryMarshal.GetArrayDataReference(KernelIm);
        ref float reRef = ref MemoryMarshal.GetReference(re);
        ref float imRef = ref MemoryMarshal.GetReference(im);
        for (int k = 0; k < Bands; k += 2 * width)
        {
            Vector<float> r0 = Vector<float>.Zero, r1 = r0, i0 = r0, i1 = r0;
            for (int n = 0; n < Taps; n++)
            {
                Vector<float> un = new(Unsafe.Add(ref uRef, n));
                nuint at = (nuint)(n * Bands + k);
                r0 = Vector.FusedMultiplyAdd(un, Vector.LoadUnsafe(ref krRef, at), r0);
                r1 = Vector.FusedMultiplyAdd(un, Vector.LoadUnsafe(ref krRef, at + (nuint)width), r1);
                i0 = Vector.FusedMultiplyAdd(un, Vector.LoadUnsafe(ref kiRef, at), i0);
                i1 = Vector.FusedMultiplyAdd(un, Vector.LoadUnsafe(ref kiRef, at + (nuint)width), i1);
            }
            r0.StoreUnsafe(ref reRef, (nuint)k);
            r1.StoreUnsafe(ref reRef, (nuint)(k + width));
            i0.StoreUnsafe(ref imRef, (nuint)k);
            i1.StoreUnsafe(ref imRef, (nuint)(k + width));
        }
    }

    private static float[] BuildWindow()
    {
        float[] window = new float[History];
        for (int n = 0; n < History; n++) window[n] = (float)SbrTables.QmfWindow[2 * n];
        return window;
    }
}
