namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// S2 plumbing: SBR handling modes, staged fills and their owners, the commit rule per activation policy, the upsample-only SBR stage and
/// its 962-sample delay. HF generation is not implemented yet, so only format, counters and the core band are asserted.
/// </summary>
[TestFixture]
public sealed class SbrPlumbingTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(ConformanceTests.FixturePath(name + ".aac"));

    private sealed record Block(int Rate, int Channels, int Length, float[][] Pcm);

    private static List<byte[]> Frames(byte[] adts)
    {
        List<byte[]> frames = [];
        AdtsFrameReader reader = new();
        adts.CopyTo(reader.GetWriteBuffer());
        reader.Advance(adts.Length);
        reader.Complete();
        while (reader.TryRead(out _, out _)) frames.Add(reader.LastFrame.ToArray());
        return frames;
    }

    private static List<Block> DecodeAdts(IEnumerable<byte[]> frames, AacDecoder decoder)
    {
        List<Block> blocks = [];
        foreach (byte[] frame in frames)
        {
            Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
            int offset = header.HeaderLength;
            int samples = decoder.DecodeBlock(frame, header, 0, ref offset, out _);
            Assert.That(samples, Is.EqualTo(decoder.OutputFrameLength));
            float[][] pcm = new float[decoder.OutputChannels][];
            for (int c = 0; c < pcm.Length; c++) pcm[c] = decoder.GetChannel(c)[..decoder.OutputFrameLength].ToArray();
            blocks.Add(new Block(decoder.OutputSampleRate, decoder.OutputChannels, decoder.OutputFrameLength, pcm));
        }
        return blocks;
    }

    private static List<Block> DecodeRaw(IEnumerable<byte[]> frames, AacDecoder decoder)
    {
        List<Block> blocks = [];
        foreach (byte[] frame in frames)
        {
            Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
            decoder.Decode(header.ObjectType, header.SamplingIndex, header.ChannelConfiguration, frame.AsSpan(header.HeaderLength, header.FrameLength - header.HeaderLength));
            float[][] pcm = new float[decoder.OutputChannels][];
            for (int c = 0; c < pcm.Length; c++) pcm[c] = decoder.GetChannel(c)[..decoder.OutputFrameLength].ToArray();
            blocks.Add(new Block(decoder.OutputSampleRate, decoder.OutputChannels, decoder.OutputFrameLength, pcm));
        }
        return blocks;
    }

    private static float[] Channel(List<Block> blocks, int channel) => [.. blocks.SelectMany(b => b.Pcm[channel])];

    private static void AssertFillInvariant(AacStatistics s)
    {
        Assert.That(s.SbrFillsSeen, Is.GreaterThanOrEqualTo(s.SbrFillsAssociated));
        Assert.That(s.SbrFillsAssociated, Is.GreaterThanOrEqualTo(s.SbrFillsAccepted));
        Assert.That(s.SbrFillsAccepted, Is.GreaterThanOrEqualTo(s.SbrFillsApplied));
    }

    private static AudioSpecificConfig AscFor(byte[] frame, params (int Value, int Bits)[] tail)
    {
        Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
        (int Value, int Bits)[] fields = [(header.ObjectType, 5), (header.SamplingIndex, 4), (header.ChannelConfiguration, 4), (0, 3), .. tail];
        return AudioSpecificConfig.Parse(AacTestData.Pack(fields), fields.Sum(f => f.Bits));
    }

    [Test]
    public void Decode_IsTheDefault_AndRejectStillRefuses()
    {
        List<byte[]> frames = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), _ => [SbrInjector.Sbr()]);
        AacDecoder decoder = new();

        Assert.That(decoder.SbrHandling, Is.EqualTo(SbrHandling.Decode));
        Assert.That(DecodeAdts(frames.Take(1), decoder).Select(b => (b.Rate, b.Channels, b.Length)), Is.EqualTo(new[] { (48000, 2, 2048) }));
        Assert.That(() => DecodeAdts(frames.Take(1), new AacDecoder { SbrHandling = SbrHandling.Reject }), Throws.TypeOf<AacUnsupportedException>());
    }

    [Test]
    public void CoreOnly_PlaysTheCoreBitIdentical()
    {
        byte[] plain = Fixture("rate_24000_mono");
        List<byte[]> frames = SbrInjector.BeforeEnd(plain, _ => [SbrInjector.Sbr()]);
        List<Block> lc = DecodeAdts(Frames(plain), new AacDecoder());
        AacDecoder decoder = new() { SbrHandling = SbrHandling.CoreOnly };
        List<Block> core = DecodeAdts(frames, decoder);

        Assert.That(decoder.SbrActive, Is.False);
        Assert.That(decoder.SbrSignaled, Is.True);
        Assert.That(Channel(core, 0), Is.EqualTo(Channel(lc, 0)));
        Assert.That(decoder.Statistics.SbrFrames, Is.Zero);
    }

    [Test]
    public void Decode_ImplicitAdts_DoublesRateAndOutputsDualMono()
    {
        List<byte[]> frames = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), _ => [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        List<Block> blocks = DecodeAdts(frames, decoder);

        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (48000, 2, 2048) }));
        Assert.That(blocks.All(b => b.Pcm[0].SequenceEqual(b.Pcm[1])), Is.True, "dual mono");
        AacStatistics s = decoder.Statistics;
        Assert.That((s.SbrActivations, s.SbrFrames, s.SbrUpsampleOnlyFrames, s.PsFrames), Is.EqualTo((1L, (long)frames.Count, (long)frames.Count, 0L)));
        Assert.That(s.SbrFramesBeforeFirstHeader, Is.EqualTo(frames.Count), "no header flag in these payloads");
        Assert.That(decoder.Format.PrerollSamples, Is.EqualTo(4096));
        Assert.That(decoder.FormatVersion, Is.EqualTo(1));
        AssertFillInvariant(s);
    }

    [Test]
    public void Decode_StereoCore_KeepsTwoChannels()
    {
        List<byte[]> frames = SbrInjector.BeforeEnd(Fixture("ms_22k_stereo"), _ => [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        List<Block> blocks = DecodeAdts(frames.Take(10), decoder);

        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (44100, 2, 2048) }));
    }

    [Test]
    public void Decode_HeaderFlag_EndsTheBeforeFirstHeaderCount()
    {
        List<byte[]> frames = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), i => [SbrInjector.Sbr(headerFlag: i >= 3)]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        DecodeAdts(frames.Take(8), decoder);

        Assert.That(decoder.Statistics.SbrFramesBeforeFirstHeader, Is.EqualTo(3));
    }

    [Test]
    public void UpsampleOnly_DelayIs962OutputSamples()
    {
        // The click stream decoded as LC (peak p at Fc) and with SBR (peak at 2p + 962 at 2Fc): 578 in the QMF banks plus 6 X_Low slots (384).
        byte[] plain = Fixture("short_clicks_22k_stereo");
        List<Block> lc = DecodeAdts(Frames(plain), new AacDecoder());
        List<Block> he = DecodeAdts(SbrInjector.BeforeEnd(plain, _ => [SbrInjector.Sbr()]), new AacDecoder { SbrHandling = SbrHandling.Decode });
        float[] core = Channel(lc, 0), sbr = Channel(he, 0);
        int lcPeak = ArgMaxAbs(core, 0, core.Length / 2);
        int hePeak = ArgMaxAbs(sbr, 2 * lcPeak, 2 * lcPeak + 2000);

        Assert.That(hePeak - 2 * lcPeak, Is.InRange(961, 963));
        // The core band is the 2× upsampled core: compare the energy around the click.
        double lcEnergy = Energy(core, lcPeak - 200, lcPeak + 200), heEnergy = Energy(sbr, hePeak - 400, hePeak + 400);
        Assert.That(heEnergy / (2 * lcEnergy), Is.EqualTo(1).Within(0.05));
    }

    private static int ArgMaxAbs(float[] data, int from, int to)
    {
        int best = from;
        for (int i = from; i < Math.Min(to, data.Length); i++)
        {
            if (Math.Abs(data[i]) > Math.Abs(data[best])) best = i;
        }
        return best;
    }

    private static double Energy(float[] data, int from, int to)
    {
        double sum = 0;
        for (int i = Math.Max(0, from); i < Math.Min(to, data.Length); i++) sum += data[i] * data[i];
        return sum;
    }

    [Test]
    public void OwnerlessFill_NeverLatches()
    {
        // FIL before the SCE: no channel element precedes it in its block (P19).
        byte[] plain = Fixture("rate_24000_mono");
        List<byte[]> frames = SbrInjector.Inject(plain, (_, _) => new Dictionary<int, SbrInjector.Element[]> { [0] = [SbrInjector.Sbr()] });
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        List<Block> blocks = DecodeAdts(frames, decoder);

        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (24000, 1, 1024) }));
        Assert.That(Channel(blocks, 0), Is.EqualTo(Channel(DecodeAdts(Frames(plain), new AacDecoder()), 0)));
        Assert.That(decoder.Statistics.SbrIgnoredFills(SbrIgnoreReason.Ownerless), Is.EqualTo(frames.Count));
        Assert.That(decoder.Statistics.SbrFillsAssociated, Is.Zero);
    }

    [Test]
    public void FillAndDataElements_DoNotChangeTheOwner()
    {
        byte[] plain = Fixture("rate_24000_mono");
        List<Block> control = DecodeAdts(SbrInjector.BeforeEnd(plain, _ => [SbrInjector.Sbr()]), new AacDecoder { SbrHandling = SbrHandling.Decode });
        SbrInjector.Element[][] variants =
        [
            [SbrInjector.Fill(0, [(0xA5, 8)]), SbrInjector.Sbr()],
            [SbrInjector.EmptyDse(), SbrInjector.Sbr()],
            [SbrInjector.Fill(11, [(0x8F, 8)]), SbrInjector.Sbr()]
        ];
        foreach (SbrInjector.Element[] variant in variants)
        {
            AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
            List<Block> blocks = DecodeAdts(SbrInjector.BeforeEnd(plain, _ => variant), decoder);

            Assert.That(Channel(blocks, 0), Is.EqualTo(Channel(control, 0)));
            Assert.That(decoder.Statistics.SbrFillsAssociated, Is.EqualTo(blocks.Count));
        }
    }

    [Test]
    public void DrcFill_IsCountedAndNotApplied()
    {
        // Errata L3: a DRC extension changes nothing in the PCM.
        byte[] plain = Fixture("rate_24000_mono");
        AacDecoder decoder = new();
        List<Block> blocks = DecodeAdts(SbrInjector.BeforeEnd(plain, _ => [SbrInjector.Fill(11, [(1, 1), (0, 3), (0x7F, 7), (0, 1)], 3)]), decoder);

        Assert.That(Channel(blocks, 0), Is.EqualTo(Channel(DecodeAdts(Frames(plain), new AacDecoder()), 0)));
        Assert.That(decoder.Statistics.DrcFrames, Is.EqualTo(blocks.Count));
    }

    [Test]
    public void DuplicateFillsForOneOwner_AreCounted()
    {
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        DecodeAdts(SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), _ => [SbrInjector.Sbr(), SbrInjector.Sbr()]).Take(4), decoder);

        Assert.That((decoder.Statistics.SbrFillsSeen, decoder.Statistics.SbrFillsAssociated, decoder.Statistics.SbrDuplicateFills), Is.EqualTo((8L, 4L, 4L)));
    }

    [Test]
    public void Adts_SbrFirstInBlockTwo_ActivatesThere()
    {
        // Errata Annex A / P1: "24 kHz mono. First block is AAC only. First SBR payload comes in block two."
        List<byte[]> frames = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), i => i == 0 ? [] : [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        List<Block> blocks = DecodeAdts(frames.Take(3), decoder);

        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)), Is.EqualTo(new[] { (24000, 1, 1024), (48000, 2, 2048), (48000, 2, 2048) }));
        Assert.That(decoder.Statistics.SbrActivations, Is.EqualTo(1));
        Assert.That(decoder.Statistics.SbrIgnoredFills(SbrIgnoreReason.LateImplicit), Is.Zero);
    }

    [Test]
    public void Raw_SbrFirstInBlockTwo_StaysLc()
    {
        // The same payloads under the raw/ASC first-frame lock (Errata D4): both frames 24 kHz mono 1024.
        List<byte[]> frames = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), i => i == 0 ? [] : [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        decoder.Configure(AscFor(frames[0]));
        List<Block> blocks = DecodeRaw(frames.Take(3), decoder);

        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (24000, 1, 1024) }));
        Assert.That(decoder.Statistics.SbrIgnoredFills(SbrIgnoreReason.LateImplicit), Is.EqualTo(2));
    }

    [Test]
    public void Raw_SbrInBlockZero_Latches()
    {
        List<byte[]> frames = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), _ => [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        decoder.Configure(AscFor(frames[0]));
        List<Block> blocks = DecodeRaw(frames.Take(3), decoder);

        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (48000, 2, 2048) }));
    }

    [Test]
    public void ExplicitSbrAbsent_IgnoresFills()
    {
        // Errata C1: "Backward-compatible ASC declares SBR absent. Block nevertheless carries SBR." → 24 kHz mono, 1024.
        List<byte[]> frames = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), _ => [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        AudioSpecificConfig config = AscFor(frames[0], (0x2B7, 11), (5, 5), (0, 1));
        Assert.That(config.Sbr, Is.False);
        decoder.Configure(config);
        List<Block> blocks = DecodeRaw(frames.Take(3), decoder);

        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (24000, 1, 1024) }));
        Assert.That(decoder.Statistics.SbrIgnoredFills(SbrIgnoreReason.SbrAbsent), Is.EqualTo(3));
        Assert.That(decoder.Statistics.SbrFrames, Is.Zero);
    }

    [Test]
    public void ExplicitSbr_IsActiveFromTheFirstBlockWithoutFills()
    {
        // Errata C16: an explicit configuration knows its output rate before any header (upsample-only until one arrives).
        List<byte[]> frames = Frames(Fixture("rate_24000_mono"));
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        decoder.Configure(AscFor(frames[0], (0x2B7, 11), (5, 5), (1, 1), (3, 4)));
        List<Block> blocks = DecodeRaw(frames.Take(3), decoder);

        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (48000, 2, 2048) }));
        Assert.That(decoder.Statistics.SbrFramesBeforeFirstHeader, Is.EqualTo(3));
    }

    [Test]
    public void ExplicitPsOff_KeepsMono()
    {
        List<byte[]> frames = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), _ => [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        decoder.Configure(AscFor(frames[0], (0x2B7, 11), (5, 5), (1, 1), (3, 4), (0x548, 11), (0, 1)));
        List<Block> blocks = DecodeRaw(frames.Take(2), decoder);

        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (48000, 1, 2048) }));
    }

    [Test]
    public void EqualRate_HeaderlessFallback_IsTheCoreThroughTheDownsampledBank()
    {
        // Errata C10: before any header an equal-rate frame sends X_Low through QmfSynthesis32: 1024 samples at the core rate, the core delayed
        // by exactly 481 samples (analysis + synthesis-32 289, plus the 6-slot HF offset), unit gain, on both dual-mono channels.
        List<byte[]> frames = Frames(Fixture("rate_24000_mono"));
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        decoder.Configure(AscFor(frames[0], (0x2B7, 11), (5, 5), (1, 1), (6, 4)));
        List<Block> blocks = DecodeRaw(frames, decoder);
        AacDecoder core = new() { SbrHandling = SbrHandling.CoreOnly };
        core.Configure(AscFor(frames[0], (0x2B7, 11), (5, 5), (1, 1), (6, 4)));
        List<Block> plain = DecodeRaw(frames, core);

        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (24000, 2, 1024) }));
        Assert.That(decoder.Statistics.SbrDownsampledFrames, Is.EqualTo(frames.Count));
        Assert.That(decoder.SbrState!.GridRate, Is.EqualTo(48000), "the downsampled grid uses the full-rate tables (Errata C4, P42)");
        Assert.That(decoder.Statistics.SbrUpsampleOnlyFrames, Is.EqualTo(frames.Count));
        float[] reference = [.. plain.SelectMany(b => b.Pcm[0])];
        for (int c = 0; c < 2; c++)
        {
            float[] ours = [.. blocks.SelectMany(b => b.Pcm[c])];
            double signal = 0, error = 0;
            for (int n = 1024; n + 481 < ours.Length; n++)
            {
                signal += (double)reference[n] * reference[n];
                double d = ours[n + 481] - reference[n];
                error += d * d;
            }
            Assert.That(signal, Is.GreaterThan(1));
            Assert.That(10 * Math.Log10(signal / error), Is.GreaterThan(40), $"channel {c}");
        }
    }

    [Test]
    public void FailedBlock_DiscardsItsFillsAndCommitsNothing()
    {
        // ErrorAfterFil: SCE, SBR fill, then a CPE whose data runs past the payload → the block throws; block 1 activates SBR (P3).
        byte[] plain = Fixture("rate_24000_mono");
        SbrInjector.Element broken = new([(1, 3), (0, 4), (0xFF, 8), (0xFF, 8)]);
        List<byte[]> frames = SbrInjector.BeforeEnd(plain, i => i == 0 ? [SbrInjector.Sbr(), broken] : [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        Assert.That(AdtsHeader.TryParse(frames[0], out AdtsHeader header), Is.True);
        int offset = header.HeaderLength;

        Assert.That(() => decoder.DecodeBlock(frames[0], header, 0, ref offset, out _), Throws.InstanceOf<AacException>());
        Assert.That(decoder.SbrActive, Is.False);
        Assert.That(decoder.Statistics.SbrFailedBlockFills, Is.EqualTo(1));
        List<Block> blocks = DecodeAdts(frames.Skip(1).Take(2), decoder);
        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (48000, 2, 2048) }));
        Assert.That(decoder.Statistics.SbrActivations, Is.EqualTo(1));
    }

    [Test]
    public void Reset_KeepsTheFormat_AndAConfigurationChangeClearsIt()
    {
        List<byte[]> he = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), _ => [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        DecodeAdts(he.Take(3), decoder);
        decoder.Reset();
        Assert.That((decoder.SbrActive, decoder.OutputSampleRate), Is.EqualTo((true, 48000)));
        DecodeAdts(he.Skip(3).Take(1), decoder);

        // A plain 22.05 kHz stream: the sfIndex change clears the latch at the next committed block (P8).
        List<Block> blocks = DecodeAdts(Frames(Fixture("rate_22050_mono")).Take(2), decoder);
        Assert.That(blocks.Select(b => (b.Rate, b.Channels, b.Length)).Distinct(), Is.EqualTo(new[] { (22050, 1, 1024) }));
        Assert.That((decoder.Statistics.Reconfigurations, decoder.FormatVersion), Is.EqualTo((1L, 2)));
    }

    [Test]
    public void Conceal_KeepsTheSbrFormatAndDrainsTheBanks()
    {
        List<byte[]> he = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), _ => [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        DecodeAdts(he.Take(20), decoder);
        decoder.Conceal(1);

        Assert.That((decoder.OutputSampleRate, decoder.OutputChannels, decoder.OutputFrameLength), Is.EqualTo((48000, 2, 2048)));
        Assert.That(decoder.GetChannel(0).ToArray().Any(v => v != 0), Is.True, "the QMF tail drains into the concealed frame");
        decoder.SilenceLastFrame();
        Assert.That(decoder.GetChannel(0).ToArray().All(v => v == 0), Is.True);
    }

    [Test]
    public void MixToStereo_UsesTheOutputFormat()
    {
        List<byte[]> he = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), _ => [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        DecodeAdts(he.Take(5), decoder);
        float[] mixed = new float[2 * 2048];

        Assert.That(decoder.MixToStereo(mixed), Is.EqualTo(2048));
        Assert.That(() => decoder.MixToStereo(new float[2048]), Throws.ArgumentException);
        for (int n = 0; n < 2048; n++) Assert.That(mixed[2 * n], Is.EqualTo(mixed[2 * n + 1]));
    }

    [Test]
    public void SteadyStateDecode_DoesNotAllocate()
    {
        List<byte[]> he = SbrInjector.BeforeEnd(Fixture("rate_24000_mono"), _ => [SbrInjector.Sbr()]);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        AdtsHeader[] headers = new AdtsHeader[he.Count];
        for (int i = 0; i < he.Count; i++) Assert.That(AdtsHeader.TryParse(he[i], out headers[i]), Is.True);
        for (int i = 0; i < 4; i++)
        {
            int offset = headers[i].HeaderLength;
            decoder.DecodeBlock(he[i], headers[i], 0, ref offset, out _);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 4; i < he.Count; i++)
        {
            int offset = headers[i].HeaderLength;
            decoder.DecodeBlock(he[i], headers[i], 0, ref offset, out _);
        }

        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(1024));
    }
}

