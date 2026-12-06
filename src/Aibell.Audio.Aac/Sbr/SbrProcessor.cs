namespace Aibell.Audio.Aac;

/// <summary>
/// The SBR stage after the AAC core (ISO/IEC 14496-3 4.6.18, Figure 4.47 p723), allocated when a format with SBR is committed. Every core channel,
/// including LFE, non-SBR and missing (zeroed) channels, goes through the 32-band analysis; each output channel has its own synthesis bank of the
/// output mode (P23). This slice (S2) produces the upsample-only path: X(k, l) = X_Low(k, l + t_HFAdj) for k &lt; 32, zero above.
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
    private const int Slots = 32;
    private const int LowSlots = Slots + SbrConstants.HfGenerationOffset;
    private const int AnalysisBands = QmfAnalysis32.Bands;
    private const int SynthesisBands = QmfSynthesis64.Bands;
    private const float InputScale = 32768f;
    private const float OutputScale = 1f / 32768f;

    private readonly int coreChannels;
    private readonly int outputChannels;
    private readonly int[] sourceOf;
    private readonly QmfAnalysis32[] analysis;
    private readonly float[][] lowRe;
    private readonly float[][] lowIm;
    private readonly QmfSynthesis64[] synthesis;
    private readonly float[][] outputs;
    private readonly float[] xRe = new float[SynthesisBands];
    private readonly float[] xIm = new float[SynthesisBands];
    private readonly float[] scaled = new float[Slots];
    private readonly float[] synthesised = new float[SynthesisBands];

    public SbrProcessor(AacOutputFormat format, int coreChannels)
    {
        if (format.Mode != SbrOutputMode.DualRate) throw new AacUnsupportedException("Equal-rate (downsampled) HE-AAC is not supported yet.");
        Format = format;
        this.coreChannels = coreChannels;
        outputChannels = format.OutputChannels;
        sourceOf = new int[outputChannels];
        // Dual mono (D15): a mono core feeds both output channels; otherwise output channel c is core channel c.
        for (int c = 0; c < outputChannels; c++) sourceOf[c] = Math.Min(c, coreChannels - 1);
        analysis = new QmfAnalysis32[coreChannels];
        lowRe = new float[coreChannels][];
        lowIm = new float[coreChannels][];
        for (int c = 0; c < coreChannels; c++)
        {
            analysis[c] = new QmfAnalysis32();
            lowRe[c] = new float[LowSlots * AnalysisBands];
            lowIm[c] = new float[LowSlots * AnalysisBands];
        }
        synthesis = new QmfSynthesis64[outputChannels];
        outputs = new float[outputChannels][];
        for (int c = 0; c < outputChannels; c++)
        {
            synthesis[c] = new QmfSynthesis64();
            outputs[c] = new float[format.OutputFrameLength];
        }
    }

    public AacOutputFormat Format { get; }

    public int CoreChannels => coreChannels;

    public ReadOnlySpan<float> Output(int channel) => outputs[channel];

    /// <summary>Runs one AAC frame (1024 core samples per channel in ±1) through analysis and the upsample-only synthesis.</summary>
    public void Process(float[][] core)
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

        for (int l = 0; l < Slots; l++)
        {
            int previousSource = -1;
            for (int oc = 0; oc < outputChannels; oc++)
            {
                int source = sourceOf[oc];
                if (source != previousSource)
                {
                    int at = (l + SbrConstants.HfAdjustmentOffset) * AnalysisBands;
                    lowRe[source].AsSpan(at, AnalysisBands).CopyTo(xRe);
                    lowIm[source].AsSpan(at, AnalysisBands).CopyTo(xIm);
                    previousSource = source;
                }
                synthesis[oc].Process(xRe, xIm, synthesised);
                Span<float> destination = outputs[oc].AsSpan(l * SynthesisBands, SynthesisBands);
                for (int i = 0; i < SynthesisBands; i++) destination[i] = synthesised[i] * OutputScale;
            }
        }
    }

    /// <summary>Clears the decoder memory (QMF histories, W′), keeping the configuration (D11, P7).</summary>
    public void ResetMemory()
    {
        for (int c = 0; c < coreChannels; c++)
        {
            analysis[c].Reset();
            Array.Clear(lowRe[c]);
            Array.Clear(lowIm[c]);
        }
        for (int c = 0; c < outputChannels; c++)
        {
            synthesis[c].Reset();
            Array.Clear(outputs[c]);
        }
    }

    /// <summary>Zeroes the last frame's output without touching any state (a block rejected after it was decoded).</summary>
    public void Silence()
    {
        foreach (float[] output in outputs) Array.Clear(output);
    }
}
