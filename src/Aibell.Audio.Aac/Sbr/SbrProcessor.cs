using System.Numerics;
using System.Runtime.InteropServices;

namespace Aibell.Audio.Aac;

/// <summary>
/// The SBR stage after the AAC core (ISO/IEC 14496-3 4.6.18, Figure 4.47 p723), allocated when a format with SBR is committed. Every core channel,
/// including LFE, non-SBR and missing (zeroed) channels, goes through the 32-band analysis; each output channel has its own synthesis bank of the
/// output mode (P23). A core channel owned by a single-channel element with accepted data this frame gets HF generation and adjustment
/// (<see cref="SbrHfChannel"/>), and so do both channels of a channel pair; every other channel takes the upsample-only path: X(k, l) =
/// X_Low(k, l + t_HFAdj) for k &lt; 32, zero above (after the previous frame's overlap, P33).
/// </summary>
/// <remarks>
/// <para>X_Low holds 40 slots: slots 0..7 are the last 8 analysis slots of the previous frame (W′), slots 8..39 this frame's W (p719-720).
/// Reading X from X_Low at slot l + 2 adds 6 slots (384 output samples) to the banks' own 578-sample round trip: 962 in all, the dual-rate delay
/// of Table 1.27.</para>
/// <para>This is the single site of the 16-bit scale (plan §3.1): ×32768 on the analysis input, ÷32768 on the synthesis output. Dual mono
/// (D15) feeds both output banks from the core channel's X, without copying PCM, so PS can later give each its own X.</para>
/// </remarks>
internal sealed class SbrProcessor
{
    /// <summary>Owner slots of SBR elements: channel elements by first output channel (0-7), independent couplings after them (8-11).</summary>
    public const int ElementSlots = 12;

    private const int Slots = 32;
    private const int LowSlots = Slots + SbrConstants.HfGenerationOffset;
    private const int AnalysisBands = QmfAnalysis32.Bands;
    private const int MaxSynthesisBands = QmfSynthesis64.Bands;
    private const float InputScale = 32768f;
    private const float OutputScale = 1f / 32768f;

    private readonly int coreChannels;
    private readonly int outputChannels;
    private readonly int[] sourceOf;
    private readonly QmfAnalysis32[] analysis;
    private readonly float[][] lowRe;
    private readonly float[][] lowIm;
    private readonly SbrHfChannel[] hf;
    private readonly QmfSynthesis64[]? synthesis64;
    private readonly QmfSynthesis32[]? synthesis32;
    private readonly int synthesisBands;
    private readonly float[][] outputs;
    private readonly float[] xRe = new float[MaxSynthesisBands];
    private readonly float[] xIm = new float[MaxSynthesisBands];
    private readonly float[] scaled = new float[Slots];
    private readonly float[] synthesised = new float[MaxSynthesisBands];
    private readonly SbrElement?[] elements = new SbrElement?[ElementSlots];

    // Independently switched coupling channels (plan D9): each has its own analysis, HF and synthesis, created on first use.
    private readonly CouplingPath?[] couplingPaths = new CouplingPath?[ElementSlots - FirstCouplingSlot];
    private readonly float[] silence = new float[Slots * Slots];

    /// <summary>The element slot of the first coupling channel element.</summary>
    public const int FirstCouplingSlot = 8;

    // PS (8.6.4): the mono X matrix band-major with the hybrid look-ahead, and the left/right matrices it renders; null without PS.
    private readonly PsStereo? stereo;

    /// <summary>The PS stereo stage, for tests (null when this processor carries no PS).</summary>
    internal PsStereo? Stereo => stereo;
    private readonly float[]? psRe, psIm, leftRe, leftIm, rightRe, rightIm;
    private bool stereoRan;

