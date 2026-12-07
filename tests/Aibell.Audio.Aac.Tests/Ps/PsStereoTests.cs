namespace Aibell.Audio.Aac.Tests;

/// <summary>PS2 steps 3-4: mapping, Ra/Rb mixing (8.6.4.6), framing and interpolation (Errata C15, D14), grid change (Table 8.47, P52).</summary>
[TestFixture]
public sealed class PsStereoTests
{
    private const int Slots = PsFrame.Slots;

    [TestCase(false)]
    [TestCase(true)]
    public void NeutralCues_GiveTheIdentityMix(bool rb)
    {
        (double h11, double h12, double h21, double h22) = PsMixing.Matrix(0, 1, rb);
        Assert.That(new[] { h11, h12, h21, h22 }, Is.EqualTo(new[] { 1.0, 1.0, 0.0, 0.0 }).Within(1e-12));
    }

    [TestCase(false, 10.0, 0.60092)]
    [TestCase(false, -14.0, 0.0)]
    [TestCase(true, 10.0, 0.60092)]
    [TestCase(true, -25.0, 0.36764)]
    [TestCase(true, 4.0, -0.589)]
    public void LeftOverRightPower_IsTheIid_AndTotalPowerIsKept(bool rb, double iidDb, double rho)
    {
        (double h11, double h12, double h21, double h22) = PsMixing.Matrix(iidDb, rho, rb);
        // l = h11 s + h21 d, r = h12 s + h22 d with s, d uncorrelated and of equal power.
        double left = h11 * h11 + h21 * h21, right = h12 * h12 + h22 * h22;
        Assert.That(10 * Math.Log10(left / right), Is.EqualTo(iidDb).Within(1e-9));
        Assert.That(left + right, Is.EqualTo(2).Within(1e-9));
    }

    [Test]
    public void Ra_HandComputed()
    {
        // IID 10 dB, ρ = 0.60092: c = 3.16228, c1 = 0.42640, c2 = 1.34840, α = 0.463072, β = −0.301901.
        (double h11, double h12, double h21, double h22) = PsMixing.Matrix(10, 0.60092, false);
        Assert.That(h11, Is.EqualTo(Math.Cos(0.463072 - 0.301901) * 1.348400).Within(2e-5));
        Assert.That(h12, Is.EqualTo(Math.Cos(-0.301901 - 0.463072) * 0.426401).Within(2e-5));
        Assert.That(h21, Is.EqualTo(Math.Sin(0.463072 - 0.301901) * 1.348400).Within(2e-5));
        Assert.That(h22, Is.EqualTo(Math.Sin(-0.301901 - 0.463072) * 0.426401).Within(2e-5));
    }

    [Test]
    public void Rb_ClampsRhoBelow0_05()
    {
        Assert.That(PsMixing.Matrix(7, 0, true), Is.EqualTo(PsMixing.Matrix(7, 0.05, true)));
        Assert.That(PsMixing.Matrix(7, -1, true), Is.EqualTo(PsMixing.Matrix(7, 0.05, true)));
    }

    [Test]
    public void MapIndices_DuplicatesThenAveragesWithTruncationTowardZero()
    {
        int[] ten = [-3, 1, 2, 3, 4, 5, 6, 7, -5, 9];
        int[] twenty = new int[20], thirtyFour = new int[34];
        PsMixing.MapIndices(ten, 10, 20, twenty);
        Assert.That(twenty[..4], Is.EqualTo(new[] { -3, -3, 1, 1 }));
        PsMixing.MapIndices(ten, 10, 34, thirtyFour);
        Assert.That(thirtyFour[1], Is.EqualTo(-3), "(−3 + −3)/2");
        Assert.That(thirtyFour[4], Is.EqualTo(1), "(idx2 + idx3)/2 of the 20-row = (1 + 1)/2");

        int[] row = [.. Enumerable.Range(0, 20).Select(b => b == 0 ? -3 : b == 1 ? -4 : b)];
        PsMixing.MapIndices(row, 20, 34, thirtyFour);
        Assert.That((thirtyFour[0], thirtyFour[1], thirtyFour[2]), Is.EqualTo((-3, -3, -4)), "(−3 + −4)/2 = −3 in ANSI C");
    }

