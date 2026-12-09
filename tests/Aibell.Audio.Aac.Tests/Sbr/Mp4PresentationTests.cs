namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// S2b MP4 presentation intervals (docs/he-aac-sbr-plan.md §5 S2b, P10-P12, P14, P15; Review G1): exact integers through
/// <see cref="Mp4Presentation.Map"/>, then end to end through <see cref="Mp4AacDecoder"/> on files written by <see cref="Mp4Builder"/>.
/// The same-rate (downsampled, d = 481) case waits for S9.
/// </summary>
[TestFixture]
public sealed class Mp4PresentationTests
{
    // Review G1 case (1): T = Fc = 22050, Fo = 44100, 25 AUs × 1024 ticks, P = 2048, Q = 1502, L = 22050 (P + L + Q = 25600).
    private static readonly Mp4Gapless Smpb = new(2048, 1502, 22050);

    private static Mp4Timing Timing(uint mediaScale = 22050, long ticks = 25600, long delta = 1024, Mp4Edit? edit = null, Mp4Gapless? gapless = null, uint movieScale = 1000) =>
        new(mediaScale, movieScale, ticks, delta, edit, gapless);

    [Test]
    public void ITunSmpbOnly_DualRate_PresentsRaw5058To49158()
    {
        Mp4Interval interval = Mp4Presentation.Map(Timing(gapless: Smpb), 44100, 22050, 962, 51200);

        Assert.That((interval.Start, interval.End, interval.Length), Is.EqualTo((5058L, 49158L, 44100L)));
        Assert.That(51200 - interval.End, Is.EqualTo(2042), "raw samples after the end");
        // Negative control (2): adding d and then also trimming 2Q from the end would give 48196.
        Assert.That(interval.End, Is.Not.EqualTo(51200 - 2 * 1502));
        Assert.That((interval.TrimConflict, interval.GaplessUnrecognized, interval.TimingInconsistent, interval.TailDeficit), Is.EqualTo((false, false, false, 0L)));
    }

    [Test]
    public void EditOnly_DualRate_PresentsTheSameInterval()
    {
        Mp4Interval interval = Mp4Presentation.Map(Timing(edit: new Mp4Edit(2048, 1000)), 44100, 22050, 962, 51200);
        Assert.That((interval.Start, interval.End), Is.EqualTo((5058L, 49158L)));
        // Without d (a decoder that compensated its own delay) the start would be 4096.
        Assert.That(Mp4Presentation.Map(Timing(edit: new Mp4Edit(2048, 1000)), 44100, 22050, 0, 51200).Start, Is.EqualTo(4096));
    }

    [Test]
    public void CoreOnlyDecode_PresentsCoreSamples()
    {
        Mp4Interval interval = Mp4Presentation.Map(Timing(gapless: Smpb), 22050, 22050, 0, 25600);
        Assert.That((interval.Start, interval.End), Is.EqualTo((2048L, 24098L)));
    }

    [Test]
    public void EditAndITunSmpb_AgreeingTrimOnce_DisagreeingUseTheEdit()
    {
        Mp4Interval agree = Mp4Presentation.Map(Timing(edit: new Mp4Edit(2048, 1000), gapless: Smpb), 44100, 22050, 962, 51200);
        Assert.That((agree.Start, agree.End, agree.TrimConflict), Is.EqualTo((5058L, 49158L, false)));

        Mp4Interval disagree = Mp4Presentation.Map(Timing(edit: new Mp4Edit(2048, 1000), gapless: new Mp4Gapless(1024, 2526, 22050)), 44100, 22050, 962, 51200);
        Assert.That((disagree.Start, disagree.End, disagree.TrimConflict), Is.EqualTo((5058L, 49158L, true)));
    }

    [Test]
    public void IntervalPastTheDecodedPcm_IsCutAndTheDeficitReported()
    {
        // (7): the last 2 AUs missing, raw span 47104 < 49158.
        Mp4Interval interval = Mp4Presentation.Map(Timing(gapless: Smpb), 44100, 22050, 962, 47104);
        Assert.That((interval.Start, interval.End, interval.TailDeficit), Is.EqualTo((5058L, 47104L, 2054L)));
    }

