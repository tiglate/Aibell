using Aibell.Audio.Aac;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Program config elements: the layout of ISO/IEC 14496-3 Table 4.2 with the speaker rules of ISO/IEC 13818-7 §8.5.2.2, read from the
/// AudioSpecificConfig (channel configuration 0) and from the payload, where the first PCE before any channel element is a trial layout update
/// (Errata D18) and a new layout is a configuration boundary (P26, Q9).
/// </summary>
public class PceTests
{
    private static readonly (bool Cpe, int Tag)[] None = [];

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-pce", name);

    /// <summary>
    /// program_config_element() fields (with its id when <paramref name="withId"/>), aligned as if it started at bit <paramref name="startBit"/> of
    /// the alignment origin (the raw_data_block or the AudioSpecificConfig).
    /// </summary>
    internal static (int Value, int Bits)[] Pce((bool Cpe, int Tag)[] front, (bool Cpe, int Tag)[]? side = null, (bool Cpe, int Tag)[]? back = null,
        int[]? lfe = null, bool withId = true, int startBit = 0, byte[]? comment = null)
    {
        side ??= None;
        back ??= None;
        lfe ??= [];
        List<(int Value, int Bits)> fields = [];
        if (withId) fields.Add((5, 3));
        fields.Add((0, 4)); fields.Add((1, 2)); fields.Add((SyntheticStream.SamplingIndex, 4));
        fields.Add((front.Length, 4)); fields.Add((side.Length, 4)); fields.Add((back.Length, 4));
        fields.Add((lfe.Length, 2)); fields.Add((0, 3)); fields.Add((0, 4));
        fields.Add((0, 1)); fields.Add((0, 1)); fields.Add((0, 1));
        foreach ((bool cpe, int tag) in front.Concat(side).Concat(back))
        {
            fields.Add((cpe ? 1 : 0, 1));
            fields.Add((tag, 4));
        }
        foreach (int tag in lfe) fields.Add((tag, 4));
        int used = startBit + fields.Sum(f => f.Bits);
        if (used % 8 != 0) fields.Add((0, 8 - used % 8));
        comment ??= [];
        fields.Add((comment.Length, 8));
        foreach (byte b in comment) fields.Add((b, 8));
        return [.. fields];
    }

    private static ProgramLayout Parse((int Value, int Bits)[] fields)
    {
        BitReader reader = new(AacTestData.Pack(fields));
        return ProgramLayout.Read(ref reader);
    }

    private static Speaker[] Speakers((bool Cpe, int Tag)[] front, (bool Cpe, int Tag)[]? side = null, (bool Cpe, int Tag)[]? back = null, int[]? lfe = null) =>
        Parse(Pce(front, side, back, lfe, withId: false)).Speakers;

    // ---- Speakers (13818-7 §8.5.2.2) ----

    [Test]
    public void Speakers_FollowTheListRules()
    {
        Assert.Multiple(() =>
        {
            // Centre first, then pairs from the centre outwards: one pair is left/right, two are the pair beside the centre then left/right.
            Assert.That(Speakers([(false, 0), (true, 0), (true, 1)], back: [(true, 2)], lfe: [0]), Is.EqualTo(ProgramLayout.Standard(7)!.Speakers));
            Assert.That(Speakers([(false, 0), (true, 0), (true, 1)], back: [(true, 2)], lfe: [0]), Is.EqualTo(new[]
            {
                Speaker.FrontCentre, Speaker.FrontLeftOfCentre, Speaker.FrontRightOfCentre, Speaker.FrontLeft, Speaker.FrontRight,
                Speaker.BackLeft, Speaker.BackRight, Speaker.Lfe
            }));
            // Two front SCEs are one left/right pair; three are the centre and a pair.
            Assert.That(Speakers([(false, 0), (false, 1)]), Is.EqualTo(new[] { Speaker.FrontLeft, Speaker.FrontRight }));
            Assert.That(Speakers([(false, 0), (false, 1), (false, 2)]), Is.EqualTo(new[] { Speaker.FrontCentre, Speaker.FrontLeft, Speaker.FrontRight }));
            // Side pairs, front to back.
            Assert.That(Speakers([(true, 0)], side: [(true, 1), (true, 2)]),
                Is.EqualTo(new[] { Speaker.FrontLeft, Speaker.FrontRight, Speaker.SideLeft, Speaker.SideRight, Speaker.SurroundLeft, Speaker.SurroundRight }));
            // Back: outside in, an odd count ends with the back centre, and two SCEs after a pair are the inner pair.
            Assert.That(Speakers([(true, 0)], back: [(true, 1), (false, 0)]),
                Is.EqualTo(new[] { Speaker.FrontLeft, Speaker.FrontRight, Speaker.BackLeft, Speaker.BackRight, Speaker.BackCentre }));
            Assert.That(Speakers([(true, 0)], back: [(true, 1), (false, 0), (false, 1)]),
                Is.EqualTo(new[] { Speaker.FrontLeft, Speaker.FrontRight, Speaker.BackLeft, Speaker.BackRight, Speaker.SurroundLeft, Speaker.SurroundRight }));
            Assert.That(Speakers([(true, 0)], back: [(false, 0), (false, 1)]),
                Is.EqualTo(new[] { Speaker.FrontLeft, Speaker.FrontRight, Speaker.BackLeft, Speaker.BackRight }));
        });
    }