    public SbrProcessor(AacOutputFormat format, int coreChannels)
    {
        if (!format.SbrActive) throw new ArgumentException("The SBR stage needs an SBR output format.", nameof(format));
        Format = format;
        // The table grid is 2 × the rate whose tables serve the core (Table 4.82) whatever the output mode (Errata C4, P43): 2 × the core rate for
        // the standard rates, 16,000 Hz for a 7,350 Hz core and 48,000 Hz for a 23,999 Hz one. The output keeps the actual rate.
        GridRate = 2 * SamplingRates.NominalRate(format.CoreRate);
        this.coreChannels = coreChannels;
        outputChannels = format.OutputChannels;
        sourceOf = new int[outputChannels];
        if (coreChannels == 1 && outputChannels == 2)
        {
            Ps = new PsState();
            stereo = new PsStereo();
            psRe = new float[MaxSynthesisBands * PsHybrid.InputStride];
            psIm = new float[MaxSynthesisBands * PsHybrid.InputStride];
            leftRe = new float[MaxSynthesisBands * Slots];
            leftIm = new float[MaxSynthesisBands * Slots];
            rightRe = new float[MaxSynthesisBands * Slots];
            rightIm = new float[MaxSynthesisBands * Slots];
        }
        // Dual mono (D15): a mono core feeds both output channels; otherwise output channel c is core channel c.
        for (int c = 0; c < outputChannels; c++) sourceOf[c] = Math.Min(c, coreChannels - 1);
        analysis = new QmfAnalysis32[coreChannels];
        lowRe = new float[coreChannels][];
        lowIm = new float[coreChannels][];
        hf = new SbrHfChannel[coreChannels];
        for (int c = 0; c < coreChannels; c++)
        {
            analysis[c] = new QmfAnalysis32();
            hf[c] = new SbrHfChannel();
            lowRe[c] = new float[LowSlots * AnalysisBands];
            lowIm[c] = new float[LowSlots * AnalysisBands];
        }
        // Every output channel, LFE included, uses the bank of the output mode (D15, P23): 64 bands at twice the core rate, or the lower 32
        // bands at the core rate (equal-rate SBR, Errata C10).
        bool downsampled = format.Mode == SbrOutputMode.Downsampled;
        synthesisBands = downsampled ? QmfSynthesis32.Bands : QmfSynthesis64.Bands;
        if (downsampled) synthesis32 = new QmfSynthesis32[outputChannels];
        else synthesis64 = new QmfSynthesis64[outputChannels];
        outputs = new float[outputChannels][];
        for (int c = 0; c < outputChannels; c++)
        {
            if (downsampled) synthesis32![c] = new QmfSynthesis32();
            else synthesis64![c] = new QmfSynthesis64();
            outputs[c] = new float[format.OutputFrameLength];
        }
    }

    public AacOutputFormat Format { get; }

    /// <summary>The PS state when a mono core is output as stereo (one eligible SCE with PS not explicitly off, P25, D15); null otherwise.</summary>
    public PsState? Ps { get; }

    public int CoreChannels => coreChannels;

    /// <summary>Whether the 32-band bank synthesises at the core rate (equal-rate SBR).</summary>
    public bool Downsampled => synthesis32 is not null;

    /// <summary>FsSBR of the frequency tables: twice the core rate.</summary>
    public int GridRate { get; }

    /// <summary>The header and table state of the SBR element owned by <paramref name="slot"/>, created on first use (at most 12, at activation time scale).</summary>
    public SbrElement Element(int slot) => elements[slot] ??= new SbrElement();

    public ReadOnlySpan<float> Output(int channel) => outputs[channel];

    /// <summary>The HF state of core channel <paramref name="channel"/>, for tests.</summary>
    internal SbrHfChannel Hf(int channel) => hf[channel];

