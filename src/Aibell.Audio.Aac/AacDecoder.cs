namespace Aibell.Audio.Aac;

/// <summary>
/// AAC-LC decoder for raw_data_block() payloads (ISO/IEC 14496-3 subpart 4). Single-threaded; all buffers are allocated once, so
/// decoding a frame allocates nothing in the steady state. A frame that fails to decode throws <see cref="AacException"/>; the decoder stays usable
/// and the caller decides whether to <see cref="Conceal"/> the gap with silence.
/// </summary>
public sealed class AacDecoder
{
    public const int FrameLength = 1024;
    private const int MaxChannels = 8;
    private const int MaxCouplings = 4;
    private const int NoiseOffset = 90;
    private const int ScaleFactorOffset = 100;

    private static readonly float[] ScaleFactorGain = BuildGains();
    private static readonly float[] Pow43 = BuildPow43();
    private static readonly int[] TnsMaxBandsLong = [31, 31, 34, 40, 42, 51, 46, 46, 42, 42, 42, 39];
    private static readonly int[] TnsMaxBandsShort = [9, 9, 10, 14, 14, 14, 14, 14, 14, 14, 14, 14];
    private static readonly string[][] Layouts =
    [
        [], ["C"], ["L", "R"], ["C", "L", "R"], ["C", "L", "R", "S"], ["C", "L", "R", "Ls", "Rs"], ["C", "L", "R", "Ls", "Rs", "LFE"],
        ["C", "L", "R", "SL", "SR", "Ls", "Rs", "LFE"]
    ];

    private readonly Imdct longTransform = new(1024);
    private readonly Imdct shortTransform = new(128);
    private readonly Filterbank[] filterbanks = new Filterbank[MaxChannels];
    // AAC LTP: per output channel, the last two blocks of output (x_rec(i) for i < 0, 4.6.7.3), created at the first LTP block; and scratch.
    private readonly float[]?[] ltpHistory = new float[MaxChannels][];
    private readonly float[] ltpTime = new float[2 * FrameLength];
    private readonly float[] ltpSpectrum = new float[FrameLength];

    // Table 4.152.
    private static readonly float[] LtpCoefficients = [0.570829f, 0.696616f, 0.813004f, 0.911304f, 0.984900f, 1.067894f, 1.194601f, 1.369533f];
    private readonly float[][] output = new float[MaxChannels][];
    // Two more streams than outputs: an element the active program does not list is parsed into them and never heard.
    private readonly ChannelStream[] chans = new ChannelStream[MaxChannels + 2];
    private readonly bool[] filled = new bool[MaxChannels];
    private readonly CouplingElement[] couplings = new CouplingElement[MaxCouplings];
    // AAC Main prediction state per output channel, created at the first Main block.
    private readonly MainPredictor?[] predictors = new MainPredictor?[MaxChannels];
    private readonly int[] sceChannel = new int[16];
    private readonly int[] cpeChannel = new int[16];
    private int couplingCount;

    /// <summary>
    /// -1 (the default) applies the coupling gain as cc_scale^-gain, as FFmpeg does; +1 would apply it as the ISO/IEC 14496-3 and 13818-7 texts
    /// literally write it, cc_scale^gain. FFmpeg's decoder was corrected to this direction "to attain conformance" with the MPEG conformance
    /// streams (its 2008 commit), so the written text is taken to be the one that is wrong; see docs/modernization/aac-he.md.
    /// </summary>
    internal int CouplingExponentSign { get; set; } = -1;
    private readonly bool[] msUsed = new bool[8 * ChannelStream.BandStride];
    private readonly uint[] noiseSeedAtBand = new uint[8 * ChannelStream.BandStride];
    private readonly float[] noiseScratch = new float[FrameLength];
    private readonly int[] pair = new int[4];
    private readonly CrcRange[] crcRanges = new CrcRange[64];
    private int crcRangeCount;
    private bool crcUnknown;
    private const uint InitialNoiseSeed = 0x2545f491;
    private uint noiseSeed = InitialNoiseSeed;
    private uint blockNoiseSeed;
    private bool formatCommitted;
    private int samplingIndex = -1;
    private int channelConfiguration = -1;
    private int objectType = 2;
    private int decodedChannels;
    private string[] roles = [];

    // The program in force (a PCE of the ASC or of the payload, ISO/IEC 14496-3 4.5.1.2): elements reach output slots by type and instance tag. Null
    // with channel configuration 1-7 and before any PCE of configuration 0: elements then take the slots in the order they come.
    private ProgramLayout? layout;
    private ProgramLayout? configLayout;
    private ProgramLayout? blockLayout;
    private int blockLayoutVersion;
    private bool blockReconfigurePending;
    private bool channelElementSeen;
    private bool pceTrialDone;
    private int previousChannels;
    private ProgramLayout? lastProgram;

    // SBR plumbing (docs/he-aac-sbr-plan.md §3.2, §4.3). Fills are staged during the element loop and committed only after the core of their
    // block has decoded (P3); the owner is the last channel element of the current raw_data_block (Review G10, P60).
    private const int MaxStagedFills = 16;
    private readonly StagedFill[] staged = new StagedFill[MaxStagedFills];
    private int stagedCount;
    private OwnerKind lastOwner;
    private int lastOwnerSlot;
    private int blockSingles;
    private int blockOthers;
    private readonly ElementSpan[] elementSpans = new ElementSpan[64];
    private int elementSpanCount;
    private AudioSpecificConfig? config;
    private AacOutputFormat? fixedFormat;
    private ActivationPolicy policy = ActivationPolicy.PerFrameTrial;
    private SbrProcessor? sbr;
    private bool sbrActive;
    private bool independentDeferred;
    private bool firstCommitDone;
    private bool reconfigurePending;
    private bool headerFlagSeen;

    public AacDecoder()
    {
        for (int i = 0; i < MaxChannels; i++)
        {
            filterbanks[i] = new Filterbank(longTransform, shortTransform);
            output[i] = new float[FrameLength];
            chans[i] = new ChannelStream();
        }
        chans[MaxChannels] = new ChannelStream();
        chans[MaxChannels + 1] = new ChannelStream();
        for (int i = 0; i < MaxCouplings; i++) couplings[i] = new CouplingElement();
    }

    /// <summary>True once an SBR extension (HE-AAC) has been seen: the core decodes at half the real sampling rate and sounds dull.</summary>
    public bool SbrSignaled { get; private set; }

    /// <summary>
    /// What a frame that signals SBR (HE-AAC) does: <see cref="SbrHandling.Decode"/> (the default) runs the SBR stage,
    /// <see cref="SbrHandling.CoreOnly"/> decodes the AAC core alone, <see cref="SbrHandling.Reject"/> throws <see cref="AacUnsupportedException"/>.
    /// </summary>
    public SbrHandling SbrHandling { get; set; } = SbrHandling.Decode;

    /// <summary>The committed output format: the core's own unless SBR is active.</summary>
    public AacOutputFormat Format => sbrActive ? sbr!.Format : AacOutputFormat.Core(SampleRate, decodedChannels);

    /// <summary>True once SBR shapes the output.</summary>
    public bool SbrActive => sbrActive;

    /// <summary>Output samples per channel of the last block: 1024, or 2048 with dual-rate SBR.</summary>
    public int OutputFrameLength => sbrActive ? sbr!.Format.OutputFrameLength : FrameLength;

    /// <summary>Output channels of the last block (a mono core with SBR outputs two unless PS is explicitly off, D15).</summary>
    public int OutputChannels => sbrActive ? sbr!.Format.OutputChannels : decodedChannels;

    /// <summary>The output rate: the core rate, or twice it with dual-rate SBR.</summary>
    public int OutputSampleRate => sbrActive ? sbr!.Format.OutputRate : SampleRate;

    /// <summary>
    /// A number that changes whenever the published <see cref="Format"/> changes (SBR activation, a new core rate or channel count, a
    /// reconfiguration), at a block boundary, for players (P2). 0 before the first block.
    /// </summary>
    public int FormatVersion { get; private set; }

    private AacOutputFormat publishedFormat;

    private void PublishFormat()
    {
        AacOutputFormat format = Format;
        if (format == publishedFormat) return;
        publishedFormat = format;
        FormatVersion++;
    }

    /// <summary>How implicit SBR may switch on: at the first committed block only (raw/ASC, Errata D4) or at any block (ADTS/TS, P1).</summary>
    internal ActivationPolicy ActivationPolicy
    {
        get => policy;
        set => policy = value;
    }

    /// <summary>True when the last decoded block carried an SBR fill eligible to switch SBR on (for the MP4 probe, P9).</summary>
    internal bool LastBlockHadEligibleFill { get; private set; }

    /// <summary>The elements of the last decoded raw_data_block with their bit extents, the END element last (for test injectors).</summary>
    internal ReadOnlySpan<ElementSpan> ElementEnds => elementSpans.AsSpan(0, elementSpanCount);

    /// <summary>Counts of the coding tools met so far; used by tests and diagnostics, never by decoding.</summary>
    public AacStatistics Statistics { get; } = new();

    /// <summary>
    /// The actual core rate: the rate of the sampling index, or the literal rate of the configuration when its index only names the tables that serve
    /// it (Table 4.82).
    /// </summary>
    public int SampleRate => samplingIndex < 0 ? 0 : config is { } c && c.SamplingIndex == samplingIndex ? c.SampleRate : SamplingRates.FromIndex(samplingIndex);

    /// <summary>Number of channels in the stream configuration (before any downmix).</summary>
    public int Channels => decodedChannels;

    /// <summary>
    /// The bit ranges of the last decoded raw data block that an ADTS <c>crc_check</c> protects (ISO/IEC 13818-7, subclause 8.1.1.1), or null
    /// when the block held something whose extent was not parsed (a coupling channel element, a decoding error).
    /// </summary>
    internal ReadOnlySpan<CrcRange> ProtectedRanges => crcUnknown ? default : crcRanges.AsSpan(0, crcRangeCount);

    internal bool CrcRangesKnown => !crcUnknown;

    /// <summary>The quantized spectrum of the first channel stream of the last element, for tests.</summary>
    internal ReadOnlySpan<int> FirstQuantized => chans[0].Quantized;

    /// <summary>True once a block has decoded: from then on a failed block is concealed at the committed format (P4); before, it publishes nothing (P6).</summary>
    public bool FormatCommitted => formatCommitted;

    /// <summary>The decoded samples of an output channel after <see cref="Decode"/>: <see cref="OutputFrameLength"/> floats in ±1.</summary>
    public ReadOnlySpan<float> GetChannel(int channel) => sbrActive ? sbr!.Output(channel) : output[channel];

