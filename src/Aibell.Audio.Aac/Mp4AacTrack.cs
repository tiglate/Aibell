using System.Buffers.Binary;

namespace Aibell.Audio.Aac;

/// <summary>
/// The sample table and decoder configuration of the first AAC track of an MP4 / M4A file (ISO/IEC 14496-12 and 14496-14): where each raw data
/// block is and how big, how much of the decoded timeline the edit list keeps, and the AudioSpecificConfig from the <c>esds</c> box.
/// QuickTime-style <c>wave</c> wrappers and sound description versions 0 to 2 are understood. Fragmented files (ISO/IEC 14496-12 8.8: an
/// <c>mvex</c> box, samples in <c>moof</c>/<c>traf</c>/<c>trun</c> boxes after the movie box) are read by scanning the top-level fragments.
/// </summary>
internal sealed class Mp4AacTrack
{
    private const int MaxMovieBytes = 256 << 20;
    private const int MaxPacketBytes = 1 << 18;

    private Mp4AacTrack(AudioSpecificConfig config, long[] offsets, int[] sizes, Mp4Timing timing)
    {
        Config = config;
        Offsets = offsets;
        Sizes = sizes;
        Timing = timing;
        Configs = [config];
    }

    /// <summary>The configuration of the first packet.</summary>
    public AudioSpecificConfig Config { get; }

    /// <summary>A track whose raw data blocks another container located (Matroska): the blocks, their configuration and their timing.</summary>
    internal static Mp4AacTrack Create(AudioSpecificConfig config, long[] offsets, int[] sizes, Mp4Timing timing) => new(config, offsets, sizes, timing);

    /// <summary>Every configuration the packets use (P14: a track may switch between sample entries); the first is <see cref="Config"/>.</summary>
    public AudioSpecificConfig[] Configs { get; private init; }

    /// <summary>For each packet, its configuration's index in <see cref="Configs"/>; null when there is one configuration.</summary>
    public int[]? PacketConfigs { get; private init; }

    public AudioSpecificConfig ConfigOf(int packet) => PacketConfigs is null ? Config : Configs[PacketConfigs[packet]];

    /// <summary>Absolute file offset of each raw data block.</summary>
    public long[] Offsets { get; }

    public int[] Sizes { get; }

    /// <summary>The timing the track declares (time scales, durations, edit, iTunSMPB); <see cref="Mp4Presentation"/> maps it onto decoded PCM.</summary>
    public Mp4Timing Timing { get; }

    public int PacketCount => Sizes.Length;

    private readonly record struct Box(uint Type, int Start, int End);

    private static uint Type(string name) => BinaryPrimitives.ReadUInt32BigEndian(System.Text.Encoding.ASCII.GetBytes(name));

    /// <summary>Finds the movie box, reads it and builds the table. Throws <see cref="NotSupportedException"/> when the file holds no playable AAC audio.</summary>
    public static Mp4AacTrack Read(Stream stream)
    {
        byte[] movie = ReadMovieBox(stream);
        long fileLength = stream.Length;
        uint movieTimescale = 0;
        List<Box> top = Children(movie, 0, movie.Length);
        if (Find(top, "mvhd") is { } mvhd) movieTimescale = ReadTimescale(movie, mvhd);
        Mp4Gapless? movieGapless = ReadGapless(movie, top);
        foreach (Box trak in top)
        {
            if (trak.Type != Type("trak")) continue;
            Mp4AacTrack? track = TryReadTrack(stream, movie, top, trak, movieTimescale, fileLength, movieGapless);
            if (track is not null) return track;
        }
        throw new NotSupportedException("The MP4 file holds no AAC track.");
    }

