namespace Aibell.Audio.Aac.Tests;

/// <summary>PS2b: IPD/OPD dequantisation (Table 8.31), mapping onto phase positions (8.6.4.6.1, Review G21), smoothing (8.6.4.6.3.2, Errata D16),
/// explicit off and a missing extension (P55), conjugation at the starred hybrid bands, and the grid-change reset (Table 8.47).</summary>
[TestFixture]
public sealed class PsPhaseTests
{
    private const double Degree = Math.PI / 180;

    private static PsFrame Frame(int ipd, int opd, int iidMode = 1, bool phase = true, int iid = 0)
    {
        PsFrame f = new() { Active = true, EnableIid = true, IidMode = iidMode, EnableIpdOpd = phase, StereoBands = iidMode % 3 == 2 ? 34 : 20 };
        f.NumEnv = f.Envelopes = 1;
        f.Borders[0] = 31;
        Array.Fill(f.Iid[0], iid, 0, f.IidCount);
        Array.Fill(f.Ipd[0], ipd, 0, f.PhaseParameters);
        Array.Fill(f.Opd[0], opd, 0, f.PhaseParameters);
        return f;
    }

    private static void Run(PsStereo stereo, PsFrame frame)
    {
        float[] x = new float[64 * PsHybrid.InputStride], o = new float[64 * PsFrame.Slots];
        stereo.Process(x, x, frame, 64, o, o, o, o);
    }

    [Test]
    public void ErrataD16_SmoothingWeightsAndTheHeldEnvelope()
    {
        // OPD history [0, 0], then OPD index 2 (π/2) and IPD 0: arg(0.75 + j); repeating it (a held num_env = 0 frame re-evaluates the indices
        // as a synthetic envelope): arg(0.25 + 1.5j). φ2 = φ_opd − φ_ipd equals φ1 here.
        PsStereo stereo = new();
        Run(stereo, Frame(0, 2));
        Assert.That(stereo.Phi1[0] / Degree, Is.EqualTo(53.130102).Within(0.01));
        Assert.That(stereo.Phi2[0] / Degree, Is.EqualTo(53.130102).Within(0.01));
        Run(stereo, Frame(0, 2));
        Assert.That(stereo.Phi1[0] / Degree, Is.EqualTo(80.537678).Within(0.01));
        Assert.That(stereo.Phi1[10] / Degree, Is.EqualTo(80.537678).Within(0.01), "every phase position");
        Assert.That(stereo.Phi1[11], Is.Zero, "above the phase range");
    }

    [Test]
    public void Ipd_EntersPhi2Only()
    {
        PsStereo stereo = new();
        Run(stereo, Frame(4, 0)); // IPD π: ¼ + ½ + e^(jπ) = −0.25 → ±π
        Assert.That(stereo.Phi1[3], Is.Zero);
        Assert.That(Math.Abs(stereo.Phi2[3]), Is.EqualTo(Math.PI).Within(1e-12));
    }

    [Test]
    public void ReviewG21_PhaseCountChange_KeepsTheHistoryByPosition()
    {
        // 20 grid: 11 phases of index 2 twice, then 5 phases of 0 (duplicated onto 10 positions, position 10 ← 0) for three envelopes.
        PsStereo stereo = new();
        Run(stereo, Frame(0, 2));
        Run(stereo, Frame(0, 2));
        double[] expected = [36.869898, 9.462322, 0];
        foreach (double angle in expected)
        {
            Run(stereo, Frame(0, 0, iidMode: 0));
            Assert.That(stereo.Phi1[10] / Degree, Is.EqualTo(angle).Within(0.01));
        }
    }

