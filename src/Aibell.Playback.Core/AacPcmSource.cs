using System.Diagnostics;
using Aibell.Audio.Aac;

namespace Aibell.Playback.Core;

/// <summary>
/// Plays AAC-LC and HE-AAC from a byte stream with the managed decoder: raw ADTS (Icecast/Shoutcast, packed-audio HLS) or MPEG-TS (HLS),
/// converted to stereo at the device rate. Damaged frames become silence, never an exception; streams the decoder cannot play (other AAC
/// profiles, other codecs) are refused up front with a message saying so. Reads block, so it is only used from the decoding thread.
/// </summary>
internal sealed class AacPcmSource : IPcmSource
{
    private const int TransportChunk = 188 * 21;
    private const int ConsecutiveFailuresTolerated = 400;
    private const int PrimeFrames = 3;

    private readonly Stream stream;
    private readonly bool transport;
    private readonly Func<long>? segmentCounter;
    private readonly int outputRate;
    private readonly AdtsFrameReader adts = new();
    private readonly AacDecoder decoder = new();
    private readonly TransportStreamDemuxer? demuxer;
    private readonly byte[] chunk = new byte[TransportChunk];
    private readonly byte[] elementary = new byte[TransportChunk + 188];
    // Stereo mix of one block: up to 2048 samples per channel with dual-rate SBR.
    private const int MaxBlockLength = 2 * AacDecoder.FrameLength;
    private readonly float[] frame = new float[2 * MaxBlockLength];
    private int elementaryOffset;
    private int elementaryLength;
    private long lastSegment;
    private StereoResampler? resampler;
    // Converters of earlier formats still holding audio: played out, in order, before the current one (P2: no PCM is dropped at a switch).
    private readonly Queue<StereoResampler> draining = new();
    private long formatVersion = -1;
    private int consecutiveFailures;
    private List<AuEntry>? index;
    private int discardFrames;
    private long framesSeen;
    private long frameBytesSeen;
    private long firstFrameOffset = -1;
    private bool inputEnded;
    private bool crcTrusted;
    private bool primed;
    private bool disposed;

    /// <summary>Format changes delivered after the first format (a new rate, channel count or SBR mode at an AU boundary; P2).</summary>
    internal long FormatChanges { get; private set; }

    /// <summary>The input rate of every converter created, in order (tests: P6 creates none for blocks that fail before the first format).</summary>
    internal List<int> ConverterRates { get; } = [];

    /// <summary>The decoder's counters.</summary>
    internal AacStatistics Statistics => decoder.Statistics;

    private AacPcmSource(Stream stream, bool transport, Func<long>? segmentCounter, uint outputRate, SbrHandling sbrHandling)
    {
        decoder.SbrHandling = sbrHandling;
        this.stream = stream;
        this.transport = transport;
        this.segmentCounter = segmentCounter;
        this.outputRate = (int)outputRate;
        lastSegment = segmentCounter?.Invoke() ?? 0;
        if (transport) demuxer = new TransportStreamDemuxer(AppendElementary, adts.MarkDiscontinuity);
    }

    /// <summary>
    /// Opens a source on <paramref name="stream"/> (which it then owns) after decoding the first frames, so unsupported profiles and other refusals
    /// surface as <see cref="NotSupportedException"/> before playback starts. Returns null (leaving the stream open) when the data is not AAC.
    /// </summary>
    public static AacPcmSource? TryOpen(Stream stream, uint outputRate, Func<long>? segmentCounter = null, AacContainer? knownContainer = null,
        SbrHandling sbrHandling = SbrHandling.Decode)
    {
        AacContainer container;
        if (knownContainer is { } known) container = known;
        else
        {
            if (!stream.CanSeek) return null;
            byte[] head = new byte[32 * 1024];
            int filled = 0;
            while (filled < head.Length)
            {
                int read = stream.Read(head, filled, head.Length - filled);
                if (read <= 0) break;
                filled += read;
            }
            stream.Seek(0, SeekOrigin.Begin);
            container = AacStreamInspector.Sniff(head.AsSpan(0, filled));
        }
        if (container is AacContainer.Mp4)
            throw new NotSupportedException("The built-in player cannot play this MP4 audio.");
        if (container is not (AacContainer.Adts or AacContainer.MpegTs)) return null;

        AacPcmSource source = new(stream, container == AacContainer.MpegTs, segmentCounter, outputRate, sbrHandling);
        try
        {
            source.Prime();
            return source;
        }
        catch
        {
            source.disposed = true;
            throw;
        }
    }

