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

    /// <summary>SBR frames synthesised by the 32-band bank at the core rate (downsampled / equal-rate SBR, Errata D2/C10).</summary>
    public long SbrDownsampledFrames { get; internal set; }

    /// <summary>Output channels whose SBR frame was not finite and was silenced, with that channel's SBR state flushed (the NaN guard).</summary>
    public long SbrNanGuardFlushes { get; internal set; }

    /// <summary>SBR frames processed before the first SBR header was seen (Errata C16).</summary>
    public long SbrFramesBeforeFirstHeader { get; internal set; }

    /// <summary>Fill elements with extension_type 13 or 14 (SBR data).</summary>
    public long SbrFillsSeen { get; internal set; }

    /// <summary>SBR fills staged with an owner that may carry SBR (SCE, CPE or independent CCE).</summary>
    public long SbrFillsAssociated { get; internal set; }

    /// <summary>Independently switched coupling channels run through SBR of their own and mixed in at the output rate (plan D9), per block.</summary>
    public long SbrCceElements { get; internal set; }

    /// <summary>SBR fills whose payload was parsed and accepted (from S4).</summary>
    public long SbrFillsAccepted { get; internal set; }

    /// <summary>SBR fills that fed a synthesis pass with HF (from S4).</summary>
    public long SbrFillsApplied { get; internal set; }

    /// <summary>Staged SBR fills discarded because their block failed to decode (P3).</summary>
    public long SbrFailedBlockFills { get; internal set; }

    /// <summary>Further SBR fills for an owner that already had one in the same block; all are staged and the first accepted one is used (P20).</summary>
    public long SbrDuplicateFills { get; internal set; }

    /// <summary>Times implicit or explicit SBR was switched on.</summary>
    public long SbrActivations { get; internal set; }

    /// <summary>sfIndex or channel-configuration changes after a committed format (P8).</summary>
    public long Reconfigurations { get; internal set; }

    /// <summary>program_config_element()s read in the payload.</summary>
    public long PceElements { get; internal set; }

    /// <summary>Payload PCEs that changed the speakers in force (at the first PCE of channel configuration 0, or a later different one).</summary>
    public long PceLayoutChanges { get; internal set; }

    /// <summary>
    /// Of <see cref="PceLayoutChanges"/>, those adopted although the header or the ASC gives a configuration: ISO/IEC 14496-3 4.5.1.2 evaluates a
    /// payload PCE only for ADTS configuration 0, the trial update follows Errata D18.
    /// </summary>
    public long PceTrialLayoutUpdates { get; internal set; }

    /// <summary>Payload PCEs only parsed: not the first of their block, after a channel element, or of another channel count than the ASC fixes.</summary>
    public long PceIgnored { get; internal set; }

    /// <summary>Payload PCEs whose layout cannot be set up (no channels, more than eight, an element listed twice); the layout in force stays.</summary>
    public long PceRejected { get; internal set; }

    /// <summary>Channel elements the program in force does not list: parsed, never output.</summary>
    /// <summary>ADTS streams of channel configuration 0 that started from a PCE found by looking ahead (<see cref="AacDecoder.AdoptProgramAhead"/>).</summary>
    public long PceAdoptedAhead { get; internal set; }

    public long PceUnlistedElements { get; internal set; }

    /// <summary>AAC Main channel frames with predictor_data_present set.</summary>
    public long MainPredictionFrames { get; internal set; }

    /// <summary>AAC Main scalefactor bands reconstructed with the predictor's estimate.</summary>
    public long MainPredictedBands { get; internal set; }

    /// <summary>AAC Main predictor reset groups signalled (13818-7 13.3.3).</summary>
    public long MainPredictorGroupResets { get; internal set; }

    /// <summary>AAC LTP channel frames with ltp_data_present set on a long window.</summary>
    public long LtpFrames { get; internal set; }

    /// <summary>AAC LTP scalefactor bands reconstructed with the long-term prediction added.</summary>
    public long LtpPredictedBands { get; internal set; }

    /// <summary>Dynamic range control fills (parsed and skipped, never applied; Errata L3).</summary>
    public long DrcFrames { get; internal set; }

    /// <summary>Frames rendered through parametric stereo (Errata B.1).</summary>
    public long PsFrames { get; internal set; }

    /// <summary>PS frames rendered without new ps_data, replaying the installed frame (Errata D15).</summary>
    public long PsAbsentFrames { get; internal set; }

    /// <summary>Of <see cref="PsAbsentFrames"/>, those replaying a frame that changed the grid: the grid reset is not repeated (P52).</summary>
    public long PsOmittedAfterGridChange { get; internal set; }

    /// <summary>PS frames rendered with IPD/OPD phase cues (8.6.4.6.3).</summary>
    public long PsIpdOpdFrames { get; internal set; }

    /// <summary>PS frames rendered on the 34-band grid (Table 8.44).</summary>
    public long PsGrid34Frames { get; internal set; }

    /// <summary>PS frames rendered with mixing procedure Rb (ICC modes 3-5).</summary>
    public long PsRbFrames { get; internal set; }

    /// <summary>
    /// Installed ps_data without a phase extension that held the last IPD/OPD cues (P55; the examined float decoder's behaviour, adopted, where
    /// the text could be read as enable_ipdopd = 0).
    /// </summary>
    public long PsHeldPhaseFrames { get; internal set; }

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

    /// <summary>MP4: jumps between media edits that did not follow on, each a re-seek with pre-roll (P13).</summary>
    public long Mp4EditJumps { get; internal set; }

    /// <summary>MP4: the edit list had a dwell or a rate other than 1 and was set aside; the whole media plays (P13).</summary>
    public bool Mp4EditListUnsupported { get; internal set; }

    /// <summary>SBR headers read (bs_header_flag 1 and the header complete inside its fill).</summary>
    public long SbrHeaders { get; internal set; }

    /// <summary>SBR resets: a first usable header of an element, a restoring header after a failure, or a change of a reset field (p700).</summary>
    public long SbrResets { get; internal set; }

    /// <summary>Headers that changed only bs_limiter_bands among the table inputs, so only the limiter table was rebuilt (Errata C3).</summary>
    public long SbrLimiterRebuilds { get; internal set; }

    /// <summary>EXT_SBR_DATA_CRC payloads whose 10-bit CRC did not match: a diagnostic only, never a reason to drop data (Errata D6).</summary>
    public long SbrCrcErrors { get; internal set; }

    /// <summary>Usable headers whose patch construction needed six patches (accepted, Errata D9; ISO p713 allows five).</summary>
    public long SbrSixPatchHeaders { get; internal set; }

    /// <summary>SBR element frames whose sbr_data() parsed, decoded and passed every check.</summary>
    public long SbrDataFrames { get; internal set; }

    /// <summary>Accepted element frames holding a value outside the 2009 ranges (coupled noise balance outside [0, 24], noise start 31; Errata D10).</summary>
    public long SbrIsoRangeDepartures { get; internal set; }

    /// <summary>Accepted element frames with bs_add_harmonic_flag set on some channel.</summary>
    public long SbrSinusoidFrames { get; internal set; }

    /// <summary>Times an element's previous envelope and noise rows stopped being a trusted base for time deltas (loss, rejection, band-count change; P28).</summary>
    public long SbrHistoryClears { get; internal set; }

    /// <summary>Channel frames whose HF band was generated and envelope-adjusted (4.6.18.6-4.6.18.7).</summary>
    public long SbrHfChannelFrames { get; internal set; }

    /// <summary>HF channel frames whose t_E(0) differs from the previous trailing border minus numTimeSlots (counted, never discarded; Errata C9).</summary>
    public long SbrBorderMismatches { get; internal set; }

    /// <summary>HF channel frames with current-frame slots covered neither by the previous overlap nor by this frame's grid (P35).</summary>
    public long SbrUncoveredHfFrames { get; internal set; }

    /// <summary>QMF slots of <see cref="SbrUncoveredHfFrames"/> whose HF band is zero (P35).</summary>
    public long SbrUncoveredHfSlots { get; internal set; }

    /// <summary>Accepted channel-pair frames whose coupling mode differs from the element's previous accepted frame (P29: rows kept as raw indices).</summary>
    public long SbrCouplingSwitchFrames { get; internal set; }

    /// <summary>SBR elements reset because a different kind of element took their slot (P61).</summary>
    public long SbrElementIdentityChanges { get; internal set; }

    /// <summary>Accepted channel-pair frames without coupling.</summary>
    public long SbrUncoupledCpeFrames { get; internal set; }

    /// <summary>PS extension payloads (bs_extension_id 2) skipped whole: no eligible single-SCE owner or PS explicitly off (P25, Errata C1).</summary>
    public long PsIgnoredPayloads { get; internal set; }

    /// <summary>ps_data() payloads installed (parsed validly inside an accepted SBR payload).</summary>
    public long PsDataFrames { get; internal set; }

    /// <summary>Times PS became active through a valid PS header (Errata D15, Review G13).</summary>
    public long PsActivations { get; internal set; }

    /// <summary>Activations where the ISO start-up condition (8.6.5.1: num_env &gt; 0 and every enabled family frequency-coded) was not met.</summary>
    public long PsStartupRuleBypass { get; internal set; }

    /// <summary>Installed frames whose stereo band count (20/34, Table 8.44) changed.</summary>
    public long PsGridChanges { get; internal set; }

    /// <summary>Installed frames with equal consecutive VAR_BORDERS endpoints (an empty mixing region, Errata §12.1).</summary>
    public long PsEqualBorders { get; internal set; }

    /// <summary>Installed frames given a synthetic envelope at slot 31 (Errata C13).</summary>
    public long PsSyntheticTailEnvelopes { get; internal set; }

    /// <summary>Extra id-2 payloads inside one SBR payload (all parsed, the last valid one controls, Review G17).</summary>
    public long PsDuplicatePayloads { get; internal set; }

    /// <summary>Headerless ps_data() met while PS was inactive: never activates (Review G13).</summary>
    public long PsHeaderlessBeforeActivation { get; internal set; }

    /// <summary>Staged ps_data() dropped because the enclosing SBR payload failed afterwards (P51).</summary>
    public long PsDiscardedByOuterFailure { get; internal set; }

    /// <summary>Seeks (<c>Reset()</c>) that cleared an active PS state (P7).</summary>
    public long PsClearedBySeek { get; internal set; }

    private readonly long[] psInvalidFrames = new long[Enum.GetValues<PsInvalidReason>().Length];

    /// <summary>ps_data() payloads rejected for <paramref name="reason"/> under the PS rejection rule (P48, P49).</summary>
    public long PsInvalidFrames(PsInvalidReason reason) => psInvalidFrames[(int)reason];

    internal void PsInvalid(PsInvalidReason reason) => psInvalidFrames[(int)reason]++;

    /// <summary>Accepted SBR payloads that left 8 or more unread bits in their fill (a syntax-closure diagnostic; Errata C2).</summary>
    internal long SbrLooseEnds { get; set; }

    /// <summary>Accepted channel frames per bs_frame_class (FIXFIX, FIXVAR, VARFIX, VARVAR): fixture-coverage diagnostics.</summary>
    internal long[] SbrGridClasses { get; } = new long[4];

    /// <summary>Accepted CPE frames with bs_coupling set (diagnostic).</summary>
    internal long SbrCoupledFrames { get; set; }

    /// <summary>Accepted channel frames whose first envelope or noise floor predicted from the previous frame (diagnostic).</summary>
    internal long SbrCrossFrameDeltas { get; set; }

    private readonly long[] invalidFrames = new long[Enum.GetValues<SbrInvalidReason>().Length];

    /// <summary>SBR element frames that ran upsample-only (no HF) for <paramref name="reason"/>.</summary>
    public long SbrInvalidFrames(SbrInvalidReason reason) => invalidFrames[(int)reason];

    internal void Invalid(SbrInvalidReason reason) => invalidFrames[(int)reason]++;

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

