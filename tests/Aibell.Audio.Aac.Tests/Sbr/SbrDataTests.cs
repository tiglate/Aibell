using W = Aibell.Audio.Aac.Tests.SbrStreamWriter;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// S4 directed tests (docs/he-aac-sbr-plan.md §5 S4): sbr_grid() classes and checks (Errata C6, P39), the resolution maps of the time delta
/// (Errata C7 / Table 9), coupled histories and start widths (Errata C8 / Table 10), the per-channel amp_res override (Review G30), the
/// Errata D10 range checks, dequantisation (Errata §8.2), the extension loop (Errata C1/C2), and the commit model (P20, P28, P30, P31).
/// </summary>
[TestFixture]
public sealed class SbrDataTests
{
    // Errata Table 9: fTableHigh = [12,13,15,17,20,24] (NHigh 5), fTableLow = [12,13,17,24] (NLow 3).
    private static SbrFrequencyTables Toy(params int[] noise) =>
        SbrFrequencyTables.FromBands([12, 13, 15, 17, 20, 24], [12, 13, 17, 24], noise.Length == 0 ? [12, 24] : noise);

    private static SbrElement Element(SbrFrequencyTables tables)
    {
        SbrElement element = new();
        element.Tables.CopyFrom(tables);
        element.HeaderSeen = true;
        return element;
    }

    /// <summary>Reads, decodes and (if accepted) commits one payload into <paramref name="element"/>, as the decoder does.</summary>
    private static SbrInvalidReason Frame(SbrElement element, int headerAmpRes, bool pair, (int Value, int Bits)[] bits, out SbrDataInfo info)
    {
        byte[] bytes = AacTestData.Pack(bits);
        BitReader reader = new(bytes, 0, bits.Sum(b => b.Bits), soft: true);
        info = default;
        int channels = pair ? 2 : 1;
        SbrInvalidReason reason = SbrDataReader.Read(ref reader, element.Tables, headerAmpRes, pair, element.Work, ref info);
        if (reason == SbrInvalidReason.None) reason = SbrDataReader.Decode(element.Work, element.Channels, channels, element.Tables, ref info);
        if (reason == SbrInvalidReason.None) element.Commit(channels, info.Coupling);
        else element.InvalidateRows();
        return reason;
    }

    private static SbrInvalidReason Sce(SbrElement element, W.Channel channel, int headerAmpRes = 0) =>
        Frame(element, headerAmpRes, false, W.Data(element.Tables, headerAmpRes, channel), out _);

    private static W.Channel Fix(int envelopes, int res, int[] dfEnv, int[][] envelope, int[] dfNoise, int[][] noise, bool[]? harmonics = null) =>
        new(W.Grid.FixFix(envelopes, res), dfEnv, dfNoise, new int[noise[0].Length], envelope, noise, harmonics);

    private static int[] Row(SbrChannel channel, int l, int bands) => channel.Envelope[(l * SbrChannel.Stride)..(l * SbrChannel.Stride + bands)];

    private static int[] NoiseRow(SbrChannel channel, int l, int nq) => channel.Noise[(l * SbrChannel.NoiseStride)..(l * SbrChannel.NoiseStride + nq)];

    // ---- sbr_grid() ----

    private static (SbrInvalidReason Reason, SbrGrid Grid, int Consumed) Grid((int Value, int Bits)[] bits, int numTimeSlots = SbrDataReader.NumTimeSlots)
    {
        byte[] bytes = AacTestData.Pack([.. bits, (0, 16)]);
        BitReader reader = new(bytes, 0, 8 * bytes.Length, soft: true);
        SbrGrid grid = new();
        SbrInvalidReason reason = grid.Read(ref reader, numTimeSlots);
        return (reason, grid, reader.BitPosition);
    }

    [TestCase(1, 1)]
    [TestCase(2, 2)]
    [TestCase(3, 2)]
    [TestCase(4, 3)]
    [TestCase(5, 3)]
    public void PointerBits_AreTheBitLengthOfLE(int numEnvelopes, int bits) => Assert.That(SbrGrid.PointerBits(numEnvelopes), Is.EqualTo(bits));

    [Test]
    public void FixVar_ReadsFreqResLastEnvelopeFirst()
    {
        // FIXVAR, var_bord_1 0, num_rel 2 (rel u = 0, 0), bsPointer 0 (2 bits), wire bits [0,1,1] → r = [1,1,0].
        (SbrInvalidReason reason, SbrGrid grid, _) = Grid([(1, 2), (0, 2), (2, 2), (0, 2), (0, 2), (0, 2), (0, 1), (1, 1), (1, 1)]);

        Assert.That((reason, grid.NumEnvelopes), Is.EqualTo((SbrInvalidReason.None, 3)));
        Assert.That(grid.FreqRes[..3], Is.EqualTo(new[] { 1, 1, 0 }));
    }

    [Test]
    public void VarFix_ReadsFreqResFirstEnvelopeFirst()
    {
        (SbrInvalidReason reason, SbrGrid grid, _) = Grid([(2, 2), (0, 2), (2, 2), (0, 2), (0, 2), (0, 2), (0, 1), (1, 1), (1, 1)]);

        Assert.That((reason, grid.NumEnvelopes), Is.EqualTo((SbrInvalidReason.None, 3)));
        Assert.That(grid.FreqRes[..3], Is.EqualTo(new[] { 0, 1, 1 }));
    }

