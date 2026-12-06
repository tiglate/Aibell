namespace Aibell.Audio.Aac;

/// <summary>How the SBR tool shapes the output (ISO/IEC 14496-3 Tables 1.25/1.26, 4.6.18.4).</summary>
public enum SbrOutputMode
{
    /// <summary>No SBR: the core's own rate and 1024 samples per block.</summary>
    None,

    /// <summary>SBR at twice the core rate: 2048 samples per block, 64-band synthesis, 962-sample delay.</summary>
    DualRate,

    /// <summary>SBR at the core rate (equal-rate signalling, Errata D2): 1024 samples per block, 32-band synthesis, 481-sample delay.</summary>
    Downsampled
}

/// <summary>
/// The PCM format a decoder commits to: rates, block length, channel count and the seek preroll hint. <see cref="Mode"/> is the single source of
/// truth for the synthesis bank, the delay and the preroll (docs/he-aac-sbr-plan.md §4.2).
/// </summary>
public readonly record struct AacOutputFormat(int CoreRate, int OutputRate, int OutputFrameLength, int OutputChannels, int PrerollSamples, SbrOutputMode Mode)
{
    /// <summary>True when SBR shapes the output.</summary>
    public bool SbrActive => Mode != SbrOutputMode.None;

    /// <summary>The output rate is above 48 kHz: no profile level cap is applied (plan D4, Errata D5); reported, never enforced.</summary>
    public bool AboveLevelCap => OutputRate > 48000;

    /// <summary>The plain AAC format of a core: no SBR.</summary>
    public static AacOutputFormat Core(int coreRate, int channels) => new(coreRate, coreRate, AacDecoder.FrameLength, channels, AacDecoder.FrameLength, SbrOutputMode.None);

    /// <summary>
    /// Resolves the output format (plan §4.2). <paramref name="config"/> is the ASC of an MP4/raw stream or null for ADTS/TS (always implicit).
    /// <paramref name="sbrSeen"/> says whether the committing block carried an SBR payload eligible to latch; it decides only implicit
    /// signalling. <paramref name="coreChannels"/> is the core's channel count; <paramref name="singleSceEligible"/> marks a mono core whose
    /// one element is a single SCE, which SBR outputs as two channels unless PS is explicitly off (D15, Errata C1).
    /// </summary>
    internal static AacOutputFormat Resolve(int coreRate, AudioSpecificConfig? config, bool sbrSeen, int coreChannels, bool singleSceEligible)
    {
        bool? explicitSbr = config?.Sbr;
        if (explicitSbr == false || explicitSbr is null && !sbrSeen) return Core(coreRate, coreChannels);
        SbrOutputMode mode = SbrOutputMode.DualRate;
        if (explicitSbr == true)
        {
            int extension = config!.ExtensionSamplingRate;
            // AudioSpecificConfig.Parse already refuses other ratios (P40) and unset rates (P41); a hand-built configuration must not slip through.
            if (extension == coreRate) mode = SbrOutputMode.Downsampled;
            else if (extension != 2 * coreRate) throw new AacUnsupportedException($"The HE-AAC extension sampling rate {extension} Hz is not supported with a {coreRate} Hz core.");
        }
        bool psOff = config?.Ps == false;
        int channels = coreChannels == 1 && singleSceEligible && !psOff ? 2 : coreChannels;
        int length = mode == SbrOutputMode.DualRate ? 2 * AacDecoder.FrameLength : AacDecoder.FrameLength;
        int rate = mode == SbrOutputMode.DualRate ? 2 * coreRate : coreRate;
        // Errata L1: two output frames of preroll when SBR is active (LC keeps one core frame).
        return new AacOutputFormat(coreRate, rate, length, channels, 2 * length, mode);
    }
}
