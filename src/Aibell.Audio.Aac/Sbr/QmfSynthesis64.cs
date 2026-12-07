using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Aibell.Audio.Aac;

/// <summary>
/// The 64-band complex QMF synthesis bank of ISO/IEC 14496-3 subclause 4.6.18.4.2 (p714-715, Figure 4.43 p717), one time slot per call:
/// 64 complex subband samples in, 64 time-domain samples out.
/// </summary>
/// <remarks>
/// <para>Conventions (shared with <see cref="QmfAnalysis32"/> and the test reference): v[0..127] are the 128 new values after the shift,
/// v[0] the newest; the scale factor 1/64 of step 2 lives in the kernel; ±1-scale floats.</para>
/// <para>Fast form: with θ(n) = π(k+0.5)(2n−255)/128, θ(127−n) = −2πk − π − θ(n), so cos θ(127−n) = −cos θ(n) and sin θ(127−n) = sin θ(n).
/// With A[n] = Σ_k Re X[k]·cos θ/64 and B[n] = Σ_k Im X[k]·sin θ/64 (n &lt; 64), v[n] = A − B and v[127−n] = −A − B: a 64×64 SIMD matrix
/// product per part, exact to float rounding. The 1280-value history is a mirrored ring, so the shift of step 1 copies nothing. Nothing
/// allocates per call.</para>
/// </remarks>
internal sealed class QmfSynthesis64
{
    public const int Bands = 64;
    private const int NewValues = 128;
    private const int History = 1280;

    // cos θ / 64 and sin θ / 64 for n < 64, laid out [k * 64 + n].
    private static readonly float[] KernelCos = new float[Bands * Bands];
    private static readonly float[] KernelSin = new float[Bands * Bands];
    private static readonly float[] Window = BuildWindow();

    private readonly float[] ring = new float[2 * History];
    private readonly float[] a = new float[Bands];
    private readonly float[] b = new float[Bands];
    private int head;

    static QmfSynthesis64()
    {
        // Vector<float> is 4, 8 or 16 lanes on every supported target: four vectors divide 64.
        if (Bands % (4 * Vector<float>.Count) != 0) throw new PlatformNotSupportedException("The QMF bank needs a SIMD width that divides 16.");
        for (int k = 0; k < Bands; k++)
        {
            for (int n = 0; n < Bands; n++)
            {
                double angle = Math.PI * (k + 0.5) * (2 * n - 255) / 128;
                KernelCos[k * Bands + n] = (float)(Math.Cos(angle) / 64);
                KernelSin[k * Bands + n] = (float)(Math.Sin(angle) / 64);
            }
        }
    }

    public void Reset()
    {
        Array.Clear(ring);
        head = 0;
    }