    /// <summary>
    /// Runs one AAC frame (1024 core samples per channel in ±1) through analysis, HF generation and adjustment where an element has accepted
    /// data, and synthesis. The report says how many channels had HF.
    /// </summary>
    public SbrHfReport Process(float[][] core)
    {
        int history = SbrConstants.HfGenerationOffset * AnalysisBands;
        for (int c = 0; c < coreChannels; c++)
        {
            float[] re = lowRe[c], im = lowIm[c];
            // W′: the last 8 slots of the previous frame become slots 0..7.
            Array.Copy(re, Slots * AnalysisBands, re, 0, history);
            Array.Copy(im, Slots * AnalysisBands, im, 0, history);
            float[] input = core[c];
            QmfAnalysis32 bank = analysis[c];
            for (int l = 0; l < Slots; l++)
            {
                for (int i = 0; i < Slots; i++) scaled[i] = input[l * Slots + i] * InputScale;
                int at = history + l * AnalysisBands;
                bank.Process(scaled, re.AsSpan(at, AnalysisBands), im.AsSpan(at, AnalysisBands));
            }
        }

        // HF for every channel of an element with accepted data (an SCE its slot, a CPE its slot and the next); every other core channel
        // (LFE, a channel element without data, a missing element) takes the fallback path (P23).
        SbrHfReport report = default;
        for (int c = 0; c < coreChannels; c++)
        {
            SbrElement? element = c < 8 ? elements[c] : null;
            if (element is { Accepted: true, HeaderSeen: true } && c + element.ChannelCount <= coreChannels)
            {
                for (int e = 0; e < element.ChannelCount; e++)
                {
                    hf[c + e].Run(lowRe[c + e], lowIm[c + e], element.Tables, element.Header, element.Channels[e], element.PendingReset, ref report);
                }
                element.PendingReset = false;
                c += element.ChannelCount - 1;
            }
            else hf[c].Fallback();
        }

        if (Ps is { Active: true })
        {
            PsFrame frame = Ps.Committed;
            report.PsRendered = true;
            report.PsAbsent = !Ps.Fresh;
            report.PsAbsentAfterGridChange = !Ps.Fresh && frame.GridChanged;
            report.PsPhase = frame.EnableIpdOpd;
            report.PsGrid34 = frame.StereoBands == 34;
            report.PsRb = frame.IccMode >= 3; // as the renderer picks the procedure: icc_mode stays installed while ICC is disabled
            RenderStereo();
        }
        else
        {
            // P49/P50: an inactive PS (fresh, rejected, sought) runs nothing, and a restart begins from cleared histories (D14).
            if (stereoRan) stereo!.Reset();
            stereoRan = false;
            RenderMono();
        }

        // The NaN guard: a frame that is not finite (a runaway gain, a poisoned history) is silenced, and the state that fed it is flushed so
        // the next frame starts clean; the element's rows are no longer trusted (P28).
        for (int oc = 0; oc < outputChannels; oc++)
        {
            if (AllFinite(outputs[oc])) continue;
            Flush(oc);
            report.NanFlushes++;
        }
        return report;
    }

    private void RenderMono()
    {
        for (int l = 0; l < Slots; l++)
        {
            int previousSource = -1;
            for (int oc = 0; oc < outputChannels; oc++)
            {
                int source = sourceOf[oc];
                if (source != previousSource)
                {
                    hf[source].Compose(l, lowRe[source], lowIm[source], xRe, xIm);
                    previousSource = source;
                }
                if (synthesis64 is not null) synthesis64[oc].Process(xRe, xIm, synthesised);
                else synthesis32![oc].Process(xRe, xIm, synthesised);
                int bands = synthesisBands;
                Span<float> destination = outputs[oc].AsSpan(l * bands, bands);
                for (int i = 0; i < bands; i++) destination[i] = synthesised[i] * OutputScale;
            }
        }
    }

