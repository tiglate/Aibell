namespace Aibell.Audio.Wma;

/// <summary>
/// The WMA Standard (v1, tag 0x0160, and v2, tag 0x0161) elementary-stream decoder of clause 6: it takes B-byte codec packets in order and
/// produces F samples per channel for every completed frame, as planar floats in +/-1. The first frame after construction or <see cref="Reset"/>
/// only primes the overlap and produces nothing (Annex B: n packets of one frame give (n - 1) F samples).
/// </summary>
internal sealed class WmaStandardDecoder
{
    private const int MaxChannels = 2;
    private const int NoiseLength = 8192;
    private const float PcmScale = -1f / 32768f;

    /// <summary>
    /// Frames of decoder delay: the buffer of frame f is presented at sample (f - OutputDelay) F, the first OutputDelay frames are dropped and
    /// the last overlap tail is drained at the end (the Annex B alignment).
    /// </summary>
    public const int OutputDelay = 2;

    private static readonly PrefixCode[] SpectralCodes = BuildSpectral();
    private static readonly PrefixCode ExponentCode = new(WmaTables.Exponent.Codes, WmaTables.Exponent.Lengths);
    private static readonly PrefixCode NoiseGainCode = new(WmaTables.NoiseGain.Codes, WmaTables.NoiseGain.Lengths);
    private static readonly float[] UnitNoise = BuildNoise();

    private readonly int version;
    private readonly int channels;
    private readonly int sampleRate;
    private readonly int frameLength;
    private readonly int frameBits;
    private readonly int packetBytes;
    private readonly bool differentialExponents;
    private readonly bool reservoir;
    private readonly bool variableBlocks;
    private readonly int maxBlockIndex;
    private readonly int blockIndexBits;
    private readonly int continuationBits;
    private readonly bool noiseMode;
    private readonly float noiseAmplitude;
    private readonly int bank;
    private readonly int codedStart;
    private readonly BlockLayout[] layouts;

    // Per channel: the frame buffer (2F: the current frame and the overlap tail), the retained envelope and its block index and maximum.
    private readonly float[][] frame;
    private readonly float[][] envelope;
    private readonly int[] envelopeIndex;
    private readonly float[] envelopeMax;
    private readonly bool[] envelopeValid;

    // Per-block scratch.
    private readonly bool[] coded = new bool[MaxChannels];
    private readonly bool[][] noiseMarked;
    private readonly int[][] noiseGain;
    private readonly int[][] coefficients;
    private readonly float[][] spectrum;
    private readonly bool[] spectrumUsed = new bool[MaxChannels];
    private readonly float[] mapped;
    private readonly float[] imdctOutput;
    private readonly float[] windowScratch;

    private int previousIndex;
    private int currentIndex;
    private int nextIndex;
    private bool blockReset = true;
    private int noisePosition;
    private int framesToDrop = OutputDelay;
    private bool drained;

    // The unfinished frame at the end of the last packet (reservoir mode), with bit positions in suffix.
    private const int MaxSuffixBytes = 1 << 20;
    private byte[] suffix;
    private int suffixStart;
    private int suffixEnd;
    private bool suffixValid;