    /// <summary>
    /// Configures the decoder from an MP4/raw AudioSpecificConfig: implicit SBR may then switch on only at the first committed block (Errata D4),
    /// and explicit SBR is committed with the first block.
    /// </summary>
    internal void Configure(AudioSpecificConfig configuration)
    {
        config = configuration;
        policy = ActivationPolicy.FirstFrameLock;
        fixedFormat = configuration.Sbr is null ? null : AacOutputFormat.Resolve(configuration.SampleRate, configuration, false, configuration.Channels, configuration.SingleSce);
        configLayout = configuration.Program;
        if (samplingIndex >= 0 && channelConfiguration == 0 && configuration.ChannelConfiguration == 0) SetLayout(configLayout);
    }

    /// <summary>Fixes the output format (for example from the MP4 packet-zero probe, P9); it overrides any implicit activation.</summary>
    internal void ConfigureOutput(AacOutputFormat format)
    {
        policy = ActivationPolicy.FirstFrameLock;
        fixedFormat = format;
    }

    /// <summary>Decodes an ADTS payload. Returns the number of samples per channel (always 1024).</summary>
    public int Decode(in AdtsHeader header, ReadOnlySpan<byte> payload)
    {
        if (header.RawBlocks != 1) throw new AacException("Use DecodeBlock for ADTS frames with several raw data blocks.");
        return Decode(header.ObjectType, header.SamplingIndex, header.ChannelConfiguration, payload);
    }

    /// <summary>
    /// Decodes raw data block number <paramref name="blockIndex"/> of an ADTS frame, which may hold up to four. Call it for each block in order, starting
    /// with <paramref name="offset"/> = <see cref="AdtsHeader.HeaderLength"/>; it moves <paramref name="offset"/> to the start of the next block (past the
    /// block's CRC when the frame is protected). <paramref name="crcValid"/> is the block's CRC verdict, or null when there was nothing to check.
    /// </summary>
    public int DecodeBlock(ReadOnlySpan<byte> frame, in AdtsHeader header, int blockIndex, ref int offset, out bool? crcValid)
    {
        crcValid = null;
        if ((uint)blockIndex >= (uint)header.RawBlocks) throw new ArgumentOutOfRangeException(nameof(blockIndex));
        if (frame.Length < header.FrameLength || offset < header.HeaderLength || offset >= header.FrameLength) throw new AacException("The ADTS frame holds fewer raw data blocks than it announces.");
        ReadOnlySpan<byte> payload = frame[offset..header.FrameLength];
        DecodeUncommitted(header.ObjectType, header.SamplingIndex, header.ChannelConfiguration, payload);
        int used = LastBlockBytes;
        if (header.HasCrc && CrcRangesKnown)
        {
            if (header.RawBlocks == 1)
            {
                ushort stored = (ushort)(frame[7] << 8 | frame[8]);
                crcValid = AdtsCrc.Compute(frame[..header.FrameLength], header.HeaderLength, ProtectedRanges) == stored;
            }
            else if (offset + used + 2 <= header.FrameLength)
            {
                ushort stored = (ushort)(frame[offset + used] << 8 | frame[offset + used + 1]);
                crcValid = AdtsCrc.ComputeBlock(frame[offset..header.FrameLength], ProtectedRanges) == stored;
            }
        }
        if (header.HasCrc && header.RawBlocks > 1) used += 2;
        offset += used;
        if (blockIndex + 1 < header.RawBlocks && offset >= header.FrameLength)
        {
            DiscardFailedBlock();
            throw new AacException("The ADTS frame holds fewer raw data blocks than it announces.");
        }
        // P17: the CRC verdict is known before the commit, so a mismatch the player trusts commits nothing (no SBR state, no format) and the
        // player conceals the AU at the committed format (P4) or, before any format, publishes nothing (P6).
        if (crcValid == false)
        {
            Statistics.AdtsCrcMismatches++;
            if (HonourCrcMismatch)
            {
                Statistics.AdtsCrcSilencedBlocks++;
                DiscardFailedBlock();
                throw new AacCrcException("The frame failed its CRC.");
            }
        }
        else if (header.HasCrc && crcValid is null) Statistics.AdtsCrcUnverifiable++;
        CommitBlock(payload);
        return OutputFrameLength;
    }

    /// <summary>
    /// Whether <see cref="DecodeBlock"/> rejects a block whose ADTS CRC verifiably mismatches (throwing <see cref="AacCrcException"/>). Players
    /// set it once some block of the stream has passed its CRC, so a stream whose CRCs we would misread is never silenced (P17).
    /// </summary>
    public bool HonourCrcMismatch { get; set; }

    /// <summary>Decodes one raw_data_block() with the given stream parameters.</summary>
    public int Decode(int audioObjectType, int sfIndex, int channelConfig, ReadOnlySpan<byte> payload)
    {
        DecodeUncommitted(audioObjectType, sfIndex, channelConfig, payload);
        CommitBlock(payload);
        return OutputFrameLength;
    }

    // The core of a block, up to (not including) the commit: elements parsed, channels reconstructed, fills staged.
    private void DecodeUncommitted(int audioObjectType, int sfIndex, int channelConfig, ReadOnlySpan<byte> payload)
    {
        if (audioObjectType is not (1 or 2 or 4)) throw new AacUnsupportedException("Only AAC Main, LC and LTP streams are supported.");
        if (sfIndex is < 0 or > 12) throw new AacUnsupportedException("This sampling rate is not supported.");
        if (channelConfig is < 0 or > 7) throw new AacUnsupportedException("This channel configuration is not supported.");
        if (sfIndex != samplingIndex || channelConfig != channelConfiguration)
        {
            // P8: the SBR side of a reconfiguration is applied at the next committing block; the new epoch starts cold, like a fresh decoder.
            if (samplingIndex >= 0)
            {
                reconfigurePending = true;
                noiseSeed = InitialNoiseSeed;
            }
            samplingIndex = sfIndex;
            channelConfiguration = channelConfig;
            foreach (Filterbank bank in filterbanks) bank.Reset();
            // A new header configuration drops a program adopted from the payload: configuration 0 starts again from the ASC's PCE, if any.
            SetLayout(channelConfig == 0 ? configLayout : null);
            ResetPredictors();
            ResetLongTermPrediction();
        }
        objectType = audioObjectType;
        roles = layout?.Roles ?? Layouts[channelConfig];
        previousChannels = decodedChannels;
        decodedChannels = 0;
        Array.Clear(filled);
        channelElementSeen = pceTrialDone = false;
        blockLayout = layout;
        blockLayoutVersion = LayoutVersion;
        blockReconfigurePending = reconfigurePending;
        stagedCount = 0;
        lastOwner = OwnerKind.None;
        blockSingles = blockOthers = 0;
        elementSpanCount = 0;
        LastBlockHadEligibleFill = false;
        crcRangeCount = 0;
        crcUnknown = true; // known only once the block has been parsed to its end
        couplingCount = 0;
        Array.Fill(sceChannel, -1);
        Array.Fill(cpeChannel, -1);
        blockNoiseSeed = noiseSeed;
        try
        {
            DecodeElements(payload, channelConfig);
        }
        catch (Exception) when (DiscardFailedBlock())
        {
            throw; // never reached: the filter only rolls back what a failed block touched
        }
    }

    private void CommitBlock(ReadOnlySpan<byte> payload)
    {
        CommitSbr(payload);
        formatCommitted = true;
        PublishFormat();
    }

    // A failed block leaves the decoder as if it had never been read (P3/P4): its fills are discarded, the noise generator is rewound, and
    // before the first good block it counts as a pre-commit failure (P6).
    private bool DiscardFailedBlock()
    {
        Statistics.SbrFailedBlockFills += stagedCount;
        stagedCount = 0;
        // The failed AU's SBR data is lost: the next frame cannot predict across it (P28).
        if (sbr is not null) Statistics.SbrHistoryClears += sbr.InvalidateHistory();
        noiseSeed = blockNoiseSeed;
        // A program adopted by this block is not kept (P3).
        if (LayoutVersion != blockLayoutVersion)
        {
            layout = blockLayout;
            roles = layout?.Roles ?? Layouts[channelConfiguration];
            LayoutVersion = blockLayoutVersion;
            reconfigurePending = blockReconfigurePending;
        }
        if (!formatCommitted) Statistics.PrecommitFailedBlocks++;
        return false;
    }

    private void DecodeElements(ReadOnlySpan<byte> payload, int channelConfig)
    {
        BitReader reader = new(payload);
        bool done = false;
        while (!done && reader.BitsLeft >= 3)
        {
            int idStart = reader.BitPosition;
            uint id = reader.ReadBits(3);
            int elementStart = reader.BitPosition;
            switch (id)
            {
                case 0: // SCE
                case 3: // LFE
                    int singleTag = (int)reader.ReadBits(4);
                    int singleSlot = SlotFor((int)id, singleTag, 1);
                    if (id == 0 && singleSlot < MaxChannels) sceChannel[singleTag] = singleSlot;
                    DecodeSingle(ref reader, singleSlot);
                    AddCrcRange(elementStart, reader.BitPosition - elementStart, 192);
                    SetOwner(singleSlot >= MaxChannels ? OwnerKind.None : id == 0 ? OwnerKind.Single : OwnerKind.Lfe, singleSlot);
                    break;
                case 1:
                    int pairTag = (int)reader.ReadBits(4);
                    int pairSlot = SlotFor(1, pairTag, 2);
                    if (pairSlot < MaxChannels) cpeChannel[pairTag] = pairSlot;
                    DecodePair(ref reader, pairSlot);
                    AddCrcRange(elementStart, reader.BitPosition - elementStart, 192);
                    AddCrcRange(secondStreamStart, reader.BitPosition - secondStreamStart, 128);
                    SetOwner(pairSlot >= MaxChannels ? OwnerKind.None : OwnerKind.Pair, pairSlot);
                    break;
                case 2:
                    DecodeCoupling(ref reader);
                    AddCrcRange(elementStart, reader.BitPosition - elementStart, 192);
                    SetOwner(couplings[couplingCount - 1].Independent ? OwnerKind.IndependentCoupling : OwnerKind.DependentCoupling, MaxChannels + couplingCount - 1);
                    break;
                case 4:
                    SkipDataStream(ref reader);
                    AddCrcRange(elementStart, reader.BitPosition - elementStart, reader.BitPosition - elementStart);
                    break;
                case 5:
                    ReadProgramConfig(ref reader);
                    AddCrcRange(elementStart, reader.BitPosition - elementStart, reader.BitPosition - elementStart);
                    break;
                case 6:
                    ReadFill(ref reader);
                    break;
                default: // END
                    done = true;
                    break;
            }
            RecordElement((int)id, idStart, reader.BitPosition);
        }
        crcUnknown = crcRangeCount > crcRanges.Length;
        reader.ByteAlign();
        LastBlockBytes = Math.Min(reader.BitPosition / 8, payload.Length);
        if (layout is not null)
        {
            // A listed element missing from the block leaves its slots silent.
            FinishChannels();
            decodedChannels = layout.Channels;
            for (int c = 0; c < decodedChannels; c++)
            {
                if (!filled[c]) Array.Clear(output[c]);
            }
            return;
        }
        // The guard runs before FinishChannels, so a rejected block does not advance the core overlap either (plan §3.2).
        if (channelConfig != 0 && decodedChannels > roles.Length) throw new AacException("The frame has more channels than its configuration.");
        FinishChannels();
        for (int c = decodedChannels; c < Math.Max(decodedChannels, roles.Length); c++) Array.Clear(output[c]);
        if (decodedChannels == 0 && roles.Length > 0) decodedChannels = roles.Length;
    }

