namespace Aibell.Audio.Matroska.Tests;

public enum Lacing { None, Xiph, Fixed, Ebml }

/// <summary>
/// Writes a small Matroska file around given frames, in shapes FFmpeg does not write: laced blocks (Xiph, fixed-size, EBML), BlockGroups instead
/// of SimpleBlocks, Segment and Cluster elements of unknown size, header-stripped frames and encrypted tracks. Written from RFC 8794 and RFC 9559.
/// </summary>
internal sealed class MatroskaBuilder
{
    public required string CodecId { get; init; }

    public required byte[] CodecPrivate { get; init; }

    public required List<byte[]> Frames { get; init; }

    public long CodecDelay { get; init; }

    public long EndPadding { get; init; }

    public Lacing Lacing { get; init; }

    public bool BlockGroups { get; init; }

    public bool UnknownSizes { get; init; }

    public byte[] StrippedPrefix { get; init; } = [];

    public bool Encrypted { get; init; }

    public string DocType { get; init; } = "webm";

    /// <summary>Tag elements written after the clusters: a TargetTypeValue (0 for none), a TagTrackUID (0 for none) and name/value pairs.</summary>
    public List<(int Level, long TrackUid, (string Name, string Value)[] Values)> Tags { get; init; } = [];

    /// <summary>The segment title (Info / Title), or null.</summary>
    public string? SegmentTitle { get; init; }

    /// <summary>The Audio element's SamplingFrequency, OutputSamplingFrequency and Channels (none is written when all are 0).</summary>
    public double SamplingFrequency { get; init; }

    public double OutputSamplingFrequency { get; init; }

    public int Channels { get; init; }

    /// <summary>Writes the Tags before the clusters (after the track list) instead of at the end, followed by a Void of <see cref="VoidAfterTags"/> bytes.</summary>
    public bool TagsFirst { get; init; }

    public int VoidAfterTags { get; init; }

    /// <summary>Starts the segment with a SeekHead pointing at the Tags (and at the Info when <see cref="SeekHeadOmitsTags"/>), followed by a Void.</summary>
    public bool WithSeekHead { get; init; }

    public bool SeekHeadOmitsTags { get; init; }

    public int VoidAfterSeekHead { get; init; }

    /// <summary>The audio track's TrackUID.</summary>
    public long TrackUid { get; init; } = 77;

