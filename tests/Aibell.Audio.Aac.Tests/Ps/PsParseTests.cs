using P = Aibell.Audio.Aac.Tests.PsWriter;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// PS1 (docs/he-aac-sbr-plan.md §7): ps_data() parsing, index reconstruction, envelope endpoints and the staged commit, one payload at a time
/// through <see cref="PsState"/> with each payload's bits as its whole id-2 budget.
/// </summary>
[TestFixture]
public sealed class PsParseTests
{
    private sealed class Harness
    {
        public readonly PsState State = new();
        public readonly AacStatistics Statistics = new();
        public PsFrame Frame => State.Committed;

        /// <summary>Reads one payload; returns the bits it left unread in its budget.</summary>
        public int Read(P.Data data)
        {
            (int Value, int Bits)[] fields = P.Bits(data);
            int length = fields.Sum(f => f.Bits);
            byte[] packed = AacTestData.Pack([.. fields, (0, 8)]);
            BitReader reader = new(packed, 0, length, soft: true);
            State.Begin();
            State.Read(ref reader);
            State.Commit(Statistics);
            return reader.BitsLeft;
        }

        public long Invalid(PsInvalidReason reason) => Statistics.PsInvalidFrames(reason);
    }

    private static P.Data Iid(int mode, int numEnvIdx, params int[][] rows) =>
        new(numEnvIdx, EnableIid: true, IidMode: mode, Iid: rows);

    private static int[] Repeat(int value, int count) => [.. Enumerable.Repeat(value, count)];

    [TestCase(1, new[] { 31 })]
    [TestCase(2, new[] { 15, 31 })]
    [TestCase(3, new[] { 7, 15, 23, 31 })]
    public void FixBorders_AreUniform_AndEndAtSlot31(int index, int[] borders)
    {
        Harness h = new();
        int[][] rows = [.. Enumerable.Range(0, borders.Length).Select(_ => P.Row(10))];

        Assert.That(h.Read(Iid(0, index, rows)), Is.Zero, "exact closure");

        Assert.That((h.Frame.Active, h.Frame.NumEnv, h.Frame.Envelopes, h.Frame.SyntheticTail), Is.EqualTo((true, borders.Length, borders.Length, false)));
        Assert.That(h.Frame.Borders[..borders.Length], Is.EqualTo(borders));
        Assert.That((h.Statistics.PsDataFrames, h.Statistics.PsActivations, h.Statistics.PsStartupRuleBypass), Is.EqualTo((1L, 1L, 0L)));
    }

    [Test]
    public void ErrataC13_AShortLastVarBorder_GetsASyntheticEnvelopeAt31_WithTheLastIndices()
    {
        Harness h = new();
        h.Read(Iid(0, 1, P.Row(10, 3), P.Row(10, -2)) with { FrameClass = 1, Borders = [10, 20] });

        Assert.That((h.Frame.NumEnv, h.Frame.Envelopes, h.Frame.SyntheticTail), Is.EqualTo((2, 3, true)));
        Assert.That(h.Frame.Borders[..3], Is.EqualTo(new[] { 10, 20, 31 }));
        Assert.That(h.Frame.Iid[0][..10], Is.EqualTo(Repeat(3, 10)));
        Assert.That(h.Frame.Iid[1][..10], Is.EqualTo(Repeat(-2, 10)));
        Assert.That(h.Frame.Iid[2], Is.EqualTo(h.Frame.Iid[1]));
        Assert.That(h.Statistics.PsSyntheticTailEnvelopes, Is.EqualTo(1));
    }

    [Test]
    public void ErrataSection12_EqualBordersAreAccepted_DecreasingOnesRejected()
    {
        Harness h = new();
        h.Read(Iid(0, 1, P.Row(10), P.Row(10)) with { FrameClass = 1, Borders = [5, 5] });
        Assert.That((h.Frame.Active, h.Statistics.PsEqualBorders), Is.EqualTo((true, 1L)));

        h.Read(Iid(0, 1, P.Row(10), P.Row(10)) with { FrameClass = 1, Borders = [6, 5] });
        Assert.That((h.Frame.Active, h.Invalid(PsInvalidReason.DecreasingBorder)), Is.EqualTo((false, 1L)), "the PS rejection rule");
    }