    // The first output slot of a channel element: the next free one without a program, the listed one with a program, or (when the program does not
    // list the element) a parse-only stream past the outputs.
    private int SlotFor(int id, int tag, int width)
    {
        channelElementSeen = true;
        if (layout is null) return decodedChannels;
        int slot = layout.Slot(id, tag);
        if (slot < 0)
        {
            Statistics.PceUnlistedElements++;
            return MaxChannels;
        }
        for (int c = slot; c < slot + width; c++)
        {
            if (filled[c]) throw new AacException("A channel element appears twice in one block.");
        }
        return slot;
    }

    /// <summary>
    /// A program_config_element() in the payload. The first one of a block that comes before every channel element (13818-7 §8.5.2.2: PCEs come
    /// first) is a trial layout update (Errata D18): it is adopted when its layout can be set up, even when the header or the ASC gives a configuration,
    /// which ISO/IEC 14496-3 4.5.1.2 only requires for ADTS channel configuration 0. Later ones are only parsed.
    /// </summary>
    private void ReadProgramConfig(ref BitReader reader)
    {
        ProgramLayout program = ProgramLayout.Read(ref reader, layout ?? lastProgram);
        lastProgram = program;
        Statistics.PceElements++;
        if (channelElementSeen || pceTrialDone)
        {
            Statistics.PceIgnored++;
            return;
        }
        pceTrialDone = true;
        if (program.Problem is not null)
        {
            Statistics.PceRejected++;
            return;
        }
        ProgramLayout? current = layout ?? ProgramLayout.Standard(channelConfiguration) ?? (formatCommitted ? ProgramLayout.StandardForCount(previousChannels) : null);
        if (program.SameSpeakers(current))
        {
            // The same speakers (D16: the output is unchanged). Under a program the new one only says which element feeds which slot; under a
            // channel configuration, or the element order, the elements keep coming in order.
            if (layout is not null && !program.SameMapping(layout)) SetLayout(program);
            return;
        }
        // A configuration from the ASC fixes the output channel count (MP4, Matroska): a program of another count cannot be followed there.
        if (config is not null && program.Channels != (configLayout?.Channels ?? config.Channels))
        {
            Statistics.PceIgnored++;
            return;
        }
        if (channelConfiguration != 0 || config is not null) Statistics.PceTrialLayoutUpdates++;
        bool change = current is not null || formatCommitted;
        SetLayout(program);
        roles = program.Roles;
        Statistics.PceLayoutChanges++;
        if (!change) return;
        // P26 with Q9: a new layout is a configuration boundary. The core starts cold like a new stream (P8), and SBR (with PS) is dropped and its
        // detection reopened at the commit, unless the configuration fixes the output format; then only its memory goes, as the slots now carry other
        // channels.
        foreach (Filterbank bank in filterbanks) bank.Reset();
        // The slots now carry other channels: AAC Main predictors and the AAC LTP history start again too.
        ResetPredictors();
        ResetLongTermPrediction();
        noiseSeed = InitialNoiseSeed;
        if (fixedFormat is null) reconfigurePending = true;
        else sbr?.ResetMemory();
    }

    private void SetLayout(ProgramLayout? program)
    {
        if (program == layout) return;
        layout = program;
        LayoutVersion++;
    }

    private void RecordElement(int id, int start, int end)
    {
        if (elementSpanCount < elementSpans.Length) elementSpans[elementSpanCount++] = new ElementSpan(id, start, end);
    }

    private void SetOwner(OwnerKind kind, int slot)
    {
        lastOwner = kind;
        lastOwnerSlot = slot;
        if (kind == OwnerKind.Single) blockSingles++;
        else blockOthers++;
    }

    /// <summary>
    /// The commit step (plan §4.3): after the core of a block has decoded, decide activation and run the SBR stage. A block that threw never gets
    /// here, so it advances no SBR state and publishes no format (P3).
    /// </summary>
    private void CommitSbr(ReadOnlySpan<byte> payload)
    {
        LastBlockHadEligibleFill = stagedCount > 0;
        if (SbrHandling != SbrHandling.Decode) return;
        if (reconfigurePending)
        {
            reconfigurePending = false;
            if (firstCommitDone && fixedFormat is null)
            {
                Statistics.Reconfigurations++;
                sbrActive = false;
                sbr = null;
                firstCommitDone = false;
                headerFlagSeen = false;
            }
        }
        int coreChannels = Math.Max(decodedChannels, roles.Length);
        if (!sbrActive)
        {
            if (fixedFormat is { } format)
            {
                if (format.SbrActive) Activate(format, coreChannels);
                else if (stagedCount > 0) Statistics.Ignore(config?.Sbr == false ? SbrIgnoreReason.SbrAbsent : SbrIgnoreReason.LateImplicit, stagedCount);
            }
            else if (stagedCount > 0 && (policy == ActivationPolicy.PerFrameTrial || !firstCommitDone))
            {
                bool single = layout is not null ? layout.SingleSce : roles.Length > 0 ? channelConfiguration == 1 : blockSingles == 1 && blockOthers == 0;
                Activate(AacOutputFormat.Resolve(SampleRate, config, true, coreChannels, single), coreChannels);
            }
            else if (stagedCount > 0)
            {
                Statistics.Ignore(SbrIgnoreReason.LateImplicit, stagedCount);
            }
        }
        firstCommitDone = true;
        if (!sbrActive)
        {
            // SBR went with a reconfiguration in this block: the coupling channels it was to carry are mixed at the core rate after all.
            if (independentDeferred)
            {
                Span<(int Channel, int List)> targets = stackalloc (int, int)[CouplingElement.MaxTargets * 2];
                for (int channel = 0; channel < decodedChannels; channel++)
                {
                    if (filled[channel]) MixIndependent(channel, targets);
                }
            }
            return;
        }
        if (sbr!.CoreChannels != coreChannels) throw new AacException("The SBR channel count changed without a reconfiguration.");
        for (int i = 0; i < stagedCount && !headerFlagSeen; i++) headerFlagSeen = PeekHeaderFlag(payload, staged[i]);
        sbr.BeginFrame();
        for (int i = 0; i < stagedCount; i++) ReadSbrPayload(payload, staged[i]);
        Statistics.SbrHistoryClears += sbr.EndFrame();
        RecordSbr(sbr.Process(output));
        sbr.BeginCouplings();
        if (independentDeferred) MixIndependentThroughSbr();
        sbr.EndCouplings();
        if (!headerFlagSeen) Statistics.SbrFramesBeforeFirstHeader++;
    }

    private void RecordSbr(in SbrHfReport report)
    {
        Statistics.SbrFrames++;
        if (sbr!.Downsampled) Statistics.SbrDownsampledFrames++;
        if (report.HfChannels == 0) Statistics.SbrUpsampleOnlyFrames++;
        Statistics.SbrHfChannelFrames += report.HfChannels;
        Statistics.SbrBorderMismatches += report.BorderMismatches;
        Statistics.SbrUncoveredHfFrames += report.UncoveredFrames;
        Statistics.SbrUncoveredHfSlots += report.UncoveredSlots;
        Statistics.SbrNanGuardFlushes += report.NanFlushes;
        if (!report.PsRendered) return;
        Statistics.PsFrames++;
        if (report.PsAbsent) Statistics.PsAbsentFrames++;
        if (report.PsAbsentAfterGridChange) Statistics.PsOmittedAfterGridChange++;
        if (report.PsPhase) Statistics.PsIpdOpdFrames++;
        if (report.PsGrid34) Statistics.PsGrid34Frames++;
        if (report.PsRb) Statistics.PsRbFrames++;
    }

    private void Activate(AacOutputFormat format, int coreChannels)
    {
        sbr = new SbrProcessor(format, coreChannels);
        sbrActive = true;
        Statistics.SbrActivations++;
    }

    /// <summary>The program layout in force, or null when the channel configuration (or, without one, the element order) gives the layout.</summary>
    internal ProgramLayout? Layout => layout;

    /// <summary>A number that changes whenever <see cref="Layout"/> changes, for outputs that reorder channels by it.</summary>
    internal int LayoutVersion { get; private set; }

    /// <summary>The live SBR state, for tests (null while SBR is inactive).</summary>
    internal SbrProcessor? SbrState => sbr;