/// <summary>S2 MP4 path: the packet-zero probe (P9), explicit SBR, the output format and pre-roll.</summary>
[TestFixture]
public sealed class Mp4SbrTests
{
    private static MemoryStream File(string name) => new(System.IO.File.ReadAllBytes(HeSyntheticFixtures.FixturePath(name)));

    private static float[] ReadAll(Mp4AacDecoder decoder)
    {
        List<float> samples = [];
        float[] buffer = new float[1000 * decoder.Channels];
        int frames;
        while ((frames = decoder.Read(buffer, 1000)) > 0) samples.AddRange(buffer.AsSpan(0, frames * decoder.Channels).ToArray());
        return [.. samples];
    }

    [Test]
    public void ImplicitMp4_DefaultDecodes_AndRejectRefuses()
    {
        using Mp4AacDecoder decoder = Mp4AacDecoder.Open(File("implicit_24k_mono.m4a"));
        Assert.That((decoder.SampleRate, decoder.Channels), Is.EqualTo((48000, 2)));
        Assert.That(() => Mp4AacDecoder.Open(File("implicit_24k_mono.m4a"), SbrHandling.Reject), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void ImplicitMp4_SbrInPacketZero_DecodesAtTwiceTheRate()
    {
        using Mp4AacDecoder core = Mp4AacDecoder.Open(File("implicit_24k_mono.m4a"), SbrHandling.CoreOnly);
        using Mp4AacDecoder he = Mp4AacDecoder.Open(File("implicit_24k_mono.m4a"), SbrHandling.Decode);

        Assert.That((core.SampleRate, core.Channels), Is.EqualTo((24000, 1)));
        // No edit or iTunSMPB in this remux: media time zero is raw index d = 962 (P11), so the last 962 raw samples are past the media end.
        Assert.That((he.SampleRate, he.Channels, he.TotalFrames, he.PresentedStart), Is.EqualTo((48000, 2, 2 * core.TotalFrames - 962, 962L)));
        Assert.That(core.PresentedStart, Is.Zero);
        float[] samples = ReadAll(he);
        Assert.That(samples, Has.Length.EqualTo(he.TotalFrames * 2));
        for (int n = 0; n < samples.Length; n += 2) Assert.That(samples[n], Is.EqualTo(samples[n + 1]), "dual mono");
        Assert.That(samples.Any(v => v != 0), Is.True);
    }

    [Test]
    public void ImplicitMp4_SbrFirstInPacketOne_StaysLc()
    {
        // Errata D4 for raw/ASC: packet 0 decides; later SBR payloads are ignored.
        using Mp4AacDecoder he = Mp4AacDecoder.Open(File("implicit_late_24k_mono.m4a"), SbrHandling.Decode);

        Assert.That((he.SampleRate, he.Channels), Is.EqualTo((24000, 1)));
        Assert.That(ReadAll(he), Has.Length.EqualTo(he.TotalFrames));
    }

    [Test]
    public void ExplicitTail_DecodesUpsampleOnly()
    {
        byte[] data = System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-mp4", "stereo_44k.m4a"));
        int at = data.AsSpan().IndexOf(new byte[] { 0x05, 0x80, 0x80, 0x80, 0x05, 0x12, 0x10, 0x56, 0xe5, 0x00 });
        Assert.That(at, Is.GreaterThan(0));
        data[at + 9] = 0x88; // sbrPresentFlag 1, extension index 1 (88200 Hz)
        using Mp4AacDecoder lc = Mp4AacDecoder.Open(new MemoryStream(System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-mp4", "stereo_44k.m4a"))));
        using Mp4AacDecoder he = Mp4AacDecoder.Open(new MemoryStream(data), SbrHandling.Decode);

        // The edit maps to twice the LC interval plus d (P10); the part of it past the decoded PCM is cut and reported (P15).
        Assert.That((he.SampleRate, he.Channels, he.PresentedStart), Is.EqualTo((88200, 2, 2 * lc.PresentedStart + 962)));
        Assert.That(he.TotalFrames + he.Statistics.Mp4TailDeficitSamples, Is.EqualTo(2 * lc.TotalFrames));
        Assert.That(() => Mp4AacDecoder.Open(new MemoryStream(data), SbrHandling.Reject), Throws.TypeOf<NotSupportedException>().With.Message.Contain("HE-AAC"));
    }

    [Test]
    public void Seek_WithTwoPacketsOfPreroll_IsExact()
    {
        using Mp4AacDecoder he = Mp4AacDecoder.Open(File("implicit_24k_mono.m4a"), SbrHandling.Decode);
        float[] all = ReadAll(he);
        long target = 5 * 2048 + 777;

        Assert.That(he.Seek(target), Is.True);
        float[] after = new float[2 * 3000];
        int read = he.Read(after, 3000);

        Assert.That(read, Is.GreaterThan(0));
        Assert.That(after.AsSpan(0, read * 2).ToArray(), Is.EqualTo(all.AsSpan((int)target * 2, read * 2).ToArray()));
    }
}