    [Test]
    public void ZeroEnvelopes_HoldTheLastIndices_InOneSyntheticEnvelope()
    {
        Harness h = new();
        h.Read(new P.Data(0, EnableIid: true, IidMode: 0));
        Assert.That((h.Frame.Active, h.Frame.Envelopes, h.Frame.Borders[0], h.Statistics.PsStartupRuleBypass), Is.EqualTo((true, 1, 31, 1L)),
            "a first num_env = 0 header activates (Review G13) against the ISO start-up rule, counted");
        Assert.That(h.Frame.Iid[0], Is.All.Zero, "no previous value: defaults");

        h.Read(Iid(0, 1, P.Row(10, 2)));
        h.Read(new P.Data(0, Header: false));

        Assert.That((h.Frame.NumEnv, h.Frame.Envelopes, h.Frame.Borders[0], h.Frame.SyntheticTail), Is.EqualTo((0, 1, 31, true)));
        Assert.That(h.Frame.Iid[0][..10], Is.EqualTo(Repeat(2, 10)));
        Assert.That(h.Statistics.PsSyntheticTailEnvelopes, Is.EqualTo(2));
    }

    [TestCase(0, 7, true)]
    [TestCase(0, -7, true)]
    [TestCase(0, 8, false)]
    [TestCase(3, 15, true)]
    [TestCase(3, -16, false)]
    public void IidIndices_AreRangeCheckedOnTheirModesGrid(int mode, int first, bool valid)
    {
        Harness h = new();
        h.Read(Iid(mode, 1, P.Row(10, first)));

        Assert.That(h.Frame.Active, Is.EqualTo(valid));
        Assert.That(h.Invalid(PsInvalidReason.RangeCheck), Is.EqualTo(valid ? 0 : 1));
    }

    [TestCase(0, true)]
    [TestCase(7, true)]
    [TestCase(-1, false)]
    public void IccIndices_LieIn0To7(int first, bool valid)
    {
        Harness h = new();
        h.Read(new P.Data(1, EnableIcc: true, IccMode: 0, Icc: [P.Row(10, first)]));

        Assert.That(h.Frame.Active, Is.EqualTo(valid));
        if (valid) Assert.That(h.Frame.Icc[0][..10], Is.EqualTo(Repeat(first, 10)));
    }

    [Test]
    public void FrequencyDeltas_Accumulate_AndTimeDeltasAddToThePreviousEnvelope()
    {
        Harness h = new();
        // Envelope 0 frequency-coded 1, +1, −2, ...; envelope 1 time-coded +1 everywhere.
        int[] df = [1, 1, -2, 0, 0, 0, 0, 0, 0, 3];
        h.Read(Iid(0, 2, df, Repeat(1, 10)) with { IidDt = [false, true] });
        Assert.That(h.Frame.Iid[0][..10], Is.EqualTo(new[] { 1, 2, 0, 0, 0, 0, 0, 0, 0, 3 }));
        Assert.That(h.Frame.Iid[1][..10], Is.EqualTo(new[] { 2, 3, 1, 1, 1, 1, 1, 1, 1, 4 }));

        // The next frame's time-coded first envelope predicts from the last envelope (the base row).
        h.Read(Iid(0, 1, Repeat(-1, 10)) with { Header = false, IidDt = [true] });
        Assert.That(h.Frame.Iid[0][..10], Is.EqualTo(new[] { 1, 2, 0, 0, 0, 0, 0, 0, 0, 3 }));
    }

    [Test]
    public void P53_ATimeCodedFirstEnvelopeAfterAModeChange_IsRejected()
    {
        Harness h = new();
        h.Read(Iid(1, 1, P.Row(20, 3)));
        h.Read(Iid(0, 1, P.Row(10)) with { IidDt = [true] });

        Assert.That((h.Frame.Active, h.Invalid(PsInvalidReason.ModeChangeTimeCoded)), Is.EqualTo((false, 1L)));
    }

