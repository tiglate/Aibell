namespace Aibell.Audio.Matroska;

/// <summary>
/// A picture attached to a Matroska file (RFC 9559 Attachments / AttachedFile with a JPEG or PNG media type). <see cref="IsFrontCover"/> follows
/// the Matroska cover art convention: the normal cover is named "cover.jpg" or "cover.png" (case-sensitive), its landscape variant "cover_land",
/// and the small ones are prefixed "small_".
/// </summary>
public sealed record MatroskaPicture(string FileName, string MediaType, string? Description, byte[] Data)
{
    /// <summary>True for the normal (portrait or square) cover.</summary>
    public bool IsFrontCover => FileName is "cover.jpg" or "cover.png";

}

/// <summary>Reads the pictures attached to a Matroska or WebM file.</summary>
public static class MatroskaPictures
{
    internal const long EbmlHeader = 0x1A45DFA3, Segment = 0x18538067, SeekHead = 0x114D9B74, Seek = 0x4DBB, SeekId = 0x53AB, SeekPosition = 0x53AC;
    internal const long Attachments = 0x1941A469, AttachedFile = 0x61A7, FileDescription = 0x467E, FileName = 0x466E, FileMediaType = 0x4660;
    internal const long FileData = 0x465C, FileUid = 0x46AE;

    /// <summary>The most bytes of attachments read (fonts and other files of a video can be large; pictures rarely are).</summary>
    internal const int MaxAttachmentsBytes = 64 << 20;

    /// <summary>
    /// The pictures of the file (seekable, positioned at its start), in storage order. Files that are not JPEG or PNG are left out, as are
    /// attachments larger than this reader takes. Throws <see cref="NotSupportedException"/> for a file that is not Matroska.
    /// </summary>
    public static IReadOnlyList<MatroskaPicture> Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        List<MatroskaPicture> pictures = [];
        foreach (byte[] attachments in ReadAttachments(stream))
        {
            foreach (var (id, start, end) in EbmlReader.Children(attachments))
            {
                if (id == AttachedFile && Parse(attachments.AsSpan(start, end - start)) is { } picture) pictures.Add(picture);
            }
        }
        return pictures;
    }

    // An AttachedFile that is a picture, or null.
    internal static MatroskaPicture? Parse(ReadOnlySpan<byte> file)
    {
        string? name = null, type = null, description = null;
        byte[]? data = null;
        foreach (var (id, start, end) in EbmlReader.Children(file))
        {
            ReadOnlySpan<byte> value = file[start..end];
            if (id == FileName) name = Text(value);
            else if (id == FileMediaType) type = Text(value);
            else if (id == FileDescription) description = Text(value);
            else if (id == FileData) data = value.ToArray();
        }
        if (name is null || data is null || !IsPictureType(type)) return null;
        return new MatroskaPicture(name, type!.ToLowerInvariant(), string.IsNullOrEmpty(description) ? null : description, data);
    }

    internal static bool IsPictureType(string? mediaType) =>
        mediaType is not null && (mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) || mediaType.Equals("image/jpg", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase));

    private static string Text(ReadOnlySpan<byte> value) => System.Text.Encoding.UTF8.GetString(value).TrimEnd('\0').Trim();

    // The bodies of the Attachments elements: the top-level walk (clusters skipped by size), then the SeekHead's targets.
    private static List<byte[]> ReadAttachments(Stream stream)
    {
        if (!stream.CanSeek) throw new NotSupportedException("Matroska attachment reading needs a seekable stream.");
        EbmlReader reader = new(stream, stream.Position);
        if (reader.ReadId() != EbmlHeader) throw new NotSupportedException("This is not a Matroska file.");
        reader.Skip(Math.Max(0, reader.ReadSize()));
        long segmentSize;
        while (true)
        {
            long id = reader.ReadId();
            if (id < 0) throw new NotSupportedException("The Matroska file has no segment.");
            segmentSize = reader.ReadSize();
            if (id == Segment) break;
            if (segmentSize < 0) throw new InvalidDataException("A Matroska element has no size.");
            reader.Skip(segmentSize);
        }
        long segmentStart = reader.Position;
        long segmentEnd = segmentSize < 0 ? reader.Length : Math.Min(reader.Length, segmentStart + segmentSize);
        List<byte[]> found = [];
        List<long> sought = [];
        HashSet<long> read = [];
        void Take(long id, long position, long size)
        {
            if (!read.Add(position)) return;
            if (id == Attachments && size <= MaxAttachmentsBytes) found.Add(reader.ReadBody(size, MaxAttachmentsBytes));
            else if (id == SeekHead && size <= 1 << 20) sought.AddRange(SeekTargets(reader.ReadBody(size, 1 << 20), segmentStart));
        }
        while (reader.Position < segmentEnd)
        {
            long position = reader.Position;
            long id = reader.ReadId();
            if (id < 0) break;
            long size = reader.ReadSize();
            long bodyStart = reader.Position;
            if (size < 0 || bodyStart + size > reader.Length) break;
            Take(id, position, size);
            reader.Seek(bodyStart + size);
        }
        foreach (long position in sought)
        {
            if (position < segmentStart || position >= segmentEnd || read.Contains(position)) continue;
            reader.Seek(position);
            if (reader.ReadId() != Attachments) continue;
            long size = reader.ReadSize();
            if (size < 0 || reader.Position + size > reader.Length) continue;
            Take(Attachments, position, size);
        }
        return found;
    }

    private static IEnumerable<long> SeekTargets(byte[] seekHead, long segmentStart)
    {
        foreach (var (id, start, end) in EbmlReader.Children(seekHead))
        {
            if (id != Seek) continue;
            long position = -1, target = 0;
            foreach (var (childId, s, e) in EbmlReader.Children(seekHead.AsSpan(start, end - start)))
            {
                ReadOnlySpan<byte> data = seekHead.AsSpan(start + s, e - s);
                if (childId == SeekId) target = (long)EbmlReader.UInt(data);
                else if (childId == SeekPosition) position = (long)EbmlReader.UInt(data);
            }
            if (position >= 0 && target == Attachments) yield return segmentStart + position;
        }
    }
}
