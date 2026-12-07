namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// S8 hardening (docs/he-aac-sbr-plan.md §5 S8): the NaN guard, streams where every SBR payload is invalid in one class (finite output, the
/// allocation and speed bars), and recovery tied to valid input: the first AU with a usable header and df = 0 renders HF, a df = 1 restore
/// waits (P28), and filter-history convergence is printed, never gated.
/// </summary>
[TestFixture]
public sealed class SbrRobustnessTests
{
    private const string Mono = "rate_22050_mono";
    private const int GridRate = 44100;
    private const int Length = 2048;

    private static SbrHeader Base => SbrStreamWriter.Header(start: 5, stop: 9);

    private static SbrFrequencyTables Tables(SbrHeader? header = null) => SbrStreamWriter.Tables(GridRate, header ?? Base);

    /// <summary><paramref name="count"/> frames of the mono LC core (cycled), each carrying what <paramref name="fill"/> gives.</summary>
    private static List<byte[]> Frames(int count, Func<int, SbrInjector.Element?> fill)
    {
        List<byte[]> core = HeStreams.Lc(Mono);
        return [.. Enumerable.Range(0, count).Select(i => SbrInjector.BeforeEnd(core[i % core.Count], _ => fill(i) is { } e ? [e] : [])[0])];
    }

    private static SbrInjector.Element Fill(SbrStreamWriter.Channel channel, SbrHeader? header = null) =>
        SbrStreamWriter.Fill(header ?? Base, SbrStreamWriter.Data(Tables(header), (header ?? Base).AmpRes, channel));

    private static SbrStreamWriter.Channel Flat(int noiseStart = 10) => SbrStreamWriter.Flat(Tables(), noiseStart: noiseStart);

    private static void Step(AacDecoder decoder, byte[] frame)
    {
        if (!AdtsHeader.TryParse(frame, out AdtsHeader header)) Assert.Fail("not an ADTS frame");
        int offset = header.HeaderLength;
        decoder.DecodeBlock(frame, header, 0, ref offset, out _);
    }

    private static float[] Output(AacDecoder decoder, int channel = 0) => decoder.GetChannel(channel)[..decoder.OutputFrameLength].ToArray();

    // --- NaN guard ---

    [Test]
    public void NanGuard_SilencesTheFrame_FlushesTheChannel_AndHfReturns()
    {
        List<byte[]> frames = Frames(16, _ => Fill(Flat()));
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        for (int i = 0; i < 6; i++) Step(decoder, frames[i]);
        long hfBefore = decoder.Statistics.SbrHfChannelFrames;

        // Poison W′: the tail of X_Low becomes slots 0..7 of the next frame, which the X assembly and the predictor both read.
        float[] low = decoder.SbrState!.LowRe(0);
        low[low.Length - 3 * 32 + 5] = float.NaN;
        Step(decoder, frames[6]);

        Assert.That(decoder.Statistics.SbrNanGuardFlushes, Is.EqualTo(1), "one source channel feeds both dual-mono outputs: one flush");
        for (int c = 0; c < decoder.OutputChannels; c++) Assert.That(Output(decoder, c), Is.All.EqualTo(0f), $"channel {c} silenced");
        for (int i = 7; i < frames.Count; i++)
        {
            Step(decoder, frames[i]);
            for (int c = 0; c < decoder.OutputChannels; c++) Assert.That(Output(decoder, c).All(float.IsFinite), Is.True, $"frame {i}");
        }
        Assert.That(decoder.Statistics.SbrNanGuardFlushes, Is.EqualTo(1));
        Assert.That(decoder.Statistics.SbrHfChannelFrames, Is.GreaterThan(hfBefore + 7), "every frame carries a header and df = 0, so HF returns at once");
        Assert.That(Output(decoder).Max(Math.Abs), Is.GreaterThan(1e-4f));
    }