    [Test]
    public void P53_ModeChanges20To10To20_WithFrequencyCoding_DecodeExactly()
    {
        Harness h = new();
        h.Read(Iid(1, 1, P.Row(20, 3)));
        Assert.That(h.Frame.Iid[0][..20], Is.EqualTo(Repeat(3, 20)));
        h.Read(Iid(0, 1, P.Row(10, 3)));
        Assert.That(h.Frame.Iid[0][..10], Is.EqualTo(Repeat(3, 10)));
        Assert.That(h.Frame.IidBase[10..], Is.All.Zero, "positions past the cue count are deterministic");
        h.Read(Iid(1, 1, P.Row(20, 3)));
        Assert.That(h.Frame.Iid[0][..20], Is.EqualTo(Repeat(3, 20)));

        // Same mode again: time coding is legal and predicts from the stored row.
        h.Read(Iid(1, 1, new int[20]) with { Header = false, IidDt = [true] });
        Assert.That((h.Frame.Active, h.Frame.Iid[0][..20]), Is.EqualTo((true, Repeat(3, 20))));
        Assert.That(h.Statistics.PsGridChanges, Is.Zero, "10 and 20 cues share the 20-band grid");
    }

    [Test]
    public void ReviewG20_AModeChangeWithZeroEnvelopes_KeepsTheRawRowUnderTheNewQuantizer()
    {
        Harness h = new();
        h.Read(Iid(3, 1, P.Row(10, 9)));
        h.Read(new P.Data(0, EnableIid: true, IidMode: 4));
        Assert.That((h.Frame.Active, h.Frame.IidMode, h.Frame.Iid[0][..10]), Is.EqualTo((true, 4, Repeat(9, 10))));

        // Fine 9 is outside the coarse grid: holding it under a coarse mode fails the range check.
        h.Read(new P.Data(0, EnableIid: true, IidMode: 1));
        Assert.That(h.Invalid(PsInvalidReason.RangeCheck), Is.EqualTo(1));
    }

    [Test]
    public void ReservedModes_AreRejected_AndInstallNothing()
    {
        Harness h = new();
        h.Read(Iid(0, 1, P.Row(10, 2)));
        h.Read(new P.Data(1, EnableIid: true, IidMode: 6));

        Assert.That((h.Frame.Active, h.Invalid(PsInvalidReason.ReservedMode)), Is.EqualTo((false, 1L)));
        Assert.That(h.Frame.Iid[0], Is.All.Zero, "P49: rows cleared");

        // P48/P49: only a new valid header reactivates; a headerless payload is not applied.
        h.Read(new P.Data(0, Header: false));
        Assert.That((h.Frame.Active, h.Statistics.PsHeaderlessBeforeActivation), Is.EqualTo((false, 1L)));
        h.Read(Iid(0, 1, P.Row(10, 1)));
        Assert.That((h.Frame.Active, h.Statistics.PsActivations), Is.EqualTo((true, 2L)));
    }

    [Test]
    public void ReviewG13_AHeaderlessPayloadBeforeActivation_TakesTheBudget_AndNeverActivates()
    {
        Harness h = new();
        Assert.That(h.Read(new P.Data(1, Header: false)), Is.Zero);
        Assert.That((h.Frame.Active, h.Statistics.PsHeaderlessBeforeActivation, h.Statistics.PsDataFrames), Is.EqualTo((false, 1L, 0L)));
    }

    [Test]
    public void P54_PhaseWithIidDisabled_IsRejected()
    {
        Harness h = new();
        P.Phase phase = new([false], [P.Row(5)], [false], [P.Row(5)]);
        h.Read(new P.Data(1, EnableIcc: true, Icc: [P.Row(10)], EnableExt: true, Phase: phase));

        Assert.That((h.Frame.Active, h.Invalid(PsInvalidReason.IpdWithoutIid)), Is.EqualTo((false, 1L)));
    }