    [Test]
    public void LcAppleStyleEdit_StartsExactlyAtTheMediaTime()
    {
        Mp4Interval interval = Mp4Presentation.Map(Timing(mediaScale: 48000, ticks: 48 * 1024, edit: new Mp4Edit(2112, 0)), 48000, 48000, 0, 48 * 1024);
        Assert.That((interval.Start, interval.End), Is.EqualTo((2112L, 48 * 1024L)));
    }

    [Test]
    public void NoTrimInformation_StartsAtTheDecoderDelay()
    {
        // P11: 25-AU dual-rate file without edts or iTunSMPB.
        Mp4Interval he = Mp4Presentation.Map(Timing(), 44100, 22050, 962, 51200);
        Assert.That((he.Start, he.Length, he.TailDeficit), Is.EqualTo((962L, 50238L, 0L)));
        Mp4Interval core = Mp4Presentation.Map(Timing(), 22050, 22050, 0, 25600);
        Assert.That((core.Start, core.Length), Is.EqualTo((0L, 25600L)));
    }

    [Test]
    public void UnbalancedITunSmpb_IsReportedAndNotUsed()
    {
        Mp4Interval interval = Mp4Presentation.Map(Timing(gapless: new Mp4Gapless(2048, 1000, 22050)), 44100, 22050, 962, 51200);
        Assert.That((interval.GaplessUnrecognized, interval.Start, interval.Length), Is.EqualTo((true, 962L, 50238L)));
    }

    [Test]
    public void TimingConsistency_IsCheckedAgainst1024CoreSamplesPerAu()
    {
        // (a) T = Fo = 44100 with 2048 ticks per AU is consistent.
        Assert.That(Mp4Presentation.Map(Timing(mediaScale: 44100, ticks: 51200, delta: 2048), 44100, 22050, 962, 51200).TimingInconsistent, Is.False);

        // (b) T = Fo = 44100 with 1024 ticks per AU: 25600 ticks (0.5805 s) against 51200 decoded samples (1.1610 s). The authored clock is
        // kept: the presented span is bounded by 25600 samples, and an edit of 1024 ticks starts at 1024 + 962.
        Mp4Interval authored = Mp4Presentation.Map(Timing(mediaScale: 44100), 44100, 22050, 962, 51200);
        Assert.That((authored.TimingInconsistent, authored.Length), Is.EqualTo((true, 25600L)));
        Assert.That(Mp4Presentation.Map(Timing(mediaScale: 44100, edit: new Mp4Edit(1024, 0)), 44100, 22050, 962, 51200).Start, Is.EqualTo(1986));

        // (c) movie time scale 1000: 1000 ticks are 44100 samples; 1001 ticks are 44144.1, so 44144.
        Mp4Timing lc = Timing(mediaScale: 44100, ticks: 100 * 1024, delta: 1024);
        Assert.That(Mp4Presentation.Map(lc with { Edit = new Mp4Edit(0, 1000) }, 44100, 44100, 0, 100 * 1024).Length, Is.EqualTo(44100));
        Assert.That(Mp4Presentation.Map(lc with { Edit = new Mp4Edit(0, 1001) }, 44100, 44100, 0, 100 * 1024).Length, Is.EqualTo(44144));
    }

    [Test]
    public void Scale_RoundsToNearestWithTiesToEven()
    {
        Assert.That((Mp4Presentation.Scale(1, 1, 2), Mp4Presentation.Scale(3, 1, 2), Mp4Presentation.Scale(5, 3, 10), Mp4Presentation.Scale(-3, 1, 2)), Is.EqualTo((0L, 2L, 2L, -2L)));
    }