    [TestCase(0)]
    [TestCase(1)]
    public void FixFix_FourEnvelopes_ConsumesFiveBits_AndSharesItsResolution(int res)
    {
        (SbrInvalidReason reason, SbrGrid grid, int consumed) = Grid([(0, 2), (2, 2), (res, 1)]);

        Assert.That((reason, consumed, grid.NumEnvelopes, grid.NumNoiseFloors), Is.EqualTo((SbrInvalidReason.None, 5, 4, 2)));
        Assert.That(grid.FreqRes[..4], Is.EqualTo(new[] { res, res, res, res }));
        Assert.That(grid.Borders[..5], Is.EqualTo(new[] { 0, 4, 8, 12, 16 }));
        Assert.That(grid.NoiseBorders, Is.EqualTo(new[] { 0, 8, 16 }));
    }

    [TestCase(0, new[] { 0, 16 }, new[] { 0, 16 })]
    [TestCase(1, new[] { 0, 8, 16 }, new[] { 0, 8, 16 })]
    public void FixFix_EvenSpacing(int tmp, int[] borders, int[] noiseBorders)
    {
        (SbrInvalidReason reason, SbrGrid grid, _) = Grid([(0, 2), (tmp, 2), (0, 1)]);

        Assert.That(reason, Is.EqualTo(SbrInvalidReason.None));
        Assert.That(grid.Borders[..borders.Length], Is.EqualTo(borders));
        Assert.That(grid.NoiseBorders[..noiseBorders.Length], Is.EqualTo(noiseBorders));
    }

    [TestCase(2, new[] { 0, 4, 8, 12, 15 }, new[] { 0, 8, 15 })]
    [TestCase(1, new[] { 0, 8, 15 }, new[] { 0, 8, 15 })]
    public void ErrataC6_Table9Row1_FifteenSlotGrid(int tmp, int[] borders, int[] noiseBorders)
    {
        // NINT(15/4) = NINT(3.75) = 4 and NINT(15/2) = NINT(7.5) = 8 (away from zero).
        (SbrInvalidReason reason, SbrGrid grid, _) = Grid([(0, 2), (tmp, 2), (0, 1)], numTimeSlots: 15);

        Assert.That(reason, Is.EqualTo(SbrInvalidReason.None));
        Assert.That(grid.Borders[..borders.Length], Is.EqualTo(borders));
        Assert.That(grid.NoiseBorders, Is.EqualTo(noiseBorders));
    }

    [Test]
    public void VarVar_DerivedExample()
    {
        // var_bord_0 1, var_bord_1 2, n0 1 (u 0 → 2), n1 1 (u 1 → 4), bsPointer 0 (2 bits), r = [0,0,0]: t_E = [1, 3, 14, 18].
        (SbrInvalidReason reason, SbrGrid grid, _) = Grid([(3, 2), (1, 2), (2, 2), (1, 2), (1, 2), (0, 2), (1, 2), (0, 2), (0, 1), (0, 1), (0, 1)]);

        Assert.That((reason, grid.NumEnvelopes), Is.EqualTo((SbrInvalidReason.None, 3)));
        Assert.That(grid.Borders[..4], Is.EqualTo(new[] { 1, 3, 14, 18 }));
        Assert.That(grid.NoiseBorders, Is.EqualTo(new[] { 1, 14, 18 }), "FIXVAR/VARVAR bsPointer 0 → middle border L_E − 1");
    }

    [Test]
    public void ErrataC6_FixFixWithEightEnvelopes_IsRejectedBeforeTheFreqResBit()
    {
        (SbrInvalidReason reason, _, int consumed) = Grid([(0, 2), (3, 2), (1, 1)]);

        Assert.That((reason, consumed), Is.EqualTo((SbrInvalidReason.InvalidGrid, 4)));
    }

    [TestCase(3, 3)]
    [TestCase(2, 3)]
    public void ErrataC6_VarVarWithMoreThanFiveEnvelopes_IsRejectedBeforeAnyBorder(int n0, int n1)
    {
        (SbrInvalidReason reason, _, int consumed) = Grid([(3, 2), (0, 2), (0, 2), (n0, 2), (n1, 2)]);

        Assert.That((reason, consumed), Is.EqualTo((SbrInvalidReason.InvalidGrid, 10)));
    }

    [Test]
    public void ErrataC6_VarVarBordersCrossingTheTrail_AreRejected()
    {
        // var_bord_0 3, n0 3 with u = 3 (8 slots each): t_E = [3, 11, 19, 27, 16] is not increasing.
        (SbrInvalidReason reason, _, _) = Grid([(3, 2), (3, 2), (0, 2), (3, 2), (0, 2), (3, 2), (3, 2), (3, 2), (0, 3), (0, 1), (0, 1), (0, 1), (0, 1)]);

        Assert.That(reason, Is.EqualTo(SbrInvalidReason.InvalidGrid));
    }