    // ---- the frame path: a unit DC signal in QMF band 10 (a pass-through hybrid band), IID cues only, ICC 0 (ρ = 1), so l = H11·s exactly ----

    private static PsFrame Frame(int iidIndex, int[]? borders = null, int[]? perEnvelope = null, int stereoBands = 20)
    {
        PsFrame f = new() { Active = true, EnableIid = true, IidMode = stereoBands == 34 ? 2 : 1, StereoBands = stereoBands };
        borders ??= [31];
        f.NumEnv = borders.Length;
        f.Envelopes = borders.Length;
        for (int e = 0; e < borders.Length; e++)
        {
            f.Borders[e] = borders[e];
            Array.Fill(f.Iid[e], perEnvelope?[e] ?? iidIndex, 0, f.IidCount);
        }
        return f;
    }

    private static double C2(int index) => Math.Sqrt(2) * Math.Pow(10, PsMixing.IidDb(index, false) / 20) /
                                          Math.Sqrt(1 + Math.Pow(10, PsMixing.IidDb(index, false) / 10));

    private static float[] Left(PsStereo stereo, PsFrame frame)
    {
        float[] xRe = new float[64 * PsHybrid.InputStride], xIm = new float[64 * PsHybrid.InputStride];
        xRe.AsSpan(10 * PsHybrid.InputStride, Slots).Fill(1f);
        float[] lRe = new float[64 * Slots], lIm = new float[64 * Slots], rRe = new float[64 * Slots], rIm = new float[64 * Slots];
        stereo.Process(xRe, xIm, frame, 64, lRe, lIm, rRe, rIm);
        return lRe.AsSpan(10 * Slots, Slots).ToArray();
    }

    [Test]
    public void ErrataD14_TheFirstFrameRampsFromZero_TheNextIsSteady()
    {
        PsStereo stereo = new();
        float[] first = Left(stereo, Frame(0));
        float[] second = Left(stereo, Frame(0));
        for (int n = 0; n < Slots; n++)
        {
            Assert.That(first[n], Is.EqualTo((n + 1) / 32.0).Within(1e-6), $"slot {n}");
            Assert.That(second[n], Is.EqualTo(1).Within(1e-6), $"slot {n}");
        }
    }

    [Test]
    public void ErrataC15_RegionsInterpolateFromSlotMinus1_AndTheTailHolds()
    {
        PsStereo stereo = new();
        Left(stereo, Frame(-4));
        float[] left = Left(stereo, Frame(0, borders: [3, 31], perEnvelope: [3, 3]));
        double from = C2(-4), to = C2(3);
        for (int n = 0; n <= 3; n++) Assert.That(left[n], Is.EqualTo(from + (n + 1) * (to - from) / 4).Within(1e-6), $"slot {n}");
        for (int n = 4; n < Slots; n++) Assert.That(left[n], Is.EqualTo(to).Within(1e-6), $"slot {n}");
    }

    [Test]
    public void ErrataC15_AZeroWidthRegion_ProcessesNoSlots()
    {
        PsStereo stereo = new();
        Left(stereo, Frame(0));
        float[] left = Left(stereo, Frame(0, borders: [10, 10, 31], perEnvelope: [-7, 7, 2]));
        Assert.That(left.All(float.IsFinite), Is.True);
        Assert.That(left[10], Is.EqualTo(C2(-7)).Within(1e-6), "slot 10 is the first endpoint");
        double b = C2(7), c = C2(2);
        for (int n = 11; n < Slots; n++) Assert.That(left[n], Is.EqualTo(b + (n - 10) * (c - b) / 21).Within(1e-6), $"slot {n}");
    }

    [Test]
    public void P52_AGridChangeIsAppliedOnce_EvenWhenTheFrameIsReplayed()
    {
        PsStereo stereo = new();
        Left(stereo, Frame(2));
        PsFrame wide = Frame(2, stereoBands: 34);
        float[] left = Left(stereo, wide);
        Left(stereo, wide);
        Left(stereo, wide);

        Assert.That(stereo.GridChanges, Is.EqualTo(1));
        // The previous final h was mapped to 34 bands, so the cue (unchanged) holds steady across the change.
        Assert.That(left, Is.All.EqualTo((float)C2(2)).Within(1e-6));
    }
}