    // PS: X of the mono core for slots 0..31, plus X_Low(k, l + 2) for l = 32..37 in the five split bands (the hybrid filters are centred
    // on SBR's look-ahead, 8.A.3), then the stereo path and one bank per channel. A frame without ps_data replays the committed frame
    // (Errata D15, Review G16).
    private void RenderStereo()
    {
        const int stride = PsHybrid.InputStride;
        float[] lr = lowRe[0], li = lowIm[0];
        SbrHfChannel channel = hf[0];
        for (int l = 0; l < Slots; l++)
        {
            channel.Compose(l, lr, li, xRe, xIm);
            for (int k = 0; k < MaxSynthesisBands; k++)
            {
                psRe![k * stride + l] = xRe[k];
                psIm![k * stride + l] = xIm[k];
            }
        }
        for (int l = Slots; l < stride; l++)
        {
            int low = (l + SbrConstants.HfAdjustmentOffset) * AnalysisBands;
            for (int k = 0; k < PsHybrid.SplitBands; k++)
            {
                psRe![k * stride + l] = lr[low + k];
                psIm![k * stride + l] = li[low + k];
            }
        }
        stereo!.Process(psRe, psIm, Ps!.Committed, channel.HighBand, leftRe, leftIm, rightRe, rightIm);
        Ps.Rendered();
        stereoRan = true;
        Synthesise(0, leftRe!, leftIm!);
        Synthesise(1, rightRe!, rightIm!);
    }

    private void Synthesise(int oc, float[] re, float[] im)
    {
        int bands = synthesisBands;
        for (int l = 0; l < Slots; l++)
        {
            for (int k = 0; k < MaxSynthesisBands; k++)
            {
                xRe[k] = re[k * Slots + l];
                xIm[k] = im[k * Slots + l];
            }
            if (synthesis64 is not null) synthesis64[oc].Process(xRe, xIm, synthesised);
            else synthesis32![oc].Process(xRe, xIm, synthesised);
            Span<float> destination = outputs[oc].AsSpan(l * bands, bands);
            for (int i = 0; i < bands; i++) destination[i] = synthesised[i] * OutputScale;
        }
    }

    // x − x is 0 for every finite x and NaN for NaN and ±∞, and NaN survives the sum.
    private static bool AllFinite(ReadOnlySpan<float> samples)
    {
        Vector<float> sum = Vector<float>.Zero;
        ReadOnlySpan<Vector<float>> vectors = MemoryMarshal.Cast<float, Vector<float>>(samples);
        foreach (Vector<float> v in vectors) sum += v - v;
        float total = Vector.Sum(sum);
        for (int i = vectors.Length * Vector<float>.Count; i < samples.Length; i++) total += samples[i] - samples[i];
        return total == 0;
    }

    private void Flush(int outputChannel)
    {
        int source = sourceOf[outputChannel];
        analysis[source].Reset();
        hf[source].Reset();
        Array.Clear(lowRe[source]);
        Array.Clear(lowIm[source]);
        for (int oc = 0; oc < outputChannels; oc++)
        {
            if (sourceOf[oc] != source) continue;
            synthesis64?[oc].Reset();
            synthesis32?[oc].Reset();
            Array.Clear(outputs[oc]);
        }
        stereo?.Reset();
        for (int slot = 0; slot < elements.Length; slot++)
        {
            if (elements[slot] is { } element && slot <= source && source < slot + Math.Max(1, element.ChannelCount)) element.InvalidateRows();
        }
    }

    /// <summary>
    /// Runs the core time signal of the independently switched coupling channel <paramref name="coupling"/> (its order in the block) through its
    /// own analysis, HF (when its element, slot 8 + <paramref name="coupling"/>, accepted data this block; else the fallback path, Errata D7)
    /// and synthesis, like an SCE (plan D9). Call <see cref="AddCoupling"/> afterwards to mix the result into its targets.
    /// </summary>
    public void ProcessCoupling(int coupling, float[] core, ref SbrHfReport report)
    {
        CouplingPath path = couplingPaths[coupling] ??= new CouplingPath(Format.OutputFrameLength, Downsampled);
        path.Used = true;
        path.TargetCount = 0;
        RunCoupling(coupling, path, core, ref report);
    }