    private static (int, int)[] VarGrid(SbrFrameClass frameClass, int numEnvelopes, int bsPointer)
    {
        List<(int, int)> bits = [((int)frameClass, 2)];
        int rel = numEnvelopes - 1;
        switch (frameClass)
        {
            case SbrFrameClass.FixVar:
            case SbrFrameClass.VarFix:
                bits.AddRange([(0, 2), (rel, 2)]);
                for (int i = 0; i < rel; i++) bits.Add((0, 2));
                break;
            default:
                int n0 = rel / 2, n1 = rel - n0;
                bits.AddRange([(0, 2), (0, 2), (n0, 2), (n1, 2)]);
                for (int i = 0; i < rel; i++) bits.Add((0, 2));
                break;
        }
        bits.Add((bsPointer, SbrGrid.PointerBits(numEnvelopes)));
        for (int l = 0; l < numEnvelopes; l++) bits.Add((0, 1));
        return [.. bits];
    }

    [TestCase((int)SbrFrameClass.FixVar, 4, 2, 3)]
    [TestCase((int)SbrFrameClass.FixVar, 4, 3, 2)]
    [TestCase((int)SbrFrameClass.VarVar, 4, 4, 1)]
    [TestCase((int)SbrFrameClass.VarVar, 4, 0, 3)]
    [TestCase((int)SbrFrameClass.VarFix, 4, 0, 1)]
    [TestCase((int)SbrFrameClass.VarFix, 4, 1, 3)]
    [TestCase((int)SbrFrameClass.VarFix, 4, 3, 2)]
    public void MiddleBorder_Table4174(int frameClass, int numEnvelopes, int bsPointer, int middle)
    {
        (SbrInvalidReason reason, SbrGrid grid, _) = Grid(VarGrid((SbrFrameClass)frameClass, numEnvelopes, bsPointer));

        Assert.That(reason, Is.EqualTo(SbrInvalidReason.None));
        Assert.That(grid.NoiseBorders[1], Is.EqualTo(grid.Borders[middle]));
    }

    [TestCase((int)SbrFrameClass.FixVar, 2, 3)]
    [TestCase((int)SbrFrameClass.VarVar, 2, 3)]
    [TestCase((int)SbrFrameClass.VarVar, 4, 5)]
    [TestCase((int)SbrFrameClass.VarVar, 5, 6)]
    [TestCase((int)SbrFrameClass.VarFix, 2, 3)]
    [TestCase((int)SbrFrameClass.VarFix, 4, 5)]
    public void P39_ZeroLengthNoiseFloors_AreRejected(int frameClass, int numEnvelopes, int bsPointer) =>
        Assert.That(Grid(VarGrid((SbrFrameClass)frameClass, numEnvelopes, bsPointer)).Reason, Is.EqualTo(SbrInvalidReason.DegenerateNoiseFloor));

    [TestCase((int)SbrFrameClass.FixVar, 4, 6)]
    [TestCase((int)SbrFrameClass.FixVar, 4, 7)]
    [TestCase((int)SbrFrameClass.VarVar, 5, 7)]
    [TestCase((int)SbrFrameClass.VarFix, 4, 6)]
    [TestCase((int)SbrFrameClass.VarFix, 4, 7)]
    public void PointersBeyondLEPlusOne_AreRejected(int frameClass, int numEnvelopes, int bsPointer) =>
        Assert.That(Grid(VarGrid((SbrFrameClass)frameClass, numEnvelopes, bsPointer)).Reason, Is.EqualTo(SbrInvalidReason.InvalidGrid));

    [Test]
    public void OneEnvelopePointer_IgnoresTheMiddleBorder_AndGivesLA()
    {
        (SbrInvalidReason reason, SbrGrid grid, _) = Grid(VarGrid(SbrFrameClass.FixVar, 1, 1));

        Assert.That((reason, grid.NumNoiseFloors, grid.LA), Is.EqualTo((SbrInvalidReason.None, 1, 1)));
        Assert.That(grid.NoiseBorders[..2], Is.EqualTo(new[] { 0, 16 }));
    }

    // ---- delta decoding (Errata C7 / Table 9, p710-711) ----