    public byte[] Build()
    {
        List<byte> file = [];
        file.AddRange(Element(0x1A45DFA3, Element(0x4286, [1]), Element(0x4282, System.Text.Encoding.ASCII.GetBytes(DocType)), Element(0x4287, [4])));
        List<byte> segment = [];
        List<byte> head = [];
        head.AddRange(Element(0x1549A966, Element(0x2AD7B1, [0x0F, 0x42, 0x40]), SegmentTitle is null ? [] : Element(0x7BA9, System.Text.Encoding.UTF8.GetBytes(SegmentTitle))));
        List<byte[]> track = [Element(0xD7, [1]), Element(0x73C5, BigEndian(TrackUid)), Element(0x83, [2]), Element(0x86, System.Text.Encoding.ASCII.GetBytes(CodecId)), Element(0x63A2, CodecPrivate)];
        if (SamplingFrequency != 0 || Channels != 0)
        {
            List<byte> audio = [];
            if (SamplingFrequency != 0) audio.AddRange(Element(0xB5, BitConverter.GetBytes(BitConverter.DoubleToInt64Bits(SamplingFrequency)).Reverse().ToArray()));
            if (OutputSamplingFrequency != 0) audio.AddRange(Element(0x78B5, BitConverter.GetBytes(BitConverter.DoubleToInt64Bits(OutputSamplingFrequency)).Reverse().ToArray()));
            if (Channels != 0) audio.AddRange(Element(0x9F, [(byte)Channels]));
            track.Add(Element(0xE1, [.. audio]));
        }
        if (CodecDelay != 0) track.Add(Element(0x56AA, BigEndian(CodecDelay)));
        if (StrippedPrefix.Length > 0) track.Add(Element(0x6D80, Element(0x6240, Element(0x5034, Element(0x4254, [3]), Element(0x4255, StrippedPrefix)))));
        if (Encrypted) track.Add(Element(0x6D80, Element(0x6240, Element(0x5035, Element(0x47E1, [5])))));
        head.AddRange(Element(0x1654AE6B, Element(0xAE, [.. track.SelectMany(t => t)])));

        List<byte[]> frames = [.. Frames.Select(f => f.AsSpan().StartsWith(StrippedPrefix) ? f[StrippedPrefix.Length..] : throw new ArgumentException("A frame lacks the prefix."))];
        for (int first = 0; first < frames.Count; first += 20)
        {
            List<byte> cluster = [.. Element(0xE7, [0])];
            List<byte[]> part = frames.GetRange(first, Math.Min(20, frames.Count - first));
            int i = 0;
            while (i < part.Count)
            {
                int count = 1;
                if (Lacing != Lacing.None)
                {
                    while (count < 8 && i + count < part.Count && (Lacing != Lacing.Fixed || part[i + count].Length == part[i].Length)) count++;
                }
                bool last = first + i + count == frames.Count;
                byte[] block = Block(part.GetRange(i, count), count > 1 ? Lacing : Lacing.None, !BlockGroups);
                if (BlockGroups || (last && EndPadding != 0))
                {
                    List<byte> group = [];
                    if (last && EndPadding != 0) group.AddRange(Element(0x75A2, BigEndian(EndPadding)));
                    group.AddRange(Element(0xA1, block));
                    cluster.AddRange(Element(0xA0, [.. group]));
                }
                else cluster.AddRange(Element(0xA3, block));
                i += count;
            }
            segment.AddRange(UnknownSizes ? [.. Id(0x1F43B675), .. UnknownSize, .. cluster] : Element(0x1F43B675, [.. cluster]));
        }
        List<byte> tags = [];
        foreach ((int level, long uid, (string Name, string Value)[] values) in Tags)
        {
            List<byte> targets = [];
            if (level != 0) targets.AddRange(Element(0x68CA, [(byte)level]));
            if (uid != 0) targets.AddRange(Element(0x63C5, BigEndian(uid)));
            List<byte> tag = [.. Element(0x63C0, [.. targets])];
            foreach ((string name, string value) in values)
                tag.AddRange(Element(0x67C8, Element(0x45A3, System.Text.Encoding.UTF8.GetBytes(name)), Element(0x4487, System.Text.Encoding.UTF8.GetBytes(value))));
            tags.AddRange(Element(0x7373, [.. tag]));
        }
        byte[] tagsElement = Element(0x1254C367, [.. tags]);
        byte[] voidAfterTags = VoidAfterTags == 0 ? [] : [0xEC, 0x01, .. BigEndian(VoidAfterTags - 9)[1..], .. new byte[VoidAfterTags - 9]];
        List<byte> body = [.. head];
        if (TagsFirst) body.AddRange([.. tagsElement, .. voidAfterTags]);
        body.AddRange(segment);
        if (!TagsFirst) body.AddRange(tagsElement);
        if (WithSeekHead)
        {
            byte[] SeekHead(long tagsAt) => Element(0x114D9B74, SeekHeadOmitsTags
                ? Element(0x4DBB, Element(0x53AB, [0x15, 0x49, 0xA9, 0x66]), Element(0x53AC, BigEndian(0)))
                : Element(0x4DBB, Element(0x53AB, [0x12, 0x54, 0xC3, 0x67]), Element(0x53AC, BigEndian(tagsAt))));
            byte[] voidAfterHead = VoidAfterSeekHead == 0 ? [] : [0xEC, 0x01, .. BigEndian(VoidAfterSeekHead - 9)[1..], .. new byte[VoidAfterSeekHead - 9]];
            int prefix = SeekHead(0).Length + voidAfterHead.Length;
            long tagsAt = prefix + (TagsFirst ? head.Count : head.Count + segment.Count);
            // The Info is right after the SeekHead and its Void.
            body.InsertRange(0, [.. SeekHead(tagsAt), .. voidAfterHead]);
        }
        segment = body;
        file.AddRange(UnknownSizes ? [.. Id(0x18538067), .. UnknownSize, .. segment] : Element(0x18538067, [.. segment]));
        return [.. file];
    }

    private static byte[] Block(List<byte[]> frames, Lacing lacing, bool simple)
    {
        List<byte> block = [0x81, 0, 0, (byte)((simple ? 0x80 : 0) | (int)lacing << 1)];
        if (lacing != Lacing.None)
        {
            block.Add((byte)(frames.Count - 1));
            if (lacing == Lacing.Xiph)
            {
                foreach (byte[] frame in frames.Take(frames.Count - 1))
                {
                    int size = frame.Length;
                    for (; size >= 255; size -= 255) block.Add(255);
                    block.Add((byte)size);
                }
            }
            else if (lacing == Lacing.Ebml)
            {
                block.AddRange(Vint4(frames[0].Length));
                for (int i = 1; i < frames.Count - 1; i++) block.AddRange(Vint4(frames[i].Length - frames[i - 1].Length + ((1 << 27) - 1)));
            }
        }
        foreach (byte[] frame in frames) block.AddRange(frame);
        return [.. block];
    }

    private static byte[] Vint4(long value) => [(byte)(0x10 | value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static readonly byte[] UnknownSize = [0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];

    private static byte[] Id(long id)
    {
        int length = id > 0xFFFFFF ? 4 : id > 0xFFFF ? 3 : id > 0xFF ? 2 : 1;
        return [.. Enumerable.Range(0, length).Select(i => (byte)(id >> (8 * (length - 1 - i))))];
    }

    private static byte[] BigEndian(long value) => [.. Enumerable.Range(0, 8).Select(i => (byte)(value >> (8 * (7 - i))))];

    internal static byte[] Element(long id, params byte[][] body)
    {
        byte[] data = [.. body.SelectMany(b => b)];
        long size = data.Length;
        return [.. Id(id), 0x01, .. Enumerable.Range(0, 7).Select(i => (byte)(size >> (8 * (6 - i)))), .. data];
    }
}