    [Test]
    public void NanGuard_InfinityIsCaughtToo()
    {
        List<byte[]> frames = Frames(4, _ => Fill(Flat()));
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        for (int i = 0; i < 3; i++) Step(decoder, frames[i]);
        float[] low = decoder.SbrState!.LowRe(0);
        low[low.Length - 2 * 32 + 1] = float.PositiveInfinity;
        Step(decoder, frames[3]);

        Assert.That(decoder.Statistics.SbrNanGuardFlushes, Is.EqualTo(1));
        Assert.That(Output(decoder).All(float.IsFinite), Is.True);
    }

    // --- Every frame invalid, one class at a time (D8) ---

    public enum InvalidClass
    {
        Truncated,
        InvalidGrid,
        RangeCheck,
        EnvelopeRange,
        AwaitingHeader,
        TableDerivation,
    }

    private static SbrInjector.Element InvalidFill(InvalidClass kind)
    {
        switch (kind)
        {
            case InvalidClass.Truncated:
                {
                    (int Value, int Bits)[] data = SbrStreamWriter.Data(Tables(), Base.AmpRes, Flat());
                    // The grid's first fields only: the byte padding cannot supply the rest.
                    return SbrStreamWriter.Fill(Base, data[..2]);
                }
            case InvalidClass.InvalidGrid:
                // FIXVAR with relative borders summing past the trailing border 16: the borders do not increase.
                {
                    SbrFrequencyTables tables = Tables();
                    SbrStreamWriter.Grid grid = new(SbrFrameClass.FixVar, [0, 0, 0, 0], RelTrail: [3, 3, 3], Pointer: 1);
                    int[][] envelope = [.. Enumerable.Range(0, 4).Select(_ => (int[])[40, .. new int[tables.NLow - 1]])];
                    int[][] noise = [.. Enumerable.Range(0, 2).Select(_ => (int[])[10, .. new int[tables.NQ - 1]])];
                    return Fill(new SbrStreamWriter.Channel(grid, new int[4], new int[2], new int[tables.NQ], envelope, noise));
                }
            case InvalidClass.RangeCheck:
                {
                    SbrStreamWriter.Channel flat = Flat(30);
                    return Fill(flat with { Noise = [[30, 1, .. new int[Tables().NQ - 2]]] });
                }
            case InvalidClass.EnvelopeRange:
                {
                    SbrStreamWriter.Channel flat = Flat();
                    return Fill(flat with { Envelope = [[120, 8, .. new int[Tables().NLow - 2]]] });
                }
            case InvalidClass.AwaitingHeader:
                return SbrInjector.Sbr();
            default:
                return SbrStreamWriter.Fill(FailingHeader().Header);
        }
    }

    // The first header (in a fixed scan order) whose tables fail at the 44.1 kHz grid. TooManyPatches was not found among the scanned
    // headers at this grid (start, stop and freq_scale varied, the rest fixed), so the class stands for any table-derivation failure of a
    // header that parses.
    private static (SbrHeader Header, SbrInvalidReason Reason) FailingHeader()
    {
        for (int start = 0; start < 16; start++)
        {
            for (int stop = 0; stop < 16; stop++)
            {
                for (int scale = 0; scale < 4; scale++)
                {
                    SbrHeader header = SbrStreamWriter.Header(start, stop, freqScale: scale);
                    SbrInvalidReason reason = new SbrFrequencyTables().TryBuild(GridRate, header);
                    if (reason != SbrInvalidReason.None) return (header, reason);
                }
            }
        }
        throw new InvalidOperationException("no failing header at 44.1 kHz");
    }

    private static SbrInvalidReason ReasonOf(InvalidClass kind) => kind switch
    {
        InvalidClass.Truncated => SbrInvalidReason.Truncated,
        InvalidClass.InvalidGrid => SbrInvalidReason.InvalidGrid,
        InvalidClass.RangeCheck => SbrInvalidReason.RangeCheck,
        InvalidClass.EnvelopeRange => SbrInvalidReason.EnvelopeRange,
        InvalidClass.AwaitingHeader => SbrInvalidReason.AwaitingHeader,
        _ => FailingHeader().Reason,
    };

