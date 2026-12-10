namespace Aibell.Audio.Aac;

/// <summary>
/// Decodes AAC-LC, AAC Main (with its prediction), AAC LTP and HE-AAC (SBR, with parametric stereo for HE-AAC v2) audio in MP4 / M4A files, the first AAC track. Output is interleaved float in the WAVE channel
/// order at the stream's own rate. Fragmented files are read through their movie fragments. The presented interval comes from the container
/// (<see cref="Mp4Presentation"/>): an edit list of several entries plays its empty edits as silence and its rate-1 media edits in order; a single media edit, else
/// a balanced iTunSMPB record, else the whole media; with HE-AAC the SBR delay (962 samples) is added once, so the encoder delay at the start
/// and the padding at the end are not played, and <see cref="TotalFrames"/> is the length that remains. Seeking decodes the block before the target to rebuild the filterbank overlap, so it is
/// exact. A damaged block becomes silence of the same length; sixteen in a row end the stream with an <see cref="InvalidDataException"/>.
/// The other profiles, and HE-AAC when <see cref="SbrHandling.Reject"/> is asked for, are refused when the file is opened
/// (<see cref="NotSupportedException"/>). Decoding allocates nothing once the file is open.
/// </summary>
public sealed class Mp4AacDecoder : IAudioDecoder
{
    private const int MaxConsecutiveFailures = 16;

    private readonly Stream stream;
    private readonly Mp4AacTrack track;
    private readonly AacDecoder decoder = new();
    private readonly AacOutputFormat format;
    private readonly SbrHandling handling;
    // The configuration the decoder is set up for: a track that switches sample entries (P14) reconfigures it at each switch.
    private AudioSpecificConfig activeConfig;
    private readonly int scale;
    private readonly Mp4Interval interval;
    // Decoder slot of each output channel; a payload PCE that moves speakers between slots (Errata D18) rewrites it in place.
    private readonly int[] order;
    private int layoutVersion;
    private readonly byte[] packet;
    private readonly float[] block;
    private int blockPosition;
    private int blockLength;
    private int nextPacket;
    private int failures;
    private long position;
    // The presentation segment being played, the frame of the presentation where it starts, and whether the decoder's next sample is the raw
    // sample the segment wants next (false after silence or a seek into silence).
    private int segment;
    private long segmentStart;
    private bool aligned;

    private Mp4AacDecoder(Stream stream, Mp4AacTrack track, SbrHandling handling, AacOutputFormat format)
    {
        this.stream = stream;
        this.track = track;
        this.format = format;
        this.handling = handling;
        decoder.SbrHandling = handling;
        decoder.Configure(track.Config);
        activeConfig = track.Config;
        if (handling == SbrHandling.Decode) decoder.ConfigureOutput(format);
        scale = format.OutputFrameLength / AacDecoder.FrameLength;
        // Plan §4.4: the container's ticks become output samples at Fo, and the SBR delay d (Table 1.27) is added once, so the first presented
        // sample is the first source sample for HE and core-only alike (P10, P11).
        int delay = format.Mode switch
        {
            SbrOutputMode.DualRate => DualRateDelay,
            SbrOutputMode.Downsampled => DownsampledDelay,
            _ => 0
        };
        interval = Mp4Presentation.Map(track.Timing, format.OutputRate, format.CoreRate, delay, (long)track.PacketCount * PacketLength);
        AacStatistics statistics = decoder.Statistics;
        if (interval.TrimConflict) statistics.Mp4TrimConflicts++;
        if (interval.GaplessUnrecognized) statistics.Mp4GaplessUnrecognized++;
        statistics.Mp4TimingInconsistent = interval.TimingInconsistent;
        statistics.Mp4TailDeficitSamples = interval.TailDeficit;
        statistics.Mp4EditListUnsupported = track.Timing.EditListUnsupported;
        // A mono core with SBR and PS not explicitly off outputs two channels (D15).
        bool parametricStereo = format.OutputChannels == 2 && track.Config.SingleSce;
        order = parametricStereo ? [0, 1] : [.. OrderOf(track.Config)];
        ChannelMask = parametricStereo ? 0 : MaskOf(track.Config);
        packet = new byte[Math.Max(1, track.Sizes.Length == 0 ? 1 : track.Sizes.Max())];
        block = new float[format.OutputFrameLength * order.Length];
    }

    public int SampleRate => format.OutputRate;

    public int Channels => order.Length;