    private void RunCoupling(int coupling, CouplingPath path, float[] core, ref SbrHfReport report)
    {
        int history = SbrConstants.HfGenerationOffset * AnalysisBands;
        float[] re = path.LowRe, im = path.LowIm;
        Array.Copy(re, Slots * AnalysisBands, re, 0, history);
        Array.Copy(im, Slots * AnalysisBands, im, 0, history);
        for (int l = 0; l < Slots; l++)
        {
            for (int i = 0; i < Slots; i++) scaled[i] = core[l * Slots + i] * InputScale;
            int at = history + l * AnalysisBands;
            path.Analysis.Process(scaled, re.AsSpan(at, AnalysisBands), im.AsSpan(at, AnalysisBands));
        }
        SbrElement? element = elements[FirstCouplingSlot + coupling];
        if (element is { Accepted: true, HeaderSeen: true, ChannelCount: 1 })
        {
            path.Hf.Run(re, im, element.Tables, element.Header, element.Channels[0], element.PendingReset, ref report);
            element.PendingReset = false;
        }
        else path.Hf.Fallback();
        int bands = synthesisBands;
        for (int l = 0; l < Slots; l++)
        {
            path.Hf.Compose(l, re, im, xRe, xIm);
            if (path.Synthesis64 is not null) path.Synthesis64.Process(xRe, xIm, synthesised);
            else path.Synthesis32!.Process(xRe, xIm, synthesised);
            Span<float> destination = path.Output.AsSpan(l * bands, bands);
            for (int i = 0; i < bands; i++) destination[i] = synthesised[i] * OutputScale;
        }
        if (AllFinite(path.Output)) return;
        path.Reset();
        element?.InvalidateRows();
        report.NanFlushes++;
    }

    /// <summary>
    /// Adds <paramref name="factor"/> × the last <see cref="ProcessCoupling"/> output of <paramref name="coupling"/> to every output channel
    /// that core channel <paramref name="coreChannel"/> feeds: one, or both of a dual mono or PS output (P27). "The time domain mix of an
    /// independently switched CCE is done after SBR decoding" (4.5.2.8.2.2).
    /// </summary>
    public void AddCoupling(int coupling, int coreChannel, float factor)
    {
        CouplingPath path = couplingPaths[coupling]!;
        if (path.TargetCount < path.Targets.Length) path.Targets[path.TargetCount++] = (coreChannel, factor);
        Mix(path, coreChannel, factor);
    }

    private void Mix(CouplingPath path, int coreChannel, float factor)
    {
        float[] contribution = path.Output;
        for (int oc = 0; oc < outputChannels; oc++)
        {
            if (sourceOf[oc] != coreChannel) continue;
            float[] destination = outputs[oc];
            for (int n = 0; n < destination.Length; n++) destination[n] += factor * contribution[n];
        }
    }

    /// <summary>Starts a block's coupling channels: none has run yet.</summary>
    public void BeginCouplings()
    {
        foreach (CouplingPath? path in couplingPaths)
        {
            if (path is not null) path.Used = false;
        }
    }

    /// <summary>
    /// Ends a block's coupling channels: a path whose coupling channel was not in the block starts cold when one comes back (its tail is
    /// dropped, as the core drops a missing coupling channel's filterbank tail).
    /// </summary>
    public void EndCouplings()
    {
        foreach (CouplingPath? path in couplingPaths)
        {
            if (path is null || path.Used) continue;
            path.Reset();
            path.TargetCount = 0;
        }
    }