    [Test]
    public void PhaseIndices_WrapModulo8_InBothDirections()
    {
        Harness h = new();
        P.Phase phase = new([false], [[7, 1, 1, 1, 1]], [false], [[0, 7, 7, 0, 0]]);
        Assert.That(h.Read(Iid(0, 1, P.Row(10)) with { EnableExt = true, Phase = phase }), Is.Zero);
        Assert.That((h.Frame.EnableIpdOpd, h.Frame.Ipd[0][..5], h.Frame.Opd[0][..5]),
            Is.EqualTo((true, new[] { 7, 0, 1, 2, 3 }, new[] { 0, 7, 6, 6, 6 })));

        P.Phase next = new([true], [[2, 2, 2, 2, 2]], [true], [[0, 0, 0, 0, 0]]);
        h.Read(Iid(0, 1, P.Row(10)) with { Header = false, EnableExt = true, IidDt = [true], Phase = next });
        Assert.That((h.Frame.Ipd[0][..5], h.Frame.Opd[0][..5]), Is.EqualTo((new[] { 1, 2, 3, 4, 5 }, new[] { 0, 7, 6, 6, 6 })));
    }

    [Test]
    public void ErrataSection11_1_Example_Phase6Plus3Is1_Iid6Plus3IsOutOfRange()
    {
        Harness h = new();
        P.Phase six = new([false], [[6, 0, 0, 0, 0]], [false], [[0, 0, 0, 0, 0]]);
        h.Read(Iid(0, 1, P.Row(10, 6)) with { EnableExt = true, Phase = six });

        P.Phase plus3 = new([true], [[3, 3, 3, 3, 3]], [true], [[0, 0, 0, 0, 0]]);
        h.Read(Iid(0, 1, new int[10]) with { Header = false, EnableExt = true, IidDt = [true], Phase = plus3 });
        Assert.That(h.Frame.Ipd[0][..5], Is.EqualTo(new[] { 1, 1, 1, 1, 1 }), "(6 + 3) mod 8");

        h.Read(Iid(0, 1, P.Row(10, 3)) with { Header = false, EnableExt = true, IidDt = [true] });
        Assert.That((h.Frame.Active, h.Invalid(PsInvalidReason.RangeCheck)), Is.EqualTo((false, 1L)), "coarse 6 + 3 = 9 > 7");
    }

    [Test]
    public void P55_AMissingPhaseExtension_HoldsTheLastPhaseCues()
    {
        Harness h = new();
        P.Phase phase = new([false], [[3, 0, 0, 0, 0]], [false], [[1, 0, 0, 0, 0]]);
        h.Read(Iid(0, 1, P.Row(10)) with { EnableExt = true, Phase = phase });
        Assert.That((h.Frame.EnableIpdOpd, h.Frame.PhaseHeld), Is.EqualTo((true, false)));

        // enable_ext stays installed, but this extension carries no id 0: the cues are held (the float reference's behaviour).
        h.Read(Iid(0, 1, P.Row(10)) with { Header = false, EnableExt = true, ExtraExtensions = [(1, [(0, 6)])] });
        Assert.That((h.Frame.Active, h.Frame.EnableIpdOpd, h.Frame.PhaseHeld, h.Frame.PhaseBaseMode), Is.EqualTo((true, true, true, 0)));
        Assert.That((h.Frame.Ipd[0][..5], h.Frame.Opd[0][..5]), Is.EqualTo((new[] { 3, 3, 3, 3, 3 }, new[] { 1, 1, 1, 1, 1 })));

        // A header with enable_ext = 0 and more envelopes: every envelope takes the last held row.
        h.Read(Iid(0, 3, P.Row(10), P.Row(10), P.Row(10), P.Row(10)) with { EnableExt = false });
        Assert.That((h.Frame.EnableIpdOpd, h.Frame.PhaseHeld, h.Frame.Envelopes), Is.EqualTo((true, true, 4)));
        for (int e = 0; e < 4; e++) Assert.That(h.Frame.Ipd[e][..5], Is.EqualTo(new[] { 3, 3, 3, 3, 3 }), $"envelope {e}");
        Assert.That(h.Statistics.PsHeldPhaseFrames, Is.EqualTo(2));

        // Explicit enable_ipdopd = 0 still turns the cues off.
        h.Read(Iid(0, 1, P.Row(10)) with { EnableExt = true, Phase = phase with { Enable = false } });
        Assert.That((h.Frame.EnableIpdOpd, h.Frame.PhaseHeld, h.Frame.PhaseBaseMode), Is.EqualTo((false, false, -1)));
        Assert.That(h.Frame.Ipd[0], Is.All.Zero);
    }