    public WmaStandardDecoder(WmaFormat format)
    {
        if (!format.IsStandard) throw new NotSupportedException($"WMA: format tag 0x{format.Tag:X4} is not WMA Standard.");
        if (format.Channels is < 1 or > MaxChannels) throw new NotSupportedException($"WMA: {format.Channels} channels (Standard carries one or two).");
        if (format.SampleRate <= 0 || format.SampleRate > 192000) throw new InvalidDataException("WMA: the sample rate is out of range.");
        if (format.BlockAlign <= 0) throw new InvalidDataException("WMA: the codec block alignment is zero.");
        if (format.AverageBytesPerSecond <= 0) throw new InvalidDataException("WMA: the nominal bit rate is zero.");
        version = format.Tag == WmaFormat.TagStandardV1 ? 1 : 2;
        channels = format.Channels;
        sampleRate = format.SampleRate;
        packetBytes = format.BlockAlign;
        int options = format.Options;
        differentialExponents = (options & 1) != 0;
        reservoir = (options & 2) != 0;
        variableBlocks = (options & 4) != 0;

        // Table 10.
        frameLength = sampleRate <= 16000 ? 512 : sampleRate <= 22050 ? 1024 : sampleRate <= 32000 ? (version == 1 ? 1024 : 2048) : 2048;
        frameBits = Log2(frameLength);

        long rate = 8L * format.AverageBytesPerSecond;
        double b = rate / ((double)channels * sampleRate);
        double bs = channels == 2 ? 1.6 * b : b;

        if (variableBlocks)
        {
            int u2 = (options >> 3) & 3;
            int i = rate / channels >= 32000 ? 1 : 0;
            maxBlockIndex = Math.Min(frameBits - 7, 1 + u2 + i * 2);
            blockIndexBits = Log2(maxBlockIndex) + 1;
        }

        // 6.2.
        int j = Math.Max(1, (int)Math.Floor(b * frameLength / 8 + 0.5));
        continuationBits = Log2(j) + 5;

        // 6.4 and Table 14.
        double factor = NoiseFactor(version, sampleRate, b, bs, out noiseMode);
        noiseAmplitude = differentialExponents ? 0.02f : 0.04f;

        // 6.6.
        bank = sampleRate >= 32000 && bs < 1.16 ? (bs < 0.72 ? 0 : 1) : 2;
        codedStart = version == 1 ? 3 : 0;

        layouts = new BlockLayout[maxBlockIndex + 1];
        for (int h = 0; h <= maxBlockIndex; h++) layouts[h] = new BlockLayout(this, h, factor);

        frame = new float[channels][];
        envelope = new float[channels][];
        envelopeIndex = new int[channels];
        envelopeMax = new float[channels];
        envelopeValid = new bool[channels];
        noiseMarked = new bool[channels][];
        noiseGain = new int[channels][];
        coefficients = new int[channels][];
        spectrum = new float[channels][];
        int maxNoiseBands = 0;
        foreach (BlockLayout layout in layouts) maxNoiseBands = Math.Max(maxNoiseBands, layout.NoiseBandCount);
        for (int c = 0; c < channels; c++)
        {
            frame[c] = new float[2 * frameLength];
            envelope[c] = new float[frameLength];
            noiseMarked[c] = new bool[maxNoiseBands];
            noiseGain[c] = new int[maxNoiseBands];
            coefficients[c] = new int[frameLength];
            spectrum[c] = new float[frameLength];
        }
        mapped = new float[frameLength];
        imdctOutput = new float[2 * frameLength];
        windowScratch = new float[2 * frameLength];
        suffix = new byte[2 * packetBytes + 8];
        Output = new float[channels][];
        for (int c = 0; c < channels; c++) Output[c] = new float[16 * frameLength];
    }

    public int Channels => channels;

    public int SampleRate => sampleRate;

    /// <summary>F: samples per channel in one frame.</summary>
    public int FrameLength => frameLength;

    /// <summary>B: bytes in one codec packet.</summary>
    public int PacketBytes => packetBytes;

    // Stream geometry, for tests that write bitstreams.
    internal int Version => version;

    internal int MaxBlockIndex => maxBlockIndex;

    internal int BlockIndexBits => blockIndexBits;

    internal bool NoiseMode => noiseMode;

    internal int Bank => bank;

    internal int CodedStart => codedStart;

    internal bool DifferentialExponents => differentialExponents;

    internal (int[] BandEdges, int CodedEnd, int[] NoiseStart, int[] NoiseEnd) Layout(int h) =>
        (layouts[h].BandEdges, layouts[h].CodedEnd, layouts[h].NoiseBandStart, layouts[h].NoiseBandEnd);

    /// <summary>
    /// True for variable blocks without the reservoir: the block length state is sent only at the stream start and then carries from frame to
    /// frame, so resuming at a packet needs the <see cref="BlockState"/> recorded there.
    /// </summary>
    public bool CarriesBlockState => variableBlocks && !reservoir;

    /// <summary>The block length state the next frame starts from (current and next block index), or -1 when the next frame sends it.</summary>
    public int BlockState => blockReset ? -1 : currentIndex << 8 | nextIndex;

    /// <summary>W: the width of a superframe's continuation length (6.2).</summary>
    public int ContinuationBits => continuationBits;