    /// <summary>
    /// A concealed frame: each coupling channel of the last block runs silence through its path (the fallback path, as its element has no data)
    /// and adds it to the same targets with the same gains, so its QMF tails drain and stay aligned with its targets' (P4).
    /// </summary>
    public void DrainCouplings(ref SbrHfReport report)
    {
        for (int k = 0; k < couplingPaths.Length; k++)
        {
            CouplingPath? path = couplingPaths[k];
            if (path is null || path.TargetCount == 0) continue;
            RunCoupling(k, path, silence, ref report);
            for (int t = 0; t < path.TargetCount; t++) Mix(path, path.Targets[t].Channel, path.Targets[t].Factor);
        }
    }

    /// <summary>Core channel <paramref name="channel"/>'s X_Low buffer (40 slots × 32 bands, real part), for tests.</summary>
    internal float[] LowRe(int channel) => lowRe[channel];

    /// <summary>Clears the decoder memory (QMF histories, W′), keeping the configuration (D11, P7).</summary>
    public void ResetMemory()
    {
        for (int c = 0; c < coreChannels; c++)
        {
            analysis[c].Reset();
            hf[c].Reset();
            Array.Clear(lowRe[c]);
            Array.Clear(lowIm[c]);
        }
        for (int c = 0; c < outputChannels; c++)
        {
            synthesis64?[c].Reset();
            synthesis32?[c].Reset();
            Array.Clear(outputs[c]);
        }
        foreach (CouplingPath? path in couplingPaths) path?.Reset();
        Ps?.Reset();
        stereo?.Reset();
        stereoRan = false;
        // P7: the configuration (last header, tables) is kept, but HF waits for the next usable header, which is treated as a reset (D2);
        // the predictor rows go too (P28).
        foreach (SbrElement? element in elements)
        {
            if (element is null) continue;
            element.HeaderSeen = false;
            element.InvalidateRows();
        }
    }

    /// <summary>A block was lost or concealed: no element's last rows can predict the next frame (P28). Returns how many elements lost trusted rows.</summary>
    public int InvalidateHistory()
    {
        int cleared = 0;
        foreach (SbrElement? element in elements)
        {
            if (element is not null && element.InvalidateRows()) cleared++;
        }
        foreach (SbrHfChannel channel in hf) channel.InvalidateHistory();
        foreach (CouplingPath? path in couplingPaths) path?.Hf.InvalidateHistory();
        return cleared;
    }

    /// <summary>
    /// Keys the element at <paramref name="slot"/> to the kind of its owner (P61): a change of kind (SCE ↔ CPE) resets that element (no header,
    /// untrusted rows) and the HF state of its channels. A tag change at the same slot and kind keeps history. True when it reset.
    /// </summary>
    public bool Claim(int slot, OwnerKind kind)
    {
        SbrElement element = Element(slot);
        if (element.Kind == kind) return false;
        bool changed = element.Kind != OwnerKind.None;
        element.Kind = kind;
        if (!changed) return false;
        element.HeaderSeen = false;
        element.InvalidateRows();
        if (slot >= FirstCouplingSlot) couplingPaths[slot - FirstCouplingSlot]?.Hf.Reset();
        else for (int c = slot; c < Math.Min(slot + 2, coreChannels); c++) hf[c].Reset();
        return true;
    }

    /// <summary>Starts a block: no element has accepted SBR data yet.</summary>
    public void BeginFrame()
    {
        foreach (SbrElement? element in elements)
        {
            if (element is not null) element.Accepted = false;
        }
    }

    /// <summary>Ends a block: an element without accepted data this block has no trusted rows for the next one. Returns how many lost them.</summary>
    public int EndFrame()
    {
        int cleared = 0;
        foreach (SbrElement? element in elements)
        {
            if (element is not null && !element.Accepted && element.InvalidateRows()) cleared++;
        }
        return cleared;
    }

    /// <summary>Zeroes the last frame's output without touching any state (a block rejected after it was decoded).</summary>
    public void Silence()
    {
        foreach (float[] output in outputs) Array.Clear(output);
    }