    // 25 AUs with a 22.05 kHz mono core and headerless SBR fills (the fixture's 7 AUs repeated: only timing matters here).
    private static List<byte[]> Frames25()
    {
        List<byte[]> he = HeStreams.He("rate_22050_mono");
        return [.. Enumerable.Range(0, 25).Select(i => he[i % he.Count])];
    }

    private static float[] RawFirstChannel(List<byte[]> frames)
    {
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        List<float> raw = [];
        foreach (byte[] frame in frames)
        {
            Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
            decoder.Decode(header, frame.AsSpan(header.HeaderLength, header.FrameLength - header.HeaderLength));
            raw.AddRange(decoder.GetChannel(0)[..decoder.OutputFrameLength].ToArray());
        }
        return [.. raw];
    }

    private static float[] FirstChannel(Mp4AacDecoder decoder)
    {
        float[] all = new float[decoder.TotalFrames * decoder.Channels + 16];
        int read = decoder.Read(all, (int)decoder.TotalFrames + 8);
        Assert.That(read, Is.EqualTo(decoder.TotalFrames));
        return [.. Enumerable.Range(0, read).Select(n => all[n * decoder.Channels])];
    }

    [Test]
    public void File_ITunSmpb_PresentsTheMappedRawInterval()
    {
        List<byte[]> frames = Frames25();
        byte[] file = new Mp4Builder { Frames = frames, MediaTimescale = 22050, Gapless = (2048, 1502, 22050) }.Build();

        using Mp4AacDecoder he = Mp4AacDecoder.Open(new MemoryStream(file), SbrHandling.Decode);
        Assert.That((he.SampleRate, he.Channels, he.PresentedStart, he.TotalFrames), Is.EqualTo((44100, 2, 5058L, 44100L)));
        float[] raw = RawFirstChannel(frames);
        Assert.That(FirstChannel(he), Is.EqualTo(raw[5058..49158]));

        using Mp4AacDecoder core = Mp4AacDecoder.Open(new MemoryStream(file), SbrHandling.CoreOnly);
        Assert.That((core.SampleRate, core.PresentedStart, core.TotalFrames), Is.EqualTo((22050, 2048L, 22050L)));
    }

    [Test]
    public void File_EmptyEditThenMediaEdit_PresentsSilenceThenTheMappedInterval()
    {
        // Plan §P13's worked case: [empty 0.5 s][media M = 2048, 1 s] at T = Fc = 22050, movie timescale 1000.
        List<byte[]> frames = Frames25();
        byte[] file = new Mp4Builder { Frames = frames, MediaTimescale = 22050, Edits = [(500, -1), (1000, 2048)] }.Build();

        using Mp4AacDecoder he = Mp4AacDecoder.Open(new MemoryStream(file), SbrHandling.Decode);
        Assert.That(he.TotalFrames, Is.EqualTo(22050L + 44100));
        float[] played = FirstChannel(he);
        Assert.That(played[..22050], Is.All.EqualTo(0f));
        Assert.That(played[22050..], Is.EqualTo(RawFirstChannel(frames)[5058..49158]));
    }

    [Test]
    public void File_TwoMediaEdits_PlayInOrderWithAJump()
    {
        List<byte[]> frames = Frames25();
        // 0.2 s from media 2048, then 0.3 s from media 8192: the second does not follow on, so it is a jump.
        byte[] file = new Mp4Builder { Frames = frames, MediaTimescale = 22050, Edits = [(200, 2048), (300, 8192)] }.Build();

        using Mp4AacDecoder he = Mp4AacDecoder.Open(new MemoryStream(file), SbrHandling.Decode);
        Assert.That(he.TotalFrames, Is.EqualTo(8820L + 13230));
        float[] played = FirstChannel(he);
        float[] raw = RawFirstChannel(frames);
        Assert.That(played[..8820], Is.EqualTo(raw[5058..13878]));
        Assert.That(played[8820..], Is.EqualTo(raw[17346..30576]).Within(1e-6f));
        Assert.That(he.Statistics.Mp4EditJumps, Is.EqualTo(1));
    }