    /// <summary>
    /// One committed SBR payload (Table 4.62, p517): the type-14 CRC as a diagnostic (Errata D6), bs_header_flag and sbr_header(), which
    /// resets and rebuilds the element's tables, rebuilds only the limiter, or leaves them (p700, Errata C3), then sbr_data(). The reader is
    /// bounded by the fill, so a truncated or random payload never escapes. The first accepted payload of an element wins (P20); a rejected
    /// one leaves the committed data untouched and the element's rows untrusted (P28, P31).
    /// </summary>
    private void ReadSbrPayload(ReadOnlySpan<byte> payload, in StagedFill fill)
    {
        // An independently switched coupling channel owns its fill with the single-channel syntax (Errata C2 Table 5, plan D9).
        if (fill.Owner is not (OwnerKind.Single or OwnerKind.Pair or OwnerKind.IndependentCoupling)) return;
        if (sbr!.Claim(fill.OwnerSlot, fill.Owner)) Statistics.SbrElementIdentityChanges++;
        SbrElement element = sbr.Element(fill.OwnerSlot);
        if (element.Accepted) return;
        BitReader reader = new(payload, fill.BitStart, fill.BitEnd, soft: true);
        if (fill.Type == 14)
        {
            int stored = (int)reader.ReadBits(10);
            if (!reader.Overrun && SbrCrc10.Compute(payload, fill.BitStart + 10, fill.BitEnd) != stored) Statistics.SbrCrcErrors++;
        }
        bool headerFlag = reader.ReadFlag();
        if (reader.Overrun)
        {
            Statistics.Invalid(SbrInvalidReason.Truncated);
            return;
        }
        if (headerFlag && !ReadSbrHeader(ref reader, element)) return;
        if (!element.HeaderSeen)
        {
            Statistics.Invalid(SbrInvalidReason.AwaitingHeader);
            return;
        }
        bool pair = fill.Owner == OwnerKind.Pair;
        SbrDataInfo info = default;
        // PS belongs to the one SCE of a mono core output as stereo (P25); its ps_data is staged behind this payload's success (P51).
        PsState? ps = fill.Owner == OwnerKind.Single && fill.OwnerSlot == 0 ? sbr.Ps : null;
        ps?.Begin();
        SbrInvalidReason reason = SbrDataReader.Read(ref reader, element.Tables, element.Header.AmpRes, pair, element.Work, ref info, ps);
        if (reason == SbrInvalidReason.None) reason = SbrDataReader.Decode(element.Work, element.Channels, pair ? 2 : 1, element.Tables, ref info);
        if (reason != SbrInvalidReason.None)
        {
            ps?.Discard(Statistics);
            Statistics.Invalid(reason);
            if (element.InvalidateRows()) Statistics.SbrHistoryClears++;
            return;
        }
        if (element.Committed && element.Coupling != info.Coupling) Statistics.SbrCouplingSwitchFrames++;
        element.Commit(pair ? 2 : 1, info.Coupling);
        ps?.Commit(Statistics);
        Statistics.SbrDataFrames++;
        Statistics.PsIgnoredPayloads += info.PsPayloads;
        if (info.IsoDeparture) Statistics.SbrIsoRangeDepartures++;
        if (element.Channels[0].AddHarmonicFlag || (pair && element.Channels[1].AddHarmonicFlag)) Statistics.SbrSinusoidFrames++;
        if (info.BitsLeft >= 8) Statistics.SbrLooseEnds++;
        if (info.Coupling) Statistics.SbrCoupledFrames++;
        else if (pair) Statistics.SbrUncoupledCpeFrames++;
        for (int c = 0; c < (pair ? 2 : 1); c++)
        {
            SbrChannel channel = element.Channels[c];
            Statistics.SbrGridClasses[(int)channel.Grid.FrameClass]++;
            if (channel.DfEnv[0] != 0 || channel.DfNoise[0] != 0) Statistics.SbrCrossFrameDeltas++;
        }
    }

    /// <summary>sbr_header() and its table update; false when the element cannot take data this frame (truncated or invalid header).</summary>
    private bool ReadSbrHeader(ref BitReader reader, SbrElement element)
    {
        SbrHeader header = SbrHeader.Read(ref reader);
        if (reader.Overrun)
        {
            // A header cut short is damaged data: the element falls back until the next usable header (D10).
            element.HeaderSeen = false;
            if (element.InvalidateRows()) Statistics.SbrHistoryClears++;
            Statistics.Invalid(SbrInvalidReason.Truncated);
            return false;
        }
        Statistics.SbrHeaders++;
        if (!element.HeaderSeen || header.ResetFieldsDiffer(element.Header))
        {
            // A first or restoring header is a reset whatever its fields (Review G8), as is a change of a reset field.
            element.Header = header;
            SbrInvalidReason failure = element.Staging.TryBuild(sbr!.GridRate, header);
            if (failure != SbrInvalidReason.None)
            {
                element.HeaderSeen = false;
                if (element.InvalidateRows()) Statistics.SbrHistoryClears++;
                Statistics.Invalid(failure);
                return false;
            }
            // P30: a reset keeps the index rows when the band counts stay; a count change leaves nothing to predict from.
            SbrFrequencyTables old = element.Tables;
            SbrFrequencyTables next = element.Staging;
            if ((old.NHigh != next.NHigh || old.NLow != next.NLow || old.NQ != next.NQ) && element.InvalidateRows()) Statistics.SbrHistoryClears++;
            element.Tables.CopyFrom(element.Staging);
            element.HeaderSeen = true;
            element.PendingReset = true;
            Statistics.SbrResets++;
            if (element.Tables.SixPatches) Statistics.SbrSixPatchHeaders++;
        }
        else
        {
            if (header.LimiterBands != element.Header.LimiterBands)
            {
                element.Tables.BuildLimiter(header.LimiterBands);
                Statistics.SbrLimiterRebuilds++;
            }
            element.Header = header;
        }
        return true;
    }

    /// <summary>Reads bs_header_flag, the first bit of sbr_extension_data after the CRC of type 14 (Table 4.62 p517).</summary>
    private static bool PeekHeaderFlag(ReadOnlySpan<byte> payload, in StagedFill fill)
    {
        BitReader reader = new(payload, fill.BitStart, fill.BitEnd, soft: true);
        if (fill.Type == 14) reader.Skip(10);
        return reader.ReadFlag() && !reader.Overrun;
    }

    /// <summary>
    /// ADTS look-ahead, before the first frame decodes: finds the first program_config_element() of channel configuration 0 in the frames already
    /// read (<paramref name="buffered"/>, from the start of the stream) and starts from its layout, as from an ASC's PCE. Without it, the blocks
    /// before the PCE place their elements in the order they come, and a PCE that says otherwise then restarts the decoder mid-stream (P26). Only
    /// a PCE that leads its block (after data stream and fill elements) is looked for; a frame of another configuration ends the search. True when
    /// a layout was taken.
    /// </summary>
    public bool AdoptProgramAhead(ReadOnlySpan<byte> buffered)
    {
        if (samplingIndex >= 0 || config is not null) return false;
        int at = 0;
        bool synced = false;
        while (at + AdtsHeader.MinimumHeaderLength <= buffered.Length)
        {
            ReadOnlySpan<byte> rest = buffered[at..];
            int tag = Id3.TagLength(rest);
            if (tag > 0)
            {
                at += tag;
                continue;
            }
            // Until two frames follow each other, a header is only a candidate: a stray sync word is skipped byte by byte.
            if (!AdtsHeader.TryParse(rest, out AdtsHeader header) || header.FrameLength > rest.Length)
            {
                if (synced) return false;
                at++;
                continue;
            }
            if (!synced && header.FrameLength + AdtsHeader.MinimumHeaderLength <= rest.Length && !AdtsHeader.TryParse(rest[header.FrameLength..], out _))
            {
                at++;
                continue;
            }
            synced = true;
            if (header.ChannelConfiguration != 0) return false;
            ProgramLayout? program = LeadingProgram(rest.Slice(header.HeaderLength, header.PayloadLength));
            at += header.FrameLength;
            if (program is null) continue;
            configLayout = program;
            Statistics.PceAdoptedAhead++;
            return true;
        }
        return false;
    }

    // The PCE at the head of a raw_data_block(), past any DSE and FIL; null when a channel element (or the end) comes first, or the PCE is not usable.
    private static ProgramLayout? LeadingProgram(ReadOnlySpan<byte> payload)
    {
        try
        {
            BitReader reader = new(payload);
            while (true)
            {
                switch (reader.ReadBits(3))
                {
                    case 4:
                        SkipDataStream(ref reader);
                        break;
                    case 5:
                        ProgramLayout program = ProgramLayout.Read(ref reader);
                        return program.Problem is null && program.Channels > 0 ? program : null;
                    case 6:
                        int count = (int)reader.ReadBits(4);
                        if (count == 15) count += (int)reader.ReadBits(8) - 1;
                        reader.Skip(count * 8);
                        break;
                    default:
                        return null;
                }
            }
        }
        catch (AacException)
        {
            return null;
        }
    }

    /// <summary>Forgets the overlap of every channel, as after a jump in the stream; the next frames fade in from silence.</summary>
    public void Reset()
    {
        foreach (Filterbank bank in filterbanks) bank.Reset();
        // AAC Main: the predictors start again from their initial state, as at the start of a stream; the encoder's reset groups resynchronise
        // them within one reset cycle (PrerollBlocks).
        ResetPredictors();
        // AAC LTP: the past output is gone; prediction restarts from silence, so the blocks after a seek predict from less than the encoder had.
        ResetLongTermPrediction();
        // D11/P7: a seek clears decoder memory and keeps the configuration and the committed format, PS included.
        if (sbr?.Ps is { Active: true }) Statistics.PsClearedBySeek++;
        sbr?.ResetMemory();
    }

    /// <summary>Zeroes the last frame's output without touching any decoder state (a block rejected after it decoded, plan §4.5).</summary>
    public void SilenceLastFrame()
    {
        if (sbrActive) sbr!.Silence();
        for (int c = 0; c < decodedChannels; c++) Array.Clear(output[c]);
    }

    /// <summary>Silences the output for a frame that could not be decoded, keeping the stream's timing.</summary>
    public void Conceal(int channels)
    {
        Statistics.ConcealedFrames++;
        if (sbr is not null) Statistics.SbrHistoryClears += sbr.InvalidateHistory();
        decodedChannels = Math.Clamp(channels, 1, MaxChannels);
        for (int c = 0; c < decodedChannels; c++)
        {
            Array.Clear(output[c]);
            filterbanks[c].Reset();
        }
        // The coupling channels' core filterbanks lose their tails like the channels' (their SBR paths drain below).
        foreach (CouplingElement cce in couplings) cce.Bank?.Reset();
        // The lost frame's reconstructed values are gone, so AAC Main predictors cannot follow the encoder's.
        ResetPredictors();
        ResetLongTermPrediction();
        // A fixed SBR format (explicit ASC or the MP4 probe) is committed even when the very first block is concealed.
        if (!sbrActive && SbrHandling == SbrHandling.Decode && fixedFormat is { SbrActive: true } format)
        {
            Activate(format, Math.Max(decodedChannels, roles.Length));
            firstCommitDone = true;
        }
        // With SBR active the concealed frame keeps the committed format: silence goes through the QMF banks, so their tails drain (P4).
        if (sbrActive)
        {
            if (decodedChannels < sbr!.CoreChannels)
            {
                for (int c = decodedChannels; c < sbr.CoreChannels; c++) Array.Clear(output[c]);
                decodedChannels = sbr.CoreChannels;
            }
            // No element has data in a concealed frame: every channel takes the fallback path (D11 b), so HF state freezes.
            sbr.BeginFrame();
            RecordSbr(sbr.Process(output));
            SbrHfReport couplingReport = default;
            sbr.DrainCouplings(ref couplingReport);
            Statistics.SbrNanGuardFlushes += couplingReport.NanFlushes;
        }
        if (samplingIndex >= 0) PublishFormat();
    }