/// <summary>Why an SBR element ran without HF (docs/he-aac-sbr-plan.md S3, requirements of 4.6.18.3.6 p713-714 and the Errata).</summary>
public enum SbrInvalidReason
{
    /// <summary>Usable.</summary>
    None,

    /// <summary>The table grid rate is not one of the 12 internal SBR rates (Errata D8).</summary>
    UnsupportedInternalRate,

    /// <summary>k2 ≤ k0: the master table is undefined.</summary>
    StopNotAboveStart,

    /// <summary>numBands, numBands0 or numBands1 is not positive (Figs 4.39/4.40).</summary>
    MasterBandsNotPositive,

    /// <summary>A master band width vDk, vDk0 or vDk1 is not positive.</summary>
    BandDeltaNotPositive,

    /// <summary>bs_xover_band ≥ NMaster.</summary>
    CrossoverNotBelowMaster,

    /// <summary>k2 − k0 exceeds the width limit of the internal rate (Errata Table 6).</summary>
    MasterTooWide,

    /// <summary>kx &gt; 32.</summary>
    StartTooHigh,

    /// <summary>kx + M &gt; 64.</summary>
    StopTooHigh,

    /// <summary>NQ &gt; 5.</summary>
    TooManyNoiseBands,

    /// <summary>The noise band table would hold an empty band (NQ above NLow); a managed requirement, not an ISO one.</summary>
    NoiseBandsNotIncreasing,