    /// <summary>The speakers of the output channels (see <see cref="IAudioDecoder.ChannelMask"/>): those of the channel configuration or the PCE in force.</summary>
    public int ChannelMask { get; private set; }

    public long TotalFrames => interval.Length;

    /// <summary>The decoder delay of dual-rate SBR in output samples: the QMF bank pair (578) plus the HF scheduling offset (384), Table 1.27.</summary>
    internal const int DualRateDelay = 962;

    /// <summary>The equal-rate SBR delay d at the core rate (Table 1.27: 962 / 2; analysis plus 32-band synthesis plus six QMF slots).</summary>
    internal const int DownsampledDelay = 481;

    /// <summary>The raw decoded sample (from the first AU, decoder delay included) that is presented first.</summary>
    internal long PresentedStart => interval.Start;

    /// <summary>The decoder's counters, including the MP4 mapping's (trim conflicts, unrecognised gapless data, inconsistent timing, tail deficit).</summary>
    public AacStatistics Statistics => decoder.Statistics;

    private int PacketLength => AacDecoder.FrameLength * scale;

    /// <summary>
    /// Reads the movie box of the file from <paramref name="stream"/> (seekable, positioned at its start). Throws <see cref="InvalidDataException"/> or
    /// <see cref="NotSupportedException"/> (also for MP4 files without AAC). HE-AAC is decoded.
    /// </summary>
    public static Mp4AacDecoder Open(Stream stream) => Open(stream, SbrHandling.Decode);

    /// <summary>
    /// <see cref="Open(Stream)"/> with a chosen SBR handling. With <see cref="SbrHandling.Decode"/> an implicit configuration is settled by a
    /// transactional packet-zero probe (P9): the first packet whose core decodes decides, on a throwaway decoder, and later SBR payloads are
    /// ignored for this track (Errata D4).
    /// </summary>
    internal static Mp4AacDecoder Open(Stream stream, SbrHandling handling)
    {
        if (!stream.CanSeek) throw new NotSupportedException("MP4 decoding needs a seekable stream.");
        return Open(stream, Mp4AacTrack.Read(stream), handling);
    }

