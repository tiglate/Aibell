namespace Aibell.Audio.Aac;

/// <summary>Counters of which coding tools a decoder has met. They exist so tests can prove a fixture really exercised a tool.</summary>
public sealed class AacStatistics
{
    public long LongChannels { get; internal set; }

    public long StartChannels { get; internal set; }

    public long ShortChannels { get; internal set; }

    public long StopChannels { get; internal set; }

    public long KaiserBesselChannels { get; internal set; }

    public long TnsChannels { get; internal set; }

    public long PulseChannels { get; internal set; }

    public long MidSideBands { get; internal set; }

    public long IntensityBands { get; internal set; }

    public long CouplingElements { get; internal set; }

    public long NoiseBands { get; internal set; }

    /// <summary>Blocks that went through the SBR stage.</summary>
    public long SbrFrames { get; internal set; }

    /// <summary>SBR frames synthesised without HF generation (upsample-only / QMF fallback).</summary>
    public long SbrUpsampleOnlyFrames { get; internal set; }

    /// <summary>SBR frames processed before the first SBR header was seen (Errata C16).</summary>
    public long SbrFramesBeforeFirstHeader { get; internal set; }

    /// <summary>Fill elements with extension_type 13 or 14 (SBR data).</summary>
    public long SbrFillsSeen { get; internal set; }

    /// <summary>SBR fills staged with an owner that may carry SBR (SCE, CPE or independent CCE).</summary>
    public long SbrFillsAssociated { get; internal set; }

    /// <summary>SBR fills whose payload was parsed and accepted (from S4).</summary>
    public long SbrFillsAccepted { get; internal set; }

    /// <summary>SBR fills that fed a synthesis pass with HF (from S4).</summary>
    public long SbrFillsApplied { get; internal set; }

    /// <summary>Staged SBR fills discarded because their block failed to decode (P3).</summary>
    public long SbrFailedBlockFills { get; internal set; }

    /// <summary>Further SBR fills for an owner that already had one in the same block (P20).</summary>
    public long SbrDuplicateFills { get; internal set; }

    /// <summary>Times implicit or explicit SBR was switched on.</summary>
    public long SbrActivations { get; internal set; }

    /// <summary>sfIndex or channel-configuration changes after a committed format (P8).</summary>
    public long Reconfigurations { get; internal set; }

    /// <summary>Dynamic range control fills (parsed and skipped, never applied; Errata L3).</summary>
    public long DrcFrames { get; internal set; }

    /// <summary>Frames where parametric stereo ran (always 0 until the PS phase; Errata B.1).</summary>
    public long PsFrames { get; internal set; }

    /// <summary>Frames the player concealed with <see cref="AacDecoder.Conceal"/> after a damaged block (P4).</summary>
    public long ConcealedFrames { get; internal set; }

    /// <summary>Blocks that failed before any block decoded, so no format was committed and no PCM was published for them (P6).</summary>
    public long PrecommitFailedBlocks { get; internal set; }

    /// <summary>Protected ADTS blocks whose CRC verifiably mismatched, honoured or not (P17).</summary>
    public long AdtsCrcMismatches { get; internal set; }

    /// <summary>Protected ADTS blocks rejected for a CRC mismatch the player trusted (<see cref="AacDecoder.HonourCrcMismatch"/>).</summary>
    public long AdtsCrcSilencedBlocks { get; internal set; }

    /// <summary>Protected ADTS blocks whose CRC could not be checked (the protected extent of some element was not parsed).</summary>
    public long AdtsCrcUnverifiable { get; internal set; }

    /// <summary>MP4: an applicable edit and a valid iTunSMPB record disagreed; the edit was used (P10).</summary>
    public long Mp4TrimConflicts { get; internal set; }

    /// <summary>MP4: an iTunSMPB record whose priming, length and padding do not add up to the media duration, so it was not used (P10).</summary>
    public long Mp4GaplessUnrecognized { get; internal set; }

    /// <summary>MP4: the per-AU durations contradict 1024 core samples per AU; the authored clock is kept (P12).</summary>
    public bool Mp4TimingInconsistent { get; internal set; }

    /// <summary>MP4: output samples the container authorises past the end of the decoded PCM (P15).</summary>
    public long Mp4TailDeficitSamples { get; internal set; }

    private readonly long[] ignoredFills = new long[Enum.GetValues<SbrIgnoreReason>().Length];

    /// <summary>SBR fills ignored for <paramref name="reason"/>.</summary>
    public long SbrIgnoredFills(SbrIgnoreReason reason) => ignoredFills[(int)reason];

    internal void Ignore(SbrIgnoreReason reason, long count = 1) => ignoredFills[(int)reason] += count;

    internal void Count(WindowSequence sequence)
    {
        switch (sequence)
        {
            case WindowSequence.OnlyLong: LongChannels++; break;
            case WindowSequence.LongStart: StartChannels++; break;
            case WindowSequence.EightShort: ShortChannels++; break;
            default: StopChannels++; break;
        }
    }
}

/// <summary>Why an SBR fill was not used (docs/he-aac-sbr-plan.md §4.3).</summary>
public enum SbrIgnoreReason
{
    /// <summary>No channel element precedes the fill in its raw data block (P19).</summary>
    Ownerless,

    /// <summary>Implicit SBR first seen after the first committed block of a raw/ASC (MP4) stream (Errata D4).</summary>
    LateImplicit,

    /// <summary>The configuration signals SBR absent (sbrPresentFlag 0).</summary>
    SbrAbsent,

    /// <summary>The fill follows an LFE (P21).</summary>
    LfeOwner,

    /// <summary>The fill follows a dependent coupling channel element (P22).</summary>
    DependentCceOwner,

    /// <summary>More SBR fills in one block than the staging array holds.</summary>
    StageOverflow
}
