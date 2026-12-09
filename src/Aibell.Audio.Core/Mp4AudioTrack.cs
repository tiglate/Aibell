using System.Buffers.Binary;

namespace Aibell.Audio;

/// <summary>An entry of an MP4 edit list: segment_duration in movie ticks, media_time in media ticks (−1 for an empty edit), and the media rate.</summary>
public readonly record struct Mp4EditListEntry(long SegmentDuration, long MediaTime, int RateInteger, int RateFraction);

/// <summary>
/// The sample table of the first audio track of an MP4 file whose sample entry a caller accepts (ISO/IEC 14496-12): the sample entry, the time
/// scales, where each sample is, how big and how long, and the edit list. Written from the specification. In a fragmented file (ISO/IEC 14496-12
/// 8.8) the samples of the movie fragments follow those of the sample table (<see cref="Mp4Fragments"/>).
/// </summary>
public sealed class Mp4AudioTrack
{
    private const int MaxMovieBytes = 256 << 20;
    private const int MaxSampleBytes = 1 << 20;

    private Mp4AudioTrack(uint entryType, byte[] entry, uint mediaTimescale, uint movieTimescale, long[] offsets, int[] sizes, long[] durations, Mp4EditListEntry[] edits)
    {
        EntryType = entryType;
        Entry = entry;
        MediaTimescale = mediaTimescale;
        MovieTimescale = movieTimescale;
        Offsets = offsets;
        Sizes = sizes;
        Durations = durations;
        Edits = edits;
    }

    /// <summary>The four-character type of the sample entry, big-endian.</summary>
    public uint EntryType { get; }

    /// <summary>The sample entry's content after its box header: the audio sample entry fields, then its child boxes.</summary>
    public byte[] Entry { get; }

    public uint MediaTimescale { get; }

    public uint MovieTimescale { get; }

    public long[] Offsets { get; }

    public int[] Sizes { get; }

    /// <summary>The duration of each sample in media ticks.</summary>
    public long[] Durations { get; }

    public Mp4EditListEntry[] Edits { get; }

    /// <summary>A four-character code as a big-endian number.</summary>
    public static uint Tag(string name) => BinaryPrimitives.ReadUInt32BigEndian(System.Text.Encoding.ASCII.GetBytes(name));