    [Test]
    public void ErrataC7_Table9Row2_LowToHigh_AcrossFrames()
    {
        SbrElement element = Element(Toy());
        Assert.That(Sce(element, Fix(1, 0, [0], [[4, 2, 3]], [0], [[10]])), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(Row(element.Channels[0], 0, 3), Is.EqualTo(new[] { 4, 6, 9 }));

        Assert.That(Sce(element, Fix(1, 1, [1], [[0, 0, 0, 0, 0]], [1], [[0]])), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(Row(element.Channels[0], 0, 5), Is.EqualTo(new[] { 4, 6, 6, 9, 9 }));
    }

    [Test]
    public void ErrataC7_Table9Row2_LowToHigh_WithinAFrame()
    {
        SbrElement element = Element(Toy());
        W.Channel channel = new(new W.Grid(SbrFrameClass.VarFix, [0, 1], RelLead: [0]), [0, 1], [0, 0], [0],
            [[4, 2, 3], [0, 0, 0, 0, 0]], [[10], [10]]);

        Assert.That(Sce(element, channel), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(Row(element.Channels[0], 1, 5), Is.EqualTo(new[] { 4, 6, 6, 9, 9 }));
    }

    [Test]
    public void ErrataC7_Table9Row3_HighToLow_AcrossFramesAndWithinAFrame()
    {
        SbrElement element = Element(Toy());
        Assert.That(Sce(element, Fix(1, 1, [0], [[3, 2, 2, 2, 2]], [0], [[10]])), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(Sce(element, Fix(1, 0, [1], [[0, 0, 0]], [1], [[0]])), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(Row(element.Channels[0], 0, 3), Is.EqualTo(new[] { 3, 5, 9 }));

        W.Channel within = new(new W.Grid(SbrFrameClass.VarFix, [1, 0], RelLead: [0]), [0, 1], [0, 0], [0], [[3, 2, 2, 2, 2], [0, 0, 0]], [[10], [10]]);
        Assert.That(Sce(element, within), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(Row(element.Channels[0], 1, 3), Is.EqualTo(new[] { 3, 5, 9 }));
    }

    [Test]
    public void NoiseTimeDelta_PredictsTheSameBandOfTheLastFloor()
    {
        SbrElement element = Element(Toy(12, 17, 24));
        Assert.That(Sce(element, Fix(2, 0, [0, 1], [[40, 0, 0], [0, 0, 0]], [0, 1], [[10, 3], [1, -2]])), Is.EqualTo(SbrInvalidReason.None));
        Assert.That((NoiseRow(element.Channels[0], 0, 2), NoiseRow(element.Channels[0], 1, 2)), Is.EqualTo((new[] { 10, 13 }, new[] { 11, 11 })));

        Assert.That(Sce(element, Fix(1, 0, [1], [[0, 0, 0]], [1], [[2, 2]])), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(NoiseRow(element.Channels[0], 0, 2), Is.EqualTo(new[] { 13, 13 }));
    }

    [Test]
    public void ErrataC8_CoupledHistories_LevelAndBalanceEachPredictFromTheirOwnRow()
    {
        SbrElement element = Element(Toy());
        W.Channel level = Fix(1, 0, [0], [[40, 0, 0]], [0], [[10]]);
        W.Channel balance = Fix(1, 0, [0], [[12, 1, 0]], [0], [[6]]);
        Assert.That(Frame(element, 0, true, W.Data(element.Tables, 0, level, balance, coupling: true), out _), Is.EqualTo(SbrInvalidReason.None));
        Assert.That((Row(element.Channels[0], 0, 3), Row(element.Channels[1], 0, 3)), Is.EqualTo((new[] { 40, 40, 40 }, new[] { 24, 26, 26 })));

        W.Channel levelDelta = Fix(1, 0, [1], [[1, 1, 1]], [1], [[0]]);
        W.Channel balanceDelta = Fix(1, 0, [1], [[1, 1, 1]], [1], [[0]]);
        Assert.That(Frame(element, 0, true, W.Data(element.Tables, 0, levelDelta, balanceDelta, coupling: true), out _), Is.EqualTo(SbrInvalidReason.None));
        Assert.That((Row(element.Channels[0], 0, 3), Row(element.Channels[1], 0, 3)), Is.EqualTo((new[] { 41, 41, 41 }, new[] { 26, 28, 28 })), "δ = 2 on balance");
    }

    // ---- start widths and the amp_res override (Errata C8 / Table 10, Review G30) ----

    [TestCase(0, false, 100, 100)]
    [TestCase(0, true, 40, 80)]
    [TestCase(1, false, 50, 50)]
    [TestCase(1, true, 20, 40)]
    public void ErrataC8_Table10_EnvelopeStartWidths(int ampRes, bool balance, int start, int index)
    {
        SbrElement element = Element(Toy());
        // amp_res 1 needs a grid other than FIXFIX/1, which would force 1.5 dB.
        int envelopes = ampRes == 0 ? 1 : 2;
        int[] df = envelopes == 1 ? [0] : [0, 1];
        int[][] Rows(int first) => envelopes == 1 ? [[first, 0, 0]] : [[first, 0, 0], [0, 0, 0]];
        int[][] noise = envelopes == 1 ? [[10]] : [[10], [0]];
        W.Channel subject = Fix(envelopes, 0, df, Rows(start), df, noise);
        W.Channel level = Fix(envelopes, 0, df, Rows(40), df, noise);
        (int, int)[] bits = balance ? W.Data(element.Tables, ampRes, level, subject, coupling: true) : W.Data(element.Tables, ampRes, subject);

        Assert.That(Frame(element, ampRes, balance, bits, out SbrDataInfo info), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(info.BitsLeft, Is.Zero, "exact consumption");
        Assert.That(element.Channels[balance ? 1 : 0].Envelope[0], Is.EqualTo(index));
    }

    [TestCase(false, 20, 20)]
    [TestCase(true, 13, 26)]
    public void ErrataC8_Table10_NoiseStartWidths(bool balance, int start, int index)
    {
        SbrElement element = Element(Toy());
        W.Channel level = Fix(1, 0, [0], [[40, 0, 0]], [0], [[balance ? 10 : start]]);
        W.Channel balanceChannel = Fix(1, 0, [0], [[12, 0, 0]], [0], [[start]]);
        (int, int)[] bits = balance ? W.Data(element.Tables, 0, level, balanceChannel, coupling: true) : W.Data(element.Tables, 0, level);

        Assert.That(Frame(element, 0, balance, bits, out SbrDataInfo info), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(info.BitsLeft, Is.Zero);
        Assert.That(element.Channels[balance ? 1 : 0].Noise[0], Is.EqualTo(index));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AmpResOverride_PerChannel_UncoupledPair(bool mirror)
    {
        // Header amp_res 1: the FIXFIX/1 channel reads a 7-bit start at 1.5 dB, the FIXVAR/2 channel a 6-bit start at 3.0 dB.
        SbrElement element = Element(Toy());
        W.Channel fixFix = Fix(1, 0, [0], [[100, 0, 0]], [0], [[10]]);
        W.Channel fixVar = new(new W.Grid(SbrFrameClass.FixVar, [0, 0], RelTrail: [0]), [0, 1], [0, 0], [0], [[30, 0, 0], [0, 0, 0]], [[10], [10]]);
        (W.Channel first, W.Channel second) = mirror ? (fixVar, fixFix) : (fixFix, fixVar);

        Assert.That(Frame(element, 1, true, W.Data(element.Tables, 1, first, second), out SbrDataInfo info), Is.EqualTo(SbrInvalidReason.None));

        SbrChannel coarse = element.Channels[mirror ? 0 : 1], fine = element.Channels[mirror ? 1 : 0];
        Assert.That((info.BitsLeft, fine.AmpRes, coarse.AmpRes), Is.EqualTo((0, 0, 1)));
        Assert.That(fine.EnvelopeOrig[0], Is.EqualTo(64 * Math.Pow(2, 50)), "a = 2");
        Assert.That(coarse.EnvelopeOrig[0], Is.EqualTo(64 * Math.Pow(2, 30)), "a = 1");
    }

    [Test]
    public void AmpResOverride_CoupledPair_AppliesToBothChannels_WithPan24()
    {
        SbrElement element = Element(Toy());
        W.Channel level = Fix(1, 0, [0], [[100, 0, 0]], [0], [[6]]);
        W.Channel balance = Fix(1, 0, [0], [[12, 0, 0]], [0], [[6]]);

        Assert.That(Frame(element, 1, true, W.Data(element.Tables, 1, level, balance, coupling: true), out SbrDataInfo info), Is.EqualTo(SbrInvalidReason.None));

        Assert.That((info.BitsLeft, element.Channels[0].AmpRes, element.Channels[1].AmpRes), Is.EqualTo((0, 0, 0)));
        Assert.That(element.Channels[1].Envelope[0], Is.EqualTo(24), "6-bit balance start ×2 = P at 1.5 dB");
        Assert.That(element.Channels[0].EnvelopeOrig[0], Is.EqualTo(element.Channels[1].EnvelopeOrig[0]), "E1 = P → equal channels");
        Assert.That(element.Channels[0].EnvelopeOrig[0], Is.EqualTo(64 * Math.Pow(2, 50)));
    }

    [Test]
    public void AmpResChange_RawIndexCarry()
    {
        // Review G5: stored indices carry across an amp_res change unscaled and are dequantised with the current a.
        SbrElement element = Element(Toy());
        Assert.That(Sce(element, Fix(1, 0, [0], [[8, 0, 0]], [0], [[10]]), headerAmpRes: 1), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(element.Channels[0].EnvelopeOrig[0], Is.EqualTo(1024));

        Assert.That(Sce(element, Fix(2, 0, [1, 1], [[0, 0, 0], [0, 0, 0]], [1, 1], [[0], [0]]), headerAmpRes: 1), Is.EqualTo(SbrInvalidReason.None));
        Assert.That((element.Channels[0].Envelope[0], element.Channels[0].EnvelopeOrig[0]), Is.EqualTo((8, 16384.0)));

        Assert.That(Sce(element, Fix(1, 0, [1], [[0, 0, 0]], [1], [[0]]), headerAmpRes: 1), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(element.Channels[0].EnvelopeOrig[0], Is.EqualTo(1024));
    }

    // ---- Errata D10 range checks ----

    [TestCase(30, 1, SbrInvalidReason.RangeCheck)]
    [TestCase(0, -1, SbrInvalidReason.RangeCheck)]
    [TestCase(29, 1, SbrInvalidReason.None)]
    public void ErrataD10_NoiseLevelReachedByADelta(int start, int delta, SbrInvalidReason expected)
    {
        SbrElement element = Element(Toy(12, 17, 24));
        Assert.That(Sce(element, Fix(1, 0, [0], [[40, 0, 0]], [0], [[start, delta]])), Is.EqualTo(expected));
    }

    [Test]
    public void ErrataD10_AbsoluteNoiseStart31_IsAcceptedAndCountedAsAnIsoDeparture()
    {
        SbrElement element = Element(Toy(12, 17, 24));
        Assert.That(Frame(element, 0, false, W.Data(element.Tables, 0, Fix(1, 0, [0], [[40, 0, 0]], [0], [[31, -1]])), out SbrDataInfo info),
            Is.EqualTo(SbrInvalidReason.None));
        Assert.That((NoiseRow(element.Channels[0], 0, 2), info.IsoDeparture), Is.EqualTo((new[] { 31, 30 }, true)));
    }

    [TestCase(12, 1, 26, SbrInvalidReason.None, true)]
    [TestCase(15, 1, 32, SbrInvalidReason.RangeCheck, false)]
    [TestCase(10, 1, 22, SbrInvalidReason.None, false)]
    public void ErrataD10_CoupledNoiseBalanceReachedByADelta(int start, int delta, int value, SbrInvalidReason expected, bool departure)
    {
        SbrElement element = Element(Toy(12, 17, 24));
        W.Channel level = Fix(1, 0, [0], [[40, 0, 0]], [0], [[10, 0]]);
        W.Channel balance = Fix(1, 0, [0], [[12, 0, 0]], [0], [[start, delta]]);

        Assert.That(Frame(element, 0, true, W.Data(element.Tables, 0, level, balance, coupling: true), out SbrDataInfo info), Is.EqualTo(expected));
        if (expected == SbrInvalidReason.None) Assert.That((element.Channels[1].Noise[1], info.IsoDeparture), Is.EqualTo((value, departure)));
    }

    [Test]
    public void ErrataD10_AbsoluteNoiseBalanceStart31_Gives62_Accepted()
    {
        SbrElement element = Element(Toy());
        W.Channel level = Fix(1, 0, [0], [[40, 0, 0]], [0], [[10]]);
        W.Channel balance = Fix(1, 0, [0], [[12, 0, 0]], [0], [[31]]);

        Assert.That(Frame(element, 0, true, W.Data(element.Tables, 0, level, balance, coupling: true), out SbrDataInfo info), Is.EqualTo(SbrInvalidReason.None));
        Assert.That((element.Channels[1].Noise[0], info.IsoDeparture), Is.EqualTo((62, true)));
    }

    [TestCase(120, 8, SbrInvalidReason.EnvelopeRange)]
    [TestCase(3, -4, SbrInvalidReason.EnvelopeRange)]
    [TestCase(120, 7, SbrInvalidReason.None)]
    [TestCase(4, -4, SbrInvalidReason.None)]
    public void ErrataD10_EnvelopeReachedByADelta(int start, int delta, SbrInvalidReason expected)
    {
        SbrElement element = Element(Toy());
        Assert.That(Sce(element, Fix(1, 0, [0], [[start, delta, 0]], [0], [[10]])), Is.EqualTo(expected));
    }

    // ---- dequantisation (p712-713, Errata §8.2) ----

    [Test]
    public void Dequantisation_Identities()
    {
        SbrElement element = Element(Toy());
        Assert.That(Sce(element, Fix(1, 0, [0], [[0, 4, 0]], [0], [[6]])), Is.EqualTo(SbrInvalidReason.None));

        Assert.That(element.Channels[0].EnvelopeOrig[..3], Is.EqualTo(new[] { 64.0, 256.0, 256.0 }));
        Assert.That(element.Channels[0].NoiseOrig[0], Is.EqualTo(1.0));
    }

    [TestCase(5, 6553.6, 26214.4)]
    [TestCase(6, 16384.0, 16384.0)]
    public void CoupledDequant_ErrataExample(int balanceStart, double left, double right)
    {
        // amp_res 1 (a = 1, P = 12) on a FIXFIX/2 grid; E0 = 8, E1 = 2 × start; Q0 = 6, Q1 = 12.
        SbrElement element = Element(Toy());
        W.Channel level = Fix(2, 0, [0, 1], [[8, 0, 0], [0, 0, 0]], [0, 1], [[6], [0]]);
        W.Channel balance = Fix(2, 0, [0, 1], [[balanceStart, 0, 0], [0, 0, 0]], [0, 1], [[6], [0]]);

        Assert.That(Frame(element, 1, true, W.Data(element.Tables, 1, level, balance, coupling: true), out _), Is.EqualTo(SbrInvalidReason.None));
        Assert.That(element.Channels[0].EnvelopeOrig[0], Is.EqualTo(left).Within(1e-9).Percent);
        Assert.That(element.Channels[1].EnvelopeOrig[0], Is.EqualTo(right).Within(1e-9).Percent);
        Assert.That(element.Channels[0].EnvelopeOrig[0] + element.Channels[1].EnvelopeOrig[0], Is.EqualTo(32768).Within(1e-9).Percent);
        Assert.That((element.Channels[0].NoiseOrig[0], element.Channels[1].NoiseOrig[0]), Is.EqualTo((1.0, 1.0)));
    }

    // ---- harmonics and the extension loop ----

    [Test]
    public void ErrataC8_Harmonics_ArePerChannelEvenWhenCoupled()
    {
        SbrElement element = Element(Toy());
        W.Channel level = Fix(1, 0, [0], [[40, 0, 0]], [0], [[10]]);
        W.Channel balance = Fix(1, 0, [0], [[12, 0, 0]], [0], [[6]], harmonics: [false, false, true, false, false]);

        Assert.That(Frame(element, 0, true, W.Data(element.Tables, 0, level, balance, coupling: true), out SbrDataInfo info), Is.EqualTo(SbrInvalidReason.None));
        Assert.That((info.BitsLeft, element.Channels[0].AddHarmonicFlag, element.Channels[1].AddHarmonicFlag), Is.EqualTo((0, false, true)));
        Assert.That(element.Channels[1].AddHarmonic[..5], Is.EqualTo(new[] { false, false, true, false, false }));
    }

    [Test]
    public void Extension_EscapedSizeHasNoMinusOne_AndPsIsSkippedWhole()
    {
        // bs_extension_size 15 + bs_esc_count 3 = 18 bytes (no −1); without an eligible PS owner the id-2 payload takes every remaining bit (Errata C1).
        SbrElement element = Element(Toy());
        (int, int)[] bits = W.Data(element.Tables, 0, Fix(1, 0, [0], [[40, 0, 0]], [0], [[10]]), extensions: [(2, 8 * 18 - 2)], extensionBytes: 18);

        Assert.That(Frame(element, 0, false, bits, out SbrDataInfo info), Is.EqualTo(SbrInvalidReason.None));
        Assert.That((info.BitsLeft, info.PsPayloads), Is.EqualTo((0, 1)));

        Assert.That(Frame(element, 0, false, bits[..^1], out _), Is.EqualTo(SbrInvalidReason.Truncated), "a fill one field short");
    }

    // ---- the commit model at decoder level (P20, P28, P30, P31) ----

    private const string Mono = "rate_22050_mono";
    private static SbrHeader Base => W.Header(start: 5, stop: 9);

    private static List<byte[]> Inject(string name, Func<int, SbrInjector.Element[]> fills) =>
        SbrInjector.BeforeEnd(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac", name + ".aac")), fills);

    private static AacDecoder Decode(IEnumerable<byte[]> frames, Action<int, AacDecoder>? after = null)
    {
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        int index = 0;
        foreach (byte[] frame in frames)
        {
            Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
            int offset = header.HeaderLength;
            decoder.DecodeBlock(frame, header, 0, ref offset, out _);
            after?.Invoke(index++, decoder);
        }
        return decoder;
    }

    /// <summary>An SCE payload: the header when given, then one FIXFIX/1 envelope (start <paramref name="start"/>) and one noise floor.</summary>
    private static SbrInjector.Element Payload(SbrHeader? header, SbrHeader active, int dfEnv = 0, int start = 40, int noiseStart = 10, int noiseDelta = 0)
    {
        SbrFrequencyTables tables = W.Tables(44100, active);
        int[] envelope = [dfEnv == 0 ? start : 1, .. Enumerable.Repeat(dfEnv == 0 ? 0 : 1, tables.NLow - 1)];
        int[] noise = [noiseStart, .. Enumerable.Repeat(0, tables.NQ - 2), noiseDelta];
        W.Channel channel = new(W.Grid.FixFix(), [dfEnv], [0], new int[tables.NQ], [envelope], [noise]);
        return W.Fill(header, W.Data(tables, active.AmpRes, channel));
    }

    [Test]
    public void P28_ATimeDeltaWithoutHistory_IsRejected_AndAFrequencyCodedFrameRestores()
    {
        List<byte[]> frames = [.. Inject(Mono, i => [Payload(i == 0 ? Base : null, Base, dfEnv: i == 0 ? 1 : 0)]).Take(4)];

        AacStatistics s = Decode(frames).Statistics;

        Assert.That((s.SbrInvalidFrames(SbrInvalidReason.NoDeltaHistory), s.SbrDataFrames), Is.EqualTo((1L, 3L)));
    }

    [Test]
    public void P28_ATimeDeltaAfterAConcealedFrame_IsRejected()
    {
        List<byte[]> frames = [.. Inject(Mono, i => [Payload(i == 0 ? Base : null, Base, dfEnv: i == 0 ? 0 : 1)]).Take(4)];

        AacDecoder decoder = Decode(frames, (i, d) => { if (i == 1) d.Conceal(1); });

        // Frame 2 predicts across the concealed frame 1: rejected; frame 3 predicts from a rejected frame: rejected too.
        Assert.That((decoder.Statistics.SbrInvalidFrames(SbrInvalidReason.NoDeltaHistory), decoder.Statistics.SbrDataFrames), Is.EqualTo((2L, 2L)));
    }

    [Test]
    public void P30_SameCountReset_KeepsIndexHistory_ACountChangeDoesNot()
    {
        SbrFrequencyTables base44 = W.Tables(44100, Base);
        SbrHeader[] candidates = [.. from start in Enumerable.Range(0, 16) from stop in Enumerable.Range(0, 14)
                                     select W.Header(start, stop)];
        bool Usable(SbrHeader h, out SbrFrequencyTables t)
        {
            t = new SbrFrequencyTables();
            return t.TryBuild(44100, h) == SbrInvalidReason.None;
        }
        SbrHeader same = candidates.First(h => Usable(h, out var t) && t.Kx != base44.Kx && (t.NHigh, t.NLow, t.NQ) == (base44.NHigh, base44.NLow, base44.NQ));
        SbrHeader other = candidates.First(h => Usable(h, out var t) && t.NLow != base44.NLow);

        AacStatistics keep = Decode(Inject(Mono, i => [Payload(i == 1 ? same : i == 0 ? Base : null, i == 0 ? Base : same, dfEnv: i == 0 ? 0 : 1)]).Take(3)).Statistics;
        AacStatistics lose = Decode(Inject(Mono, i => [Payload(i == 1 ? other : i == 0 ? Base : null, i == 0 ? Base : other, dfEnv: i == 0 ? 0 : 1)]).Take(3)).Statistics;

        Assert.That((keep.SbrResets, keep.SbrDataFrames, keep.SbrInvalidFrames(SbrInvalidReason.NoDeltaHistory)), Is.EqualTo((2L, 3L, 0L)));
        Assert.That((lose.SbrResets, lose.SbrInvalidFrames(SbrInvalidReason.NoDeltaHistory)), Is.EqualTo((2L, 2L)));
    }

    [Test]
    public void P31_ARejectedPairFrame_CommitsNothing()
    {
        SbrFrequencyTables tables = W.Tables(44100, Base);
        W.Channel Flat(int start, int noiseDelta = 0) =>
            new(W.Grid.FixFix(), [0], [0], new int[tables.NQ], [[start, .. new int[tables.NLow - 1]]], [[30, .. Enumerable.Repeat(0, tables.NQ - 2), noiseDelta]]);
        SbrInjector.Element good = W.Fill(Base, W.Data(tables, 0, Flat(40), Flat(50)));
        // Frame 1: channel 0 is valid (start 60), channel 1's last noise delta reaches 31.
        SbrInjector.Element bad = W.Fill(null, W.Data(tables, 0, Flat(60), Flat(50, noiseDelta: 1)));
        int[]? before = null;

        AacDecoder decoder = Decode(Inject("ms_22k_stereo", i => [i == 0 ? good : bad]).Take(2), (i, d) =>
        {
            if (i == 0) before = [.. d.SbrState!.Element(0).Channels[0].Envelope];
        });

        SbrElement element = decoder.SbrState!.Element(0);
        Assert.That(decoder.Statistics.SbrInvalidFrames(SbrInvalidReason.RangeCheck), Is.EqualTo(1));
        Assert.That(element.Channels[0].Envelope, Is.EqualTo(before), "channel 0's valid data was not committed");
        Assert.That((element.Channels[0].EnvelopeRowValid, element.Channels[1].NoiseRowValid), Is.EqualTo((false, false)));
    }

    [Test]
    public void P20_DuplicateFills_FirstValidWins_AndTheNextFramePredictsFromIt()
    {
        AacDecoder decoder = Decode(Inject(Mono, i => i == 0 ? [Payload(Base, Base, start: 40), Payload(Base, Base, start: 70)] : [Payload(null, Base, dfEnv: 1)]).Take(2));

        Assert.That((decoder.Statistics.SbrDuplicateFills, decoder.Statistics.SbrDataFrames), Is.EqualTo((1L, 2L)));
        Assert.That(decoder.SbrState!.Element(0).Channels[0].Envelope[0], Is.EqualTo(41), "40 from the first payload, then +1");
    }

    [Test]
    public void P20_DuplicateFills_AnInvalidFirstGivesWayToAValidSecond()
    {
        // The first payload's noise delta leaves [0, 30]; the second is valid and is the one used.
        AacDecoder decoder = Decode(Inject(Mono, _ => [Payload(Base, Base, noiseStart: 30, noiseDelta: 1), Payload(Base, Base, start: 70)]).Take(1));

        Assert.That((decoder.Statistics.SbrInvalidFrames(SbrInvalidReason.RangeCheck), decoder.Statistics.SbrDataFrames), Is.EqualTo((1L, 1L)));
        Assert.That(decoder.SbrState!.Element(0).Channels[0].Envelope[0], Is.EqualTo(70));
    }

    [Test]
    public void P39_ARejectedDegenerateFloor_DoesNotPredict()
    {
        SbrFrequencyTables tables = W.Tables(44100, Base);
        // VARFIX L_E = 2, bsPointer 3 → middle border 2 = L_E: rejected; the next frame's time-coded noise has no base.
        W.Channel degenerate = new(new W.Grid(SbrFrameClass.VarFix, [0, 0], RelLead: [0], Pointer: 3), [0, 1], [0, 0], new int[tables.NQ],
            [[40, .. new int[tables.NLow - 1]], new int[tables.NLow]], [[10, .. new int[tables.NQ - 1]], new int[tables.NQ]]);
        W.Channel timeNoise = new(W.Grid.FixFix(), [0], [1], new int[tables.NQ], [[40, .. new int[tables.NLow - 1]]], [new int[tables.NQ]]);
        SbrInjector.Element[] fills = [Payload(Base, Base), W.Fill(null, W.Data(tables, 0, degenerate)), W.Fill(null, W.Data(tables, 0, timeNoise))];

        AacStatistics s = Decode(Inject(Mono, i => [fills[Math.Min(i, 2)]]).Take(3)).Statistics;

        Assert.That((s.SbrInvalidFrames(SbrInvalidReason.DegenerateNoiseFloor), s.SbrInvalidFrames(SbrInvalidReason.NoDeltaHistory), s.SbrDataFrames),
            Is.EqualTo((1L, 1L, 1L)));
    }

    [Test]
    public void G10_ACpeWithAnSceSyntaxFill_NeverThrows_AndTheNextCorrectFrameRestores()
    {
        SbrFrequencyTables tables = W.Tables(44100, Base);
        W.Channel flat = W.Flat(tables);
        SbrInjector.Element[] fills =
        [
            W.Fill(Base, W.Data(tables, 0, flat, flat)),
            W.Fill(null, W.Data(tables, 0, flat)),
            W.Fill(null, W.Data(tables, 0, flat, flat)),
        ];

        AacStatistics s = Decode(Inject("ms_22k_stereo", i => [fills[Math.Min(i, 2)]]).Take(3)).Statistics;

        long invalid = Enum.GetValues<SbrInvalidReason>().Sum(s.SbrInvalidFrames);
        Assert.That(invalid + s.SbrDataFrames, Is.EqualTo(3), "every frame is either accepted or named");
        Assert.That(s.SbrDataFrames, Is.GreaterThanOrEqualTo(2), "frames 0 and 2");
    }
}
