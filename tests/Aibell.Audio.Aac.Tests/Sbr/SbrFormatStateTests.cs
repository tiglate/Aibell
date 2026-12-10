namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// S2b at decoder level (docs/he-aac-sbr-plan.md §5 S2b, Review G2/G4): ADTS reconfiguration splices, header fields that do not reconfigure,
/// failed blocks (P4), the forbidden LC prediction flag (P5) and pre-commit failures (P6). Every splice asserts the per-frame
/// (rate, channels, samples) before any PCM.
/// </summary>
[TestFixture]
public sealed class SbrFormatStateTests
{
    private sealed record Block(int Rate, int Channels, int Length, float[][] Pcm)
    {
        public (int, int, int) Shape => (Rate, Channels, Length);
    }

    private static Block Decode(AacDecoder decoder, byte[] frame)
    {
        Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
        int offset = header.HeaderLength;
        int samples = decoder.DecodeBlock(frame, header, 0, ref offset, out _);
        Assert.That(samples, Is.EqualTo(decoder.OutputFrameLength));
        return Snapshot(decoder);
    }

    private static Block Snapshot(AacDecoder decoder)
    {
        float[][] pcm = new float[decoder.OutputChannels][];
        for (int c = 0; c < pcm.Length; c++) pcm[c] = decoder.GetChannel(c)[..decoder.OutputFrameLength].ToArray();
        return new Block(decoder.OutputSampleRate, decoder.OutputChannels, decoder.OutputFrameLength, pcm);
    }

    private static List<Block> DecodeAll(IEnumerable<byte[]> frames, AacDecoder? decoder = null)
    {
        decoder ??= new AacDecoder { SbrHandling = SbrHandling.Decode };
        return [.. frames.Select(f => Decode(decoder, f))];
    }

    private static (int, int, int)[] Shapes(params ((int, int, int) Shape, int Count)[] runs) => [.. runs.SelectMany(r => Enumerable.Repeat(r.Shape, r.Count))];