    /// <summary>True when frames may continue across packets (option bit 1).</summary>
    public bool UsesReservoir => reservoir;

    /// <summary>The decoded samples of the last <see cref="DecodePacket"/>, planar, <see cref="OutputFrames"/> per channel.</summary>
    public float[][] Output { get; }

    public int OutputFrames { get; private set; }

    /// <summary>
    /// Forgets every carried state (overlap, envelopes, block lengths, reservoir tail), as after a seek: the next <see cref="OutputDelay"/> frames
    /// are dropped again, so the first frame decoded after the reset is presented from its own start (sample 0 of the next output).
    /// <paramref name="blockState"/>, a <see cref="BlockState"/> recorded at the packet decoding resumes from, restores the block lengths of a
    /// stream that only sends them at its start (<see cref="CarriesBlockState"/>).
    /// </summary>
    public void Reset(int blockState = -1)
    {
        for (int c = 0; c < channels; c++)
        {
            Array.Clear(frame[c]);
            envelopeValid[c] = false;
        }
        previousIndex = 0;
        if (blockState >= 0)
        {
            currentIndex = blockState >> 8;
            nextIndex = blockState & 0xFF;
            blockReset = false;
        }
        else
        {
            currentIndex = nextIndex = 0;
            blockReset = true;
        }
        noisePosition = 0;
        framesToDrop = OutputDelay;
        drained = false;
        suffixValid = false;
        OutputFrames = 0;
    }

    /// <summary>At the end of the stream: presents the remaining overlap tail as one last frame (once); false when there is nothing to give.</summary>
    public bool Drain()
    {
        OutputFrames = 0;
        if (drained || framesToDrop > 0 || OutputDelay < 2) return false;
        drained = true;
        for (int c = 0; c < channels; c++) frame[c].AsSpan(0, frameLength).CopyTo(Output[c]);
        OutputFrames = 1;
        return true;
    }

    /// <summary>
    /// The count K of a reservoir packet (Table 12): the frames that complete in it, a continuation from the previous packet included. One for a
    /// packet without the reservoir.
    /// </summary>
    public int CompletedFrames(ReadOnlySpan<byte> packet)
    {
        if (!reservoir) return 1;
        if (packet.Length < 1) return 0;
        return packet[0] & 0x0F;
    }

    /// <summary>Decodes one codec packet (B bytes). Throws <see cref="InvalidDataException"/> on damaged data, after which the caller should <see cref="Reset"/>.</summary>
    public void DecodePacket(ReadOnlySpan<byte> packet)
    {
        OutputFrames = 0;
        if (packet.Length < packetBytes) throw new InvalidDataException("WMA: short codec packet.");
        packet = packet[..packetBytes];
        int packetEnd = packetBytes * 8;
        if (!reservoir)
        {
            // Without the reservoir the block length state carries from frame to frame; only the stream start (or a reset) sends it in full.
            WmaBitReader single = new(packet, 0, packetEnd);
            DecodeFrame(ref single, 0);
            return;
        }

        WmaBitReader header = new(packet, 0, packetEnd);
        header.Skip(4);
        int count = (int)header.Read(4);
        if (count == 0)
        {
            // Nothing completes here: the whole packet continues the pending frame.
            if (suffixValid) Append(packet, 8, packetEnd - 8);
            return;
        }
        int continuation = (int)header.Read(continuationBits);
        int framesStart = header.Position + continuation;
        if (framesStart > packetEnd) throw new InvalidDataException("WMA: the continuation runs past the packet.");
        if (suffixValid)
        {
            Append(packet, header.Position, continuation);
            suffixValid = false;
            if (suffixEnd > suffixStart)
            {
                WmaBitReader old = new(suffix, suffixStart, suffixEnd);
                DecodeFrame(ref old, 0);
            }
        }
        WmaBitReader reader = new(packet, framesStart, packetEnd);
        // Only the first new frame of the packet resets the block lengths; a frame continued into the next packet carries them on.
        if (count > 1) blockReset = true;
        for (int k = 1; k < count; k++) DecodeFrame(ref reader, 0);
        int rest = packetEnd - reader.Position;
        suffixStart = reader.Position & 7;
        suffixEnd = suffixStart;
        Array.Clear(suffix);
        Append(packet, reader.Position, rest);
        suffixValid = true;
    }