    [Test]
    public void Speakers_AcceptFfmpegsOrder()
    {
        // FFmpeg's -aac_pce writes the front pair before the centre SCE, and the LFE of 5.1 as a lone side SCE.
        Assert.That(Speakers([(true, 0), (false, 0)], side: [(false, 1)], back: [(true, 1)]), Is.EqualTo(new[]
        {
            Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre, Speaker.Lfe, Speaker.BackLeft, Speaker.BackRight
        }));
    }

    [Test]
    public void SingleSce_IsOneSceAndNothingElse()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Parse(Pce([(false, 3)], withId: false)).SingleSce, Is.True);
            Assert.That(Parse(Pce([(false, 0)], lfe: [0], withId: false)).SingleSce, Is.False);
            Assert.That(Parse(Pce([(true, 0)], withId: false)).SingleSce, Is.False);
        });
    }

    [Test]
    public void Problems_AreReported()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Parse(Pce([(true, 0), (true, 0)], withId: false)).Problem, Does.Contain("twice"));
            Assert.That(Parse(Pce([(false, 0), (true, 0), (true, 1)], side: [(true, 2)], back: [(false, 1)], lfe: [0], withId: false)).Problem, Does.Contain("9 channels"));
            Assert.That(Parse(Pce(None, withId: false)).Problem, Does.Contain("no channels"));
        });
    }

    [Test]
    public void WaveOrder_FollowsTheSpeakerMask()
    {
        Assert.Multiple(() =>
        {
            // Hexagonal (C, L R, back L R, back centre): FL FR FC BL BR BC, the back centre in its own place.
            ProgramLayout hexagonal = Parse(Pce([(false, 0), (true, 0)], back: [(true, 1), (false, 1)], withId: false));
            Assert.That(hexagonal.WaveOrder, Is.EqualTo(new[] { 1, 2, 0, 3, 4, 5 }));
            Assert.That(hexagonal.ChannelMask, Is.EqualTo(0x137));
            // Quad with sides: FL FR SL SR.
            ProgramLayout quadSide = Parse(Pce([(true, 0)], side: [(true, 1)], withId: false));
            Assert.That(quadSide.WaveOrder, Is.EqualTo(new[] { 0, 1, 2, 3 }));
            Assert.That(quadSide.ChannelMask, Is.EqualTo(0x603));
            // Table 1.19: configuration 4 is FL FR FC BC, 6 is 5.1, 7 has the centre pair as FLC FRC and the outer pair as FL FR.
            Assert.That(ProgramLayout.Standard(4)!.WaveOrder, Is.EqualTo(new[] { 1, 2, 0, 3 }));
            Assert.That(ProgramLayout.Standard(4)!.ChannelMask, Is.EqualTo(0x107));
            Assert.That(ProgramLayout.Standard(6)!.WaveOrder, Is.EqualTo(new[] { 1, 2, 0, 5, 3, 4 }));
            Assert.That(ProgramLayout.Standard(6)!.ChannelMask, Is.EqualTo(0x3F));
            Assert.That(ProgramLayout.Standard(7)!.WaveOrder, Is.EqualTo(new[] { 3, 4, 0, 7, 5, 6, 1, 2 }));
            Assert.That(ProgramLayout.Standard(7)!.ChannelMask, Is.EqualTo(0xFF));
            // Three front pairs (FLC FRC, FL FR, then the wide pair): the wide pair has no WAVE bit of its own and takes the nearest free one, the sides.
            ProgramLayout wide = Parse(Pce([(false, 0), (true, 0), (true, 1), (true, 2)], withId: false));
            Assert.That(wide.ChannelMask, Is.EqualTo(0x6C7));
            Assert.That(wide.WaveOrder, Is.EqualTo(new[] { 3, 4, 0, 1, 2, 5, 6 }));
            // Two LFEs cannot both have a bit: the canonical layout of the count, without a mask.
            ProgramLayout twoLfe = Parse(Pce([(true, 0)], lfe: [0, 1], withId: false));
            Assert.That(twoLfe.ChannelMask, Is.Zero);
            Assert.That(twoLfe.WaveOrder, Is.EqualTo(new[] { 0, 1, 2, 3 }));
        });
    }

    [Test]
    public void Mp4_Configuration4_PutsTheCentreAndBackCentreInTheirOwnPlaces()
    {
        // FFmpeg's 4.0 (FL FR FC BC, 300 to 1200 Hz) without a PCE: channel configuration 4.
        using Mp4AacDecoder decoder = Mp4AacDecoder.Open(File.OpenRead(FixturePath("config_40.m4a")));
        Assert.That(decoder.ChannelMask, Is.EqualTo(0x107));
        float[] interleaved = new float[24000 * 4];
        int frames = decoder.Read(interleaved, 24000);
        Assert.That(Deinterleave(interleaved, frames, 4).Select(Tone), Is.EqualTo(new[] { 300, 600, 900, 1200 }));
    }

    [Test]
    public void Mp4_Configuration7_PlaysTheCentrePairBesideTheCentre()
    {
        // Configuration 7 (Table 1.19): C, the pair beside it, the outer front pair, the surround pair, LFE. Each slot carries one spectral line.
        int[] lines = [16, 32, 48, 64, 80, 96, 112, 8];
        int[] Line(int slot)
        {
            int[] spectrum = new int[1024];
            spectrum[lines[slot]] = 9;
            return spectrum;
        }
        byte[] Block(int _)
        {
            SyntheticStream s = new();
            s.SingleChannel(0, 100, 30, Line(0));
            s.ChannelPair(0, 100, Line(1), 100, Line(2), 30);
            s.ChannelPair(1, 100, Line(3), 100, Line(4), 30);
            s.ChannelPair(2, 100, Line(5), 100, Line(6), 30);
            s.Add(3, 3); s.Add(0, 4);
            s.IndividualChannelStream(100, 30, Line(7));
            s.End();
            return s.ToBytes();
        }
        byte[][] blocks = [.. Enumerable.Range(0, 8).Select(Block)];
        using MemoryStream data = new([.. blocks.SelectMany(b => b)]);
        long[] offsets = new long[blocks.Length];
        for (int i = 1; i < blocks.Length; i++) offsets[i] = offsets[i - 1] + blocks[i - 1].Length;
        byte[] asc = AacTestData.Pack([(2, 5), (SyntheticStream.SamplingIndex, 4), (7, 4), (0, 3)]);
        using Mp4AacDecoder decoder = Mp4AacDecoder.Open(data, asc, offsets, [.. blocks.Select(b => b.Length)], 0, 0, 44100);
        Assert.That(decoder.ChannelMask, Is.EqualTo(0xFF));
        float[] interleaved = new float[blocks.Length * AacDecoder.FrameLength * 8];
        int frames = decoder.Read(interleaved, blocks.Length * AacDecoder.FrameLength);
        float[][] channels = Deinterleave(interleaved, frames, 8);

        // WAVE order: FL FR FC LFE BL BR FLC FRC, that is the outer pair, the centre, the LFE, the surrounds, then the centre pair.
        int[] expected = [lines[3], lines[4], lines[0], lines[7], lines[5], lines[6], lines[1], lines[2]];
        Assert.That(channels.Select(c => DominantLine(c, lines)), Is.EqualTo(expected));
    }

    // The spectral line (of those given) whose tone, at (k + 1/2) · 44100 / 2048 Hz, dominates a channel past the first block.
    private static int DominantLine(float[] samples, int[] lines)
    {
        int best = -1;
        double bestPower = -1;
        foreach (int line in lines)
        {
            double re = 0, im = 0;
            for (int n = 2048; n < samples.Length; n++)
            {
                double phase = 2 * Math.PI * (line + 0.5) * n / 2048.0;
                re += samples[n] * Math.Cos(phase);
                im += samples[n] * Math.Sin(phase);
            }
            double power = re * re + im * im;
            if (power > bestPower)
            {
                bestPower = power;
                best = line;
            }
        }
        return best;
    }

    // ---- AudioSpecificConfig ----

    private static byte[] Asc(int channelConfiguration, (int Value, int Bits)[] program, bool extensionFlag = false, (int Value, int Bits)[]? tail = null)
    {
        List<(int Value, int Bits)> fields = [(2, 5), (SyntheticStream.SamplingIndex, 4), (channelConfiguration, 4), (0, 1), (0, 1), (extensionFlag ? 1 : 0, 1)];
        fields.AddRange(program);
        if (extensionFlag) fields.Add((0, 1));
        if (tail is not null) fields.AddRange(tail);
        return AacTestData.Pack([.. fields]);
    }

    [Test]
    public void ParseConfig_ReadsTheProgramOfConfiguration0()
    {
        byte[] asc = Asc(0, Pce([(false, 0), (true, 0)], back: [(true, 1)], lfe: [0], withId: false, startBit: 16), extensionFlag: true);
        AudioSpecificConfig config = AudioSpecificConfig.Parse(asc, asc.Length * 8);
        Assert.Multiple(() =>
        {
            Assert.That(config.ChannelConfiguration, Is.Zero);
            Assert.That(config.Channels, Is.EqualTo(6));
            Assert.That(config.Program!.Speakers, Is.EqualTo(ProgramLayout.Standard(6)!.Speakers));
            Assert.That(config.SingleSce, Is.False);
            Assert.That(config.Sbr, Is.Null);
        });
    }

    [Test]
    public void ParseConfig_LooksForTheSbrTailOnlyAfterTheProgram()
    {
        // The comment field holds the SBR sync pattern (0x2B7, then object type 5 and sbrPresentFlag); it is part of the PCE, not a tail (P44).
        byte[] marker = [0x56, 0xE2, 0xC0];
        byte[] asc = Asc(0, Pce([(true, 0)], withId: false, startBit: 16, comment: marker));
        AudioSpecificConfig config = AudioSpecificConfig.Parse(asc, asc.Length * 8);
        Assert.Multiple(() =>
        {
            Assert.That(config.Channels, Is.EqualTo(2));
            Assert.That(config.Sbr, Is.Null);
            Assert.That(config.ExtensionSearchOffsetBits, Is.EqualTo(-1));
        });
    }

    [Test]
    public void ParseConfig_RefusesAProgramThatCannotBeSetUp()
    {
        byte[] asc = Asc(0, Pce([(false, 0), (true, 0), (true, 1)], side: [(true, 2)], back: [(false, 1)], lfe: [0], withId: false, startBit: 16));
        Assert.That(() => AudioSpecificConfig.Parse(asc), Throws.TypeOf<NotSupportedException>().With.Message.Contain("channel layout"));
    }

    // ---- FFmpeg -aac_pce fixtures ----

    // Input channel i is a sine of 300 * (i + 1) Hz; the expected tone of each output, in the decoder's slots (ADTS) and in WAVE order (MP4).
    private static readonly object[] FfmpegFixtures =
    [
        new object[] { "surround_51", new[] { 300, 600, 900, 1200, 1500, 1800 }, new[] { 300, 600, 900, 1200, 1500, 1800 } },
        new object[] { "surround_71", new[] { 300, 600, 900, 1200, 1500, 1800, 2100, 2400 }, new[] { 300, 600, 900, 1200, 1500, 1800, 2100, 2400 } },
        // FFmpeg lists the pair beside the centre (tag 1) before the outer pair (tag 0): tags, not the element order, place them.
        new object[] { "front_60", new[] { 900, 1200, 300, 600, 1500, 1800 }, new[] { 300, 600, 900, 1200, 1500, 1800 } },
        new object[] { "quad_side", new[] { 300, 600, 900, 1200 }, new[] { 300, 600, 900, 1200 } }
    ];

    [TestCaseSource(nameof(FfmpegFixtures))]
    public void Adts_FfmpegPrograms_PutEveryElementInItsListedSlot(string name, int[] slots, int[] wave)
    {
        (float[][] channels, AacDecoder decoder) = DecodeAdtsChannels(File.ReadAllBytes(FixturePath(name + ".aac")));
        Assert.Multiple(() =>
        {
            Assert.That(decoder.Channels, Is.EqualTo(slots.Length));
            Assert.That(channels.Select(Tone), Is.EqualTo(slots));
            Assert.That(decoder.Statistics.PceLayoutChanges, Is.EqualTo(1));
            Assert.That(decoder.Statistics.PceTrialLayoutUpdates, Is.Zero);
        });
    }

    [TestCaseSource(nameof(FfmpegFixtures))]
    public void Mp4_ProgramInTheConfiguration_PlaysInWaveOrder(string name, int[] slots, int[] wave)
    {
        using Mp4AacDecoder decoder = Mp4AacDecoder.Open(File.OpenRead(FixturePath(name + ".m4a")));
        Assert.That(decoder.Channels, Is.EqualTo(wave.Length));
        float[] interleaved = new float[24000 * wave.Length];
        int frames = decoder.Read(interleaved, 24000);
        float[][] channels = Deinterleave(interleaved, frames, wave.Length);
        Assert.That(channels.Select(Tone), Is.EqualTo(wave));
    }

    [Test]
    public void Adts_Surround51_MatchesFfmpeg()
    {
        // FFmpeg's decoder writes this program in the PCE's order, the decoder's slot order.
        (float[][] decoded, _) = DecodeAdtsChannels(File.ReadAllBytes(FixturePath("surround_51.aac")));
        int channels = decoded.Length;
        float[] samples = new float[decoded[0].Length * channels];
        for (int n = 0; n < decoded[0].Length; n++)
        {
            for (int c = 0; c < channels; c++) samples[n * channels + c] = decoded[c][n] * 32768f;
        }
        short[] reference = ReadReference("surround_51");
        Assert.That(channels, Is.EqualTo(6));
        Assert.That(samples, Has.Length.EqualTo(reference.Length));
        Assert.That(ConformanceTests.SnrDb(samples, reference), Is.GreaterThan(50));
    }

    // ---- Payload PCEs (Errata D18) ----

    private static byte[] Block(Action<SyntheticStream> elements, (int Value, int Bits)[]? pce = null)
    {
        SyntheticStream block = new();
        if (pce is not null) foreach ((int value, int bits) in pce) block.Add(value, bits);
        elements(block);
        block.End();
        return block.ToBytes();
    }

    private static void Sce(SyntheticStream block, int tag, int frame) => block.SingleChannel(tag, 150, 30, SyntheticStream.Spectrum(10 + frame + tag));

    private static void Cpe(SyntheticStream block, int tag, int frame) =>
        block.ChannelPair(tag, 146, SyntheticStream.Spectrum(20 + frame + tag), 148, SyntheticStream.Spectrum(30 + frame + tag), 30);

    [Test]
    public void Adts_ElementsReachTheirSlotsByTag()
    {
        // The PCE lists the pair before the centre, and the stream sends the centre first.
        (bool, int)[] front = [(true, 1), (false, 0)];
        byte[] mapped = Join(8, f => SyntheticStream.AdtsFrame(0, Block(b => { Sce(b, 0, f); Cpe(b, 1, f); }, f == 0 ? Pce(front) : null)));
        byte[] plain = Join(8, f => SyntheticStream.AdtsFrame(3, Block(b => { Sce(b, 0, f); Cpe(b, 1, f); })));
        (float[][] a, AacDecoder decoder) = DecodeAdtsChannels(mapped);
        (float[][] b, _) = DecodeAdtsChannels(plain);
        Assert.Multiple(() =>
        {
            Assert.That(decoder.Layout!.Speakers, Is.EqualTo(new[] { Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre }));
            Assert.That(a[0], Is.EqualTo(b[1]));
            Assert.That(a[1], Is.EqualTo(b[2]));
            Assert.That(a[2], Is.EqualTo(b[0]));
        });
    }

    // ---- ADTS look-ahead for a later PCE ----

    // The centre comes first and the PCE puts it after the pair, only from frame 3 on (a stream cut after its first frames, or an encoder that
    // repeats the PCE now and then).
    private static byte[] PceFromFrame(int pceFrame, int dataStreamBytes = 0) => Join(8, f => SyntheticStream.AdtsFrame(0, Block(b =>
    {
        Sce(b, 0, f);
        Cpe(b, 1, f);
    }, f == pceFrame ? [.. DataStream(dataStreamBytes), .. Pce([(true, 1), (false, 0)], startBit: dataStreamBytes == 0 ? 0 : 3 + 4 + 1 + 8 + 8 * dataStreamBytes)] : null)));

    private static (int Value, int Bits)[] DataStream(int bytes) =>
        bytes == 0 ? [] : [(4, 3), (0, 4), (0, 1), (bytes, 8), .. Enumerable.Repeat((0x5A, 8), bytes)];

    [Test]
    public void Adts_LookAhead_StartsFromALaterPce()
    {
        (float[][] everyFrame, _) = DecodeAdtsChannels(PceFromFrame(0));
        (float[][] guessed, AacDecoder plain) = DecodeAdtsChannels(PceFromFrame(3));
        (float[][] ahead, AacDecoder decoder) = DecodeAdtsChannels(PceFromFrame(3), lookAhead: true);
        (float[][] afterData, _) = DecodeAdtsChannels(PceFromFrame(3, dataStreamBytes: 2), lookAhead: true);
        Assert.Multiple(() =>
        {
            // Without looking ahead the first frames come out in element order (the centre on the front left), and the PCE restarts the decoder.
            Assert.That(plain.Statistics.PceLayoutChanges, Is.EqualTo(1));
            Assert.That(plain.Statistics.Reconfigurations, Is.EqualTo(1));
            Assert.That(guessed[0], Is.Not.EqualTo(everyFrame[0]));
            Assert.That(decoder.Statistics.PceAdoptedAhead, Is.EqualTo(1));
            Assert.That(decoder.Statistics.Reconfigurations, Is.Zero);
            Assert.That(decoder.Layout!.Speakers, Is.EqualTo(new[] { Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre }));
            Assert.That(ahead, Is.EqualTo(everyFrame));
            Assert.That(afterData, Is.EqualTo(everyFrame));
        });
    }

    [Test]
    public void Adts_LookAhead_StopsAtAnotherConfiguration()
    {
        byte[] stream = [.. Join(2, f => SyntheticStream.AdtsFrame(3, Block(b => { Sce(b, 0, f); Cpe(b, 0, f); }))), .. PceFromFrame(0)];
        AacDecoder decoder = new();
        Assert.That(decoder.AdoptProgramAhead(stream), Is.False);
        Assert.That(new AacDecoder().AdoptProgramAhead(PceFromFrame(-1)), Is.False);
        Assert.That(new AacDecoder().AdoptProgramAhead([]), Is.False);
    }

    [Test]
    public void Adts_AnElementTheProgramDoesNotList_IsNotOutput()
    {
        byte[] stream = Join(4, f => SyntheticStream.AdtsFrame(0, Block(b => { Sce(b, 0, f); Cpe(b, 0, f); }, Pce([(true, 0)]))));
        byte[] pairOnly = Join(4, f => SyntheticStream.AdtsFrame(2, Block(b => Cpe(b, 0, f))));
        (float[][] a, AacDecoder decoder) = DecodeAdtsChannels(stream);
        (float[][] b, _) = DecodeAdtsChannels(pairOnly);
        Assert.Multiple(() =>
        {
            Assert.That(decoder.Channels, Is.EqualTo(2));
            Assert.That(decoder.Statistics.PceUnlistedElements, Is.EqualTo(4));
            Assert.That(a, Is.EqualTo(b));
        });
    }

    [Test]
    public void Adts_ProgramUnderAChannelConfiguration_IsATrialUpdate()
    {
        // The header says stereo; the PCE in every block says centre and pair (Errata D18), and is followed.
        byte[] stream = Join(6, f => SyntheticStream.AdtsFrame(2, Block(b => { Sce(b, 0, f); Cpe(b, 0, f); }, Pce([(false, 0), (true, 0)]))));
        (_, AacDecoder decoder) = DecodeAdtsChannels(stream);
        Assert.Multiple(() =>
        {
            Assert.That(decoder.Channels, Is.EqualTo(3));
            Assert.That(decoder.Statistics.PceElements, Is.EqualTo(6));
            Assert.That(decoder.Statistics.PceTrialLayoutUpdates, Is.EqualTo(1));
            Assert.That(decoder.Statistics.PceLayoutChanges, Is.EqualTo(1));
            Assert.That(decoder.LayoutVersion, Is.EqualTo(1));
        });
    }

    [Test]
    public void Adts_ANewLayout_IsAConfigurationBoundary()
    {
        byte[] stream = Join(8, f => f < 4
            ? SyntheticStream.AdtsFrame(0, Block(b => Cpe(b, 0, f), Pce([(true, 0)])))
            : SyntheticStream.AdtsFrame(0, Block(b => { Sce(b, 0, f); Cpe(b, 0, f); }, Pce([(false, 0), (true, 0)]))));
        List<byte[]> frames = HeStreams.Split(stream);
        AacDecoder decoder = new();
        List<(int Channels, int Version)> seen = [];
        foreach (byte[] frame in frames)
        {
            Decode(decoder, frame);
            seen.Add((decoder.Channels, decoder.FormatVersion));
        }
        Assert.Multiple(() =>
        {
            Assert.That(seen.Select(s => s.Channels), Is.EqualTo(new[] { 2, 2, 2, 2, 3, 3, 3, 3 }));
            Assert.That(seen[4].Version, Is.EqualTo(seen[3].Version + 1));
            Assert.That(decoder.Statistics.Reconfigurations, Is.EqualTo(1));
            Assert.That(decoder.Statistics.PceLayoutChanges, Is.EqualTo(2));
        });
    }

    [Test]
    public void Adts_OnlyTheFirstLeadingPce_IsATrial()
    {
        (int, int)[] second = Pce([(false, 0), (true, 0)], startBit: Pce([(true, 0)]).Sum(f => f.Bits));
        byte[] twoPces = Join(2, f => SyntheticStream.AdtsFrame(0, Block(b => { foreach ((int v, int n) in second) b.Add(v, n); Cpe(b, 0, f); }, Pce([(true, 0)]))));
        (_, AacDecoder first) = DecodeAdtsChannels(twoPces);
        Assert.Multiple(() =>
        {
            Assert.That(first.Channels, Is.EqualTo(2));
            Assert.That(first.Statistics.PceIgnored, Is.EqualTo(2));
        });

        // A PCE after a channel element is only parsed.
        byte[] late = Join(2, f => SyntheticStream.AdtsFrame(0, LatePce(f)));
        (_, AacDecoder lateDecoder) = DecodeAdtsChannels(late);
        Assert.Multiple(() =>
        {
            Assert.That(lateDecoder.Layout, Is.Null);
            Assert.That(lateDecoder.Statistics.PceIgnored, Is.EqualTo(2));
        });
    }

    // A block with a CPE, then a PCE (aligned to the block start at its real bit position), then END.
    private static byte[] LatePce(int frame)
    {
        SyntheticStream block = new();
        Cpe(block, 0, frame);
        int position = block.BitCount;
        foreach ((int v, int n) in Pce([(false, 0), (true, 0)], startBit: position)) block.Add(v, n);
        block.End();
        return block.ToBytes();
    }

    [Test]
    public void Adts_AFailedBlock_DoesNotKeepItsProgram()
    {
        List<byte[]> frames =
        [
            SyntheticStream.AdtsFrame(0, Block(b => Cpe(b, 0, 0), Pce([(true, 0)]))),
            SyntheticStream.AdtsFrame(0, Block(b => Cpe(b, 0, 1))),
        ];
        byte[] whole = Block(b => { Sce(b, 0, 2); Cpe(b, 0, 2); }, Pce([(false, 0), (true, 0)]));
        frames.Add(SyntheticStream.AdtsFrame(0, whole[..(whole.Length / 3)]));
        frames.Add(SyntheticStream.AdtsFrame(0, Block(b => Cpe(b, 0, 3))));
        AacDecoder decoder = new();
        Decode(decoder, frames[0]);
        Decode(decoder, frames[1]);
        int version = decoder.LayoutVersion;
        Assert.That(() => Decode(decoder, frames[2]), Throws.InstanceOf<AacException>());
        Assert.Multiple(() =>
        {
            Assert.That(decoder.LayoutVersion, Is.EqualTo(version));
            Assert.That(decoder.Layout!.Channels, Is.EqualTo(2));
        });
        decoder.Conceal(decoder.Channels);
        Decode(decoder, frames[3]);
        Assert.Multiple(() =>
        {
            Assert.That(decoder.Channels, Is.EqualTo(2));
            Assert.That(decoder.Statistics.Reconfigurations, Is.Zero);
        });
    }

    [Test]
    public void Adts_AProgramThatCannotBeSetUp_KeepsTheLayout()
    {
        byte[] stream = Join(3, f => SyntheticStream.AdtsFrame(0, Block(b => Cpe(b, 0, f), f == 0 ? Pce([(true, 0)]) : Pce([(true, 0), (true, 0)]))));
        (_, AacDecoder decoder) = DecodeAdtsChannels(stream);
        Assert.Multiple(() =>
        {
            Assert.That(decoder.Channels, Is.EqualTo(2));
            Assert.That(decoder.Statistics.PceRejected, Is.EqualTo(2));
            Assert.That(decoder.Statistics.PceLayoutChanges, Is.EqualTo(1));
        });
    }

    [Test]
    public void Adts_TheSameSpeakersAsTheConfiguration_DecodeUnchanged()
    {
        // D16: configuration 6 with a PCE of the same speakers in every block decodes exactly as without it.
        static byte[] Surround(int f, bool pce) => SyntheticStream.AdtsFrame(6, Block(b =>
        {
            Sce(b, 0, f);
            Cpe(b, 0, f);
            Cpe(b, 1, f);
            b.Add(3, 3); b.Add(0, 4);
            b.IndividualChannelStream(140, 12, SyntheticStream.Spectrum(50 + f, 12));
        }, pce ? Pce([(false, 0), (true, 0)], back: [(true, 1)], lfe: [0]) : null));
        (float[][] with, AacDecoder decoder) = DecodeAdtsChannels(Join(6, f => Surround(f, true)));
        (float[][] without, _) = DecodeAdtsChannels(Join(6, f => Surround(f, false)));
        Assert.Multiple(() =>
        {
            Assert.That(with, Is.EqualTo(without));
            Assert.That(decoder.Layout, Is.Null);
            Assert.That(decoder.Statistics.PceElements, Is.EqualTo(6));
            Assert.That(decoder.Statistics.PceLayoutChanges, Is.Zero);
        });
    }

    [Test]
    public void Adts_ARepeatedProgram_AllocatesNothing()
    {
        List<(AdtsHeader Header, byte[] Payload)> frames = [];
        foreach (byte[] frame in HeStreams.Split(Join(12, f => SyntheticStream.AdtsFrame(0, Block(b => { Sce(b, 0, f); Cpe(b, 1, f); }, Pce([(true, 1), (false, 0)]))))))
        {
            AdtsFrameReader reader = new();
            frame.CopyTo(reader.GetWriteBuffer());
            reader.Advance(frame.Length);
            reader.Complete();
            reader.TryRead(out AdtsHeader header, out ReadOnlySpan<byte> payload);
            frames.Add((header, payload.ToArray()));
        }
        AacDecoder decoder = new();
        for (int i = 0; i < 4; i++) decoder.Decode(frames[i].Header, frames[i].Payload);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 4; i < frames.Count; i++) decoder.Decode(frames[i].Header, frames[i].Payload);
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    // ---- HE-AAC (P25, P26 with Q9) ----

    [Test]
    public void HeAac_ANewLayout_RestartsSbrDetection()
    {
        // Implicit HE-AAC stereo; from frame 3 on a PCE moves the pair to the side speakers. With Q9 the new layout drops SBR, and the
        // fills of the next block switch it on again as for a new stream.
        byte[] he = SbrInjector.Join(HeStreams.He("ms_22k_stereo"));
        (int, int)[] side = Pce(None, side: [(true, 0)]);
        byte[] stream = SbrInjector.Join(SbrInjector.Inject(he, (f, _) => f >= 3
            ? new Dictionary<int, SbrInjector.Element[]> { [0] = [new SbrInjector.Element(side)] }
            : new Dictionary<int, SbrInjector.Element[]>()));
        AacDecoder decoder = new();
        int sbrBefore = 0;
        int index = 0;
        foreach (byte[] frame in HeStreams.Split(stream))
        {
            Decode(decoder, frame);
            if (index++ == 2) sbrBefore = (int)decoder.Statistics.SbrActivations;
        }
        Assert.Multiple(() =>
        {
            Assert.That(sbrBefore, Is.EqualTo(1));
            Assert.That(decoder.Statistics.PceTrialLayoutUpdates, Is.EqualTo(1));
            Assert.That(decoder.Statistics.Reconfigurations, Is.EqualTo(1));
            Assert.That(decoder.Statistics.SbrActivations, Is.EqualTo(2));
            Assert.That(decoder.SbrActive, Is.True);
            Assert.That(decoder.Layout!.Speakers, Is.EqualTo(new[] { Speaker.SideLeft, Speaker.SideRight }));
        });
    }

    [Test]
    public void HeAacV2_AOneSceProgram_KeepsParametricStereo()
    {
        // P25: an ADTS stream of configuration 0 whose PCE is one SCE is a mono core that PS may widen, like configuration 1.
        byte[] original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", "noise_44k_ps.aac"));
        List<byte[]> frames = SbrInjector.Inject(original, (f, _) => f == 0
            ? new Dictionary<int, SbrInjector.Element[]> { [0] = [new SbrInjector.Element(Pce([(false, 0)]))] }
            : new Dictionary<int, SbrInjector.Element[]>());
        foreach (byte[] frame in frames)
        {
            frame[2] &= 0xFE;
            frame[3] &= 0x3F;
        }
        AacDecoder withPce = new(), plain = new();
        List<byte[]> originalFrames = HeStreams.Split(original);
        for (int i = 0; i < frames.Count; i++)
        {
            Decode(withPce, frames[i]);
            Decode(plain, originalFrames[i]);
            Assert.That(withPce.OutputChannels, Is.EqualTo(plain.OutputChannels), $"frame {i}");
            for (int c = 0; c < plain.OutputChannels; c++) Assert.That(withPce.GetChannel(c).ToArray(), Is.EqualTo(plain.GetChannel(c).ToArray()), $"frame {i}");
        }
        Assert.Multiple(() =>
        {
            Assert.That(withPce.OutputChannels, Is.EqualTo(2));
            Assert.That(withPce.Statistics.PsFrames, Is.GreaterThan(0));
            Assert.That(withPce.Layout!.SingleSce, Is.True);
        });
    }

    // ---- MP4 / Matroska raw blocks with payload PCEs ----

    [Test]
    public void Mp4_APayloadProgramOfTheSameCount_RemapsTheOutput()
    {
        // ASC: configuration 3 (centre, pair). From block 4 on, a PCE puts the pair at the front and the SCE at the back centre: the SCE now
        // takes the third WAVE place through the program, as the centre did through the configuration, so once the boundary's overlap has
        // rebuilt the output is what it was.
        (float[] remapped, AacStatistics statistics) = DecodeRaw(f => Block(b => { Sce(b, 0, f); Cpe(b, 0, f); }, f >= 4 ? Pce([(true, 0)], back: [(false, 0)]) : null));
        (float[] plain, _) = DecodeRaw(f => Block(b => { Sce(b, 0, f); Cpe(b, 0, f); }));
        int from = 5 * AacDecoder.FrameLength * 3;
        Assert.Multiple(() =>
        {
            Assert.That(statistics.PceTrialLayoutUpdates, Is.EqualTo(1));
            Assert.That(remapped.AsSpan(from).ToArray(), Is.EqualTo(plain.AsSpan(from).ToArray()));
            Assert.That(remapped.AsSpan(0, 4 * AacDecoder.FrameLength * 3).ToArray(), Is.EqualTo(plain.AsSpan(0, 4 * AacDecoder.FrameLength * 3).ToArray()));
        });
    }

    [Test]
    public void Mp4_APayloadProgramOfAnotherCount_IsNotFollowed()
    {
        (float[] withPce, AacStatistics statistics) = DecodeRaw(f => Block(b => { Sce(b, 0, f); Cpe(b, 0, f); }, f >= 4 ? Pce([(true, 0)]) : null));
        (float[] plain, _) = DecodeRaw(f => Block(b => { Sce(b, 0, f); Cpe(b, 0, f); }));
        Assert.Multiple(() =>
        {
            Assert.That(statistics.PceIgnored, Is.EqualTo(4));
            Assert.That(statistics.PceLayoutChanges, Is.Zero);
            Assert.That(withPce, Is.EqualTo(plain));
        });
    }

    // Eight raw blocks through the Matroska entry point with an ASC of configuration 3 (AAC LC, 44.1 kHz), all of them read.
    private static (float[] Samples, AacStatistics Statistics) DecodeRaw(Func<int, byte[]> block)
    {
        byte[][] blocks = [.. Enumerable.Range(0, 8).Select(block)];
        using MemoryStream data = new([.. blocks.SelectMany(b => b)]);
        long[] offsets = new long[blocks.Length];
        for (int i = 1; i < blocks.Length; i++) offsets[i] = offsets[i - 1] + blocks[i - 1].Length;
        byte[] asc = AacTestData.Pack([(2, 5), (SyntheticStream.SamplingIndex, 4), (3, 4), (0, 3)]);
        using Mp4AacDecoder decoder = Mp4AacDecoder.Open(data, asc, offsets, [.. blocks.Select(b => b.Length)], 0, 0, 44100);
        float[] samples = new float[blocks.Length * AacDecoder.FrameLength * 3];
        int frames = decoder.Read(samples, blocks.Length * AacDecoder.FrameLength);
        Assert.That(frames, Is.EqualTo(blocks.Length * AacDecoder.FrameLength));
        return (samples, decoder.Statistics);
    }

    // ---- helpers ----

    private static byte[] Join(int count, Func<int, byte[]> frame) => [.. Enumerable.Range(0, count).SelectMany(frame)];

    private static void Decode(AacDecoder decoder, byte[] frame)
    {
        AdtsFrameReader reader = new();
        frame.CopyTo(reader.GetWriteBuffer());
        reader.Advance(frame.Length);
        reader.Complete();
        Assert.That(reader.TryRead(out AdtsHeader header, out ReadOnlySpan<byte> payload), Is.True);
        decoder.Decode(header, payload);
    }

    private static (float[][] Channels, AacDecoder Decoder) DecodeAdtsChannels(byte[] stream, bool lookAhead = false)
    {
        AacDecoder decoder = new();
        if (lookAhead) decoder.AdoptProgramAhead(stream);
        List<float>[] channels = [];
        foreach (byte[] frame in HeStreams.Split(stream))
        {
            Decode(decoder, frame);
            if (channels.Length != decoder.OutputChannels) channels = [.. Enumerable.Range(0, decoder.OutputChannels).Select(_ => new List<float>())];
            for (int c = 0; c < channels.Length; c++) channels[c].AddRange(decoder.GetChannel(c).ToArray());
        }
        return ([.. channels.Select(c => c.ToArray())], decoder);
    }

    private static float[][] Deinterleave(float[] interleaved, int frames, int channels)
    {
        float[][] result = [.. Enumerable.Range(0, channels).Select(_ => new float[frames])];
        for (int n = 0; n < frames; n++)
        {
            for (int c = 0; c < channels; c++) result[c][n] = interleaved[n * channels + c];
        }
        return result;
    }

    // The fixture tone (a multiple of 300 Hz at 48 kHz) that dominates a channel, measured past the encoder delay.
    private static int Tone(float[] samples)
    {
        const int start = 4096, length = 8192;
        int best = 0;
        double bestPower = 0;
        for (int tone = 300; tone <= 2400; tone += 300)
        {
            double re = 0, im = 0;
            for (int n = 0; n < length && start + n < samples.Length; n++)
            {
                double phase = 2 * Math.PI * tone * n / 48000.0;
                re += samples[start + n] * Math.Cos(phase);
                im += samples[start + n] * Math.Sin(phase);
            }
            double power = re * re + im * im;
            if (power > bestPower)
            {
                bestPower = power;
                best = tone;
            }
        }
        return best;
    }

    private static short[] ReadReference(string name)
    {
        using System.IO.Compression.GZipStream gzip = new(File.OpenRead(FixturePath(name + ".pcm.gz")), System.IO.Compression.CompressionMode.Decompress);
        using MemoryStream bytes = new();
        gzip.CopyTo(bytes);
        byte[] raw = bytes.ToArray();
        short[] samples = new short[raw.Length / 2];
        Buffer.BlockCopy(raw, 0, samples, 0, raw.Length);
        return samples;
    }
}