    /// <summary>Mixes the last decoded frame to interleaved stereo (mono is duplicated, surround is folded down); returns frames written.</summary>
    public int MixToStereo(Span<float> interleaved)
    {
        int length = OutputFrameLength;
        if (interleaved.Length < 2 * length) throw new ArgumentException($"The buffer must hold {2 * length} samples.", nameof(interleaved));
        int count = OutputChannels;
        if (count == 1)
        {
            ReadOnlySpan<float> mono = GetChannel(0);
            for (int n = 0; n < length; n++) interleaved[2 * n] = interleaved[2 * n + 1] = mono[n];
            return length;
        }
        if (count == 2)
        {
            ReadOnlySpan<float> left = GetChannel(0), right = GetChannel(1);
            for (int n = 0; n < length; n++)
            {
                interleaved[2 * n] = left[n];
                interleaved[2 * n + 1] = right[n];
            }
            return length;
        }
        // ITU-R BS.775 style fold-down: centre and surrounds at -3 dB, LFE dropped, scaled so full-scale input cannot clip.
        // Without a channel configuration (a program config element instead) the channels are taken in the standard order for their count.
        string[] mixRoles = roles.Length > 0 ? roles : Layouts[Math.Min(count, Layouts.Length - 1)];
        float norm = 1f / (1f + 0.7071f + 0.7071f);
        Span<float> leftGain = stackalloc float[MaxChannels];
        Span<float> rightGain = stackalloc float[MaxChannels];
        for (int c = 0; c < count && c < MaxChannels; c++)
        {
            string role = c < mixRoles.Length ? mixRoles[c] : "";
            (leftGain[c], rightGain[c]) = role switch
            {
                "C" => (0.7071f, 0.7071f),
                "L" or "SL" or "Ls" => (1f, 0f),
                "R" or "SR" or "Rs" => (0f, 1f),
                "S" => (0.7071f, 0.7071f),
                _ => (0f, 0f)
            };
            if (role is "Ls" or "SL" or "Rs" or "SR") { leftGain[c] *= 0.7071f; rightGain[c] *= 0.7071f; }
        }
        for (int n = 0; n < length; n++)
        {
            float l = 0, r = 0;
            for (int c = 0; c < count && c < MaxChannels; c++)
            {
                float sample = GetChannel(c)[n];
                l += sample * leftGain[c];
                r += sample * rightGain[c];
            }
            interleaved[2 * n] = l * norm;
            interleaved[2 * n + 1] = r * norm;
        }
        return length;
    }

    /// <summary>
    /// Blocks to decode (and drop) before a seek target so the output there is right: one for the filterbank overlap, two with SBR (Errata L1). AAC
    /// Main predictors restart from zero after a seek and only converge as they adapt and as the encoder resets their groups (13818-7 13.3.3);
    /// after <see cref="MainPredictionPreroll"/> blocks the remaining error is small (measured 66-82 dB below the signal on FFmpeg encodes) and keeps
    /// fading. AAC LTP predicts from the output before the target, which a seek loses; after <see cref="LongTermPredictionPreroll"/> blocks its
    /// error is small too (measured 72 to 89 dB below the signal on streams that predict every block).
    /// </summary>
    public int PrerollBlocks => objectType switch
    {
        1 => MainPredictionPreroll,
        4 => LongTermPredictionPreroll,
        _ => sbrActive ? 2 : 1,
    };

    /// <summary>The seek pre-roll of an AAC Main stream, in blocks.</summary>
    public const int MainPredictionPreroll = 96;

    /// <summary>The seek pre-roll of an AAC LTP stream, in blocks.</summary>
    public const int LongTermPredictionPreroll = 32;

    /// <summary>Decodes AAC Main as if no band used prediction (the predictors still adapt): for tests that prove a stream needs prediction.</summary>
    internal bool IgnorePrediction { get; set; }

    /// <summary>Decodes AAC LTP as if no band used the prediction: for tests that prove a stream needs it.</summary>
    internal bool IgnoreLongTermPrediction { get; set; }

    /// <summary>Bytes the last decoded raw_data_block() occupied, including its closing alignment.</summary>
    public int LastBlockBytes { get; private set; }

    private void DecodeSingle(ref BitReader reader, int channel)
    {
        if (channel >= MaxChannels && layout is null) throw new AacException("Too many channels in one frame.");
        ChannelStream stream = chans[channel];
        stream.Info = stream.OwnInfo;
        ReadChannel(ref reader, stream, commonWindow: false);
        Dequantize(stream);
        GenerateNoise(stream, null, default);
        if (channel >= MaxChannels) return;
        Predict(stream, channel, right: false);
        PredictLongTerm(stream, channel, stream.Info.Ltp[0]);
        filled[channel] = true;
        decodedChannels = Math.Max(decodedChannels, channel + 1);
    }

    private int secondStreamStart;

    private void AddCrcRange(int start, int available, int required)
    {
        if (crcRangeCount < crcRanges.Length) crcRanges[crcRangeCount] = new CrcRange(start, available, required);
        crcRangeCount++;
    }

    private void DecodePair(ref BitReader reader, int channel)
    {
        if (channel + 2 > MaxChannels && layout is null) throw new AacException("Too many channels in one frame.");
        ChannelStream left = chans[channel], right = chans[channel + 1];
        bool common = reader.ReadFlag();
        int maskPresent = 0;
        Array.Clear(msUsed);
        if (common)
        {
            left.Info = left.OwnInfo;
            right.Info = left.OwnInfo;
            left.Info.Read(ref reader, SamplingRates.TableIndexOf(samplingIndex), objectType, commonWindow: true);
            maskPresent = (int)reader.ReadBits(2);
            if (maskPresent == 3) throw new AacException("The ms_mask_present value 3 is reserved.");
            if (maskPresent == 1)
            {
                for (int g = 0; g < left.Info.NumWindowGroups; g++)
                {
                    for (int sfb = 0; sfb < left.Info.MaxSfb; sfb++) msUsed[g * ChannelStream.BandStride + sfb] = reader.ReadFlag();
                }
            }
        }
        else
        {
            left.Info = left.OwnInfo;
            right.Info = right.OwnInfo;
        }
        ReadChannel(ref reader, left, common);
        secondStreamStart = reader.BitPosition;
        ReadChannel(ref reader, right, common);
        PairContext context = new(maskPresent, common);
        Reconstruct(left, right, context, channel);
        if (channel >= MaxChannels) return;
        filled[channel] = filled[channel + 1] = true;
        decodedChannels = Math.Max(decodedChannels, channel + 2);
    }

    private readonly record struct PairContext(int MaskPresent, bool Common);

    // The spectral tools of a pair in the order of ISO/IEC 14496-3 Figure 4.2: M/S, then prediction (AAC Main or LTP), then intensity stereo. The
    // left channel is predicted before intensity copies it, and the right channel's Main predictors are updated with its intensity bands as decoded
    // (13818-7 12.2.4). faad2 decodes this way bit for bit; FFmpeg's decoder (8.x, measured 2026-12-09) runs the right channel's predictors before
    // intensity, so they adapt to zero in those bands and its output departs from both where prediction and intensity stereo meet. With a common
    // window the right channel's LTP data is the second set of the shared ics_info (Table 4.6).
    private void Reconstruct(ChannelStream left, ChannelStream right, PairContext context, int channel)
    {
        Dequantize(left);
        Dequantize(right);
        GenerateNoise(left, null, context);
        GenerateNoise(right, left, context);
        if (context.Common && context.MaskPresent != 0) ApplyMidSide(left, right, left.Info, context.MaskPresent);
        Predict(left, channel, right: false);
        PredictLongTerm(left, channel, left.Info.Ltp[0]);
        PredictLongTerm(right, channel + 1, right.Info.Ltp[context.Common ? 1 : 0]);
        if (context.Common) ApplyIntensity(left, right, left.Info, context.MaskPresent);
        Predict(right, channel + 1, right: true);
    }

    // AAC Main prediction (13818-7 clause 13) of one channel, before coupling and TNS.
    private void Predict(ChannelStream stream, int channel, bool right)
    {
        // Elements the program does not list decode into scratch slots past MaxChannels; they are never output, so they need no predictor.
        if (objectType != 1 || channel >= MaxChannels) return;
        MainPredictor bank = predictors[channel] ??= new MainPredictor();
        IcsInfo info = stream.Info;
        Statistics.MainPredictedBands += bank.Apply(stream.Spectrum, stream, info, SamplingRates.TableIndexOf(samplingIndex), right, IgnorePrediction);
        if (!info.PredictorDataPresent) return;
        Statistics.MainPredictionFrames++;
        if (info.PredictorReset) Statistics.MainPredictorGroupResets++;
    }

    private void ResetPredictors()
    {
        foreach (MainPredictor? bank in predictors) bank?.Reset();
    }

    /// <summary>
    /// AAC LTP (ISO/IEC 14496-3 4.6.7.3) of one channel on a long window: x_est(i) = ltp_coef · x_rec(i − ltp_lag) from the channel's past
    /// output, the filterbank's pending aliased half and zeros, taken through the MDCT with this block's windows and, when the channel uses TNS,
    /// the TNS analysis filter (4.6.7.4.1), then added in the bands ltp_long_used selects. PNS bands take no prediction (4.6.7.4.2).
    /// </summary>
    private void PredictLongTerm(ChannelStream stream, int channel, LtpData ltp)
    {
        // Elements the program does not list decode into scratch slots past MaxChannels: never output, so never predicted.
        if (objectType != 4 || channel >= MaxChannels || !ltp.Present || stream.Info.IsShort) return;
        float[] history = ltpHistory[channel] ??= new float[2 * FrameLength];
        Filterbank bank = filterbanks[channel];
        ReadOnlySpan<float> overlap = bank.Overlap;
        float coefficient = LtpCoefficients[ltp.Coefficient];
        for (int i = 0; i < ltpTime.Length; i++)
        {
            int j = i - ltp.Lag;
            float value = j < 0 ? history[history.Length + j] : j < FrameLength ? overlap[j] : 0;
            ltpTime[i] = coefficient * value;
        }
        IcsInfo info = stream.Info;
        bank.Forward(ltpTime, info.Sequence, info.WindowShape, ltpSpectrum);
        if (stream.TnsPresent) ApplyTns(stream, ltpSpectrum, analysis: true);
        int bands = Math.Min(info.MaxSfb, LtpData.MaxLongSfb);
        Statistics.LtpFrames++;
        for (int sfb = 0; sfb < bands; sfb++)
        {
            if (!ltp.LongUsed[sfb] || stream.Codebook[sfb] == Codebooks.NoiseBook || IgnoreLongTermPrediction) continue;
            for (int k = info.SwbOffset[sfb]; k < info.SwbOffset[sfb + 1]; k++) stream.Spectrum[k] += ltpSpectrum[k];
            Statistics.LtpPredictedBands++;
        }
    }