    // Appends bits [start, start + count) of source to the pending suffix.
    private void Append(ReadOnlySpan<byte> source, int start, int count)
    {
        if (suffixEnd + count > suffix.Length * 8)
        {
            int needed = (suffixEnd + count + 7) / 8;
            if (needed > MaxSuffixBytes) throw new InvalidDataException("WMA: a frame continues for longer than the reservoir allows.");
            Array.Resize(ref suffix, Math.Max(needed, 2 * suffix.Length));
        }
        for (int i = 0; i < count; i++)
        {
            int s = start + i;
            int bit = (source[s >> 3] >> (7 - (s & 7))) & 1;
            int d = suffixEnd + i;
            if (bit != 0) suffix[d >> 3] |= (byte)(0x80 >> (d & 7));
        }
        suffixEnd += count;
    }

    private void DecodeFrame(ref WmaBitReader reader, int origin)
    {
        int offset = 0;
        while (offset < frameLength) offset += DecodeBlock(ref reader, origin, offset);
        if (offset != frameLength) throw new InvalidDataException("WMA: the block lengths do not add up to the frame length.");
        if (framesToDrop > 0)
        {
            framesToDrop--;
        }
        else
        {
            for (int c = 0; c < channels; c++) frame[c].AsSpan(0, frameLength).CopyTo(Output[c].AsSpan(OutputFrames * frameLength));
            OutputFrames++;
        }
        for (int c = 0; c < channels; c++)
        {
            float[] buffer = frame[c];
            buffer.AsSpan(frameLength, frameLength).CopyTo(buffer);
            Array.Clear(buffer, frameLength, frameLength);
        }
    }

    // Table 13. Returns the block length N.
    private int DecodeBlock(ref WmaBitReader reader, int origin, int offset)
    {
        if (variableBlocks)
        {
            if (blockReset)
            {
                previousIndex = ReadBlockIndex(ref reader);
                currentIndex = ReadBlockIndex(ref reader);
                blockReset = false;
            }
            else
            {
                previousIndex = currentIndex;
                currentIndex = nextIndex;
            }
            nextIndex = ReadBlockIndex(ref reader);
        }
        BlockLayout layout = layouts[currentIndex];
        int n = layout.Length;
        if (offset + n > frameLength) throw new InvalidDataException("WMA: a block runs past the end of its frame.");

        bool midSide = channels == 2 && reader.ReadFlag();
        bool any = false;
        for (int c = 0; c < channels; c++)
        {
            coded[c] = reader.ReadFlag();
            any |= coded[c];
            spectrumUsed[c] = false;
        }

        if (any)
        {
            int gain = 1;
            while (true)
            {
                int digit = (int)reader.Read(7);
                gain += digit;
                if (digit < 127) break;
            }

            if (noiseMode) ReadNoise(ref reader, layout);
            ReadEnvelopes(ref reader, layout);

            for (int c = 0; c < channels; c++)
            {
                if (coded[c]) ReadCoefficients(ref reader, layout, c, gain, midSide);
                if (version == 1 && channels == 2) reader.AlignFrom(origin);
            }

            for (int c = 0; c < channels; c++)
            {
                if (!coded[c]) continue;
                if (envelopeValid[c])
                {
                    Reconstruct(layout, c, gain);
                }
                else
                {
                    Array.Clear(spectrum[c], 0, n);
                }
                spectrumUsed[c] = true;
            }

            if (midSide) ToLeftRight(n);
        }

        int previous = frameLength >> previousIndex;
        int next = frameLength >> nextIndex;
        for (int c = 0; c < channels; c++)
        {
            if (spectrumUsed[c]) Synthesize(layout, c, offset, previous, next);
        }
        return n;
    }

    private int ReadBlockIndex(ref WmaBitReader reader)
    {
        int index = (int)reader.Read(blockIndexBits);
        if (index > maxBlockIndex) throw new InvalidDataException("WMA: block size index out of range.");
        return index;
    }