    /// <summary>
    /// Plays raw AAC data blocks that another container located (Matroska's A_AAC): block i is <paramref name="sizes"/>[i] bytes at
    /// <paramref name="offsets"/>[i] of <paramref name="stream"/> (seekable), decoded with <paramref name="audioSpecificConfig"/>. The first
    /// <paramref name="priming"/> and the last <paramref name="padding"/> ticks of <paramref name="timescale"/> are not played (Matroska's
    /// CodecDelay and DiscardPadding, in nanoseconds); with HE-AAC the SBR delay is accounted for as in MP4. Throws
    /// <see cref="NotSupportedException"/> for a profile this decoder does not play and <see cref="InvalidDataException"/> for a damaged configuration.
    /// </summary>
    public static Mp4AacDecoder Open(Stream stream, ReadOnlySpan<byte> audioSpecificConfig, long[] offsets, int[] sizes, long priming, long padding, uint timescale)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(offsets);
        ArgumentNullException.ThrowIfNull(sizes);
        if (!stream.CanSeek) throw new NotSupportedException("AAC decoding needs a seekable stream.");
        if (offsets.Length != sizes.Length || timescale == 0) throw new ArgumentException("The block tables do not match.");
        if (offsets.Length == 0) throw new NotSupportedException("The AAC track holds no audio.");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timescale, (uint)int.MaxValue);
        AudioSpecificConfig config = AudioSpecificConfig.Parse(audioSpecificConfig);
        long total = Mp4Presentation.Scale((long)offsets.Length * AacDecoder.FrameLength, (int)timescale, (uint)config.SampleRate);
        priming = Math.Max(0, priming);
        padding = Math.Max(0, padding);
        Mp4Edit? edit = (priming > 0 || padding > 0) && total - priming - padding > 0 ? new Mp4Edit(priming, total - priming - padding) : null;
        Mp4Timing timing = new(timescale, timescale, total, -1, edit, null);
        return Open(stream, Mp4AacTrack.Create(config, offsets, sizes, timing), SbrHandling.Decode);
    }

    private static Mp4AacDecoder Open(Stream stream, Mp4AacTrack track, SbrHandling handling)
    {
        AacOutputFormat format = OutputFormat(stream, track, 0, handling);
        // P14: a track that switches sample entries plays when every configuration gives the same output (rate, channels, SBR mode and the
        // channel layout), so the switch is invisible past the decoder; anything else is refused rather than decoded at the wrong rate.
        for (int i = 1; i < track.Configs.Length; i++)
        {
            if (OutputFormat(stream, track, i, handling) != format || track.Configs[i].ChannelConfiguration != track.Config.ChannelConfiguration
                || !OrderOf(track.Configs[i]).AsSpan().SequenceEqual(OrderOf(track.Config)) || MaskOf(track.Configs[i]) != MaskOf(track.Config))
                throw new NotSupportedException("The MP4 track switches between different audio configurations.");
        }
        Mp4AacDecoder decoder = new(stream, track, handling, format);
        decoder.Start();
        return decoder;
    }

    private static AacOutputFormat OutputFormat(Stream stream, Mp4AacTrack track, int configIndex, SbrHandling handling)
    {
        AudioSpecificConfig config = track.Configs[configIndex];
        if (config.Sbr == true && handling != SbrHandling.Decode) throw new NotSupportedException("HE-AAC (SBR) is not supported.");
        if (handling != SbrHandling.Decode) return AacOutputFormat.Core(config.SampleRate, config.Channels);
        bool sbrSeen = config.Sbr is null && ProbeImplicitSbr(stream, track, configIndex);
        return AacOutputFormat.Resolve(config.SampleRate, config, sbrSeen, config.Channels, config.SingleSce);
    }

    // The WAVE order and speaker mask of a configuration: those of its channel configuration (Table 1.19), or of the speakers of its PCE.
    private static int[] OrderOf(AudioSpecificConfig config) => LayoutOf(config)?.WaveOrder ?? [];

    private static int MaskOf(AudioSpecificConfig config) => LayoutOf(config)?.ChannelMask ?? 0;

    private static ProgramLayout? LayoutOf(AudioSpecificConfig config) => config.Program ?? ProgramLayout.Standard(config.ChannelConfiguration);

    // The packet-zero probe (P9) on the first packets that use configuration `configIndex`.
    private static bool ProbeImplicitSbr(Stream stream, Mp4AacTrack track, int configIndex)
    {
        AacDecoder probe = new() { SbrHandling = SbrHandling.CoreOnly };
        AudioSpecificConfig config = track.Configs[configIndex];
        byte[] buffer = new byte[Math.Max(1, track.Sizes.Length == 0 ? 1 : track.Sizes.Max())];
        int tried = 0;
        for (int index = 0; index < track.PacketCount && tried < MaxConsecutiveFailures; index++)
        {
            if (track.PacketConfigs is { } map && map[index] != configIndex) continue;
            tried++;
            try
            {
                stream.Seek(track.Offsets[index], SeekOrigin.Begin);
                stream.ReadExactly(buffer.AsSpan(0, track.Sizes[index]));
                probe.Decode(config.CoreObjectType, config.SamplingIndex, config.ChannelConfiguration, buffer.AsSpan(0, track.Sizes[index]));
                return probe.LastBlockHadEligibleFill;
            }
            catch (Exception exception) when (exception is AacException or EndOfStreamException)
            {
                // A packet whose core fails does not decide (P9); try the next one.
            }
        }
        return false;
    }

    public int Read(Span<float> destination, int frames)
    {
        int channels = Channels;
        int produced = 0;
        Mp4Segment[] segments = interval.Segments;
        while (produced < frames && position < TotalFrames)
        {
            Mp4Segment current = segments[segment];
            long left = segmentStart + current.Length - position;
            if (left <= 0)
            {
                // The next segment: a media edit that does not follow on from the last one needs a re-seek (P13).
                segmentStart += current.Length;
                segment++;
                if (segment < segments.Length && !segments[segment].Silent && aligned && segments[segment].RawStart != current.RawEnd)
                {
                    aligned = false;
                    decoder.Statistics.Mp4EditJumps++;
                }
                continue;
            }
            int want = (int)Math.Min(frames - produced, left);
            if (current.Silent)
            {
                destination.Slice(produced * channels, want * channels).Clear();
                produced += want;
                position += want;
                aligned = false;
                continue;
            }
            if (!aligned)
            {
                if (!SeekRaw(current.RawStart + position - segmentStart)) break;
                aligned = true;
            }
            if (blockPosition >= blockLength && !LoadNextPacket()) break;
            int take = Math.Min(want, blockLength - blockPosition);
            block.AsSpan(blockPosition * channels, take * channels).CopyTo(destination[(produced * channels)..]);
            blockPosition += take;
            produced += take;
            position += take;
        }
        return produced;
    }

    public bool Seek(long frame)
    {
        if (frame < 0 || frame > TotalFrames) return false;
        blockPosition = blockLength = 0;
        position = frame;
        Mp4Segment[] segments = interval.Segments;
        segment = 0;
        segmentStart = 0;
        aligned = false;
        if (segments.Length == 0) return true;
        while (segment < segments.Length - 1 && frame >= segmentStart + segments[segment].Length)
        {
            segmentStart += segments[segment].Length;
            segment++;
        }
        aligned = false;
        if (frame == TotalFrames || segments[segment].Silent) return true;
        if (!SeekRaw(segments[segment].RawStart + frame - segmentStart)) return false;
        aligned = true;
        return true;
    }

    // Positions the decoder so that its next sample is raw decoded sample `timeline` (from the first AU, decoder delay included).
    private bool SeekRaw(long timeline)
    {
        blockPosition = blockLength = 0;
        int index = (int)(timeline / PacketLength);
        if (index >= track.PacketCount) return false;
        // The filterbank overlaps consecutive blocks: the one before the target is decoded (and dropped) so the target block comes out whole.
        decoder.Reset();
        failures = 0;
        // One packet of pre-roll for AAC-LC, two when SBR is active (Errata L1), more for AAC Main's predictors and AAC LTP's history
        // (AacDecoder.PrerollBlocks); never a packet of another configuration (P14).
        int core = track.ConfigOf(index).CoreObjectType;
        int preroll = Math.Min(index, Math.Max(format.SbrActive ? 2 : 1,
            core == 1 ? AacDecoder.MainPredictionPreroll : core == 4 ? AacDecoder.LongTermPredictionPreroll : 1));
        while (preroll > 0 && !ReferenceEquals(track.ConfigOf(index - preroll), track.ConfigOf(index))) preroll--;
        for (nextPacket = index - preroll; nextPacket < index;) LoadNextPacket();
        nextPacket = index;
        if (!LoadNextPacket()) return false;
        blockPosition = (int)(timeline - (long)index * PacketLength);
        return true;
    }

    public void Dispose() => stream.Dispose();

    // Decodes the first block now so implicit HE-AAC (SBR signalled inside the data) is refused at open time; then rewinds to the start of the audio.
    private void Start()
    {
        if (track.PacketCount > 0)
        {
            nextPacket = 0;
            LoadNextPacket();
        }
        if (!Seek(0)) position = 0;
    }

    private bool LoadNextPacket()
    {
        if (nextPacket >= track.PacketCount) return false;
        int index = nextPacket++;
        int size = track.Sizes[index];
        int channels = order.Length;
        try
        {
            if (stream.Position != track.Offsets[index]) stream.Seek(track.Offsets[index], SeekOrigin.Begin);
            stream.ReadExactly(packet.AsSpan(0, size));
            AudioSpecificConfig config = track.ConfigOf(index);
            if (!ReferenceEquals(config, activeConfig))
            {
                // A switch of sample entry (P14): the new configuration starts from a clean decoder, as a new stream would.
                decoder.Configure(config);
                if (handling == SbrHandling.Decode) decoder.ConfigureOutput(format);
                decoder.Reset();
                activeConfig = config;
            }
            decoder.Decode(config.CoreObjectType, config.SamplingIndex, config.ChannelConfiguration, packet.AsSpan(0, size));
            failures = 0;
        }
        catch (AacUnsupportedException exception)
        {
            throw new NotSupportedException("This AAC audio uses a feature that is not supported: " + exception.Message, exception);
        }
        catch (Exception exception) when (exception is AacException or EndOfStreamException)
        {
            if (++failures >= MaxConsecutiveFailures) throw new InvalidDataException("The AAC stream is damaged.", exception);
            decoder.Conceal(activeConfig.Channels);
        }
        int length = PacketLength;
        if (decoder.OutputFrameLength != length) throw new InvalidDataException("The AAC stream does not match its configuration.");
        if (decoder.LayoutVersion != layoutVersion)
        {
            layoutVersion = decoder.LayoutVersion;
            // The decoder only follows a payload PCE that keeps the channel count here (the ASC fixes it).
            if (decoder.Layout is { } program && program.Channels == channels)
            {
                program.WaveOrder.CopyTo(order, 0);
                ChannelMask = program.ChannelMask;
            }
        }
        for (int c = 0; c < channels; c++)
        {
            ReadOnlySpan<float> source = decoder.GetChannel(order[c]);
            for (int n = 0; n < length; n++) block[n * channels + c] = source[n];
        }
        blockPosition = 0;
        blockLength = length;
        return true;
    }
}