    // The decoder's output of each channel becomes the LTP history of the blocks that follow.
    // The channel's reconstructed core output, as the next frames' LTP history. A coupling channel mixed after SBR (plan D9) is still part of
    // the core-rate output the encoder predicted from, so it is added to the history as the core-rate mix would have added it.
    private void RememberLongTermOutput(int channel, Span<(int Channel, int List)> targets)
    {
        if (objectType != 4 || channel >= MaxChannels) return;
        float[] history = ltpHistory[channel] ??= new float[2 * FrameLength];
        Array.Copy(history, FrameLength, history, 0, FrameLength);
        output[channel].AsSpan(0, FrameLength).CopyTo(history.AsSpan(FrameLength));
        if (independentDeferred) MixIndependent(channel, history.AsSpan(FrameLength, FrameLength), targets);
    }

    /// <summary>The AAC LTP history of a channel (the last two frames of its core output), for tests.</summary>
    internal ReadOnlySpan<float> LongTermHistory(int channel) => ltpHistory[channel];

    private void ResetLongTermPrediction()
    {
        foreach (float[]? history in ltpHistory)
        {
            if (history is not null) Array.Clear(history);
        }
    }

    private void DecodeCoupling(ref BitReader reader)
    {
        reader.Skip(4); // element_instance_tag
        if (couplingCount >= MaxCouplings) throw new AacException("Too many coupling channel elements in one block.");
        CouplingElement cce = couplings[couplingCount];
        cce.Independent = reader.ReadFlag();
        cce.TargetCount = (int)reader.ReadBits(3) + 1;
        int lists = 0;
        for (int c = 0; c < cce.TargetCount; c++)
        {
            lists++;
            cce.TargetIsCpe[c] = reader.ReadFlag();
            cce.TargetTag[c] = (int)reader.ReadBits(4);
            cce.Left[c] = cce.Right[c] = false;
            if (cce.TargetIsCpe[c])
            {
                cce.Left[c] = reader.ReadFlag();
                cce.Right[c] = reader.ReadFlag();
                if (cce.Left[c] && cce.Right[c]) lists++;
            }
        }
        cce.Lists = lists;
        cce.Domain = reader.ReadBit();
        cce.Signed = reader.ReadFlag();
        cce.Scale = (int)reader.ReadBits(2);
        ChannelStream stream = cce.Stream;
        stream.Info = stream.OwnInfo;
        ReadChannel(ref reader, stream, commonWindow: false);
        Dequantize(stream);
        IcsInfo info = stream.Info;
        // List 0 (the first target) is coupled at natural scale: exponent 0, in phase.
        Array.Clear(cce.Gain, 0, ChannelStream.BandStride * 8);
        Array.Fill(cce.Sign, (sbyte)1, 0, ChannelStream.BandStride * 8);
        for (int list = 1; list < lists; list++)
        {
            bool common = cce.Independent || reader.ReadFlag();
            int baseIndex = list * 8 * ChannelStream.BandStride;
            if (common)
            {
                int value = Codebooks.ScaleFactor.Decode(ref reader) - 60;
                for (int g = 0; g < info.NumWindowGroups; g++)
                {
                    for (int sfb = 0; sfb < info.MaxSfb; sfb++)
                    {
                        cce.Gain[baseIndex + g * ChannelStream.BandStride + sfb] = value;
                        cce.Sign[baseIndex + g * ChannelStream.BandStride + sfb] = 1;
                    }
                }
                continue;
            }
            // Differential elements, accumulated over the list.
            int accumulated = 0;
            for (int g = 0; g < info.NumWindowGroups; g++)
            {
                for (int sfb = 0; sfb < info.MaxSfb; sfb++)
                {
                    int at = baseIndex + g * ChannelStream.BandStride + sfb;
                    cce.Sign[at] = 1;
                    if (stream.Codebook[g * ChannelStream.BandStride + sfb] != Codebooks.ZeroBook)
                        accumulated += Codebooks.ScaleFactor.Decode(ref reader) - 60;
                    // ISO/IEC 14496-3: the phase is the lowest bit of the accumulated element and the exponent the rest.
                    cce.Sign[at] = (sbyte)(cce.Signed ? 1 - 2 * (accumulated & 1) : 1);
                    cce.Gain[at] = cce.Signed ? accumulated >> 1 : accumulated;
                }
            }
        }
        couplingCount++;
        Statistics.CouplingElements++;
    }

    /// <summary>Applies coupling, TNS and the filterbank to every channel of the block, once all its elements are known.</summary>
    private void FinishChannels()
    {
        Span<(int Channel, int List)> targets = stackalloc (int, int)[CouplingElement.MaxTargets * 2];
        // With SBR running, an independently switched coupling channel goes through SBR of its own and is mixed in at the output rate (plan D9).
        // The commit decides whether SBR runs; this foresees it (an activating block included), and the commit mixes at the core rate if not.
        bool sbrAhead = SbrHandling == SbrHandling.Decode && (sbrActive || fixedFormat is { SbrActive: true }
            || (fixedFormat is null && stagedCount > 0 && (policy == ActivationPolicy.PerFrameTrial || !firstCommitDone || reconfigurePending)));
        independentDeferred = false;
        for (int k = 0; k < couplingCount; k++) independentDeferred |= couplings[k].Independent && sbrAhead;
        // An independently switched coupling channel is decoded to the time domain on its own and added to its targets afterwards.
        for (int k = 0; k < couplingCount; k++)
        {
            CouplingElement cce = couplings[k];
            if (!cce.Independent) continue;
            if (cce.Stream.TnsPresent) ApplyTns(cce.Stream, cce.Stream.Spectrum, analysis: false);
            cce.Bank ??= new Filterbank(longTransform, shortTransform);
            cce.Bank.Process(cce.Stream.Spectrum, cce.Stream.Info.Sequence, cce.Stream.Info.WindowShape, cce.Time);
        }
        for (int channel = 0; channel < decodedChannels; channel++)
        {
            if (!filled[channel]) continue;
            ChannelStream stream = chans[channel];
            for (int k = 0; k < couplingCount; k++)
            {
                CouplingElement cce = couplings[k];
                if (cce.Independent || cce.Domain != 0) continue;
                CoupleDependent(cce, channel, stream, targets);
            }
            Statistics.Count(stream.Info.Sequence);
            if (stream.Info.WindowShape == 1) Statistics.KaiserBesselChannels++;
            if (stream.TnsPresent)
            {
                Statistics.TnsChannels++;
                ApplyTns(stream, stream.Spectrum, analysis: false);
            }
            for (int k = 0; k < couplingCount; k++)
            {
                CouplingElement cce = couplings[k];
                if (cce.Independent || cce.Domain != 1) continue;
                CoupleDependent(cce, channel, stream, targets);
            }
            filterbanks[channel].Process(stream.Spectrum, stream.Info.Sequence, stream.Info.WindowShape, output[channel]);
            if (!independentDeferred) MixIndependent(channel, targets);
            RememberLongTermOutput(channel, targets);
        }
    }

    // Adds each independently switched coupling channel's core time signal to channel, with the gain of the list that targets it.
    private void MixIndependent(int channel, Span<(int Channel, int List)> targets) => MixIndependent(channel, output[channel], targets);

    private void MixIndependent(int channel, Span<float> destination, Span<(int Channel, int List)> targets)
    {
        for (int k = 0; k < couplingCount; k++)
        {
            CouplingElement cce = couplings[k];
            if (!cce.Independent) continue;
            int found = cce.Targets(sceChannel, cpeChannel, targets);
            for (int t = 0; t < found; t++)
            {
                if (targets[t].Channel != channel) continue;
                float factor = IndependentFactor(cce, targets[t].List);
                for (int n = 0; n < FrameLength; n++) destination[n] += factor * cce.Time[n];
            }
        }
    }

    private float IndependentFactor(CouplingElement cce, int list) =>
        list == 0 ? 1f : cce.GainFactor(cce.Gain[list * 8 * ChannelStream.BandStride], 1, CouplingExponentSign);

    // Plan D9: after SBR, each independently switched coupling channel runs through its own SBR path (with its fill's data, or the fallback
    // path without one) and is added to its targets at the output rate, with the same gains as the core-rate mix.
    private void MixIndependentThroughSbr()
    {
        Span<(int Channel, int List)> targets = stackalloc (int, int)[CouplingElement.MaxTargets * 2];
        SbrHfReport report = default;
        for (int k = 0; k < couplingCount; k++)
        {
            CouplingElement cce = couplings[k];
            if (!cce.Independent) continue;
            sbr!.ProcessCoupling(k, cce.Time, ref report);
            Statistics.SbrCceElements++;
            int found = cce.Targets(sceChannel, cpeChannel, targets);
            for (int t = 0; t < found; t++)
            {
                if (targets[t].Channel < sbr.CoreChannels) sbr.AddCoupling(k, targets[t].Channel, IndependentFactor(cce, targets[t].List));
            }
        }
        Statistics.SbrHfChannelFrames += report.HfChannels;
        Statistics.SbrBorderMismatches += report.BorderMismatches;
        Statistics.SbrUncoveredHfFrames += report.UncoveredFrames;
        Statistics.SbrUncoveredHfSlots += report.UncoveredSlots;
        Statistics.SbrNanGuardFlushes += report.NanFlushes;
    }

    // Adds the coupling channel's spectrum, band by band with the gain of its list, to a channel with the same window layout.
    private void CoupleDependent(CouplingElement cce, int channel, ChannelStream target, Span<(int Channel, int List)> targets)
    {
        IcsInfo source = cce.Stream.Info, destination = target.Info;
        if (source.Sequence != destination.Sequence || source.NumWindowGroups != destination.NumWindowGroups) return;
        int found = cce.Targets(sceChannel, cpeChannel, targets);
        for (int t = 0; t < found; t++)
        {
            if (targets[t].Channel != channel) continue;
            int list = targets[t].List;
            int windowStart = 0;
            for (int g = 0; g < source.NumWindowGroups; g++)
            {
                if (source.GroupLength[g] != destination.GroupLength[g]) return;
                for (int sfb = 0; sfb < source.MaxSfb; sfb++)
                {
                    int at = (list * 8 + g) * ChannelStream.BandStride + sfb;
                    float factor = list == 0 ? 1f : cce.GainFactor(cce.Gain[at], cce.Sign[at], CouplingExponentSign);
                    int width = source.SwbOffset[sfb + 1] - source.SwbOffset[sfb];
                    for (int w = 0; w < source.GroupLength[g]; w++)
                    {
                        int start = (windowStart + w) * (source.IsShort ? 128 : 0) + source.SwbOffset[sfb];
                        for (int i = start; i < start + width; i++) target.Spectrum[i] += factor * cce.Stream.Spectrum[i];
                    }
                }
                windowStart += source.GroupLength[g];
            }
        }
    }

