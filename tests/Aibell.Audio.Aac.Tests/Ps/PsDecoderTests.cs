using P = Aibell.Audio.Aac.Tests.PsWriter;
using W = Aibell.Audio.Aac.Tests.SbrStreamWriter;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// PS1 through the decoder: ps_data in the SBR extension budget (Errata C2), duplicates, eligibility (P25), the stage behind the outer SBR
/// payload (P51), seek clearing (P7), and the stereo rendering of PS2 (P49, P50).
/// </summary>
[TestFixture]
public sealed class PsDecoderTests
{
    private const string Mono = "rate_22050_mono";
    private const string Stereo = "ms_22k_stereo";
    private static SbrHeader Base => W.Header(start: 5, stop: 9);

    private static P.Data Valid(int first, bool header = true) => new(1, Header: header, EnableIid: true, Iid: [P.Row(10, first)]);

    internal static List<byte[]> Inject(string name, Func<int, SbrInjector.Element[]> fills) =>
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

    /// <summary>An SCE (or CPE) SBR payload with a valid FIXFIX envelope and the given id-2 payloads; <paramref name="envelopeStart"/> 127 with a
    /// +1 delta fails the outer range check after the extension was read.</summary>
    internal static SbrInjector.Element Payload(bool header, P.Data[] ps, bool pair = false, bool outerFailure = false)
    {
        SbrFrequencyTables tables = W.Tables(44100, Base);
        int[] envelope = [outerFailure ? 127 : 40, outerFailure ? 1 : 0, .. new int[tables.NLow - 2]];
        W.Channel channel = new(W.Grid.FixFix(), [0], [0], new int[tables.NQ], [envelope], [[10, .. new int[tables.NQ - 1]]]);
        (int, (int, int)[])[] extensions = [.. ps.Select(d => (2, P.Bits(d)))];
        int bits = extensions.Sum(e => 2 + e.Item2.Sum(f => f.Item2));
        return W.Fill(header ? Base : null, W.Data(tables, 0, channel, pair ? channel : null, rawExtensions: extensions, extensionBytes: (bits + 7) / 8));
    }

    [Test]
    public void ErrataC2_PsDataUsesOnlyItsBits_AndTheLastValidDuplicateControls()
    {
        // Two id-2 payloads share one budget: the loop continues after the first with the bits it left.
        AacDecoder decoder = Decode(Inject(Mono, i => [Payload(i == 0, [Valid(1), Valid(2)])]).Take(3));
        AacStatistics s = decoder.Statistics;
        PsFrame frame = decoder.SbrState!.Ps!.Committed;

        Assert.That((s.SbrDataFrames, s.SbrLooseEnds, s.PsDataFrames, s.PsDuplicatePayloads, s.PsIgnoredPayloads), Is.EqualTo((3L, 0L, 3L, 3L, 0L)));
        Assert.That((frame.Active, frame.Iid[0][..10]), Is.EqualTo((true, Enumerable.Repeat(2, 10).ToArray())));
        Assert.That(s.PsActivations, Is.EqualTo(1));
    }

    [Test]
    public void ReviewG17_AnInvalidDuplicateAfterAValidOne_DoesNotReject()
    {
        P.Data reserved = new(1, EnableIid: true, IidMode: 7);
        AacDecoder decoder = Decode(Inject(Mono, i => [Payload(i == 0, [Valid(3), reserved])]).Take(2));

        Assert.That((decoder.SbrState!.Ps!.Active, decoder.Statistics.PsInvalidFrames(PsInvalidReason.ReservedMode)), Is.EqualTo((true, 0L)));
        Assert.That(decoder.SbrState.Ps.Committed.Iid[0][0], Is.EqualTo(3));
    }

    [Test]
    public void ReviewG17_DuplicatesAreParsedInOrder_AHeaderlessOneReadsTheHeaderBeforeIt()
    {
        // On a fresh stream the first payload activates PS, so the headerless second one is applied on top of it.
        AacDecoder decoder = Decode(Inject(Mono, i => [Payload(i == 0, [Valid(1), Valid(2, header: false) with { IidDt = [true] }])]).Take(1));
        AacStatistics s = decoder.Statistics;

        Assert.That((decoder.SbrState!.Ps!.Active, s.PsHeaderlessBeforeActivation, s.PsActivations), Is.EqualTo((true, 0L, 1L)));
        Assert.That(decoder.SbrState.Ps.Committed.Iid[0][..10], Is.EqualTo(new[] { 3, 1, 1, 1, 1, 1, 1, 1, 1, 1 }), "time-coded on the first");
    }