    /// <summary>Synthesises one slot from <paramref name="re"/> and <paramref name="im"/> (64 bands each) into 64 samples, oldest first.</summary>
    public void Process(ReadOnlySpan<float> re, ReadOnlySpan<float> im, Span<float> output)
    {
        if (re.Length < Bands || im.Length < Bands || output.Length < Bands) throw new ArgumentException("The QMF buffers are too small.");

        // Step 2 (matrix part): A and B for n < 64, four output vectors at a time so eight independent accumulators stay in registers.
        int width = Vector<float>.Count;
        ref float cosRef = ref MemoryMarshal.GetArrayDataReference(KernelCos);
        ref float sinRef = ref MemoryMarshal.GetArrayDataReference(KernelSin);
        ref float aRef = ref MemoryMarshal.GetArrayDataReference(a);
        ref float bRef = ref MemoryMarshal.GetArrayDataReference(b);
        for (int n = 0; n < Bands; n += 4 * width)
        {
            Vector<float> a0 = Vector<float>.Zero, a1 = a0, a2 = a0, a3 = a0, b0 = a0, b1 = a0, b2 = a0, b3 = a0;
            for (int k = 0; k < Bands; k++)
            {
                Vector<float> xr = new(re[k]), xi = new(im[k]);
                nuint at = (nuint)(k * Bands + n);
                a0 = Vector.FusedMultiplyAdd(xr, Vector.LoadUnsafe(ref cosRef, at), a0);
                a1 = Vector.FusedMultiplyAdd(xr, Vector.LoadUnsafe(ref cosRef, at + (nuint)width), a1);
                a2 = Vector.FusedMultiplyAdd(xr, Vector.LoadUnsafe(ref cosRef, at + (nuint)(2 * width)), a2);
                a3 = Vector.FusedMultiplyAdd(xr, Vector.LoadUnsafe(ref cosRef, at + (nuint)(3 * width)), a3);
                b0 = Vector.FusedMultiplyAdd(xi, Vector.LoadUnsafe(ref sinRef, at), b0);
                b1 = Vector.FusedMultiplyAdd(xi, Vector.LoadUnsafe(ref sinRef, at + (nuint)width), b1);
                b2 = Vector.FusedMultiplyAdd(xi, Vector.LoadUnsafe(ref sinRef, at + (nuint)(2 * width)), b2);
                b3 = Vector.FusedMultiplyAdd(xi, Vector.LoadUnsafe(ref sinRef, at + (nuint)(3 * width)), b3);
            }
            a0.StoreUnsafe(ref aRef, (nuint)n);
            a1.StoreUnsafe(ref aRef, (nuint)(n + width));
            a2.StoreUnsafe(ref aRef, (nuint)(n + 2 * width));
            a3.StoreUnsafe(ref aRef, (nuint)(n + 3 * width));
            b0.StoreUnsafe(ref bRef, (nuint)n);
            b1.StoreUnsafe(ref bRef, (nuint)(n + width));
            b2.StoreUnsafe(ref bRef, (nuint)(n + 2 * width));
            b3.StoreUnsafe(ref bRef, (nuint)(n + 3 * width));
        }

        // Step 1: shift by 128; step 2: write v[0..127], mirrored so v[0..1279] stays contiguous.
        head = head == 0 ? History - NewValues : head - NewValues;
        ref float ringRef = ref MemoryMarshal.GetArrayDataReference(ring);
        ref float front = ref Unsafe.Add(ref ringRef, head);
        ref float back = ref Unsafe.Add(ref ringRef, head + History);
        for (int n = 0; n < Bands; n++)
        {
            float an = Unsafe.Add(ref aRef, n), bn = Unsafe.Add(ref bRef, n);
            Unsafe.Add(ref front, n) = Unsafe.Add(ref back, n) = an - bn;
            Unsafe.Add(ref front, NewValues - 1 - n) = Unsafe.Add(ref back, NewValues - 1 - n) = -an - bn;
        }

        // Steps 3-5: out[k] = Σ_{j<5} v[256j + k]·c[128j + k] + v[256j + 192 + k]·c[128j + 64 + k] (SIMD across k).
        ref float windowRef = ref MemoryMarshal.GetArrayDataReference(Window);
        ref float outRef = ref MemoryMarshal.GetReference(output);
        for (int k = 0; k < Bands; k += width)
        {
            Vector<float> even = Vector<float>.Zero, odd = Vector<float>.Zero;
            for (int j = 0; j < 5; j++)
            {
                even = Vector.FusedMultiplyAdd(Vector.LoadUnsafe(ref front, (nuint)(256 * j + k)), Vector.LoadUnsafe(ref windowRef, (nuint)(128 * j + k)), even);
                odd = Vector.FusedMultiplyAdd(Vector.LoadUnsafe(ref front, (nuint)(256 * j + 192 + k)), Vector.LoadUnsafe(ref windowRef, (nuint)(128 * j + 64 + k)), odd);
            }
            (even + odd).StoreUnsafe(ref outRef, (nuint)k);
        }
    }

    private static float[] BuildWindow()
    {
        float[] window = new float[640];
        for (int i = 0; i < 640; i++) window[i] = (float)SbrTables.QmfWindow[i];
        return window;
    }
}