    [Test]
    public void ReviewG21_Maps()
    {
        int[] eleven = [.. Enumerable.Range(0, 11)], five = [1, 2, 3, 4, 5], output = new int[17];
        PsMixing.MapPhases(eleven, 11, 34, output);
        Assert.That(output[11..], Is.EqualTo(new[] { 7, 8, 8, 9, 9, 10 }), "34 grid, 11 coded: positions 11, 12-13, 14-15, 16 ← 7, 8, 9, 10");
        PsMixing.MapPhases(five, 5, 34, output);
        Assert.That(output[5..], Is.EqualTo(new[] { 2, 3, 3, 3, 3, 4, 4, 5, 5, 5, 5, 0 }), "34 grid, 5 coded (Review G21, 1-based values)");
        PsMixing.MapPhases(five, 5, 20, output);
        Assert.That(output[..11], Is.EqualTo(new[] { 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 0 }), "20 grid, 5 coded: duplicated, position 10 ← 0");
    }

    [Test]
    public void P55_ExplicitOff_PausesTheSmoother()
    {
        PsStereo paused = new(), straight = new();
        Run(paused, Frame(0, 2));
        Run(paused, Frame(0, 2, phase: false));
        Assert.That(paused.Phi1.ToArray(), Is.All.Zero, "phases 0 while off");
        Run(paused, Frame(0, 2));
        Run(straight, Frame(0, 2));
        Run(straight, Frame(0, 2));
        Assert.That(paused.Phi1[0], Is.EqualTo(straight.Phi1[0]), "history kept across the off frame");
        Assert.That(paused.PhaseEndpoints, Is.EqualTo(2));
    }

    [Test]
    public void StarredHybridBands_AreConjugated()
    {
        PsStereo stereo = new();
        Run(stereo, Frame(0, 2, iid: 3));
        // 20 grid: k = 1 → 0*, k = 2 → 0; 34 grid would use k = 9..11.
        for (int i = 0; i < 4; i++)
        {
            Assert.That(stereo.H(i, 1), Is.EqualTo(stereo.H(i, 2)), $"real {i}");
            Assert.That(stereo.H(i + 4, 1), Is.EqualTo(-stereo.H(i + 4, 2)), $"imaginary {i}");
        }
        Assert.That((stereo.H(4, 2), stereo.H(5, 2)), Is.Not.EqualTo((0.0, 0.0)), "h21 = h22 = 0 at ρ = 1, but h11/h12 carry the phase");
    }

    [Test]
    public void TableC8_47_AGridChangeClearsTheSmoother()
    {
        PsStereo stereo = new();
        Run(stereo, Frame(0, 2));
        Run(stereo, Frame(0, 2, iidMode: 2));
        Assert.That(stereo.Phi1[0] / Degree, Is.EqualTo(53.130102).Within(0.01), "the 34-band frame starts from an empty history");
    }

    [Test]
    public void ErrataC13_TheSyntheticTailStepsTheSmoother()
    {
        // VAR borders [10]: the list gets a synthetic envelope at slot 31 with the same indices, so two endpoints are evaluated: 53.13°, 80.54°.
        PsFrame f = Frame(0, 2);
        f.FrameClass = 1;
        f.Borders[0] = 10;
        f.Borders[1] = 31;
        f.Envelopes = 2;
        f.SyntheticTail = true;
        Array.Copy(f.Opd[0], f.Opd[1], PsFrame.MaxPhase);
        PsStereo stereo = new();
        Run(stereo, f);
        Assert.That(stereo.PhaseEndpoints, Is.EqualTo(2));
        Assert.That(stereo.Phi1[0] / Degree, Is.EqualTo(80.537678).Within(0.01));
    }