    [TestCase(InvalidClass.Truncated)]
    [TestCase(InvalidClass.InvalidGrid)]
    [TestCase(InvalidClass.RangeCheck)]
    [TestCase(InvalidClass.EnvelopeRange)]
    [TestCase(InvalidClass.AwaitingHeader)]
    [TestCase(InvalidClass.TableDerivation)]
    public void EveryFrameInvalid_StaysFiniteUpsampleOnly_AndMeetsTheBars(InvalidClass kind)
    {
        const int Count = 200;
        List<byte[]> frames = Frames(Count, _ => InvalidFill(kind));
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        for (int i = 0; i < 10; i++) Step(decoder, frames[i]);
        long before = GC.GetAllocatedBytesForCurrentThread();
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        bool finite = true;
        for (int i = 10; i < Count; i++)
        {
            Step(decoder, frames[i]);
            ReadOnlySpan<float> pcm = decoder.GetChannel(0)[..decoder.OutputFrameLength];
            foreach (float x in pcm) finite &= float.IsFinite(x);
        }
        watch.Stop();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        double ratio = watch.Elapsed.TotalSeconds / ((Count - 10) * (double)Length / GridRate);
        AacStatistics s = decoder.Statistics;
        TestContext.Out.WriteLine($"{kind}: {ratio:P2} of real time, {allocated} bytes over {Count - 10} frames, invalid {s.SbrInvalidFrames(ReasonOf(kind))} ({ReasonOf(kind)})");

        Assert.That(finite, Is.True);
        Assert.That(s.SbrInvalidFrames(ReasonOf(kind)), Is.EqualTo(Count));
        Assert.That((s.SbrFrames, s.SbrUpsampleOnlyFrames, s.SbrHfChannelFrames), Is.EqualTo(((long)Count, (long)Count, 0L)));
        Assert.That(allocated, Is.LessThan(1024));
        Assert.That(ratio, Is.LessThan(0.1));
    }

    [Test]
    public void TenHeaderlessAus_AreAllUpsampleOnly()
    {
        List<byte[]> frames = Frames(10, _ => SbrInjector.Sbr());
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        foreach (byte[] frame in frames) Step(decoder, frame);
        AacStatistics s = decoder.Statistics;

        Assert.That((s.SbrFrames, s.SbrUpsampleOnlyFrames, s.SbrInvalidFrames(SbrInvalidReason.AwaitingHeader)), Is.EqualTo((10L, 10L, 10L)));
    }

    // --- Recovery tied to valid input ---

    private static double HfEnergy(float[] pcm, int from, int to)
    {
        double sum = 0;
        for (int n = from; n < to; n++) sum += (double)pcm[n] * pcm[n];
        return sum;
    }