    private void Prime()
    {
        // Decode the first frames now: refusals (SBR, unsupported profile, a TS that carries MP3 or AC-3) must be reported before playback.
        try
        {
            if (!transport) LookAhead();
            // P6: only frames that published audio count; blocks failing before the first format publish nothing. The decoder's failure budget
            // (ConsecutiveFailuresTolerated) bounds the probe.
            int decoded = 0;
            while (decoded < PrimeFrames && DecodeNextFrame())
            {
                if (decoder.FormatCommitted) decoded++;
            }
            if (decoded == 0) throw new NotSupportedException("The built-in player found no AAC audio in this stream.");
        }
        catch (AacUnsupportedException exception)
        {
            throw new NotSupportedException("The built-in player cannot play this AAC stream: " + exception.Message, exception);
        }
        if (demuxer is { Kind: not (TransportAudioKind.AacAdts or TransportAudioKind.None) })
            throw new NotSupportedException("The built-in player cannot play this HLS stream: its audio is not AAC.");
        primed = true;
    }

    // An ADTS stream of channel configuration 0 may carry its PCE only some frames in: the decoder takes its layout from the start. A file fills the
    // reader's buffer (a few dozen frames). A network stream is read on only while its first frame says configuration 0 and no PCE has come
    // yet, up to the same buffer and NetworkLookAhead: a stream of a fixed configuration starts as soon as its first read is in.
    private void LookAhead()
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            FeedMore();
            if (inputEnded || adts.GetWriteBuffer().Length == 0) break;
            if (stream.CanSeek) continue;
            if (!StartsWithConfigurationZero(adts.Pending) || Stopwatch.GetElapsedTime(started) > NetworkLookAhead) break;
            if (decoder.AdoptProgramAhead(adts.Pending)) return;
        }
        decoder.AdoptProgramAhead(adts.Pending);
    }

    /// <summary>How long opening a network ADTS stream of channel configuration 0 waits for a PCE to come.</summary>
    internal static readonly TimeSpan NetworkLookAhead = TimeSpan.FromMilliseconds(500);

    // Whether the first ADTS header in data (after any ID3 tags) is of channel configuration 0. No header yet counts as no: nothing to wait for.
    private static bool StartsWithConfigurationZero(ReadOnlySpan<byte> data)
    {
        int at = 0;
        while (at < data.Length)
        {
            int tag = Id3.TagLength(data[at..]);
            if (tag > 0)
            {
                at += tag;
                continue;
            }
            if (AdtsHeader.TryParse(data[at..], out AdtsHeader header)) return header.ChannelConfiguration == 0;
            at++;
        }
        return false;
    }

    public int Read(Span<float> destination, int frames)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int produced = 0;
        while (produced < frames)
        {
            if (draining.TryPeek(out StereoResampler? old))
            {
                int drained = old.Pull(destination[(produced * 2)..], frames - produced);
                produced += drained;
                if (drained == 0) draining.Dequeue();
                continue;
            }
            int got = resampler is null ? 0 : resampler.Pull(destination[(produced * 2)..], frames - produced);
            produced += got;
            if (got > 0 || DecodeNextFrame()) continue;
            // End of input (P15): the converter's last frames are released, without a filter tail.
            if (resampler is null || resampler.Finished) break;
            resampler.Finish();
        }
        return produced;
    }

    /// <summary>Decodes one more frame into the resampler. False when the input has ended.</summary>
    private bool DecodeNextFrame()
    {
        while (true)
        {
            if (adts.TryRead(out AdtsHeader header, out _))
            {
                DecodeFrame(header);
                return true;
            }
            if (inputEnded) return false;
            FeedMore();
        }
    }

    // Decodes every raw data block of the ADTS frame just read and delivers each one's audio; a block that fails becomes silence.
    private void DecodeFrame(in AdtsHeader header)
    {
        ReadOnlySpan<byte> frame = adts.LastFrame;
        int offset = header.HeaderLength;
        bool headerDamaged = AdtsCrc.VerifyHeader(frame, header) == false && crcTrusted;
        framesSeen += header.RawBlocks;
        frameBytesSeen += header.FrameLength;
        if (firstFrameOffset < 0) firstFrameOffset = adts.LastFrameOffset;
        for (int block = 0; block < header.RawBlocks; block++)
        {
            try
            {
                if (headerDamaged) throw new AacException("The frame header failed its CRC.");
                decoder.HonourCrcMismatch = crcTrusted;
                decoder.DecodeBlock(frame, header, block, ref offset, out bool? crc);
                if (crc == true) crcTrusted = true;
                consecutiveFailures = 0;
            }
            catch (AacCrcException)
            {
                // P17/P18: the block's boundaries are known, so only this AU is lost; the decoder committed nothing from it.
                if (++consecutiveFailures > ConsecutiveFailuresTolerated) throw new InvalidDataException("The stream is not valid AAC audio.");
                if (decoder.SbrHandling == SbrHandling.Decode && !decoder.FormatCommitted) continue;
                decoder.Conceal(Math.Max(1, decoder.Channels));
                Output(header);
                continue;
            }
            catch (AacUnsupportedException)
            {
                if (!primed) throw;
                throw new NotSupportedException("The built-in player cannot play this AAC stream: it changed to a format that is not supported.");
            }
            catch (AacException)
            {
                if (++consecutiveFailures > ConsecutiveFailuresTolerated) throw new InvalidDataException("The stream is not valid AAC audio.");
                // P6: with HE-AAC decoding on, a block that fails before the first format publishes nothing (the decoder counts it); with the
                // LC player (SBR refused) the silent core-rate frame stays as it was.
                if (decoder.SbrHandling == SbrHandling.Decode && !decoder.FormatCommitted) return;
                decoder.Conceal(Math.Max(1, decoder.Channels));
                // Without the end of this block the next one cannot be found: the rest of the frame is silent too.
                for (int rest = block; rest < header.RawBlocks; rest++)
                {
                    if (rest > block) decoder.Conceal(Math.Max(1, decoder.Channels));
                    Output(header);
                }
                return;
            }
            Output(header);
        }
    }

    // After a seek the first block only rebuilds the overlap of the filterbank and is not played.
    private void Output(in AdtsHeader header)
    {
        if (discardFrames > 0) discardFrames--;
        else Deliver(decoder.SampleRate == 0 ? header.SampleRate : decoder.OutputSampleRate);
    }

    // The CRC rules were implemented from ISO/IEC 13818-7 without a reference stream to confirm them, so a failing CRC only discards a block once
    // some block of the same stream has passed (crcTrusted, handed to the decoder as HonourCrcMismatch): a stream whose CRCs never match is
    // taken to be read wrongly by us, not damaged.

    private void Deliver(int inputRate)
    {
        // Capacity for the largest block whatever the current format, so a resampler created while LC survives later 2048-sample SBR blocks:
        // Prime can push 3 frames of up to 4 raw blocks each.
        if (decoder.FormatVersion != formatVersion)
        {
            if (formatVersion >= 0) FormatChanges++;
            formatVersion = decoder.FormatVersion;
        }
        if (resampler is not null && resampler.InputRate != inputRate)
        {
            // P2: the old converter is played out up to its last input frame before the new rate starts.
            resampler.Finish();
            draining.Enqueue(resampler);
            resampler = null;
        }
        if (resampler is null)
        {
            resampler = new StereoResampler(inputRate, outputRate, (PrimeFrames + 1) * 4 * MaxBlockLength);
            ConverterRates.Add(inputRate);
        }
        int length = decoder.MixToStereo(frame);
        resampler.Push(frame, length);
    }

    private void FeedMore()
    {
        if (!transport)
        {
            Span<byte> room = adts.GetWriteBuffer();
            int read = stream.Read(room);
            if (read <= 0)
            {
                inputEnded = true;
                adts.Complete();
                return;
            }
            adts.Advance(read);
            return;
        }

        if (elementaryOffset < elementaryLength)
        {
            Transfer();
            return;
        }
        int bytes = stream.Read(chunk);
        if (bytes <= 0)
        {
            elementaryOffset = elementaryLength = 0;
            demuxer!.Complete();
            Transfer();
            if (elementaryOffset >= elementaryLength)
            {
                inputEnded = true;
                adts.Complete();
            }
            return;
        }
        elementaryOffset = elementaryLength = 0;
        long segment = segmentCounter?.Invoke() ?? 0;
        if (segment != lastSegment)
        {
            // The bytes just read belong to a new segment; the end of the previous one is flushed into the elementary buffer first.
            lastSegment = segment;
            demuxer!.StartSegment();
        }
        demuxer!.Push(chunk.AsSpan(0, bytes));
        Transfer();
    }

    private void Transfer()
    {
        Span<byte> room = adts.GetWriteBuffer();
        int copy = Math.Min(room.Length, elementaryLength - elementaryOffset);
        elementary.AsSpan(elementaryOffset, copy).CopyTo(room);
        adts.Advance(copy);
        elementaryOffset += copy;
    }

    private void AppendElementary(ReadOnlySpan<byte> data)
    {
        if (elementaryLength + data.Length > elementary.Length) data = data[..(elementary.Length - elementaryLength)];
        data.CopyTo(elementary.AsSpan(elementaryLength));
        elementaryLength += data.Length;
    }

    /// <summary>
    /// Local ADTS files seek exactly: the first seek indexes every frame's offset, then decoding restarts one frame before the target (to rebuild
    /// the filterbank overlap; two with SBR, more with AAC Main's predictors and AAC LTP's history, see AacDecoder.PrerollBlocks), accurate to one frame (about 21 ms). Network files that honour byte ranges seek by estimate, since indexing
    /// would mean downloading the whole file: the byte position comes from the average frame size seen so far, which is exact for constant-bitrate
    /// files and approximate for variable-bitrate ones (the position then drifts by the estimate's error, as the player counts from the requested time).
    /// They reach back by the same pre-roll as local files, estimated the same way, so AAC Main and LTP land with their prediction rebuilt.
    /// Live streams and HLS refuse, and playback goes on from where it is.
    /// </summary>
    public bool Seek(long frame)
    {
        if (transport) return false;
        double seconds = Math.Max(0, frame) / (double)outputRate;
        long inputFrame;
        long byteOffset;
        if (stream is FileStream)
        {
            index ??= BuildIndex();
            if (index.Count == 0) return false;
            int target = FindAu(index, seconds);
            // P16: preroll and discard count AUs (raw data blocks), two with SBR (Errata L1), never reaching back past the start of the target's
            // configuration (a reconfiguration starts cold anyway). Blocks before `first` in its ADTS frame decode too and are discarded.
            int first = Math.Max(index[target].SegmentStart, target - decoder.PrerollBlocks);
            stream.Seek(index[first].Offset, SeekOrigin.Begin);
            ResetAfterSeek(index[first].Ordinal + target - first);
            return true;
        }
        if (stream is HttpAudioStream { CanRangeSeek: true } network && framesSeen > 0 && decoder.SampleRate > 0)
        {
            double averageFrame = (double)frameBytesSeen / framesSeen;
            inputFrame = (long)(seconds * decoder.SampleRate / AacDecoder.FrameLength);
            // The pre-roll starts that many frames early (at the first frame near the start). The estimate is exact for constant-size frames;
            // landing mid-frame, the reader resynchronizes at the next one.
            long preroll = Math.Min(decoder.PrerollBlocks, inputFrame);
            byteOffset = (long)(firstFrameOffset + (inputFrame - preroll) * averageFrame);
            byteOffset = Math.Clamp(byteOffset, 0, Math.Max(0, network.Length - 1));
            try
            {
                network.Seek(byteOffset, SeekOrigin.Begin);
            }
            catch (IOException)
            {
                return false;
            }
            // The pre-roll frames rebuild the overlap (two with SBR, Errata L1), AAC Main's predictors and AAC LTP's history, and are dropped.
            ResetAfterSeek((int)preroll);
            return true;
        }
        return false;
    }

    private void ResetAfterSeek(int discard)
    {
        adts.Reset();
        decoder.Reset();
        resampler = null;
        draining.Clear();
        inputEnded = false;
        consecutiveFailures = 0;
        discardFrames = discard;
    }

    /// <summary>One AU of a local ADTS file: its frame's offset, its raw data block ordinal in that frame, its start time and its configuration's first AU.</summary>
    private readonly record struct AuEntry(long Offset, int Ordinal, double Start, int SegmentStart);

    // The last AU starting at or before `seconds` (AU starts are cumulative sums of 1024 / core rate, so a time computed from the same sum lands
    // on its AU despite rounding).
    private static int FindAu(List<AuEntry> entries, double seconds)
    {
        int low = 0, high = entries.Count - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (entries[middle].Start <= seconds + 1e-9) low = middle;
            else high = middle - 1;
        }
        return low;
    }

    // Indexes every AU of the file from the ADTS headers alone: an AU lasts 1024 / core rate seconds with or without dual-rate SBR.
    private List<AuEntry> BuildIndex()
    {
        List<AuEntry> entries = [];
        double start = 0;
        int segmentStart = 0, configuration = -1;
        void Add(AdtsFrameReader reader, in AdtsHeader header)
        {
            int key = header.SamplingIndex << 4 | header.ChannelConfiguration;
            if (key != configuration)
            {
                configuration = key;
                segmentStart = entries.Count;
            }
            for (int block = 0; block < header.RawBlocks; block++)
            {
                entries.Add(new AuEntry(reader.LastFrameOffset, block, start, segmentStart));
                start += (double)AacDecoder.FrameLength / header.SampleRate;
            }
        }
        stream.Seek(0, SeekOrigin.Begin);
        AdtsFrameReader scan = new();
        while (true)
        {
            while (scan.TryRead(out AdtsHeader header, out _)) Add(scan, header);
            Span<byte> room = scan.GetWriteBuffer();
            int read = stream.Read(room);
            if (read <= 0) break;
            scan.Advance(read);
        }
        scan.Complete();
        while (scan.TryRead(out AdtsHeader header, out _)) Add(scan, header);
        return entries;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stream.Dispose();
    }
}