    [Test]
    public void ReviewG17_ARejectedDuplicateBeforeAValidOne_KeepsTheBudgetAligned()
    {
        P.Data decreasing = Valid(5) with { FrameClass = 1, NumEnvIdx = 1, Borders = [9, 4], Iid = [P.Row(10, 5), P.Row(10)] };
        AacDecoder decoder = Decode(Inject(Mono, i => [Payload(i == 0, [decreasing, Valid(2)])]).Take(2));
        AacStatistics s = decoder.Statistics;

        Assert.That((decoder.SbrState!.Ps!.Active, s.PsInvalidFrames(PsInvalidReason.DecreasingBorder), s.SbrLooseEnds), Is.EqualTo((true, 0L, 0L)));
        Assert.That(decoder.SbrState.Ps.Committed.Iid[0][..10], Is.EqualTo(Enumerable.Repeat(2, 10).ToArray()));
    }

    [Test]
    public void ARejectedPsData_LeavesTheSbrFrameValid()
    {
        P.Data decreasing = Valid(1) with { FrameClass = 1, NumEnvIdx = 1, Borders = [9, 4], Iid = [P.Row(10), P.Row(10)] };
        AacDecoder decoder = Decode(Inject(Mono, i => [Payload(i == 0, [i == 2 ? decreasing : Valid(1, header: i == 0)])]).Take(4));
        AacStatistics s = decoder.Statistics;

        Assert.That((s.SbrDataFrames, s.SbrHfChannelFrames), Is.EqualTo((4L, 4L)), "Review G17 F4a: a PS failure only");
        Assert.That(s.PsInvalidFrames(PsInvalidReason.DecreasingBorder), Is.EqualTo(1));
        Assert.That((decoder.SbrState!.Ps!.Active, s.PsHeaderlessBeforeActivation), Is.EqualTo((false, 1L)), "P49: a new header is needed");
    }

    [Test]
    public void P49_P50_ARejectionBypassesPs_UntilANewHeaderRestartsIt()
    {
        // Frames 0-1 pan right (IID index 5), frame 2 is rejected, frame 3 is headerless (stays inactive), frame 4 brings a header back.
        P.Data decreasing = Valid(5) with { FrameClass = 1, NumEnvIdx = 1, Borders = [9, 4], Iid = [P.Row(10), P.Row(10)] };
        // Compared after the first 1024 output samples: the banks keep running (P49), so the stereo tail of the last PS frame rings into the
        // first ~600 samples of the next one.
        List<bool> stereo = [];
        Decode(Inject(Mono, i => [Payload(i is 0 or 4, [i == 2 ? decreasing : Valid(5, header: i is 0 or 4)])]).Take(6),
            (_, d) => stereo.Add(!d.GetChannel(0)[1024..].SequenceEqual(d.GetChannel(1)[1024..])));

        Assert.That(stereo, Is.EqualTo(new[] { true, true, false, false, true, true }), "P50: dual mono while inactive; P49: restart on a header");
    }

    [Test]
    public void ErrataD15_OmittedPsDataReplaysTheCommittedFrame()
    {
        List<bool> stereo = [];
        AacDecoder decoder = Decode(Inject(Mono, i => [Payload(i == 0, i is 1 or 2 ? [] : [Valid(5, header: i == 0)])]).Take(4),
            (_, d) => stereo.Add(!d.GetChannel(0)[1024..].SequenceEqual(d.GetChannel(1)[1024..])));

        Assert.That(stereo, Is.EqualTo(new[] { true, true, true, true }), "omission keeps PS active and rendering");
        Assert.That((decoder.Statistics.PsDataFrames, decoder.SbrState!.Ps!.Active), Is.EqualTo((2L, true)));
        Assert.That((decoder.Statistics.PsFrames, decoder.Statistics.PsAbsentFrames), Is.EqualTo((4L, 2L)));
    }

    [Test]
    public void Statistics_CountTheRenderedPsFrames_AndP52_ResetsTheGridOnce()
    {
        // Frames 0-1: 20-band grid, Ra; frame 2: 34-band grid, Rb; frames 3-4 omitted (replayed); frame 5 drops the phase extension (held, P55).
        P.Data Frame(int i) => i < 2 ? PsSynthetic.Constant(1, 1, 1, 1, 1, 2)
            : i == 5 ? PsSynthetic.Constant(5, 1, 5, 1, 1, 2) with { EnableExt = false } : PsSynthetic.Constant(5, 1, 5, 1, 1, 2);
        AacDecoder decoder = Decode(Inject(Mono, i => [Payload(i == 0, i is 3 or 4 ? [] : [Frame(i)])]).Take(6));
        AacStatistics s = decoder.Statistics;

        Assert.That((s.PsFrames, s.PsAbsentFrames, s.PsIpdOpdFrames, s.PsGrid34Frames, s.PsRbFrames, s.PsHeldPhaseFrames),
            Is.EqualTo((6L, 2L, 6L, 4L, 4L, 1L)));
        Assert.That((s.PsGridChanges, decoder.SbrState!.Stereo!.GridChanges, s.PsOmittedAfterGridChange), Is.EqualTo((1L, 1, 2L)),
            "20 to 34, then two replays of the changing frame: one reset");
    }