    // Table 13 order 5: flags for every coded channel, then the gains of the marked bands channel by channel.
    private void ReadNoise(ref WmaBitReader reader, BlockLayout layout)
    {
        int bands = layout.NoiseBandCount;
        for (int c = 0; c < channels; c++)
        {
            if (!coded[c]) continue;
            for (int j = 0; j < bands; j++) noiseMarked[c][j] = reader.ReadFlag();
        }
        for (int c = 0; c < channels; c++)
        {
            if (!coded[c]) continue;
            bool first = true;
            int value = 0;
            for (int j = 0; j < bands; j++)
            {
                if (!noiseMarked[c][j]) continue;
                if (first)
                {
                    value = (int)reader.Read(7) - 19;
                    first = false;
                }
                else
                {
                    value += WmaTables.NoiseGain.Deltas[NoiseGainCode.Read(ref reader)];
                }
                noiseGain[c][j] = value;
            }
        }
    }

    private void ReadEnvelopes(ref WmaBitReader reader, BlockLayout layout)
    {
        bool refresh = layout.Index == 0 || reader.ReadFlag();
        Span<double> lsp = stackalloc double[10];
        for (int c = 0; c < channels; c++)
        {
            if (!coded[c]) continue;
            // A reused envelope that was never received (right after a seek) leaves the channel silent for this block.
            if (!refresh) continue;
            float[] values = envelope[c];
            int n = layout.Length;
            float max = 0;
            if (differentialExponents)
            {
                int[] edges = layout.BandEdges;
                int exponent = version == 1 ? 10 + (int)reader.Read(5) : 36;
                for (int band = 0; band + 1 < edges.Length; band++)
                {
                    if (version == 2 || band > 0) exponent += WmaTables.Exponent.Deltas[ExponentCode.Read(ref reader)];
                    float value = (float)Math.Pow(10, exponent / 16.0);
                    values.AsSpan(edges[band], edges[band + 1] - edges[band]).Fill(value);
                    max = Math.Max(max, value);
                }
            }
            else
            {
                for (int k = 0; k < 10; k++)
                {
                    int width = k is 0 or 8 or 9 ? 3 : 4;
                    lsp[k] = WmaTables.Lsp[k][reader.Read(width)];
                }
                for (int i = 0; i < n; i++)
                {
                    double w = 2 * Math.Cos(Math.PI * i / frameLength);
                    double p = 0.5, q = 0.5;
                    for (int k = 0; k < 5; k++)
                    {
                        p *= w - lsp[2 * k + 1];
                        q *= w - lsp[2 * k];
                    }
                    double sum = p * p * (2 - w) + q * q * (2 + w);
                    float value = (float)Math.Pow(Math.Max(sum, 1e-30), -0.25);
                    values[i] = value;
                    max = Math.Max(max, value);
                }
            }
            envelopeIndex[c] = layout.Index;
            envelopeMax[c] = max;
            envelopeValid[c] = true;
        }
    }

    // 6.6: run/level symbols into the explicitly coded positions of [codedStart, codedEnd) that no marked noise band takes.
    private void ReadCoefficients(ref WmaBitReader reader, BlockLayout layout, int c, int gain, bool midSide)
    {
        int fill = layout.CodedEnd - codedStart;
        if (noiseMode)
        {
            for (int j = 0; j < layout.NoiseBandCount; j++)
            {
                if (noiseMarked[c][j]) fill -= layout.NoiseBandEnd[j] - layout.NoiseBandStart[j];
            }
        }
        int[] q = coefficients[c];
        Array.Clear(q, 0, Math.Max(0, fill));
        PrefixCode code = SpectralCodes[2 * bank + (midSide && c == 1 ? 1 : 0)];
        var table = WmaTables.Spectral[2 * bank + (midSide && c == 1 ? 1 : 0)];
        int magnitudeBits = gain < 15 ? 13 : gain < 32 ? 12 : gain < 40 ? 11 : gain < 45 ? 10 : 9;
        int cursor = 0;
        while (cursor < fill)
        {
            int symbol = code.Read(ref reader);
            if (symbol == 1) break;
            int run, magnitude;
            if (symbol == 0)
            {
                magnitude = (int)reader.Read(magnitudeBits);
                run = (int)reader.Read(frameBits);
            }
            else
            {
                run = table.Runs[symbol];
                magnitude = table.Magnitudes[symbol];
            }
            bool positive = reader.ReadFlag();
            cursor += run;
            if (cursor >= fill) throw new InvalidDataException("WMA: a coefficient run passes the end of the coded region.");
            q[cursor++] = positive ? magnitude : -magnitude;
        }
    }