    [Test]
    public void File_EditListWithADwell_IsSetAsideAndReported()
    {
        byte[] file = new Mp4Builder { Frames = Frames25(), MediaTimescale = 22050, Edits = [(500, -1), (1000, 2048)], EditRate = 0 }.Build();
        using Mp4AacDecoder he = Mp4AacDecoder.Open(new MemoryStream(file), SbrHandling.Decode);
        Assert.That((he.Statistics.Mp4EditListUnsupported, he.PresentedStart, he.TotalFrames), Is.EqualTo((true, 962L, 25L * 2048 - 962)));
    }

    [Test]
    public void File_EditPastATruncatedEnd_IsCutAndReported()
    {
        byte[] file = new Mp4Builder { Frames = Frames25(), MediaTimescale = 22050, Edits = [(1000, 2048)], TruncatedPackets = 2 }.Build();

        using Mp4AacDecoder he = Mp4AacDecoder.Open(new MemoryStream(file), SbrHandling.Decode);

        Assert.That((he.PresentedStart, he.TotalFrames, he.Statistics.Mp4TailDeficitSamples), Is.EqualTo((5058L, 47104L - 5058, 2054L)));
        Assert.That(FirstChannel(he), Has.Length.EqualTo(47104 - 5058));
    }

    [Test]
    public void File_EditAndITunSmpbDisagree_TheEditWins()
    {
        byte[] file = new Mp4Builder { Frames = Frames25(), MediaTimescale = 22050, Edits = [(1000, 2048)], Gapless = (1024, 2526, 22050) }.Build();
        using Mp4AacDecoder he = Mp4AacDecoder.Open(new MemoryStream(file), SbrHandling.Decode);
        Assert.That((he.PresentedStart, he.TotalFrames, he.Statistics.Mp4TrimConflicts), Is.EqualTo((5058L, 44100L, 1L)));
    }

    [Test]
    public void File_InconsistentTiming_KeepsTheAuthoredClockAndIsReported()
    {
        byte[] file = new Mp4Builder { Frames = Frames25(), MediaTimescale = 44100, SampleDelta = 1024, Edits = [(0, 1024)] }.Build();
        using Mp4AacDecoder he = Mp4AacDecoder.Open(new MemoryStream(file), SbrHandling.Decode);
        Assert.That((he.Statistics.Mp4TimingInconsistent, he.PresentedStart, he.TotalFrames), Is.EqualTo((true, 1986L, 25600L - 1024)));
    }

    [Test]
    public void File_IdenticalSampleDescriptions_PlayLikeOne()
    {
        List<byte[]> frames = Frames25();
        byte[] single = new Mp4Builder { Frames = frames, MediaTimescale = 22050 }.Build();
        byte[] twice = new Mp4Builder { Frames = frames, MediaTimescale = 22050, SecondAsc = Mp4Builder.AscOf(frames[0]), SecondFrom = 10 }.Build();

        using Mp4AacDecoder a = Mp4AacDecoder.Open(new MemoryStream(single), SbrHandling.Decode);
        using Mp4AacDecoder b = Mp4AacDecoder.Open(new MemoryStream(twice), SbrHandling.Decode);
        Assert.That(FirstChannel(b), Is.EqualTo(FirstChannel(a)));
    }