    private static float[] DecodeAll(List<byte[]> frames, out List<long> hfPerFrame)
    {
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        List<float> pcm = [];
        hfPerFrame = [];
        long last = 0;
        foreach (byte[] frame in frames)
        {
            Step(decoder, frame);
            pcm.AddRange(Output(decoder));
            hfPerFrame.Add(decoder.Statistics.SbrHfChannelFrames - last);
            last = decoder.Statistics.SbrHfChannelFrames;
        }
        return [.. pcm];
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RecoveryRendersRestoringAuButConvergesLater(bool restoreWithNoiseDelta)
    {
        // AUs k..k+2 fail the range check (their rows are no longer trusted); AU k+3 carries a usable header. With df = 0 it renders HF at
        // once; with df_noise = 1 it has no history to apply the delta to (P28), so HF waits for AU k+4.
        const int K = 6, Count = 18;
        SbrStreamWriter.Channel flat = Flat();
        SbrStreamWriter.Channel noiseDelta = flat with { DfNoise = [1], Noise = [new int[Tables().NQ]] };
        List<byte[]> clean = Frames(Count, _ => Fill(flat));
        List<byte[]> damaged = Frames(Count, i => i >= K && i < K + 3 ? InvalidFill(InvalidClass.RangeCheck)
            : i == K + 3 && restoreWithNoiseDelta ? Fill(noiseDelta) : Fill(flat));

        float[] reference = OracleHarness.HighPass(DecodeAll(clean, out _), GridRate, 12000);
        float[] recovered = OracleHarness.HighPass(DecodeAll(damaged, out List<long> hf), GridRate, 12000);

        int first = restoreWithNoiseDelta ? K + 4 : K + 3;
        for (int i = K; i < first; i++) Assert.That(hf[i], Is.Zero, $"AU {i} is upsample-only");
        Assert.That(hf[first], Is.EqualTo(1), $"AU {first} renders HF");
        // The HF of the restoring AU: its synthesis output, past the 64-band window's settling (640 samples).
        double ratio = HfEnergy(recovered, first * Length + 640, (first + 1) * Length) / HfEnergy(reference, first * Length + 640, (first + 1) * Length);
        TestContext.Out.WriteLine($"restoring AU {first}: HF energy {10 * Math.Log10(ratio):F2} dB against the clean decode");
        Assert.That(10 * Math.Log10(ratio), Is.InRange(-1.0, 1.0));
        for (int i = first; i < Math.Min(Count, first + 8); i++)
        {
            double error = 0, signal = 0;
            for (int n = i * Length; n < (i + 1) * Length; n++)
            {
                double d = recovered[n] - reference[n];
                error += d * d;
                signal += (double)reference[n] * reference[n];
            }
            TestContext.Out.WriteLine($"AU {i}: HF residual {10 * Math.Log10(error / signal):F1} dB");
        }
    }

    // --- Bars (D8) ---

    [Test]
    public void HeStereo48k_IsUnderATenthOfRealTime_AndAllocatesUnder1KiBOver200Frames()
    {
        List<byte[]> frames = HeStreams.Split(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", "sweep_48k_stereo.aac")));
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        foreach (byte[] frame in frames.Take(10)) Step(decoder, frame);
        Assert.That((decoder.OutputSampleRate, decoder.OutputChannels), Is.EqualTo((48000, 2)));
        long hfBefore = decoder.Statistics.SbrHfChannelFrames;
        const int Count = 200;
        long before = GC.GetAllocatedBytesForCurrentThread();
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < Count; i++) Step(decoder, frames[10 + i % (frames.Count - 10)]);
        watch.Stop();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        double ratio = watch.Elapsed.TotalSeconds / (Count * (double)Length / 48000);
        TestContext.Out.WriteLine($"HE stereo 48 kHz: {ratio:P2} of real time, {allocated} bytes over {Count} frames");

        Assert.That(decoder.Statistics.SbrHfChannelFrames - hfBefore, Is.EqualTo(2 * Count), "both channels of every frame have HF");
        Assert.That(allocated, Is.LessThan(1024));
        Assert.That(ratio, Is.LessThan(0.1));
    }

    // --- Codec-level and transport-level faults on fdkaac HE streams (Review G2) ---

    private static List<(AdtsHeader Header, byte[] Frame)> HeFrames(string name)
    {
        byte[] data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", name + ".aac"));
        AdtsFrameReader reader = new();
        data.CopyTo(reader.GetWriteBuffer());
        reader.Advance(data.Length);
        reader.Complete();
        List<(AdtsHeader, byte[])> frames = [];
        while (reader.TryRead(out AdtsHeader header, out _)) frames.Add((header, reader.LastFrame.ToArray()));
        return frames;
    }

    private static int DecodeFrame(AacDecoder decoder, in AdtsHeader header, byte[] frame) =>
        decoder.Decode(header, frame.AsSpan(header.HeaderLength, frame.Length - header.HeaderLength));

    private static void AssertFinite(AacDecoder decoder, string what)
    {
        for (int c = 0; c < decoder.OutputChannels; c++)
        {
            foreach (float x in decoder.GetChannel(c)[..decoder.OutputFrameLength])
            {
                if (!float.IsFinite(x)) Assert.Fail($"{what}: channel {c} is not finite");
            }
        }
    }

    [TestCase("clicks_44k_mono")]
    [TestCase("clicks_44k_stereo_coupled")]
    [TestCase("noise_44k_stereo")]
    [TestCase("noise_44k_ps")]
    public void CodecLevel_ABadAuIsIsolated_AndTheNextGoodAuDecodesWhole(string name)
    {
        // Each fault in isolation: the AUs before it decode clean, the bad AU either throws AacException (0 samples) or decodes, and the next
        // known good AU gives exactly OutputFrameLength finite samples. Faults: truncation, bit flips, random bytes (never an id 7 forgery).
        List<(AdtsHeader Header, byte[] Frame)> frames = HeFrames(name);
        Random random = new(name.GetHashCode(StringComparison.Ordinal) & 0x7fff);
        int faults = 0, rejected = 0;
        for (int trial = 0; trial < 60; trial++)
        {
            int k = random.Next(2, frames.Count - 1);
            AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
            for (int i = Math.Max(0, k - 3); i < k; i++) DecodeFrame(decoder, frames[i].Header, frames[i].Frame);
            (AdtsHeader header, byte[] good) = frames[k];
            byte[] payload = good[header.HeaderLength..];
            payload = (trial % 3) switch
            {
                0 => payload[..random.Next(payload.Length)],
                1 => Flip(payload, random),
                _ => RandomBytes(payload.Length, random),
            };
            faults++;
            try
            {
                int samples = decoder.Decode(header, payload);
                Assert.That(samples, Is.EqualTo(decoder.OutputFrameLength));
                AssertFinite(decoder, $"damaged AU {k}");
            }
            catch (AacException)
            {
                rejected++;
            }
            (AdtsHeader nextHeader, byte[] next) = frames[k + 1];
            Assert.That(DecodeFrame(decoder, nextHeader, next), Is.EqualTo(decoder.OutputFrameLength), $"trial {trial}: AU {k + 1} after the fault");
            Assert.That(decoder.OutputFrameLength, Is.EqualTo(2048));
            AssertFinite(decoder, $"AU {k + 1}");
        }
        TestContext.Out.WriteLine($"{name}: {faults} faults, {rejected} rejected with AacException");
    }

    private static byte[] Flip(byte[] payload, Random random)
    {
        byte[] damaged = (byte[])payload.Clone();
        for (int flips = random.Next(1, 6); flips > 0; flips--) damaged[random.Next(damaged.Length)] ^= (byte)(1 << random.Next(8));
        return damaged;
    }

    private static byte[] RandomBytes(int length, Random random)
    {
        byte[] bytes = new byte[length];
        random.NextBytes(bytes);
        bytes[0] &= 0x3f; // keep the first element id below 7
        return bytes;
    }

    [TestCase("clicks_44k_stereo_coupled")]
    [TestCase("sweep_48k_mono")]
    public void TransportLevel_EveryRecoveredGoodFrameDecodes_AndLossIsReported(string name)
    {
        // An ADTS byte stream with bit flips, a cut and a frame_length that swallows the next frame: the reader resynchronises; every frame
        // it recovers that is byte-identical to an original decodes, the others are rejected or decoded, and the skipped bytes are counted.
        List<(AdtsHeader Header, byte[] Frame)> frames = HeFrames(name);
        HashSet<string> originals = [.. frames.Select(f => Convert.ToBase64String(f.Frame))];
        Random random = new(11);
        List<byte> stream = [];
        for (int i = 0; i < frames.Count; i++)
        {
            byte[] frame = frames[i].Frame;
            if (i % 9 == 4) frame = [.. frame[..frames[i].Header.HeaderLength], .. Flip(frame[frames[i].Header.HeaderLength..], random)];
            else if (i % 9 == 6) frame = frame[..(frame.Length / 2)];
            else if (i % 9 == 8)
            {
                // frame_length (13 bits at bit 30) grown by the next frame's size: this frame swallows the next one.
                frame = (byte[])frame.Clone();
                int length = Math.Min(8191, frame.Length + (i + 1 < frames.Count ? frames[i + 1].Frame.Length : 0));
                frame[3] = (byte)(frame[3] & 0xfc | length >> 11);
                frame[4] = (byte)(length >> 3);
                frame[5] = (byte)(frame[5] & 0x1f | (length & 7) << 5);
            }
            stream.AddRange(frame);
        }
        byte[] bytes = [.. stream];
        AdtsFrameReader reader = new();
        bytes.CopyTo(reader.GetWriteBuffer());
        reader.Advance(bytes.Length);
        reader.Complete();
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        int recovered = 0, good = 0;
        while (reader.TryRead(out AdtsHeader header, out ReadOnlySpan<byte> payload))
        {
            recovered++;
            bool original = originals.Contains(Convert.ToBase64String(reader.LastFrame));
            if (original)
            {
                good++;
                Assert.That(decoder.Decode(header, payload), Is.EqualTo(decoder.OutputFrameLength), $"recovered good frame at byte {reader.LastFrameOffset}");
            }
            else
            {
                try
                {
                    decoder.Decode(header, payload);
                }
                catch (AacException)
                {
                }
            }
            AssertFinite(decoder, $"frame at byte {reader.LastFrameOffset}");
        }
        TestContext.Out.WriteLine($"{name}: {frames.Count} frames written, {recovered} recovered ({good} intact), {reader.SkippedBytes} bytes skipped");
        Assert.That(good, Is.Positive, "no resync loss count is gated, only that intact frames come through");
        Assert.That(reader.SkippedBytes, Is.GreaterThan(0), "the swallowed and cut frames are reported as skipped bytes");
    }

    // --- Seek (§6.4) ---

    private static float[] LowPass(ReadOnlySpan<float> signal, double cutoff, int rate)
    {
        const int Taps = 255;
        double[] h = new double[Taps];
        double fc = cutoff / rate;
        for (int i = 0; i < Taps; i++)
        {
            int m = i - Taps / 2;
            double sinc = m == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * m) / (Math.PI * m);
            h[i] = sinc * (0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (Taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (Taps - 1)));
        }
        float[] output = new float[signal.Length];
        for (int n = 0; n < signal.Length; n++)
        {
            double sum = 0;
            for (int i = Math.Max(0, n - signal.Length + 1); i < Taps && i <= n; i++) sum += h[i] * signal[n - i];
            output[n] = (float)sum;
        }
        return output;
    }