    private static byte[] ReadMovieBox(Stream stream)
    {
        long end = stream.Length;
        Span<byte> header = stackalloc byte[16];
        while (stream.Position + 8 <= end)
        {
            long start = stream.Position;
            stream.ReadExactly(header[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            int headerSize = 8;
            if (size == 1)
            {
                if (start + 16 > end) break;
                stream.ReadExactly(header[8..16]);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - start;
            }
            if (size < headerSize || size > end - start) throw new InvalidDataException("An MP4 box is damaged or truncated.");
            if (type == Type("moov"))
            {
                long payload = size - headerSize;
                if (payload > MaxMovieBytes) throw new InvalidDataException("The MP4 movie box is too large.");
                byte[] movie = new byte[payload];
                stream.ReadExactly(movie);
                return movie;
            }
            stream.Seek(start + size, SeekOrigin.Begin);
        }
        throw new NotSupportedException("The MP4 file has no movie box.");
    }

    private static List<Box> Children(byte[] data, int start, int end)
    {
        List<Box> boxes = [];
        int position = start;
        while (position + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
            uint type = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position + 4));
            int headerSize = 8;
            if (size == 1)
            {
                if (position + 16 > end) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(position + 8));
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - position;
            }
            if (size < headerSize || size > end - position) break;
            boxes.Add(new Box(type, position + headerSize, (int)(position + size)));
            position += (int)size;
        }
        return boxes;
    }

    private static Box? Find(List<Box> boxes, string type)
    {
        uint wanted = Type(type);
        foreach (Box box in boxes)
        {
            if (box.Type == wanted) return box;
        }
        return null;
    }

    // mvhd and mdhd share the layout of their first fields: version and flags, then times (4 or 8 bytes each) and the timescale.
    private static uint ReadTimescale(byte[] movie, Box header)
    {
        ReadOnlySpan<byte> data = movie.AsSpan(header.Start, header.End - header.Start);
        if (data.Length < 4) throw new InvalidDataException("A MP4 header box is damaged.");
        int at = data[0] == 1 ? 20 : 12;
        if (data.Length < at + 4) throw new InvalidDataException("A MP4 header box is damaged.");
        return BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
    }

    private static Mp4AacTrack? TryReadTrack(Stream stream, byte[] movie, List<Box> top, Box trak, uint movieTimescale, long fileLength, Mp4Gapless? movieGapless)
    {
        List<Box> trakChildren = Children(movie, trak.Start, trak.End);
        if (Find(trakChildren, "mdia") is not { } mdia) return null;
        List<Box> mdiaChildren = Children(movie, mdia.Start, mdia.End);
        if (Find(mdiaChildren, "hdlr") is not { } hdlr || hdlr.End - hdlr.Start < 12 || BinaryPrimitives.ReadUInt32BigEndian(movie.AsSpan(hdlr.Start + 8)) != Type("soun")) return null;
        if (Find(mdiaChildren, "minf") is not { } minf) return null;
        List<Box> minfChildren = Children(movie, minf.Start, minf.End);
        if (Find(minfChildren, "stbl") is not { } stbl) return null;
        List<Box> table = Children(movie, stbl.Start, stbl.End);
        if (Find(table, "stsd") is not { } stsd) return null;

        List<byte[]?> descriptions = ReadSampleDescriptions(movie, stsd);
        if (descriptions.Count == 0 || descriptions[0] is null) return null;
        if (Find(mdiaChildren, "mdhd") is not { } mdhd) throw new InvalidDataException("The AAC track has no media header.");
        uint mediaTimescale = ReadTimescale(movie, mdhd);
        if (mediaTimescale == 0) throw new InvalidDataException("The AAC track has no time scale.");

        if (Find(table, "stsz") is not { } stszBox || Find(table, "stsc") is not { } stscBox || Find(table, "stts") is not { } sttsBox) throw new InvalidDataException("The AAC track has no sample table.");
        Box? chunkBox = Find(table, "stco") ?? Find(table, "co64");
        if (chunkBox is not { } chunks) throw new InvalidDataException("The AAC track has no chunk offsets.");
        bool wide = Find(table, "stco") is null;

        int[] sizes = ReadSizes(movie, stszBox, fileLength);
        long[] offsets = ReadOffsets(movie, stscBox, chunks, wide, sizes, fileLength);
        int count = offsets.Length;
        if (count < sizes.Length) sizes = sizes[..count];
        long chunkCount = chunks.End - chunks.Start >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(movie.AsSpan(chunks.Start + 4)) : 0;
        int[] packetDescriptions = Mp4SampleDescriptions.FromChunks(movie.AsSpan(stscBox.Start, stscBox.End - stscBox.Start), chunkCount, count);
        // Unfragmented: the time-to-sample table gives the timing, every run counted (also samples cut off by a short file).
        (long totalTicks, long uniformDelta) = ReadTicks(movie, sttsBox);

        if (Find(top, "mvex") is { } mvex && Find(trakChildren, "tkhd") is { } tkhd)
        {
            List<long> durations = ReadDurations(movie, sttsBox, count);
            Mp4FragmentSamples fragments = new();
            fragments.Offsets.AddRange(offsets);
            fragments.Sizes.AddRange(sizes);
            fragments.Durations.AddRange(durations);
            fragments.Descriptions.AddRange(packetDescriptions);
            Mp4Fragments.Read(stream, movie.AsSpan(mvex.Start, mvex.End - mvex.Start), ReadTrackId(movie, tkhd), fileLength, MaxPacketBytes, fragments);
            offsets = [.. fragments.Offsets];
            sizes = [.. fragments.Sizes];
            packetDescriptions = [.. fragments.Descriptions];
            (totalTicks, uniformDelta) = Ticks(fragments.Durations);
        }
        if (offsets.Length == 0) throw new NotSupportedException("The AAC track holds no samples.");

        (Mp4Edit? edit, Mp4EditEntry[]? edits, bool unsupported) = ReadEditList(movie, trakChildren, movieTimescale);
        Mp4Gapless? gapless = ReadGapless(movie, trakChildren) ?? movieGapless;
        (AudioSpecificConfig[] configs, int[]? packetConfigs) = ReadConfigs(descriptions, packetDescriptions);
        return new Mp4AacTrack(configs[0], offsets, sizes, new Mp4Timing(mediaTimescale, movieTimescale, totalTicks, uniformDelta, edit, gapless, edits, unsupported))
        {
            Configs = configs,
            PacketConfigs = packetConfigs
        };
    }

    // P14: the configuration of every sample entry the packets use, the first packet's first; entries with byte-identical ASCs count as one. An
    // entry that is not AAC is refused. Whether the configurations can share one output is the decoder's question.
    private static (AudioSpecificConfig[] Configs, int[]? PacketConfigs) ReadConfigs(List<byte[]?> descriptions, int[] packetDescriptions)
    {
        List<byte[]> distinct = [];
        Dictionary<int, int> configOfDescription = [];
        foreach (int used in Mp4SampleDescriptions.Used(packetDescriptions))
        {
            if (used > descriptions.Count) throw new InvalidDataException("An MP4 sample names a sample entry the track does not have.");
            if (descriptions[used - 1] is not { } asc) throw new NotSupportedException("The MP4 track switches between different audio configurations.");
            int found = distinct.FindIndex(d => d.AsSpan().SequenceEqual(asc));
            if (found < 0)
            {
                found = distinct.Count;
                distinct.Add(asc);
            }
            configOfDescription[used] = found;
        }
        if (distinct.Count == 0) distinct.Add(descriptions[0]!);
        AudioSpecificConfig[] configs = [.. distinct.Select(asc => AudioSpecificConfig.Parse(asc, asc.Length * 8))];
        return (configs, configs.Length == 1 ? null : [.. packetDescriptions.Select(d => configOfDescription[d])]);
    }

    // iTunSMPB (udta/meta/ilst/'----' named iTunSMPB): " 00000000 PPPPPPPP QQQQQQQQ LLLLLLLLLLLLLLLL ..." in hexadecimal: priming,
    // padding and audio length in media ticks. Looked for under the given box list's udta (track first, then movie).
    private static Mp4Gapless? ReadGapless(byte[] movie, List<Box> parent)
    {
        if (Find(parent, "udta") is not { } udta || Find(Children(movie, udta.Start, udta.End), "meta") is not { } meta) return null;
        // 'meta' is a full box in ISO files and a plain one in QuickTime files: try both.
        List<Box> metaChildren = Children(movie, meta.Start + 4, meta.End);
        if (Find(metaChildren, "ilst") is null) metaChildren = Children(movie, meta.Start, meta.End);
        if (Find(metaChildren, "ilst") is not { } ilst) return null;
        foreach (Box item in Children(movie, ilst.Start, ilst.End))
        {
            if (item.Type != Type("----")) continue;
            string? name = null, value = null;
            foreach (Box part in Children(movie, item.Start, item.End))
            {
                if (part.Type == Type("name") && part.End - part.Start >= 4) name = System.Text.Encoding.UTF8.GetString(movie, part.Start + 4, part.End - part.Start - 4);
                else if (part.Type == Type("data") && part.End - part.Start >= 8) value = System.Text.Encoding.UTF8.GetString(movie, part.Start + 8, part.End - part.Start - 8);
            }
            if (name != "iTunSMPB" || value is null) continue;
            string[] fields = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4) return null;
            try
            {
                return new Mp4Gapless(Convert.ToInt64(fields[1], 16), Convert.ToInt64(fields[2], 16), Convert.ToInt64(fields[3], 16));
            }
            catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
            {
                return null;
            }
        }
        return null;
    }

    // The edit list says which part of the media is the presentation: media_time (in media ticks) skips the encoder delay and segment_duration
    // (in movie ticks) ends it. A single media edit is the common case (Edit). Longer lists (P13) play in order: empty edits (media_time −1) as
    // silence, media edits at rate 1 as their part of the media. A dwell (rate 0) or any other rate sets the whole list aside: the whole media
    // plays, and the list is reported as unsupported.
    private static (Mp4Edit? Single, Mp4EditEntry[]? List, bool Unsupported) ReadEditList(byte[] movie, List<Box> trakChildren, uint movieTimescale)
    {
        if (Find(trakChildren, "edts") is not { } edts || Find(Children(movie, edts.Start, edts.End), "elst") is not { } elst || movieTimescale == 0) return (null, null, false);
        ReadOnlySpan<byte> data = movie.AsSpan(elst.Start, elst.End - elst.Start);
        if (data.Length < 8) return (null, null, false);
        int version = data[0];
        long count = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        int entrySize = version == 1 ? 20 : 12;
        count = Math.Min(count, (data.Length - 8) / entrySize);
        List<Mp4EditEntry> entries = [];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> entry = data[(8 + i * entrySize)..];
            long duration = version == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(entry) : BinaryPrimitives.ReadUInt32BigEndian(entry);
            long mediaTime = version == 1 ? BinaryPrimitives.ReadInt64BigEndian(entry[8..]) : BinaryPrimitives.ReadInt32BigEndian(entry[4..]);
            ReadOnlySpan<byte> rate = entry[(version == 1 ? 16 : 8)..];
            short rateInteger = BinaryPrimitives.ReadInt16BigEndian(rate);
            short rateFraction = BinaryPrimitives.ReadInt16BigEndian(rate[2..]);
            if (duration < 0) return (null, null, true);
            if (mediaTime == -1)
            {
                entries.Add(new Mp4EditEntry(-1, duration));
                continue;
            }
            if (mediaTime < 0 || rateInteger != 1 || rateFraction != 0) return (null, null, true);
            entries.Add(new Mp4EditEntry(mediaTime, duration));
        }
        if (entries.Count == 0) return (null, null, false);
        // A duration of 0 means "to the end" in the files that write one.
        if (entries.Count == 1 && entries[0].MediaTime >= 0) return (new Mp4Edit(entries[0].MediaTime, entries[0].SegmentDuration), null, false);
        if (entries.All(e => e.MediaTime < 0)) return (null, null, true);
        return (null, [.. entries], false);
    }

    // The durations of the first `samples` samples of the time-to-sample table (the ones in the movie box of a fragmented file, usually none).
    private static List<long> ReadDurations(byte[] movie, Box stts, int samples)
    {
        ReadOnlySpan<byte> data = movie.AsSpan(stts.Start, stts.End - stts.Start);
        uint runs = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        List<long> durations = new(samples);
        for (int run = 0; run < runs && durations.Count < samples; run++)
        {
            uint count = BinaryPrimitives.ReadUInt32BigEndian(data[(8 + run * 8)..]);
            uint delta = BinaryPrimitives.ReadUInt32BigEndian(data[(12 + run * 8)..]);
            for (uint i = 0; i < count && durations.Count < samples; i++) durations.Add(delta);
        }
        return durations;
    }

    // The total duration in media ticks, and the duration shared by every sample but the last (−1 when they differ).
    private static (long Total, long UniformDelta) ReadTicks(byte[] movie, Box stts)
    {
        ReadOnlySpan<byte> data = movie.AsSpan(stts.Start, stts.End - stts.Start);
        if (data.Length < 8) throw new InvalidDataException("The time-to-sample table is damaged.");
        uint runs = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        if (data.Length - 8 < (long)runs * 8) throw new InvalidDataException("The time-to-sample table is truncated.");
        long ticks = 0, uniform = 0;
        for (int run = 0; run < runs; run++)
        {
            uint samples = BinaryPrimitives.ReadUInt32BigEndian(data[(8 + run * 8)..]);
            uint delta = BinaryPrimitives.ReadUInt32BigEndian(data[(12 + run * 8)..]);
            ticks += (long)samples * delta;
            if (samples == 0) continue;
            // The last run may be a single shorter sample (the end of the stream); every other sample must share one duration.
            bool lastSingle = run == runs - 1 && samples == 1 && uniform != 0;
            if (lastSingle) continue;
            if (uniform == 0) uniform = delta;
            else if (uniform != delta) uniform = -1;
        }
        return (ticks, uniform == 0 ? -1 : uniform);
    }

    // The same for the per-sample durations of a fragmented track.
    private static (long Total, long UniformDelta) Ticks(List<long> durations)
    {
        long ticks = 0, uniform = 0;
        for (int i = 0; i < durations.Count; i++)
        {
            long delta = durations[i];
            ticks += delta;
            // The last sample may be shorter (the end of the stream); every other sample must share one duration.
            if (i == durations.Count - 1 && i > 0 && uniform != 0) continue;
            if (uniform == 0) uniform = delta;
            else if (uniform != delta) uniform = -1;
        }
        return (ticks, uniform == 0 ? -1 : uniform);
    }

    // tkhd: version and flags, creation and modification times (4 or 8 bytes each), then track_ID.
    private static uint ReadTrackId(byte[] movie, Box tkhd)
    {
        int at = movie[tkhd.Start] == 1 ? 20 : 12;
        if (tkhd.End - tkhd.Start < at + 4) throw new InvalidDataException("The track header is damaged.");
        return BinaryPrimitives.ReadUInt32BigEndian(movie.AsSpan(tkhd.Start + at));
    }

    // The ASC bytes of every sample entry (null for an entry that is not AAC); the first entry decides whether the track is AAC at all.
    // Encrypted audio ('enca') and MP3 in MP4 are refused.
    private static List<byte[]?> ReadSampleDescriptions(byte[] movie, Box stsd)
    {
        if (stsd.End - stsd.Start < 16) throw new InvalidDataException("The sample description is damaged.");
        List<byte[]?> result = [];
        foreach (Box entry in Children(movie, stsd.Start + 8, stsd.End))
        {
            if (entry.Type == Type("enca") && result.Count == 0) throw new NotSupportedException("The MP4 audio is encrypted.");
            if (entry.Type != Type("mp4a"))
            {
                if (result.Count == 0) return result;
                result.Add(null);
                continue;
            }
            if (entry.End - entry.Start < 28) throw new InvalidDataException("The AAC sample entry is damaged.");
            int version = BinaryPrimitives.ReadUInt16BigEndian(movie.AsSpan(entry.Start + 8));
            int childStart = entry.Start + 28 + version switch { 1 => 16, 2 => 36, _ => 0 };
            Box esds = FindEsds(movie, childStart, entry.End) ?? throw new InvalidDataException("The AAC sample entry has no 'esds' box.");
            result.Add(ParseEsds(movie.AsSpan(esds.Start, esds.End - esds.Start)));
        }
        return result;
    }

    private static Box? FindEsds(byte[] movie, int start, int end)
    {
        foreach (Box child in Children(movie, start, end))
        {
            if (child.Type == Type("esds")) return child;
            if (child.Type == Type("wave") && FindEsds(movie, child.Start, child.End) is { } inner) return inner;
        }
        return null;
    }

    // Descriptor length: 1 to 4 bytes of 7 bits, the top bit says another follows (ISO/IEC 14496-1, subclause 8.3.3).
    private static bool ReadDescriptor(ReadOnlySpan<byte> data, ref int position, out byte tag, out int length)
    {
        tag = 0;
        length = 0;
        if (position >= data.Length) return false;
        tag = data[position++];
        for (int i = 0; i < 4; i++)
        {
            if (position >= data.Length) return false;
            byte next = data[position++];
            length = length << 7 | next & 0x7F;
            if ((next & 0x80) == 0) break;
        }
        return length <= data.Length - position;
    }

    private static byte[] ParseEsds(ReadOnlySpan<byte> box)
    {
        if (box.Length < 4) throw new InvalidDataException("The 'esds' box is damaged.");
        ReadOnlySpan<byte> data = box[4..];
        int position = 0;
        if (!ReadDescriptor(data, ref position, out byte tag, out _) || tag != 0x03 || data.Length - position < 3) throw new InvalidDataException("The 'esds' box is damaged.");
        int flags = data[position + 2];
        position += 3;
        if ((flags & 0x80) != 0) position += 2;
        if ((flags & 0x40) != 0 && position < data.Length) position += 1 + data[position];
        if ((flags & 0x20) != 0) position += 2;
        if (position > data.Length || !ReadDescriptor(data, ref position, out tag, out _) || tag != 0x04 || data.Length - position < 13) throw new InvalidDataException("The 'esds' box is damaged.");
        byte objectType = data[position];
        // 0x40: MPEG-4 audio; 0x66 to 0x68: MPEG-2 AAC Main, LC and SSR. Anything else (0x69 and 0x6B are MP3) is not for this decoder.
        if (objectType is not (0x40 or 0x66 or 0x67 or 0x68)) throw new NotSupportedException("The MP4 audio is not AAC.");
        position += 13;
        if (!ReadDescriptor(data, ref position, out tag, out int length) || tag != 0x05) throw new InvalidDataException("The 'esds' box has no decoder configuration.");
        // MP4 gives the ASC length in bytes only: every byte counts as available bits (ISO 14496-3 1.6.3.10, bits_to_decode()).
        return data.Slice(position, length).ToArray();
    }

    private static int[] ReadSizes(byte[] movie, Box box, long fileLength)
    {
        ReadOnlySpan<byte> data = movie.AsSpan(box.Start, box.End - box.Start);
        if (data.Length < 12) throw new InvalidDataException("The sample size table is damaged.");
        uint fixedSize = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        if (count > fileLength) throw new InvalidDataException("The sample size table is damaged.");
        int[] sizes = new int[count];
        if (fixedSize != 0)
        {
            if (fixedSize > MaxPacketBytes) throw new InvalidDataException("An AAC packet is implausibly large.");
            Array.Fill(sizes, (int)fixedSize);
            return sizes;
        }
        if (data.Length - 12 < (long)count * 4) throw new InvalidDataException("The sample size table is truncated.");
        for (int i = 0; i < sizes.Length; i++)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(data[(12 + i * 4)..]);
            if (size > MaxPacketBytes) throw new InvalidDataException("An AAC packet is implausibly large.");
            sizes[i] = (int)size;
        }
        return sizes;
    }

    private static long[] ReadOffsets(byte[] movie, Box stsc, Box chunkBox, bool wide, int[] sizes, long fileLength)
    {
        ReadOnlySpan<byte> map = movie.AsSpan(stsc.Start, stsc.End - stsc.Start);
        if (map.Length < 8) throw new InvalidDataException("The sample-to-chunk table is damaged.");
        uint runs = BinaryPrimitives.ReadUInt32BigEndian(map[4..]);
        if (map.Length - 8 < (long)runs * 12) throw new InvalidDataException("The sample-to-chunk table is truncated.");

        ReadOnlySpan<byte> chunks = movie.AsSpan(chunkBox.Start, chunkBox.End - chunkBox.Start);
        if (chunks.Length < 8) throw new InvalidDataException("The chunk offset table is damaged.");
        uint chunkCount = BinaryPrimitives.ReadUInt32BigEndian(chunks[4..]);
        int entrySize = wide ? 8 : 4;
        if (chunks.Length - 8 < (long)chunkCount * entrySize) throw new InvalidDataException("The chunk offset table is truncated.");

        List<long> offsets = new(sizes.Length);
        int sample = 0;
        for (int run = 0; run < runs && sample < sizes.Length; run++)
        {
            uint firstChunk = BinaryPrimitives.ReadUInt32BigEndian(map[(8 + run * 12)..]);
            uint perChunk = BinaryPrimitives.ReadUInt32BigEndian(map[(12 + run * 12)..]);
            uint lastChunk = run + 1 < runs ? BinaryPrimitives.ReadUInt32BigEndian(map[(8 + (run + 1) * 12)..]) - 1 : chunkCount;
            if (firstChunk < 1) throw new InvalidDataException("The sample-to-chunk table is damaged.");
            for (uint chunk = firstChunk; chunk <= Math.Min(lastChunk, chunkCount) && sample < sizes.Length; chunk++)
            {
                ReadOnlySpan<byte> entry = chunks[(8 + (int)(chunk - 1) * entrySize)..];
                long position = wide ? (long)BinaryPrimitives.ReadUInt64BigEndian(entry) : BinaryPrimitives.ReadUInt32BigEndian(entry);
                for (uint i = 0; i < perChunk && sample < sizes.Length; i++)
                {
                    // A packet that reaches past the end of the file (a cut-off download) ends the track there.
                    if (position < 0 || position + sizes[sample] > fileLength) return [.. offsets];
                    offsets.Add(position);
                    position += sizes[sample];
                    sample++;
                }
            }
        }
        return [.. offsets];
    }
}
