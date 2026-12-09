using System.Buffers.Binary;

namespace Aibell.Audio;

/// <summary>
/// The samples of one track gathered from the movie fragments of an MP4 file: file offset, size, duration (in media ticks) and the 1-based
/// sample_description_index (tfhd, else trex) of each.
/// </summary>
public sealed class Mp4FragmentSamples
{
    public List<long> Offsets { get; } = [];

    public List<int> Sizes { get; } = [];

    public List<long> Durations { get; } = [];

    public List<int> Descriptions { get; } = [];
}

/// <summary>
/// Reads the samples of a track from the movie fragments of a fragmented MP4 file (ISO/IEC 14496-12 8.8): the movie box holds an <c>mvex</c> box
/// with the track's defaults (<c>trex</c>), and each top-level <c>moof</c> box holds track fragments (<c>traf</c>) whose header (<c>tfhd</c>)
/// overrides the defaults and whose runs (<c>trun</c>) list the samples.
/// </summary>
public static class Mp4Fragments
{
    private const int MaxFragmentBytes = 64 << 20;

    private static readonly uint Moof = Tag("moof"), Traf = Tag("traf"), Tfhd = Tag("tfhd"), Trun = Tag("trun"), Trex = Tag("trex");

    /// <summary>
    /// Appends to <paramref name="samples"/> every sample of track <paramref name="trackId"/> in the fragments of <paramref name="stream"/> (seekable),
    /// in file order. <paramref name="mvex"/> is the content of the movie box's <c>mvex</c> box (after its header). A sample larger than
    /// <paramref name="maxSampleBytes"/> is an <see cref="InvalidDataException"/>; a sample or fragment cut off by the end of the file ends the
    /// track there.
    /// </summary>
    public static void Read(Stream stream, ReadOnlySpan<byte> mvex, uint trackId, long fileLength, int maxSampleBytes, Mp4FragmentSamples samples)
    {
        uint defaultDuration = 0, defaultSize = 0, defaultDescription = 1;
        foreach ((uint type, int start, int end) in Children(mvex))
        {
            if (type != Trex || end - start < 24 || BinaryPrimitives.ReadUInt32BigEndian(mvex[(start + 4)..]) != trackId) continue;
            defaultDescription = Math.Max(1, BinaryPrimitives.ReadUInt32BigEndian(mvex[(start + 8)..]));
            defaultDuration = BinaryPrimitives.ReadUInt32BigEndian(mvex[(start + 12)..]);
            defaultSize = BinaryPrimitives.ReadUInt32BigEndian(mvex[(start + 16)..]);
        }
        Span<byte> header = stackalloc byte[16];
        stream.Seek(0, SeekOrigin.Begin);
        while (stream.Position + 8 <= fileLength)
        {
            long start = stream.Position;
            stream.ReadExactly(header[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            int headerSize = 8;
            if (size == 1)
            {
                if (start + 16 > fileLength) break;
                stream.ReadExactly(header[8..16]);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
                headerSize = 16;
            }
            else if (size == 0) size = fileLength - start;
            // A cut-off file keeps the fragments that are whole.
            if (size < headerSize || size > fileLength - start) break;
            if (type == Moof)
            {
                if (size - headerSize > MaxFragmentBytes) throw new InvalidDataException("An MP4 movie fragment box is too large.");
                byte[] moof = new byte[size - headerSize];
                stream.ReadExactly(moof);
                ReadMovieFragment(moof, start, trackId, defaultDuration, defaultSize, defaultDescription, fileLength, maxSampleBytes, samples);
            }
            stream.Seek(start + size, SeekOrigin.Begin);
        }
    }

    private static void ReadMovieFragment(byte[] moof, long moofStart, uint trackId, uint trexDuration, uint trexSize, uint trexDescription, long fileLength,
        int maxSampleBytes, Mp4FragmentSamples samples)
    {
        // Without an explicit base, the first track fragment's data is based at the moof box and each later one follows the previous one's data.
        long dataEnd = moofStart;
        foreach ((uint trafType, int trafStart, int trafEnd) in Children(moof))
        {
            if (trafType != Traf) continue;
            ReadOnlySpan<byte> traf = moof.AsSpan(trafStart, trafEnd - trafStart);
            List<(uint Type, int Start, int End)> parts = Children(traf);
            if (parts.FirstOrDefault(p => p.Type == Tfhd) is not { End: > 0 } tfhd || tfhd.End - tfhd.Start < 8) continue;
            ReadOnlySpan<byte> fields = traf[tfhd.Start..tfhd.End];
            int flags = fields[1] << 16 | fields[2] << 8 | fields[3];
            uint id = BinaryPrimitives.ReadUInt32BigEndian(fields[4..]);
            int at = 8;
            // default-base-is-moof (0x020000) bases every run at the moof box.
            long baseOffset = (flags & 0x020000) != 0 ? moofStart : dataEnd;
            uint duration = trexDuration, size = trexSize, description = trexDescription;
            if ((flags & 0x01) != 0 && fields.Length >= at + 8)
            {
                baseOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(fields[at..]);
                at += 8;
            }
            if ((flags & 0x02) != 0 && fields.Length >= at + 4)
            {
                description = Math.Max(1, BinaryPrimitives.ReadUInt32BigEndian(fields[at..]));
                at += 4;
            }
            if ((flags & 0x08) != 0 && fields.Length >= at + 4)
            {
                duration = BinaryPrimitives.ReadUInt32BigEndian(fields[at..]);
                at += 4;
            }
            if ((flags & 0x10) != 0 && fields.Length >= at + 4) size = BinaryPrimitives.ReadUInt32BigEndian(fields[at..]);
            long position = baseOffset;
            foreach ((uint type, int start, int end) in parts)
            {
                if (type != Trun || end - start < 8) continue;
                ReadOnlySpan<byte> run = traf[start..end];
                int runFlags = run[1] << 16 | run[2] << 8 | run[3];
                uint count = BinaryPrimitives.ReadUInt32BigEndian(run[4..]);
                int p = 8;
                if ((runFlags & 0x01) != 0)
                {
                    if (run.Length < p + 4) break;
                    position = baseOffset + BinaryPrimitives.ReadInt32BigEndian(run[p..]);
                    p += 4;
                }
                if ((runFlags & 0x04) != 0) p += 4;
                bool hasDuration = (runFlags & 0x100) != 0, hasSize = (runFlags & 0x200) != 0;
                int skipped = ((runFlags & 0x400) != 0 ? 4 : 0) + ((runFlags & 0x800) != 0 ? 4 : 0);
                int entry = (hasDuration ? 4 : 0) + (hasSize ? 4 : 0) + skipped;
                if (run.Length - p < (long)count * entry) throw new InvalidDataException("A track fragment run is truncated.");
                for (uint i = 0; i < count; i++)
                {
                    uint sampleDuration = duration, sampleSize = size;
                    if (hasDuration)
                    {
                        sampleDuration = BinaryPrimitives.ReadUInt32BigEndian(run[p..]);
                        p += 4;
                    }
                    if (hasSize)
                    {
                        sampleSize = BinaryPrimitives.ReadUInt32BigEndian(run[p..]);
                        p += 4;
                    }
                    p += skipped;
                    if (id == trackId)
                    {
                        if (sampleSize > maxSampleBytes) throw new InvalidDataException("An MP4 sample is implausibly large.");
                        // A sample that reaches past the end of the file (a cut-off download) ends the track there.
                        if (position < 0 || position + sampleSize > fileLength) return;
                        samples.Offsets.Add(position);
                        samples.Sizes.Add((int)sampleSize);
                        samples.Durations.Add(sampleDuration);
                        samples.Descriptions.Add((int)Math.Min(description, int.MaxValue));
                    }
                    position += sampleSize;
                }
            }
            dataEnd = position;
        }
    }

    private static List<(uint Type, int Start, int End)> Children(ReadOnlySpan<byte> data)
    {
        List<(uint, int, int)> boxes = [];
        int position = 0;
        while (data.Length - position >= 8)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(data[(position + 4)..]);
            int header = 8;
            if (size == 1)
            {
                if (data.Length - position < 16) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data[(position + 8)..]);
                header = 16;
            }
            else if (size == 0) size = data.Length - position;
            if (size < header || size > data.Length - position) break;
            boxes.Add((type, position + header, position + (int)size));
            position += (int)size;
        }
        return boxes;
    }

    private static uint Tag(string name) => BinaryPrimitives.ReadUInt32BigEndian(System.Text.Encoding.ASCII.GetBytes(name));
}