    private static double SnrDb(ReadOnlySpan<float> reference, ReadOnlySpan<float> test)
    {
        double signal = 0, error = 0;
        for (int n = 0; n < reference.Length; n++)
        {
            signal += (double)reference[n] * reference[n];
            double d = test[n] - reference[n];
            error += d * d;
        }
        return error == 0 ? double.PositiveInfinity : 10 * Math.Log10(signal / error);
    }

    private static float[] ChannelOf(float[] interleaved, int channels, int channel) =>
        [.. Enumerable.Range(0, interleaved.Length / channels).Select(i => interleaved[i * channels + channel])];

    [Test]
    public void AdtsSeek_RestoresHfAtTheFirstHeaderAfterTheTarget_AndTheCoreBandMatches()
    {
        // The writer sends a header every 6th AU (df = 0 everywhere) and headerless data in between: after Reset() and the two-AU pre-roll the
        // AUs before the next header are upsample-only (P7), the header AU renders HF, and from there the HF energy per AU tracks the
        // continuous decode within ±1 dB (indexNoise differs by design, so no sample equality). The core band is ≥ 50 dB throughout.
        const int Count = 36, Target = 15, Period = 6;
        SbrStreamWriter.Channel flat = Flat();
        (int Value, int Bits)[] data = SbrStreamWriter.Data(Tables(), Base.AmpRes, flat);
        List<byte[]> frames = Frames(Count, i => SbrStreamWriter.Fill(i % Period == 0 ? Base : null, data));
        int restore = (Target + Period - 1) / Period * Period;

        float[] continuous = DecodeAll(frames, out _);
        float[] seeked = DecodeAll(frames[(Target - 2)..], out List<long> hf);
        seeked = seeked[(2 * Length)..];
        hf = hf[2..];
        float[] reference = continuous[(Target * Length)..];

        for (int i = 0; i < restore - Target; i++) Assert.That(hf[i], Is.Zero, $"AU {Target + i} waits for a header");
        Assert.That(hf[restore - Target], Is.EqualTo(1), $"AU {restore} carries the header and renders HF");
        double core = SnrDb(LowPass(reference, 3000, GridRate), LowPass(seeked, 3000, GridRate));
        TestContext.Out.WriteLine($"ADTS seek to AU {Target}: core band {core:F1} dB, HF from AU {restore}");
        Assert.That(core, Is.GreaterThanOrEqualTo(50));
        float[] hfReference = OracleHarness.HighPass(reference, GridRate, 12000);
        float[] hfSeeked = OracleHarness.HighPass(seeked, GridRate, 12000);
        for (int au = restore - Target + 1; au < Count - Target; au++)
        {
            double ratio = HfEnergy(hfSeeked, au * Length, (au + 1) * Length) / HfEnergy(hfReference, au * Length, (au + 1) * Length);
            Assert.That(10 * Math.Log10(ratio), Is.InRange(-1.0, 1.0), $"AU {Target + au}");
        }
    }