    /// <summary>Patch construction would need a seventh patch (Errata D9).</summary>
    TooManyPatches,

    /// <summary>Patch construction could not progress (two zero-width passes in a row, or no source band).</summary>
    PatchNoProgress,

    /// <summary>No usable header yet for the element (start, seek, or after a failed header; D2).</summary>
    AwaitingHeader,

    /// <summary>The SBR payload ended inside the header or the data, or its extension ran past the fill.</summary>
    Truncated,

    /// <summary>sbr_grid() out of range: FIXFIX with 8 envelopes, VARVAR with more than 5, borders not increasing, or bs_pointer > L_E + 1 (Errata C6).</summary>
    InvalidGrid,

    /// <summary>The middle noise border falls on the first or last envelope border, a zero-length noise floor (P39).</summary>
    DegenerateNoiseFloor,

    /// <summary>A bit pattern that is no codeword of its SBR Huffman book.</summary>
    InvalidCodeword,

    /// <summary>A time-direction delta at the first envelope or noise floor without a trusted previous row (P28, P30).</summary>
    NoDeltaHistory,

    /// <summary>A noise floor index reached by a delta outside [0, 30] (Errata D10).</summary>
    RangeCheck,

    /// <summary>An envelope index reached by a delta outside [0, 127]; ISO would decode it (Errata D10 compatibility rule).</summary>
    EnvelopeRange
}