    // 6.7: spectral values of coded channel c into spectrum[c][0..N).
    private void Reconstruct(BlockLayout layout, int c, int gain)
    {
        int n = layout.Length;
        float[] x = spectrum[c];
        int[] q = coefficients[c];
        float max = envelopeMax[c];
        double d = layout.Norm * Math.Pow(10, gain / 20.0) / max;
        int start = codedStart, end = layout.CodedEnd;

        if (!noiseMode)
        {
            MapSpan(c, layout.Index, 0, n, 0);
            Array.Clear(x, 0, n);
            // The envelope pointer starts at the first coded bin, so v1 (coded from bin 3) scales coefficient j by envelope value j, not j + 3:
            // the reference decoder's behaviour, which the spec's "q_i E_i D" does not spell out (docs/modernization/wma.md, D-v1-pointer).
            for (int i = start; i < end; i++) x[i] = (float)(q[i - start] * mapped[i - start] * d);
            return;
        }

        // Spans: below the region, explicit runs and marked bands inside it, beyond it; the envelope pointer advances per span.
        int pointer = MapSpan(c, layout.Index, 0, start, 0);
        int bin = start;
        for (int j = 0; j <= layout.NoiseBandCount; j++)
        {
            bool marked = j < layout.NoiseBandCount && noiseMarked[c][j];
            int spanEnd = j < layout.NoiseBandCount ? layout.NoiseBandStart[j] : end;
            if (j < layout.NoiseBandCount && !marked) continue;
            if (spanEnd > bin) pointer = MapSpan(c, layout.Index, bin, spanEnd - bin, pointer);
            bin = spanEnd;
            if (marked)
            {
                int bandEnd = layout.NoiseBandEnd[j];
                pointer = MapSpan(c, layout.Index, bin, bandEnd - bin, pointer);
                bin = bandEnd;
            }
        }
        MapSpan(c, layout.Index, end, n - end, pointer);

        // The last marked band: its mean squared envelope normalizes every marked band.
        int last = -1;
        for (int j = 0; j < layout.NoiseBandCount; j++)
        {
            if (noiseMarked[c][j]) last = j;
        }
        double lastEnergy = last >= 0 ? MeanSquare(layout.NoiseBandStart[last], layout.NoiseBandEnd[last]) : 1;

        float amplitude = noiseAmplitude;
        int k = 0;
        for (int i = 0; i < start; i++) x[i] = (float)(NextNoise(amplitude) * mapped[i] * d);
        int band = 0;
        for (int i = start; i < end;)
        {
            while (band < layout.NoiseBandCount && layout.NoiseBandEnd[band] <= i) band++;
            if (band < layout.NoiseBandCount && noiseMarked[c][band] && i >= layout.NoiseBandStart[band])
            {
                int bandStart = layout.NoiseBandStart[band], bandEnd = layout.NoiseBandEnd[band];
                double energy = MeanSquare(bandStart, bandEnd);
                double scale = layout.Norm * Math.Sqrt(lastEnergy > 0 ? energy / lastEnergy : 0) * Math.Pow(10, noiseGain[c][band] / 20.0) / (max * amplitude);
                for (; i < bandEnd; i++) x[i] = (float)(NextNoise(amplitude) * mapped[i] * scale);
                continue;
            }
            x[i] = (float)((q[k++] + NextNoise(amplitude)) * mapped[i] * d);
            i++;
        }
        double beyond = end > 0 ? mapped[end - 1] * d : 0;
        for (int i = end; i < n; i++) x[i] = (float)(NextNoise(amplitude) * beyond);
    }

    private double MeanSquare(int start, int end)
    {
        double sum = 0;
        for (int i = start; i < end; i++) sum += (double)mapped[i] * mapped[i];
        return end > start ? sum / (end - start) : 0;
    }

    private float NextNoise(float amplitude)
    {
        float value = UnitNoise[noisePosition] * amplitude;
        noisePosition = (noisePosition + 1) & (NoiseLength - 1);
        return value;
    }