    private static void AssertSamePcm(IReadOnlyList<Block> actual, IReadOnlyList<Block> expected, string what)
    {
        Assert.That(actual, Has.Count.EqualTo(expected.Count), what);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.That(actual[i].Shape, Is.EqualTo(expected[i].Shape), $"{what}: block {i} shape");
            for (int c = 0; c < expected[i].Channels; c++) Assert.That(actual[i].Pcm[c], Is.EqualTo(expected[i].Pcm[c]), $"{what}: block {i} channel {c}");
        }
    }

    [Test]
    public void Splice_He22kCoreToHe24kCore_SwitchesAtBsFirstFrame_AndBIsAFreshDecode()
    {
        List<byte[]> a = [.. HeStreams.He("rate_22050_mono").Take(3)];
        List<byte[]> b = [.. HeStreams.He("rate_24000_mono").Take(4)];
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };

        List<Block> blocks = DecodeAll(a.Concat(b), decoder);

        Assert.That(blocks.Select(x => x.Shape).ToArray(), Is.EqualTo(Shapes(((44100, 2, 2048), 3), ((48000, 2, 2048), 4))), "no extra A-tail frame");
        Assert.That((decoder.Statistics.Reconfigurations, decoder.Statistics.SbrActivations, decoder.FormatVersion), Is.EqualTo((1L, 2L, 2)));
        // P8: the new epoch starts cold, so B decodes exactly as it would alone.
        AssertSamePcm(blocks[3..], DecodeAll(b), "B after the splice");
    }

    [Test]
    public void Splice_HeMonoSceToHeStereoCpe_SameRate_IsTwoChannelsOnBothSides()
    {
        List<byte[]> a = [.. HeStreams.He("rate_22050_mono").Take(3)];
        List<byte[]> b = [.. HeStreams.He("ms_22k_stereo").Take(4)];
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };

        List<Block> blocks = DecodeAll(a.Concat(b), decoder);

        Assert.That(blocks.Select(x => x.Shape).ToArray(), Is.EqualTo(Shapes(((44100, 2, 2048), 7))));
        Assert.That((decoder.Statistics.Reconfigurations, decoder.Statistics.SbrActivations), Is.EqualTo((1L, 2L)));
        Assert.That(blocks[..3].All(x => x.Pcm[0].SequenceEqual(x.Pcm[1])), Is.True, "A is dual mono");
        AssertSamePcm(blocks[3..], DecodeAll(b), "B after the splice");
    }

    [Test]
    public void Splice_Lc44kToHe22kCore_KeepsTheRateAndDoublesTheBlock()
    {
        List<byte[]> a = [.. HeStreams.Lc("rate_44100_mono").Take(3)];
        List<byte[]> b = [.. HeStreams.He("rate_22050_mono").Take(4)];

        List<Block> blocks = DecodeAll(a.Concat(b));

        // The reported rate stays 44100 while the AU duration doubles (1024/44100 → 2048/44100).
        Assert.That(blocks.Select(x => x.Shape).ToArray(), Is.EqualTo(Shapes(((44100, 1, 1024), 3), ((44100, 2, 2048), 4))));
        AssertSamePcm(blocks[3..], DecodeAll(b), "B after the splice");
    }

    [Test]
    public void Splice_He22kCoreToLc44k_ClearsTheHeDeclarations()
    {
        List<byte[]> a = [.. HeStreams.He("rate_22050_mono").Take(3)];
        List<byte[]> b = [.. HeStreams.Lc("rate_44100_mono").Take(4)];
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };

        List<Block> blocks = DecodeAll(a.Concat(b), decoder);

        Assert.That(blocks.Select(x => x.Shape).ToArray(), Is.EqualTo(Shapes(((44100, 2, 2048), 3), ((44100, 1, 1024), 4))));
        Assert.That((decoder.SbrActive, decoder.Statistics.Reconfigurations), Is.EqualTo((false, 1L)));
        AssertSamePcm(blocks[3..], DecodeAll(b), "B after the splice");
    }

    [Test]
    public void ProfileAndMpegIdChanges_DoNotReconfigure()
    {
        List<byte[]> he = [.. HeStreams.He("rate_24000_mono").Take(8)];
        // From AU 3 on: profile LC → Main (AOT 2 → 1); from AU 5 on also the MPEG-2 ID.
        List<byte[]> changed = [.. he.Select((f, i) => i < 3 ? f : i < 5 ? HeStreams.SetProfile(f, 0) : HeStreams.SetMpegId(HeStreams.SetProfile(f, 0), true))];
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };

        List<Block> blocks = DecodeAll(changed, decoder);

        Assert.That(blocks.Select(x => x.Shape).ToArray(), Is.EqualTo(Shapes(((48000, 2, 2048), he.Count))));
        Assert.That((decoder.Statistics.Reconfigurations, decoder.Statistics.SbrActivations, decoder.FormatVersion), Is.EqualTo((0L, 1L, 1)));
        AssertSamePcm(blocks, DecodeAll(he), "PCM is unchanged by the header fields");
    }

    [Test]
    public void ProfileChangeToSsr_IsStillRefused()
    {
        List<byte[]> he = [.. HeStreams.He("rate_24000_mono").Take(4)];
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        DecodeAll(he.Take(2), decoder);

        // ADTS profile 2 is AAC SSR (object type 3), which stays unsupported; profile 3 (LTP) now decodes.
        Assert.That(() => Decode(decoder, HeStreams.SetProfile(he[2], 2)), Throws.TypeOf<AacUnsupportedException>());
    }

    [Test]
    public void FailedBlock_WithoutConceal_LeavesTheDecoderAsIfTheAuWereRemoved()
    {
        List<byte[]> he = [.. HeStreams.He("rate_24000_mono").Take(10)];
        int k = HeStreams.FirstLongSce(he, 4);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        List<Block> blocks = [];
        for (int i = 0; i < he.Count; i++)
        {
            if (i == k) Assert.That(() => Decode(decoder, HeStreams.DamageMaxSfb(he[i])), Throws.TypeOf<AacException>());
            else blocks.Add(Decode(decoder, he[i]));
        }

        Assert.That(blocks[k].Shape, Is.EqualTo((48000, 2, 2048)), "AU k+1");
        Assert.That(decoder.Statistics.SbrFailedBlockFills, Is.Zero, "the fault comes before the FIL, so nothing was staged");
        // Review G2: the good AUs after the failure match a control stream with AU k removed.
        AssertSamePcm(blocks, DecodeAll(he.Where((_, i) => i != k)), "AU k removed");
    }

    [Test]
    public void ForbiddenLcPredictionFlag_IsADamagedBlock_AndMainPredictionStaysUnsupported()
    {
        List<byte[]> he = [.. HeStreams.He("rate_24000_mono").Take(10)];
        int k = HeStreams.FirstLongSce(he, 4);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        DecodeAll(he.Take(k), decoder);

        Assert.That(() => Decode(decoder, HeStreams.SetPredictorFlag(he[k])), Throws.TypeOf<AacException>());
        Assert.That(Decode(decoder, he[k + 1]).Shape, Is.EqualTo((48000, 2, 2048)), "AU k+1 decodes normally");
        Assert.That(() => Decode(decoder, HeStreams.SetPredictorFlag(HeStreams.SetProfile(he[k + 2], 0))), Throws.TypeOf<AacUnsupportedException>(),
            "a declared AAC Main stream with prediction is unsupported, not damaged");
    }

    [Test]
    public void FailuresBeforeTheFirstGoodBlock_AreCountedAsPrecommit_AndLaterOnesAreNot()
    {
        List<byte[]> he = [.. HeStreams.He("rate_24000_mono").Take(10)];
        int first = HeStreams.FirstLongSce(he, 0);
        int later = HeStreams.FirstLongSce(he, first + 2);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };

        Assert.That(() => Decode(decoder, HeStreams.DamageMaxSfb(he[first])), Throws.TypeOf<AacException>());
        Assert.That((decoder.FormatCommitted, decoder.FormatVersion), Is.EqualTo((false, 0)));
        Assert.That(Decode(decoder, he[first + 1]).Shape, Is.EqualTo((48000, 2, 2048)));
        Assert.That(() => Decode(decoder, HeStreams.DamageMaxSfb(he[later])), Throws.TypeOf<AacException>());

        Assert.That((decoder.Statistics.PrecommitFailedBlocks, decoder.FormatCommitted, decoder.FormatVersion), Is.EqualTo((1L, true, 1)));
    }

    [Test]
    public void Conceal_CountsAndKeepsTheCommittedFormat_WithTheQmfTailDraining()
    {
        List<byte[]> he = [.. HeStreams.He("rate_24000_mono").Take(6)];
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        List<Block> before = DecodeAll(he.Take(5), decoder);
        Assume.That(before[^1].Pcm[0].Any(v => v != 0), "the last good frame carries signal");

        decoder.Conceal(1);
        Block concealed = Snapshot(decoder);

        Assert.That((concealed.Shape, decoder.Statistics.ConcealedFrames, decoder.FormatVersion), Is.EqualTo(((48000, 2, 2048), 1L, 1)));
        Assert.That(concealed.Pcm[0].Any(v => v != 0), Is.True, "the 962-sample QMF tail drains into the concealed frame");
    }

    [Test]
    public void FormatVersion_AlsoChangesForAnLcRateChange()
    {
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        DecodeAll(HeStreams.Lc("rate_44100_mono").Take(2), decoder);
        Assert.That(decoder.FormatVersion, Is.EqualTo(1));
        DecodeAll(HeStreams.Lc("rate_22050_mono").Take(2), decoder);
        Assert.That((decoder.FormatVersion, decoder.OutputSampleRate), Is.EqualTo((2, 22050)));
    }
}