    // ---- individual_channel_stream() -----------------------------------------------------------------------------

    private void ReadChannel(ref BitReader reader, ChannelStream stream, bool commonWindow)
    {
        stream.GlobalGain = (int)reader.ReadBits(8);
        if (!commonWindow) stream.Info.Read(ref reader, SamplingRates.TableIndexOf(samplingIndex), objectType);
        IcsInfo info = stream.Info;
        ReadSections(ref reader, stream, info);
        ReadScaleFactors(ref reader, stream, info);
        stream.PulsePresent = reader.ReadFlag();
        if (stream.PulsePresent) ReadPulse(ref reader, stream, info);
        stream.TnsPresent = reader.ReadFlag();
        if (stream.TnsPresent) ReadTns(ref reader, stream, info);
        if (reader.ReadFlag()) throw new AacUnsupportedException("AAC SSR gain control is not supported.");
        ReadSpectrum(ref reader, stream, info);
    }

    private static void ReadSections(ref BitReader reader, ChannelStream stream, IcsInfo info)
    {
        int lengthBits = info.IsShort ? 3 : 5;
        int escape = (1 << lengthBits) - 1;
        for (int g = 0; g < info.NumWindowGroups; g++)
        {
            int k = 0;
            while (k < info.MaxSfb)
            {
                int book = (int)reader.ReadBits(4);
                if (book == 12) throw new AacException("The reserved codebook 12 is used.");
                int length = 0, increment;
                do
                {
                    increment = (int)reader.ReadBits(lengthBits);
                    length += increment;
                }
                while (increment == escape);
                if (length == 0 || k + length > info.MaxSfb) throw new AacException("A section runs past max_sfb.");
                for (int sfb = k; sfb < k + length; sfb++) stream.Codebook[g * ChannelStream.BandStride + sfb] = (byte)book;
                k += length;
            }
            Array.Clear(stream.Codebook, g * ChannelStream.BandStride + info.MaxSfb, ChannelStream.BandStride - info.MaxSfb);
        }
    }

    private static void ReadScaleFactors(ref BitReader reader, ChannelStream stream, IcsInfo info)
    {
        int last = stream.GlobalGain;
        int noise = stream.GlobalGain - NoiseOffset - 256;
        int intensity = 0;
        bool firstNoise = true;
        for (int g = 0; g < info.NumWindowGroups; g++)
        {
            for (int sfb = 0; sfb < info.MaxSfb; sfb++)
            {
                int at = g * ChannelStream.BandStride + sfb;
                int book = stream.Codebook[at];
                if (book == Codebooks.ZeroBook)
                {
                    stream.ScaleFactor[at] = 0;
                }
                else if (book >= Codebooks.IntensityBook2)
                {
                    intensity += Codebooks.ScaleFactor.Decode(ref reader) - 60;
                    stream.ScaleFactor[at] = intensity;
                }
                else if (book == Codebooks.NoiseBook)
                {
                    if (firstNoise)
                    {
                        noise += (int)reader.ReadBits(9);
                        firstNoise = false;
                    }
                    else noise += Codebooks.ScaleFactor.Decode(ref reader) - 60;
                    stream.ScaleFactor[at] = noise;
                }
                else
                {
                    last += Codebooks.ScaleFactor.Decode(ref reader) - 60;
                    if (last is < 0 or > 255) throw new AacException("A scalefactor is out of range.");
                    stream.ScaleFactor[at] = last;
                }
            }
        }
    }

    private static void ReadPulse(ref BitReader reader, ChannelStream stream, IcsInfo info)
    {
        if (info.IsShort) throw new AacException("Pulse data is not allowed in short blocks.");
        stream.PulseCount = (int)reader.ReadBits(2) + 1;
        stream.PulseStartSfb = (int)reader.ReadBits(6);
        if (stream.PulseStartSfb >= info.NumSwb) throw new AacException("pulse_start_sfb is out of range.");
        for (int i = 0; i < stream.PulseCount; i++)
        {
            stream.PulseOffset[i] = (int)reader.ReadBits(5);
            stream.PulseAmplitude[i] = (int)reader.ReadBits(4);
        }
    }

    private static void ReadTns(ref BitReader reader, ChannelStream stream, IcsInfo info)
    {
        bool isShort = info.IsShort;
        for (int w = 0; w < info.NumWindows; w++)
        {
            int filters = (int)reader.ReadBits(isShort ? 1 : 2);
            stream.TnsFilterCount[w] = filters;
            if (filters == 0) continue;
            int resolution = reader.ReadBit();
            stream.TnsResolution[w] = resolution;
            for (int f = 0; f < filters; f++)
            {
                stream.TnsLength[w, f] = (int)reader.ReadBits(isShort ? 4 : 6);
                int order = (int)reader.ReadBits(isShort ? 3 : 5);
                stream.TnsOrder[w, f] = order;
                if (order == 0) continue;
                stream.TnsDirection[w, f] = reader.ReadBit();
                int compress = reader.ReadBit();
                stream.TnsCompress[w, f] = compress;
                int bits = resolution + 3 - compress;
                for (int i = 0; i < order; i++) stream.TnsCoefficient[w, f, i] = (int)reader.ReadBits(bits);
            }
        }
    }

    private void ReadSpectrum(ref BitReader reader, ChannelStream stream, IcsInfo info)
    {
        Array.Clear(stream.Quantized);
        Span<int> values = pair;
        int[] offsets = info.SwbOffset;
        int windowStart = 0;
        for (int g = 0; g < info.NumWindowGroups; g++)
        {
            int groupLength = info.GroupLength[g];
            for (int sfb = 0; sfb < info.MaxSfb; sfb++)
            {
                int book = stream.Codebook[g * ChannelStream.BandStride + sfb];
                if (book is Codebooks.ZeroBook or >= Codebooks.NoiseBook) continue;
                int width = offsets[sfb + 1] - offsets[sfb];
                int dimension = Codebooks.Size(book);
                for (int w = 0; w < groupLength; w++)
                {
                    int baseIndex = (windowStart + w) * (info.IsShort ? 128 : 0) + offsets[sfb];
                    for (int bin = 0; bin < width; bin += dimension)
                    {
                        Codebooks.Decode(book, ref reader, values);
                        if (book == 11)
                        {
                            for (int i = 0; i < 2; i++)
                            {
                                if (Math.Abs(values[i]) == 16) values[i] = values[i] < 0 ? -ReadEscape(ref reader) : ReadEscape(ref reader);
                            }
                        }
                        for (int i = 0; i < dimension; i++) stream.Quantized[baseIndex + bin + i] = values[i];
                    }
                }
            }
            windowStart += groupLength;
        }
        if (stream.PulsePresent)
        {
            Statistics.PulseChannels++;
            int k = offsets[stream.PulseStartSfb];
            for (int j = 0; j < stream.PulseCount; j++)
            {
                k += stream.PulseOffset[j];
                if (k >= FrameLength) throw new AacException("A pulse position is out of range.");
                if (stream.Quantized[k] > 0) stream.Quantized[k] += stream.PulseAmplitude[j];
                else stream.Quantized[k] -= stream.PulseAmplitude[j];
            }
        }
    }

    private static int ReadEscape(ref BitReader reader)
    {
        int bits = 4;
        while (reader.ReadFlag())
        {
            if (++bits > 12) throw new AacException("An escape sequence is too long.");
        }
        return (1 << bits) + (int)reader.ReadBits(bits);
    }

    // ---- reconstruction ------------------------------------------------------------------------------------------

    private static void Dequantize(ChannelStream stream)
    {
        IcsInfo info = stream.Info;
        Array.Clear(stream.Spectrum);
        int windowStart = 0;
        for (int g = 0; g < info.NumWindowGroups; g++)
        {
            for (int sfb = 0; sfb < info.MaxSfb; sfb++)
            {
                int at = g * ChannelStream.BandStride + sfb;
                int book = stream.Codebook[at];
                if (book is Codebooks.ZeroBook or >= Codebooks.NoiseBook) continue;
                float gain = ScaleFactorGain[stream.ScaleFactor[at]];
                int width = info.SwbOffset[sfb + 1] - info.SwbOffset[sfb];
                for (int w = 0; w < info.GroupLength[g]; w++)
                {
                    int start = (windowStart + w) * (info.IsShort ? 128 : 0) + info.SwbOffset[sfb];
                    for (int bin = 0; bin < width; bin++)
                    {
                        int q = stream.Quantized[start + bin];
                        float magnitude = Pow43[Math.Min(Math.Abs(q), Pow43.Length - 1)] * gain;
                        stream.Spectrum[start + bin] = q < 0 ? -magnitude : magnitude;
                    }
                }
            }
            windowStart += info.GroupLength[g];
        }
    }

    private void GenerateNoise(ChannelStream stream, ChannelStream? first, PairContext context)
    {
        IcsInfo info = stream.Info;
        int windowStart = 0;
        for (int g = 0; g < info.NumWindowGroups; g++)
        {
            for (int sfb = 0; sfb < info.MaxSfb; sfb++)
            {
                int at = g * ChannelStream.BandStride + sfb;
                if (stream.Codebook[at] != Codebooks.NoiseBook) continue;
                Statistics.NoiseBands++;
                // A pair may ask for the same noise in both channels: the second channel replays the first one's random numbers.
                bool correlated = first is not null && context.Common && first.Codebook[at] == Codebooks.NoiseBook
                    && (context.MaskPresent == 2 || context.MaskPresent == 1 && msUsed[at]);
                if (first is null) noiseSeedAtBand[at] = noiseSeed;
                int width = info.SwbOffset[sfb + 1] - info.SwbOffset[sfb];
                double target = Math.Pow(2.0, 0.25 * stream.ScaleFactor[at]);
                for (int w = 0; w < info.GroupLength[g]; w++)
                {
                    int start = (windowStart + w) * (info.IsShort ? 128 : 0) + info.SwbOffset[sfb];
                    uint seed = correlated ? noiseSeedAtBand[at] : noiseSeed;
                    double energy = 0;
                    for (int i = 0; i < width; i++)
                    {
                        seed = seed * 1664525u + 1013904223u;
                        float value = (int)seed;
                        noiseScratch[i] = value;
                        energy += (double)value * value;
                    }
                    if (!correlated) noiseSeed = seed;
                    else if (w + 1 < info.GroupLength[g]) noiseSeedAtBand[at] = seed;
                    float scale = energy > 0 ? (float)(target / Math.Sqrt(energy)) : 0f;
                    for (int i = 0; i < width; i++) stream.Spectrum[start + i] = noiseScratch[i] * scale;
                }
            }
            windowStart += info.GroupLength[g];
        }
    }