    // One independently switched coupling channel's own SBR path (plan D9): about 145 KB, like a channel.
    private sealed class CouplingPath
    {
        public readonly QmfAnalysis32 Analysis = new();
        public readonly SbrHfChannel Hf = new();
        public readonly float[] LowRe = new float[LowSlots * AnalysisBands];
        public readonly float[] LowIm = new float[LowSlots * AnalysisBands];
        public readonly QmfSynthesis64? Synthesis64;
        public readonly QmfSynthesis32? Synthesis32;
        public readonly float[] Output;

        // The targets of the last block (core channel, gain), for a concealed frame; at most 8 targets of 2 channels each.
        public readonly (int Channel, float Factor)[] Targets = new (int, float)[16];
        public int TargetCount;
        public bool Used;

        public CouplingPath(int frameLength, bool downsampled)
        {
            if (downsampled) Synthesis32 = new QmfSynthesis32();
            else Synthesis64 = new QmfSynthesis64();
            Output = new float[frameLength];
        }

        public void Reset()
        {
            Analysis.Reset();
            Hf.Reset();
            Array.Clear(LowRe);
            Array.Clear(LowIm);
            Synthesis64?.Reset();
            Synthesis32?.Reset();
            Array.Clear(Output);
        }
    }
}

/// <summary>
/// One SBR element's header state (plan D2, P31): the last header, whether a usable one applies, and the live tables. A header is built into
/// <see cref="Staging"/> and copied to <see cref="Tables"/> only when it passes every requirement.
/// </summary>
internal sealed class SbrElement
{
    public SbrHeader Header;

    /// <summary>A usable header applies: HF may run (from S5). False at start, after Reset and after a failed header.</summary>
    public bool HeaderSeen;

    public readonly SbrFrequencyTables Tables = new();

    public readonly SbrFrequencyTables Staging = new();

    /// <summary>The committed channels: this frame's accepted data and the predictor base of the next frame.</summary>
    public SbrChannel[] Channels = [new(), new()];

    /// <summary>The working channels a payload is parsed and decoded into; swapped with <see cref="Channels"/> on acceptance (P31).</summary>
    public SbrChannel[] Work = [new(), new()];

    /// <summary>The committed frame was coupled (channel 1 holds balance indices).</summary>
    public bool Coupling;

    /// <summary>A payload of this element was accepted in the current block (P20: later duplicates are skipped).</summary>
    public bool Accepted;

    /// <summary>The channel count of the accepted payload (1 for an SCE, 2 for a CPE).</summary>
    public int ChannelCount;

    /// <summary>The kind of element that owns this slot's SBR data (P61).</summary>
    public OwnerKind Kind;

    /// <summary>Some payload of this element has been committed (for the coupling-switch count).</summary>
    public bool Committed;

    /// <summary>A header reset since the last HF frame: the next HF frame refills G_Temp/Q_Temp and restarts the noise phase (p731-732).</summary>
    public bool PendingReset;

    /// <summary>Commits the working channels: they become the committed frame and the trusted predictor rows.</summary>
    public void Commit(int channels, bool coupling)
    {
        for (int c = 0; c < channels; c++)
        {
            SbrChannel previous = Channels[c];
            SbrChannel next = Work[c];
            Array.Copy(previous.InvfMode, next.PreviousInvfMode, next.PreviousInvfMode.Length);
            next.EnvelopeRowValid = true;
            next.NoiseRowValid = true;
            Channels[c] = next;
            Work[c] = previous;
        }
        Coupling = coupling;
        ChannelCount = channels;
        Accepted = true;
        Committed = true;
    }

    /// <summary>Marks every channel's rows untrusted; true when some were trusted.</summary>
    public bool InvalidateRows()
    {
        bool any = false;
        foreach (SbrChannel channel in Channels)
        {
            any |= channel.EnvelopeRowValid || channel.NoiseRowValid;
            channel.EnvelopeRowValid = false;
            channel.NoiseRowValid = false;
        }
        return any;
    }
}