    // 6.3: the retained envelope (block index he) on bins [start, start + length) of block index h, the pointer advancing by the same scaling.
    private int MapSpan(int c, int h, int start, int length, int pointer)
    {
        float[] source = envelope[c];
        int he = envelopeIndex[c];
        int limit = (frameLength >> he) - 1;
        for (int k = 0; k < length; k++)
        {
            int index = pointer + Scale(k, h, he);
            mapped[start + k] = source[Math.Min(index, limit)];
        }
        return pointer + Scale(length, h, he);
    }

    private static int Scale(int value, int h, int he) => h >= he ? value << (h - he) : value >> (he - h);

    // 6.7: ordinary left and right are M + S and M - S; a missing mid is zero and a missing side leaves both channels the mid.
    private void ToLeftRight(int n)
    {
        float[] m = spectrum[0], s = spectrum[1];
        if (coded[0] && coded[1])
        {
            for (int i = 0; i < n; i++)
            {
                float a = m[i], b = s[i];
                m[i] = a + b;
                s[i] = a - b;
            }
        }
        else if (coded[1])
        {
            for (int i = 0; i < n; i++)
            {
                m[i] = s[i];
                s[i] = -s[i];
            }
        }
        else if (coded[0])
        {
            m.AsSpan(0, n).CopyTo(s);
        }
        spectrumUsed[0] = spectrumUsed[1] = coded[0] || coded[1];
    }

    // 6.7: inverse MDCT, the transition window and overlap-add at frame offset F/2 + O - N/2.
    private void Synthesize(BlockLayout layout, int c, int offset, int previous, int next)
    {
        int n = layout.Length;
        layout.Imdct.Transform(spectrum[c].AsSpan(0, n), imdctOutput, PcmScale);
        Span<float> window = windowScratch.AsSpan(0, 2 * n);
        BuildWindow(window, n, previous, next);
        Span<float> target = frame[c].AsSpan(frameLength / 2 + offset - n / 2, 2 * n);
        for (int i = 0; i < 2 * n; i++) target[i] += imdctOutput[i] * window[i];
    }

    private void BuildWindow(Span<float> window, int n, int previous, int next)
    {
        Span<float> left = window[..n];
        if (previous >= n)
        {
            layouts[Log2(frameLength / n)].Sine.CopyTo(left);
        }
        else
        {
            int zeros = (n - previous) / 2;
            left[..zeros].Clear();
            layouts[Log2(frameLength / previous)].Sine.CopyTo(left[zeros..]);
            left[(zeros + previous)..].Fill(1);
        }
        Span<float> right = window[n..];
        if (next >= n)
        {
            float[] sine = layouts[Log2(frameLength / n)].Sine;
            for (int i = 0; i < n; i++) right[i] = sine[n - 1 - i];
        }
        else
        {
            int ones = (n - next) / 2;
            right[..ones].Fill(1);
            float[] sine = layouts[Log2(frameLength / next)].Sine;
            for (int i = 0; i < next; i++) right[ones + i] = sine[next - 1 - i];
            right[(ones + next)..].Clear();
        }
    }

    private static int Log2(int value)
    {
        int log = 0;
        while ((1 << (log + 1)) <= value) log++;
        return log;
    }

    // Table 14: whether noise substitution is on, and the factor of the Nyquist frequency where the noise bands start.
    private static double NoiseFactor(int version, int sampleRate, double b, double bs, out bool enabled)
    {
        int rateClass = sampleRate;
        if (version == 2)
        {
            rateClass = sampleRate;
            foreach (int threshold in (ReadOnlySpan<int>)[8000, 11025, 16000, 22050, 44100])
            {
                if (threshold <= sampleRate) rateClass = threshold;
            }
        }
        switch (rateClass)
        {
            case 44100:
                enabled = bs < 0.61;
                return 0.4;
            case 22050:
                enabled = bs < 1.16;
                return bs >= 0.72 ? 0.7 : 0.6;
            case 16000:
                enabled = true;
                return b > 0.5 ? 0.5 : 0.3;
            case 11025:
                enabled = true;
                return 0.7;
            case 8000:
                enabled = b <= 0.75;
                return b <= 0.625 ? 0.5 : 0.65;
            default:
                enabled = true;
                return b >= 0.8 ? 0.75 : b >= 0.6 ? 0.6 : 0.5;
        }
    }