    private void ApplyMidSide(ChannelStream left, ChannelStream right, IcsInfo info, int maskPresent)
    {
        int windowStart = 0;
        for (int g = 0; g < info.NumWindowGroups; g++)
        {
            for (int sfb = 0; sfb < info.MaxSfb; sfb++)
            {
                int at = g * ChannelStream.BandStride + sfb;
                if (!(msUsed[at] || maskPresent == 2) || left.Codebook[at] >= Codebooks.NoiseBook || right.Codebook[at] >= Codebooks.NoiseBook) continue;
                Statistics.MidSideBands++;
                int width = info.SwbOffset[sfb + 1] - info.SwbOffset[sfb];
                for (int w = 0; w < info.GroupLength[g]; w++)
                {
                    int start = (windowStart + w) * (info.IsShort ? 128 : 0) + info.SwbOffset[sfb];
                    for (int i = start; i < start + width; i++)
                    {
                        float m = left.Spectrum[i], s = right.Spectrum[i];
                        left.Spectrum[i] = m + s;
                        right.Spectrum[i] = m - s;
                    }
                }
            }
            windowStart += info.GroupLength[g];
        }
    }

    private void ApplyIntensity(ChannelStream left, ChannelStream right, IcsInfo info, int maskPresent)
    {
        int windowStart = 0;
        for (int g = 0; g < info.NumWindowGroups; g++)
        {
            for (int sfb = 0; sfb < info.MaxSfb; sfb++)
            {
                int at = g * ChannelStream.BandStride + sfb;
                int book = right.Codebook[at];
                if (book < Codebooks.IntensityBook2) continue;
                Statistics.IntensityBands++;
                float sign = book == Codebooks.IntensityBook ? 1f : -1f;
                if (maskPresent == 1 && msUsed[at]) sign = -sign;
                float scale = sign * (float)Math.Pow(0.5, 0.25 * right.ScaleFactor[at]);
                int width = info.SwbOffset[sfb + 1] - info.SwbOffset[sfb];
                for (int w = 0; w < info.GroupLength[g]; w++)
                {
                    int start = (windowStart + w) * (info.IsShort ? 128 : 0) + info.SwbOffset[sfb];
                    for (int i = start; i < start + width; i++) right.Spectrum[i] = scale * left.Spectrum[i];
                }
            }
            windowStart += info.GroupLength[g];
        }
    }

    // The TNS synthesis (all-pole) filter of the channel's TNS data over target, or with analysis the matching (all-zero) analysis filter that
    // AAC LTP applies to its prediction (4.6.7.4.1).
    private void ApplyTns(ChannelStream stream, Span<float> target, bool analysis)
    {
        IcsInfo info = stream.Info;
        int tables = SamplingRates.TableIndexOf(samplingIndex);
        int maxBands = info.IsShort ? TnsMaxBandsShort[tables] : TnsMaxBandsLong[tables];
        int maxOrder = info.IsShort ? 7 : objectType == 1 ? 20 : 12;
        Span<float> lpc = stackalloc float[33];
        Span<float> scratch = stackalloc float[33];
        Span<float> reflection = stackalloc float[32];
        for (int w = 0; w < info.NumWindows; w++)
        {
            int bottom = info.NumSwb;
            for (int f = 0; f < stream.TnsFilterCount[w]; f++)
            {
                int top = bottom;
                bottom = Math.Max(top - stream.TnsLength[w, f], 0);
                int order = Math.Min(stream.TnsOrder[w, f], maxOrder);
                if (order == 0) continue;
                int resolutionBits = stream.TnsResolution[w] + 3;
                int storedBits = resolutionBits - stream.TnsCompress[w, f];
                int signMask = 1 << (storedBits - 1);
                float quantUp = (float)(((1 << (resolutionBits - 1)) - 0.5) / (Math.PI / 2));
                float quantDown = (float)(((1 << (resolutionBits - 1)) + 0.5) / (Math.PI / 2));
                for (int i = 0; i < order; i++)
                {
                    int coefficient = stream.TnsCoefficient[w, f, i];
                    if ((coefficient & signMask) != 0) coefficient |= ~((signMask << 1) - 1);
                    reflection[i] = (float)Math.Sin(coefficient / (coefficient >= 0 ? quantUp : quantDown));
                }
                lpc[0] = 1;
                for (int m = 1; m <= order; m++)
                {
                    for (int i = 1; i < m; i++) scratch[i] = lpc[i] + reflection[m - 1] * lpc[m - i];
                    for (int i = 1; i < m; i++) lpc[i] = scratch[i];
                    lpc[m] = reflection[m - 1];
                }
                int start = info.SwbOffset[Math.Min(Math.Min(bottom, maxBands), info.MaxSfb)];
                int end = info.SwbOffset[Math.Min(Math.Min(top, maxBands), info.MaxSfb)];
                int size = end - start;
                if (size <= 0) continue;
                int increment = 1, index = start;
                if (stream.TnsDirection[w, f] != 0)
                {
                    increment = -1;
                    index = end - 1;
                }
                int windowBase = w * (info.IsShort ? 128 : 0);
                if (analysis)
                {
                    // Last to first, so every input a value needs is still unfiltered.
                    for (int n = size - 1; n >= 0; n--)
                    {
                        int position = windowBase + index + n * increment;
                        float value = target[position];
                        int available = Math.Min(order, n);
                        for (int i = 1; i <= available; i++) value += lpc[i] * target[position - i * increment];
                        target[position] = value;
                    }
                    continue;
                }
                for (int n = 0; n < size; n++)
                {
                    int position = windowBase + index;
                    float value = target[position];
                    int available = Math.Min(order, n);
                    for (int i = 1; i <= available; i++) value -= lpc[i] * target[position - i * increment];
                    target[position] = value;
                    index += increment;
                }
            }
        }
    }

    // ---- other elements ------------------------------------------------------------------------------------------

    private static void SkipDataStream(ref BitReader reader)
    {
        reader.Skip(4);
        bool align = reader.ReadFlag();
        int count = (int)reader.ReadBits(8);
        if (count == 255) count += (int)reader.ReadBits(8);
        if (align) reader.ByteAlign();
        reader.Skip(count * 8);
    }

    private void ReadFill(ref BitReader reader)
    {
        int count = (int)reader.ReadBits(4);
        if (count == 15) count += (int)reader.ReadBits(8) - 1;
        if (count == 0) return;
        // extension_type is the first nibble; 13 and 14 carry SBR data (HE-AAC), the sign that this stream is not plain AAC-LC.
        uint type = reader.Peek(4);
        if (type is 13 or 14)
        {
            SbrSignaled = true;
            Statistics.SbrFillsSeen++;
            if (SbrHandling == SbrHandling.Reject) throw new AacUnsupportedException("This stream uses HE-AAC (SBR), which is not supported yet.");
            Stage((int)type, reader.BitPosition, count);
        }
        else if (type == 11)
        {
            Statistics.DrcFrames++; // EXT_DYNAMIC_RANGE: parsed past, never applied (Errata L3)
        }
        reader.Skip(count * 8);
    }

    /// <summary>
    /// Stages an SBR fill for the commit step without parsing it (plan §4.3). The SBR bits are [type start + 4, type start + 8·count): the count
    /// includes the type nibble (Errata C2; Table 4.62 p517).
    /// </summary>
    private void Stage(int type, int typeStart, int count)
    {
        switch (lastOwner)
        {
            case OwnerKind.None: Statistics.Ignore(SbrIgnoreReason.Ownerless); return;
            case OwnerKind.Lfe: Statistics.Ignore(SbrIgnoreReason.LfeOwner); return;
            case OwnerKind.DependentCoupling: Statistics.Ignore(SbrIgnoreReason.DependentCceOwner); return;
        }
        bool duplicate = false;
        for (int i = 0; i < stagedCount && !duplicate; i++) duplicate = staged[i].OwnerSlot == lastOwnerSlot;
        if (stagedCount == MaxStagedFills)
        {
            Statistics.Ignore(SbrIgnoreReason.StageOverflow);
            return;
        }
        // P20: duplicates are staged too, in order; the commit uses the first that is accepted.
        staged[stagedCount++] = new StagedFill(lastOwner, lastOwnerSlot, type, typeStart + 4, typeStart + 8 * count);
        if (duplicate) Statistics.SbrDuplicateFills++;
        else Statistics.SbrFillsAssociated++;
    }

    private static float[] BuildGains()
    {
        float[] gains = new float[256];
        for (int i = 0; i < gains.Length; i++) gains[i] = (float)Math.Pow(2.0, 0.25 * (i - ScaleFactorOffset));
        return gains;
    }

    private static float[] BuildPow43()
    {
        float[] table = new float[8192 + 64];
        for (int i = 0; i < table.Length; i++) table[i] = (float)Math.Pow(i, 4.0 / 3.0);
        return table;
    }
}

/// <summary>What a decoder does with SBR (HE-AAC) data (plan D5).</summary>
public enum SbrHandling
{
    /// <summary>A block that signals SBR throws <see cref="AacUnsupportedException"/>.</summary>
    Reject,

    /// <summary>SBR data is detected and skipped; the AAC core plays alone at its own rate.</summary>
    CoreOnly,

    /// <summary>The SBR stage runs.</summary>
    Decode
}

/// <summary>When implicit SBR may switch on (Errata D4, P1).</summary>
internal enum ActivationPolicy
{
    /// <summary>Only at the first committed block after configuration (raw/ASC, MP4).</summary>
    FirstFrameLock,

    /// <summary>At any committed block while SBR is inactive (ADTS, MPEG-TS).</summary>
    PerFrameTrial
}

/// <summary>The kind of the last channel element of a raw_data_block, which owns the SBR fills after it (Review G10).</summary>
internal enum OwnerKind
{
    None,
    Single,
    Pair,
    IndependentCoupling,
    DependentCoupling,
    Lfe
}

/// <summary>An SBR fill seen in the element loop, parsed only once its block has decoded.</summary>
internal readonly record struct StagedFill(OwnerKind Owner, int OwnerSlot, int Type, int BitStart, int BitEnd);

/// <summary>One syntactic element of a raw_data_block: its id and the bits from its id to its end.</summary>
internal readonly record struct ElementSpan(int Id, int StartBit, int EndBit);