    [Test]
    public void P55_AMissingPhaseExtension_HoldsNothingWhenPhaseWasOff()
    {
        Harness h = new();
        h.Read(Iid(0, 1, P.Row(10)) with { EnableExt = true, ExtraExtensions = [(1, [(0, 6)])] });
        h.Read(Iid(0, 1, P.Row(10)) with { EnableExt = false });
        Assert.That((h.Frame.EnableIpdOpd, h.Frame.PhaseHeld), Is.EqualTo((false, false)));
    }

    [Test]
    public void ANestedExtensionOverrun_RejectsThePsDataOnly()
    {
        Harness h = new();
        // Five IPD and five OPD codes do not fit a one-byte extension.
        P.Phase phase = new([false], [[1, 1, 1, 1, 1]], [false], [[1, 1, 1, 1, 1]]);
        h.Read(Iid(0, 1, P.Row(10)) with { EnableExt = true, Phase = phase, ExtensionBytes = 1 });

        Assert.That((h.Frame.Active, h.Invalid(PsInvalidReason.Truncated)), Is.EqualTo((false, 1L)));
    }

    [Test]
    public void UnknownExtensionIds_TakeTheRestOfTheExtension()
    {
        Harness h = new();
        Assert.That(h.Read(Iid(0, 1, P.Row(10)) with { EnableExt = true, ExtraExtensions = [(3, [(0x5a5a, 16)])] }), Is.Zero);
        Assert.That((h.Frame.Active, h.Frame.EnableIpdOpd), Is.EqualTo((true, false)));
    }

    [Test]
    public void Table8_44_StereoBands_FollowTheEnabledFamilies()
    {
        Harness h = new();
        h.Read(Iid(2, 1, P.Row(34)));
        Assert.That(h.Frame.StereoBands, Is.EqualTo(34));
        h.Read(new P.Data(1));
        Assert.That(h.Frame.StereoBands, Is.EqualTo(34), "both families disabled: the count stays");
        h.Read(new P.Data(1, EnableIcc: true, IccMode: 3, Icc: [P.Row(10)]));
        Assert.That(h.Frame.StereoBands, Is.EqualTo(20));
        h.Read(new P.Data(1, EnableIcc: true, IccMode: 5, Icc: [P.Row(34)]));
        Assert.That(h.Frame.StereoBands, Is.EqualTo(34));

        Assert.That(h.Statistics.PsGridChanges, Is.EqualTo(3));
    }

    [Test]
    public void DisablingAFamily_ResetsItsRowsAndBase()
    {
        Harness h = new();
        h.Read(new P.Data(1, EnableIid: true, Iid: [P.Row(10, 4)], EnableIcc: true, Icc: [P.Row(10, 2)]));
        h.Read(new P.Data(1, EnableIcc: true, Icc: [P.Row(10, 2)]));

        Assert.That((h.Frame.IidBaseMode, h.Frame.Iid[0].Max(), h.Frame.IidBase.Max()), Is.EqualTo((-1, 0, 0)));
        Assert.That(h.Frame.Icc[0][..10], Is.EqualTo(Repeat(2, 10)));
        // Re-enabled with no previous parameter, a time-coded first envelope predicts from 0 (p1123).
        h.Read(Iid(0, 1, P.Row(10, 1)) with { IidDt = [true] });
        Assert.That((h.Frame.Active, h.Frame.Iid[0][..10]), Is.EqualTo((true, new[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0 })));
    }
}