    [TestCase("noise_44k_mono_downsampled")]
    [TestCase("clicks_48k_stereo_downsampled")]
    public void Mp4Seek_TargetsKeepThePresentedLength_AndTheCoreBand(string name)
    {
        // Review G1: seeks to 0, inside the first AU, mid-file, the last full AU, the last sample, exactly the end and past it. Each lands on
        // the requested presented sample, the rest of the presentation has exactly TotalFrames − target samples, and the core band matches
        // the continuous decode.
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he", name + ".m4a");
        using Mp4AacDecoder whole = Mp4AacDecoder.Open(File.OpenRead(path), SbrHandling.Decode);
        int channels = whole.Channels, rate = whole.SampleRate;
        long total = whole.TotalFrames;
        float[] continuous = new float[total * channels];
        Assert.That(whole.Read(continuous, (int)total), Is.EqualTo(total));

        foreach (long target in new[] { 0, 100, total / 2, total - 1024 - 17, total - 1, total, total + 100 })
        {
            using Mp4AacDecoder decoder = Mp4AacDecoder.Open(File.OpenRead(path), SbrHandling.Decode);
            bool ok = decoder.Seek(target);
            if (target > total)
            {
                Assert.That(ok, Is.False, "past the end");
                continue;
            }
            Assert.That(ok, Is.True, $"seek to {target}");
            float[] rest = new float[(total - target + 1) * channels];
            int read = decoder.Read(rest, (int)(total - target + 1));
            Assert.That(read, Is.EqualTo(total - target), $"presented length after seeking to {target}");
            if (read < 4096) continue;
            for (int c = 0; c < channels; c++)
            {
                float[] reference = ChannelOf(continuous, channels, c)[(int)target..];
                float[] seeked = ChannelOf(rest[..(read * channels)], channels, c);
                double core = SnrDb(LowPass(reference, 3000, rate), LowPass(seeked, 3000, rate));
                TestContext.Out.WriteLine($"{name} seek {target} ch{c}: core band {core:F1} dB");
                Assert.That(core, Is.GreaterThanOrEqualTo(50), $"seek {target} ch{c}");
            }
        }
    }
}