    /// <summary>
    /// Reads the first sound track whose first sample entry has a type <paramref name="accept"/> takes. Throws <see cref="NotSupportedException"/>
    /// when there is none (or it holds no samples) and <see cref="InvalidDataException"/> for a damaged file.
    /// </summary>
    public static Mp4AudioTrack Read(Stream stream, Func<uint, bool> accept)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(accept);
        if (!stream.CanSeek) throw new NotSupportedException("MP4 decoding needs a seekable stream.");
        byte[] movie = ReadMovieBox(stream);
        long fileLength = stream.Length;
        List<(uint Type, int Start, int End)> top = Children(movie, 0, movie.Length);
        uint movieTimescale = Find(top, "mvhd") is { } mvhd ? ReadTimescale(movie, mvhd) : 0;
        foreach (var trak in top)
        {
            if (trak.Type != Tag("trak")) continue;
            Mp4AudioTrack? track = TryReadTrack(stream, movie, top, trak, movieTimescale, fileLength, accept);
            if (track is not null) return track;
        }
        throw new NotSupportedException("The MP4 file holds no track of this kind.");
    }

    private static byte[] ReadMovieBox(Stream stream)
    {
        long length = stream.Length;
        Span<byte> header = stackalloc byte[16];
        stream.Seek(0, SeekOrigin.Begin);
        while (stream.Position + 8 <= length)
        {
            long start = stream.Position;
            stream.ReadExactly(header[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            int headerSize = 8;
            if (size == 1)
            {
                stream.ReadExactly(header[8..16]);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
                headerSize = 16;
            }
            else if (size == 0) size = length - start;
            if (size < headerSize || size > length - start) break;
            if (type == Tag("moov"))
            {
                if (size - headerSize > MaxMovieBytes) throw new InvalidDataException("The MP4 movie box is too large.");
                byte[] movie = new byte[size - headerSize];
                stream.ReadExactly(movie);
                return movie;
            }
            stream.Seek(start + size, SeekOrigin.Begin);
        }
        throw new NotSupportedException("The file has no MP4 movie box.");
    }

    private static List<(uint Type, int Start, int End)> Children(byte[] data, int start, int end)
    {
        List<(uint, int, int)> boxes = [];
        int position = start;
        while (end - position >= 8)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
            uint type = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position + 4));
            int header = 8;
            if (size == 1)
            {
                if (end - position < 16) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(position + 8));
                header = 16;
            }
            else if (size == 0) size = end - position;
            if (size < header || size > end - position) break;
            boxes.Add((type, position + header, position + (int)size));
            position += (int)size;
        }
        return boxes;
    }

    private static (uint Type, int Start, int End)? Find(List<(uint Type, int Start, int End)> boxes, string type)
    {
        uint wanted = Tag(type);
        foreach (var box in boxes)
        {
            if (box.Type == wanted) return box;
        }
        return null;
    }

    // mvhd and mdhd: version and flags, then times (4 or 8 bytes each) and the time scale.
    private static uint ReadTimescale(byte[] movie, (uint Type, int Start, int End) header)
    {
        int at = header.Start + (movie[header.Start] == 1 ? 20 : 12);
        if (header.End - at < 4) throw new InvalidDataException("A MP4 header box is damaged.");
        return BinaryPrimitives.ReadUInt32BigEndian(movie.AsSpan(at));
    }

    private static Mp4AudioTrack? TryReadTrack(Stream stream, byte[] movie, List<(uint Type, int Start, int End)> top, (uint Type, int Start, int End) trak,
        uint movieTimescale, long fileLength, Func<uint, bool> accept)
    {
        var trakChildren = Children(movie, trak.Start, trak.End);
        if (Find(trakChildren, "mdia") is not { } mdia) return null;
        var mdiaChildren = Children(movie, mdia.Start, mdia.End);
        if (Find(mdiaChildren, "hdlr") is not { } hdlr || hdlr.End - hdlr.Start < 12 || BinaryPrimitives.ReadUInt32BigEndian(movie.AsSpan(hdlr.Start + 8)) != Tag("soun")) return null;
        if (Find(mdiaChildren, "minf") is not { } minf || Find(Children(movie, minf.Start, minf.End), "stbl") is not { } stbl) return null;
        var table = Children(movie, stbl.Start, stbl.End);
        if (Find(table, "stsd") is not { } stsd || stsd.End - stsd.Start < 8) return null;
        var entries = Children(movie, stsd.Start + 8, stsd.End);
        if (entries.Count == 0 || !accept(entries[0].Type)) return null;
        if (Find(mdiaChildren, "mdhd") is not { } mdhd) throw new InvalidDataException("The audio track has no media header.");
        uint mediaTimescale = ReadTimescale(movie, mdhd);
        if (mediaTimescale == 0) throw new InvalidDataException("The audio track has no time scale.");
        if (Find(table, "stsz") is not { } stsz || Find(table, "stsc") is not { } stsc || Find(table, "stts") is not { } stts) throw new InvalidDataException("The audio track has no sample table.");
        bool wide = Find(table, "stco") is null;
        if ((Find(table, "stco") ?? Find(table, "co64")) is not { } chunks) throw new InvalidDataException("The audio track has no chunk offsets.");

        int[] sizes = ReadSizes(movie, stsz, fileLength);
        long[] offsets = ReadOffsets(movie, stsc, chunks, wide, sizes, fileLength);
        if (offsets.Length < sizes.Length) sizes = sizes[..offsets.Length];
        long[] durations = ReadDurations(movie, stts, offsets.Length);
        int[] descriptions = Mp4SampleDescriptions.FromChunks(movie.AsSpan(stsc.Start, stsc.End - stsc.Start), ChunkCount(movie, chunks), offsets.Length);
        if (Find(top, "mvex") is { } mvex && Find(trakChildren, "tkhd") is { } tkhd)
        {
            Mp4FragmentSamples fragments = new();
            Mp4Fragments.Read(stream, movie.AsSpan(mvex.Start, mvex.End - mvex.Start), ReadTrackId(movie, tkhd), fileLength, MaxSampleBytes, fragments);
            offsets = [.. offsets, .. fragments.Offsets];
            sizes = [.. sizes, .. fragments.Sizes];
            durations = [.. durations, .. fragments.Durations];
            descriptions = [.. descriptions, .. fragments.Descriptions];
        }
        if (offsets.Length == 0) throw new NotSupportedException("The audio track holds no samples.");
        // The samples decode with one configuration: every entry they use must be the first one's bytes (entries nothing uses do not matter).
        var entry = entries[Math.Min(descriptions[0], entries.Count) - 1];
        foreach (int used in Mp4SampleDescriptions.Used(descriptions))
        {
            if (used > entries.Count) throw new InvalidDataException("An MP4 sample names a sample entry the track does not have.");
            var other = entries[used - 1];
            if (other.Type != entry.Type || !movie.AsSpan(other.Start, other.End - other.Start).SequenceEqual(movie.AsSpan(entry.Start, entry.End - entry.Start)))
                throw new NotSupportedException("The MP4 track switches between different audio configurations.");
        }
        if (!accept(entry.Type)) return null;
        Mp4EditListEntry[] edits = ReadEdits(movie, trakChildren);
        return new Mp4AudioTrack(entry.Type, movie[entry.Start..entry.End], mediaTimescale, movieTimescale, offsets, sizes, durations, edits);
    }

    private static long ChunkCount(byte[] movie, (uint Type, int Start, int End) chunks) =>
        chunks.End - chunks.Start >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(movie.AsSpan(chunks.Start + 4)) : 0;

    // tkhd: version and flags, creation and modification times (4 or 8 bytes each), then track_ID.
    private static uint ReadTrackId(byte[] movie, (uint Type, int Start, int End) tkhd)
    {
        int at = movie[tkhd.Start] == 1 ? 20 : 12;
        if (tkhd.End - tkhd.Start < at + 4) throw new InvalidDataException("The track header is damaged.");
        return BinaryPrimitives.ReadUInt32BigEndian(movie.AsSpan(tkhd.Start + at));
    }

    private static Mp4EditListEntry[] ReadEdits(byte[] movie, List<(uint Type, int Start, int End)> trakChildren)
    {
        if (Find(trakChildren, "edts") is not { } edts || Find(Children(movie, edts.Start, edts.End), "elst") is not { } elst) return [];
        ReadOnlySpan<byte> data = movie.AsSpan(elst.Start, elst.End - elst.Start);
        if (data.Length < 8) return [];
        int version = data[0];
        int entrySize = version == 1 ? 20 : 12;
        long count = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data[4..]), (data.Length - 8) / entrySize);
        Mp4EditListEntry[] edits = new Mp4EditListEntry[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> e = data[(8 + i * entrySize)..];
            long duration = version == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(e) : BinaryPrimitives.ReadUInt32BigEndian(e);
            long mediaTime = version == 1 ? BinaryPrimitives.ReadInt64BigEndian(e[8..]) : BinaryPrimitives.ReadInt32BigEndian(e[4..]);
            ReadOnlySpan<byte> rate = e[(version == 1 ? 16 : 8)..];
            edits[i] = new Mp4EditListEntry(duration, mediaTime, BinaryPrimitives.ReadInt16BigEndian(rate), BinaryPrimitives.ReadInt16BigEndian(rate[2..]));
        }
        return edits;
    }

    private static int[] ReadSizes(byte[] movie, (uint Type, int Start, int End) box, long fileLength)
    {
        ReadOnlySpan<byte> data = movie.AsSpan(box.Start, box.End - box.Start);
        if (data.Length < 12) throw new InvalidDataException("The sample size table is damaged.");
        uint fixedSize = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        if (count > fileLength) throw new InvalidDataException("The sample size table is damaged.");
        int[] sizes = new int[count];
        if (fixedSize != 0)
        {
            if (fixedSize > MaxSampleBytes) throw new InvalidDataException("An MP4 sample is implausibly large.");
            Array.Fill(sizes, (int)fixedSize);
            return sizes;
        }
        if (data.Length - 12 < (long)count * 4) throw new InvalidDataException("The sample size table is truncated.");
        for (int i = 0; i < sizes.Length; i++)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(data[(12 + i * 4)..]);
            if (size > MaxSampleBytes) throw new InvalidDataException("An MP4 sample is implausibly large.");
            sizes[i] = (int)size;
        }
        return sizes;
    }

    private static long[] ReadOffsets(byte[] movie, (uint Type, int Start, int End) stsc, (uint Type, int Start, int End) chunkBox, bool wide, int[] sizes, long fileLength)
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
                    // A sample that reaches past the end of the file (a cut-off download) ends the track there.
                    if (position < 0 || position + sizes[sample] > fileLength) return [.. offsets];
                    offsets.Add(position);
                    position += sizes[sample];
                    sample++;
                }
            }
        }
        return [.. offsets];
    }

    // The duration of each of the first `count` samples; samples the table does not cover get the last duration it gives.
    private static long[] ReadDurations(byte[] movie, (uint Type, int Start, int End) stts, int count)
    {
        ReadOnlySpan<byte> data = movie.AsSpan(stts.Start, stts.End - stts.Start);
        if (data.Length < 8) throw new InvalidDataException("The time-to-sample table is damaged.");
        uint runs = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        if (data.Length - 8 < (long)runs * 8) throw new InvalidDataException("The time-to-sample table is truncated.");
        long[] durations = new long[count];
        int sample = 0;
        long delta = 0;
        for (int run = 0; run < runs && sample < count; run++)
        {
            uint repeat = BinaryPrimitives.ReadUInt32BigEndian(data[(8 + run * 8)..]);
            delta = BinaryPrimitives.ReadUInt32BigEndian(data[(12 + run * 8)..]);
            for (uint i = 0; i < repeat && sample < count; i++) durations[sample++] = delta;
        }
        for (; sample < count; sample++) durations[sample] = delta;
        return durations;
    }
}