    [Test]
    public void File_DifferentSampleDescription_IsRefusedAtOpen()
    {
        // The second description is the same 22.05 kHz mono LC core with an explicit "SBR absent" extension: different ASC bytes.
        byte[] other = AacTestData.Pack([(2, 5), (7, 4), (1, 4), (0, 3), (0x2b7, 11), (5, 5), (0, 1)]);
        byte[] file = new Mp4Builder { Frames = Frames25(), MediaTimescale = 22050, SecondAsc = other, SecondFrom = 10 }.Build();

        Assert.That(() => Mp4AacDecoder.Open(new MemoryStream(file), SbrHandling.Decode), Throws.TypeOf<NotSupportedException>().With.Message.Contain("configurations"));
        Assert.That(() => Mp4AacDecoder.Open(new MemoryStream(file)), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void File_SwitchToAnotherEntryWithTheSameOutput_PlaysAcrossTheSwitch()
    {
        // LC at 44.1 kHz mono: the second entry adds an explicit "SBR absent" extension (different ASC bytes, the same core-only output).
        List<byte[]> lc = HeStreams.Lc("rate_44100_mono");
        int at = lc.Count / 2;
        Assert.That(lc.Count - at, Is.GreaterThanOrEqualTo(3));
        byte[] other = AacTestData.Pack([(2, 5), (4, 4), (1, 4), (0, 3), (0x2b7, 11), (5, 5), (0, 1)]);
        byte[] single = new Mp4Builder { Frames = lc, MediaTimescale = 44100 }.Build();
        byte[] switching = new Mp4Builder { Frames = lc, MediaTimescale = 44100, SecondAsc = other, SecondFrom = at }.Build();

        using Mp4AacDecoder a = Mp4AacDecoder.Open(new MemoryStream(single));
        using Mp4AacDecoder b = Mp4AacDecoder.Open(new MemoryStream(switching));
        float[] whole = FirstChannel(a), switched = FirstChannel(b);
        Assert.That(b.TotalFrames, Is.EqualTo(a.TotalFrames));
        // The switch starts a clean decoder, so the block where the new entry begins lacks the old one's overlap; the rest is the same audio.
        Assert.That(switched.AsSpan(0, at * 1024).ToArray(), Is.EqualTo(whole.AsSpan(0, at * 1024).ToArray()));
        Assert.That(switched.AsSpan((at + 1) * 1024).ToArray(), Is.EqualTo(whole.AsSpan((at + 1) * 1024).ToArray()));

        // A seek past the switch lands where the whole decode is; one into the switch block pre-rolls no packet of the first entry.
        float[] block = new float[512];
        Assert.That(b.Seek(at * 1024 + 100), Is.True);
        Assert.That(b.Read(block, 512), Is.EqualTo(512));
        Assert.That(block, Is.EqualTo(switched.AsSpan(at * 1024 + 100, 512).ToArray()));
        Assert.That(b.Seek((at + 1) * 1024 + 7), Is.True);
        Assert.That(b.Read(block, 512), Is.EqualTo(512));
        Assert.That(block, Is.EqualTo(whole.AsSpan((at + 1) * 1024 + 7, 512).ToArray()));
    }

    [Test]
    public void File_SwitchToAnotherRate_IsRefusedAtOpen()
    {
        List<byte[]> lc = HeStreams.Lc("rate_44100_mono");
        byte[] other = AacTestData.Pack([(2, 5), (3, 4), (1, 4), (0, 3)]);
        byte[] file = new Mp4Builder { Frames = lc, MediaTimescale = 44100, SecondAsc = other, SecondFrom = 10 }.Build();
        Assert.That(() => Mp4AacDecoder.Open(new MemoryStream(file)), Throws.TypeOf<NotSupportedException>().With.Message.Contain("configurations"));
    }

    [Test]
    public void File_LcWithOnlyABalancedITunSmpb_IsNowTrimmedByIt()
    {
        // Behaviour change pinned (P10): an LC file with a balanced iTunSMPB and no edit list used to play untrimmed; it now starts at P.
        List<byte[]> lc = HeStreams.Lc("rate_44100_mono");
        long ticks = lc.Count * 1024L;
        byte[] file = new Mp4Builder { Frames = lc, MediaTimescale = 44100, Gapless = (2112, ticks - 2112 - 8000, 8000) }.Build();

        using Mp4AacDecoder decoder = Mp4AacDecoder.Open(new MemoryStream(file));

        Assert.That((decoder.SampleRate, decoder.PresentedStart, decoder.TotalFrames), Is.EqualTo((44100, 2112L, 8000L)));
    }
}