    [Test]
    public void TableC8_47_TheGridChangeMapsTheComplexCoefficients()
    {
        // A unit DC signal in QMF band 3 (stereo band 8 on the 20 grid, 11-14 on the 34 grid: inside the phase range, not conjugated), ρ = 1 and
        // the same cues everywhere, so l = H11·s. OPD 2 gives 53.13° on the 20 grid; the 34-band frame restarts the smoother to the same angle,
        // so if the mapped start keeps the imaginary part the output holds steady.
        float[] Left(PsStereo stereo, PsFrame frame, out float[] imaginary)
        {
            float[] xRe = new float[64 * PsHybrid.InputStride], xIm = new float[64 * PsHybrid.InputStride];
            xRe.AsSpan(3 * PsHybrid.InputStride, PsHybrid.InputStride).Fill(1f);
            float[] lRe = new float[64 * PsFrame.Slots], lIm = new float[64 * PsFrame.Slots], rRe = new float[64 * PsFrame.Slots], rIm = new float[64 * PsFrame.Slots];
            stereo.Process(xRe, xIm, frame, 64, lRe, lIm, rRe, rIm);
            imaginary = lIm.AsSpan(3 * PsFrame.Slots, PsFrame.Slots).ToArray();
            return lRe.AsSpan(3 * PsFrame.Slots, PsFrame.Slots).ToArray();
        }
        PsStereo changed = new();
        Left(changed, Frame(0, 2, iid: 3), out _);
        float[] re = Left(changed, Frame(0, 2, iidMode: 2, iid: 3), out float[] im);
        Assert.That(changed.GridChanges, Is.EqualTo(1));
        Assert.That(im[0], Is.Not.Zero, "the phase reaches the output");
        for (int n = 0; n < PsFrame.Slots; n++)
        {
            Assert.That((re[n], im[n]), Is.EqualTo((re[0], im[0])).Within(1e-6), $"slot {n}: the mapped start equals the new endpoint");
        }
        Assert.That(Math.Atan2(im[0], re[0]) / Degree, Is.EqualTo(53.130102).Within(0.01), "the restarted smoother's angle (ρ = 1: H11 = c1·e^(jφ1))");
    }

    [Test]
    public void ErrataD15_AReplayStartsFromTheLastEndpoint_WhateverTheEarlierCounts()
    {
        // Three envelopes with different IID, then one, then that one replayed: the replay interpolates from the one-envelope frame's own
        // endpoint, so with IID only (no smoothing) it is exactly steady. ffmpeg starts it from the endpoint indexed by the count two frames
        // back (here a stale one; measured, not adopted).
        PsFrame three = Frame(0, 0, phase: false);
        three.NumEnv = three.Envelopes = 3;
        (three.Borders[0], three.Borders[1], three.Borders[2]) = (9, 20, 31);
        for (int e = 0; e < 3; e++) Array.Fill(three.Iid[e], -5 + 4 * e, 0, three.IidCount);
        PsFrame one = Frame(0, 0, phase: false, iid: -2);
        PsStereo stereo = new();
        Run(stereo, three);
        Run(stereo, one);
        double[] end = [.. Enumerable.Range(0, 4).Select(i => stereo.H(i, 15))];
        float[] xRe = new float[64 * PsHybrid.InputStride], xIm = new float[64 * PsHybrid.InputStride];
        xRe.AsSpan(10 * PsHybrid.InputStride, PsFrame.Slots).Fill(1f);
        float[] lRe = new float[64 * PsFrame.Slots], lIm = new float[64 * PsFrame.Slots], rRe = new float[64 * PsFrame.Slots], rIm = new float[64 * PsFrame.Slots];
        stereo.Process(xRe, xIm, one, 64, lRe, lIm, rRe, rIm);
        float[] left = lRe.AsSpan(10 * PsFrame.Slots, PsFrame.Slots).ToArray();
        Assert.That(left, Is.All.EqualTo(left[^1]).Within(1e-6), "steady from slot 0");
        for (int i = 0; i < 4; i++) Assert.That(stereo.H(i, 15), Is.EqualTo(end[i]).Within(1e-12), $"h{i} unchanged");
    }

    [Test]
    public void PhaseRotation_KeepsTheMatrixMagnitudes()
    {
        PsStereo with = new(), without = new();
        Run(with, Frame(3, 6, iid: 4));
        Run(without, Frame(0, 0, phase: false, iid: 4));
        for (int k = 0; k < PsHybrid.Bands20; k++)
        {
            for (int i = 0; i < 4; i++)
            {
                double magnitude = Math.Sqrt(with.H(i, k) * with.H(i, k) + with.H(i + 4, k) * with.H(i + 4, k));
                Assert.That(magnitude, Is.EqualTo(Math.Abs(without.H(i, k))).Within(1e-12), $"k {k}, h{i}");
            }
        }
    }
}