    private static PrefixCode[] BuildSpectral()
    {
        var codes = new PrefixCode[WmaTables.Spectral.Length];
        for (int t = 0; t < codes.Length; t++) codes[t] = new PrefixCode(WmaTables.Spectral[t].Codes, WmaTables.Spectral[t].Lengths);
        return codes;
    }

    // 6.7: z0 = 1, z(i+1) = (314159 z(i) + 1) mod 2^32, n(i) = wrap32(z(i+1)) sqrt(3) / 2^31 (times A when used).
    private static float[] BuildNoise()
    {
        var noise = new float[NoiseLength];
        uint z = 1;
        for (int i = 0; i < NoiseLength; i++)
        {
            z = unchecked(314159u * z + 1u);
            noise[i] = (float)((int)z * Math.Sqrt(3) / 2147483648.0);
        }
        return noise;
    }

    /// <summary>The band structure of one block size: exponent bands, coded region, noise bands, transform and window.</summary>
    private sealed class BlockLayout
    {
        public BlockLayout(WmaStandardDecoder decoder, int index, double noiseFactor)
        {
            Index = index;
            int f = decoder.frameLength;
            int n = f >> index;
            Length = n;
            int fs = decoder.sampleRate;
            BandEdges = decoder.version == 1 ? EdgesV1(n, fs) : EdgesV2(n, fs);
            CodedEnd = (f - 9 * f / 100) >> index;
            Norm = decoder.version == 1 ? 1 / Math.Sqrt(n / 2.0) : 2.0 / n;
            Imdct = new Imdct(n);
            Sine = new float[n];
            for (int i = 0; i < n; i++) Sine[i] = (float)Math.Sin(Math.PI * (i + 0.5) / (2 * n));

            var starts = new List<int>();
            var ends = new List<int>();
            if (decoder.noiseMode)
            {
                int edge = (int)Math.Floor(n * noiseFactor + 0.5);
                for (int band = 0; band + 1 < BandEdges.Length; band++)
                {
                    int a = Math.Max(BandEdges[band], edge), b = Math.Min(BandEdges[band + 1], CodedEnd);
                    if (b > a)
                    {
                        starts.Add(a);
                        ends.Add(b);
                    }
                }
            }
            NoiseBandStart = [.. starts];
            NoiseBandEnd = [.. ends];
        }

        public int Index { get; }

        public int Length { get; }

        public int[] BandEdges { get; }

        public int CodedEnd { get; }

        public double Norm { get; }

        public Imdct Imdct { get; }

        public float[] Sine { get; }

        public int[] NoiseBandStart { get; }

        public int[] NoiseBandEnd { get; }

        public int NoiseBandCount => NoiseBandStart.Length;

        private static int[] EdgesV1(int n, int fs)
        {
            var edges = new List<int> { 0 };
            foreach (int f in WmaTables.CriticalFrequencies)
            {
                int edge = (int)Math.Min(n, (2L * n * f + fs / 2) / fs);
                if (edge > edges[^1]) edges.Add(edge);
            }
            if (edges[^1] < n) edges.Add(n);
            return [.. edges];
        }

        private static int[] EdgesV2(int n, int fs)
        {
            if (n is 128 or 256 or 512 && fs >= 22050)
            {
                int rateClass = fs >= 44100 ? 44100 : fs >= 32000 ? 32000 : 22050;
                foreach (var row in WmaTables.ShortBands)
                {
                    if (row.RateClass != rateClass || row.BlockSize != n) continue;
                    var result = new int[row.Widths.Length + 1];
                    for (int i = 0; i < row.Widths.Length; i++) result[i + 1] = result[i] + row.Widths[i];
                    return result;
                }
            }
            var edges = new List<int> { 0 };
            foreach (int f in WmaTables.CriticalFrequencies)
            {
                double x = 2.0 * n * f / fs;
                int edge = Math.Min(n, 4 * (int)Math.Floor(x / 4 + 0.5));
                if (edge > edges[^1]) edges.Add(edge);
            }
            if (edges[^1] < n) edges.Add(n);
            return [.. edges];
        }
    }
}
