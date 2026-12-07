using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Aibell.Audio.Aac;

/// <summary>
/// The 32-band downsampled complex QMF synthesis bank of ISO/IEC 14496-3 subclause 4.6.18.4.3 (p715, Figure 4.44 p718), one time slot per
/// call: the lower 32 complex subband samples in, 32 time-domain samples out (equal-rate SBR, Errata D2/C10).
/// </summary>
/// <remarks>
/// <para>v[n] = Re Σ_{k&lt;32} X[k]·exp(iπ(k+0.5)(2n−127.5)/64)/64 for n &lt; 64, with the printed 1/64 factor and no other gain. Unlike the
/// 64-band kernel this one has no mirror symmetry in n, so it is a plain 32×64 SIMD matrix product. The 640-value history is a mirrored ring,
/// so the shift by 64 copies nothing; the output takes every other window coefficient: out[k] = Σ_{j&lt;5} v[128j + k]·c[128j + 2k] +
/// v[128j + 96 + k]·c[128j + 64 + 2k]. Nothing allocates per call.</para>
/// </remarks>
internal sealed class QmfSynthesis32
{
    public const int Bands = 32;
    private const int NewValues = 64;
    private const int History = 640;

    // cos θ / 64 and −sin θ / 64, laid out [k * 64 + n].
    private static readonly float[] KernelCos = new float[Bands * NewValues];
    private static readonly float[] KernelSin = new float[Bands * NewValues];

    // c[2i] for i < 320 (every other coefficient of Table 4.A.89).
    private static readonly float[] Window = BuildWindow();

    private readonly float[] ring = new float[2 * History];
    private readonly float[] v = new float[NewValues];
    private int head;

    static QmfSynthesis32()
    {
        if (NewValues % (4 * Vector<float>.Count) != 0 || Bands % Vector<float>.Count != 0)
        {
            throw new PlatformNotSupportedException("The QMF bank needs a SIMD width that divides 16.");
        }
        for (int k = 0; k < Bands; k++)
        {
            for (int n = 0; n < NewValues; n++)
            {
                double angle = Math.PI * (k + 0.5) * (2 * n - 127.5) / 64;
                KernelCos[k * NewValues + n] = (float)(Math.Cos(angle) / 64);
                KernelSin[k * NewValues + n] = (float)(-Math.Sin(angle) / 64);
            }
        }
    }

    public void Reset()
    {
        Array.Clear(ring);
        head = 0;
    }

    /// <summary>Synthesises one slot from the first 32 bands of <paramref name="re"/> and <paramref name="im"/> into 32 samples, oldest first.</summary>
    public void Process(ReadOnlySpan<float> re, ReadOnlySpan<float> im, Span<float> output)
    {
        if (re.Length < Bands || im.Length < Bands || output.Length < Bands) throw new ArgumentException("The QMF buffers are too small.");

        int width = Vector<float>.Count;
        ref float cosRef = ref MemoryMarshal.GetArrayDataReference(KernelCos);
        ref float sinRef = ref MemoryMarshal.GetArrayDataReference(KernelSin);
        ref float vRef = ref MemoryMarshal.GetArrayDataReference(v);
        for (int n = 0; n < NewValues; n += 4 * width)
        {
            Vector<float> s0 = Vector<float>.Zero, s1 = s0, s2 = s0, s3 = s0;
            for (int k = 0; k < Bands; k++)
            {
                Vector<float> xr = new(re[k]), xi = new(im[k]);
                nuint at = (nuint)(k * NewValues + n);
                s0 = Vector.FusedMultiplyAdd(xi, Vector.LoadUnsafe(ref sinRef, at), Vector.FusedMultiplyAdd(xr, Vector.LoadUnsafe(ref cosRef, at), s0));
                s1 = Vector.FusedMultiplyAdd(xi, Vector.LoadUnsafe(ref sinRef, at + (nuint)width),
                    Vector.FusedMultiplyAdd(xr, Vector.LoadUnsafe(ref cosRef, at + (nuint)width), s1));
                s2 = Vector.FusedMultiplyAdd(xi, Vector.LoadUnsafe(ref sinRef, at + (nuint)(2 * width)),
                    Vector.FusedMultiplyAdd(xr, Vector.LoadUnsafe(ref cosRef, at + (nuint)(2 * width)), s2));
                s3 = Vector.FusedMultiplyAdd(xi, Vector.LoadUnsafe(ref sinRef, at + (nuint)(3 * width)),
                    Vector.FusedMultiplyAdd(xr, Vector.LoadUnsafe(ref cosRef, at + (nuint)(3 * width)), s3));
            }
            s0.StoreUnsafe(ref vRef, (nuint)n);
            s1.StoreUnsafe(ref vRef, (nuint)(n + width));
            s2.StoreUnsafe(ref vRef, (nuint)(n + 2 * width));
            s3.StoreUnsafe(ref vRef, (nuint)(n + 3 * width));
        }

        // Shift by 64 and write v[0..63], mirrored so v[0..639] stays contiguous.
        head = head == 0 ? History - NewValues : head - NewValues;
        ref float ringRef = ref MemoryMarshal.GetArrayDataReference(ring);
        ref float front = ref Unsafe.Add(ref ringRef, head);
        v.AsSpan().CopyTo(ring.AsSpan(head, NewValues));
        v.AsSpan().CopyTo(ring.AsSpan(head + History, NewValues));

        ref float windowRef = ref MemoryMarshal.GetArrayDataReference(Window);
        ref float outRef = ref MemoryMarshal.GetReference(output);
        for (int k = 0; k < Bands; k += width)
        {
            Vector<float> even = Vector<float>.Zero, odd = Vector<float>.Zero;
            for (int j = 0; j < 5; j++)
            {
                even = Vector.FusedMultiplyAdd(Vector.LoadUnsafe(ref front, (nuint)(128 * j + k)), Vector.LoadUnsafe(ref windowRef, (nuint)(64 * j + k)), even);
                odd = Vector.FusedMultiplyAdd(Vector.LoadUnsafe(ref front, (nuint)(128 * j + 96 + k)), Vector.LoadUnsafe(ref windowRef, (nuint)(64 * j + 32 + k)), odd);
            }
            (even + odd).StoreUnsafe(ref outRef, (nuint)k);
        }
    }

    private static float[] BuildWindow()
    {
        float[] window = new float[320];
        for (int i = 0; i < 320; i++) window[i] = (float)SbrTables.QmfWindow[2 * i];
        return window;
    }
}