    [Test]
    public void P51_AnOuterSbrFailure_DiscardsTheStagedPsData()
    {
        AacDecoder decoder = Decode(Inject(Mono, i => [Payload(i == 0, [Valid(i + 1)], outerFailure: i == 1)]).Take(2));
        AacStatistics s = decoder.Statistics;

        Assert.That(s.SbrInvalidFrames(SbrInvalidReason.EnvelopeRange), Is.EqualTo(1));
        Assert.That((s.PsDiscardedByOuterFailure, s.PsDataFrames), Is.EqualTo((1L, 1L)));
        Assert.That(decoder.SbrState!.Ps!.Committed.Iid[0][0], Is.EqualTo(1), "the earlier accepted PS state stays");
    }

    [Test]
    public void P7_ASeekClearsPs_AndAHeaderReactivatesIt()
    {
        List<byte[]> frames = [.. Inject(Mono, i => [Payload(true, [Valid(1, header: i is 0 or 3)])]).Take(4)];
        AacDecoder decoder = Decode(frames, (i, d) =>
        {
            if (i == 1) d.Reset();
        });
        AacStatistics s = decoder.Statistics;

        Assert.That((s.PsClearedBySeek, s.PsHeaderlessBeforeActivation, s.PsActivations), Is.EqualTo((1L, 1L, 2L)));
        Assert.That(decoder.SbrState!.Ps!.Active, Is.True);
    }

    [Test]
    public void P25_PsInAChannelPair_IsSkippedWhole()
    {
        AacDecoder decoder = Decode(Inject(Stereo, i => [Payload(i == 0, [Valid(1)], pair: true)]).Take(3));

        Assert.That(decoder.SbrState!.Ps, Is.Null);
        Assert.That((decoder.Statistics.PsIgnoredPayloads, decoder.Statistics.SbrDataFrames), Is.EqualTo((3L, 3L)));
    }

    /// <summary>The oracle fixture reaches the decorrelator (ICC below 1) and both IID grids; Rb (icc_mode ≥ 3) and 34 bands are unit-tested only.</summary>
    [Test]
    public void PanFixture_CoversDecorrelationAndBothIidGrids()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", "pan_44k_ps.aac");
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        int[] icc = new int[8], iccModes = new int[6], iidModes = new int[6], bands = new int[35];
        foreach (byte[] frame in HeStreams.Split(File.ReadAllBytes(path)))
        {
            Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
            int offset = header.HeaderLength;
            decoder.DecodeBlock(frame, header, 0, ref offset, out _);
            PsFrame f = decoder.SbrState!.Ps!.Committed;
            if (!f.Active) continue;
            bands[f.StereoBands]++;
            iidModes[f.IidMode]++;
            if (f.EnableIcc)
            {
                iccModes[f.IccMode]++;
                for (int e = 0; e < f.Envelopes; e++) for (int b = 0; b < f.IccCount; b++) icc[f.Icc[e][b]]++;
            }
        }
        Assert.That(icc[3] + icc[4] + icc[5], Is.GreaterThan(100), "ρ ≤ 0.6: d reaches the output");
        Assert.That((iidModes[1] > 0, iidModes[4] > 0), Is.EqualTo((true, true)), "coarse and fine IID");
    }

    [Test]
    public void PS2_ActivePsRendersTwoDistinctChannels()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", "pan_44k_ps.aac");
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        int frames = 0, distinct = 0;
        foreach (byte[] frame in HeStreams.Split(File.ReadAllBytes(path)))
        {
            Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
            int offset = header.HeaderLength;
            decoder.DecodeBlock(frame, header, 0, ref offset, out _);
            if (!decoder.GetChannel(1).SequenceEqual(decoder.GetChannel(0))) distinct++;
            frames++;
        }

        Assert.That(distinct, Is.GreaterThan(frames / 2), "PS2: the panned source renders as stereo, not dual mono");

        Assert.That((decoder.OutputChannels, decoder.SbrState!.Ps!.Active, decoder.Statistics.PsDataFrames), Is.EqualTo((2, true, (long)frames)));
        Assert.That(decoder.Statistics.PsGridChanges + decoder.Statistics.PsInvalidFrames(PsInvalidReason.ModeChangeTimeCoded), Is.Zero);
    }
}
