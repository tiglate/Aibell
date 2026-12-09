using System.Globalization;

namespace Aibell.Audio.Matroska;

/// <summary>
/// The library fields of a Matroska or WebM file (RFC 9559 and its tagging rules): the tags (Tags / Tag / SimpleTag) that apply to the whole file
/// or to its audio track, the segment title, and the audio format and exact duration from <see cref="MatroskaDecoder"/> when it can play the
/// track (else the segment duration). A Tag's TargetTypeValue says what it describes: 50 the album, 30 the track; a Tag without one is read as
/// describing the track, as FFmpeg and most taggers write them.
/// </summary>
public sealed record MatroskaTags(
    string? Title,
    string? Artist,
    string? Album,
    string? AlbumArtist,
    string? Genre,
    string? Composer,
    string? Comment,
    int TrackNumber,
    int DiscNumber,
    int Year,
    TimeSpan Duration,
    int SampleRate,
    int Channels)
{
    private const long EbmlHeader = 0x1A45DFA3, Segment = 0x18538067, SeekHead = 0x114D9B74, Seek = 0x4DBB, SeekId = 0x53AB, SeekPosition = 0x53AC;
    private const long Info = 0x1549A966, TimestampScale = 0x2AD7B1, DurationElement = 0x4489, SegmentTitle = 0x7BA9;
    private const long Tracks = 0x1654AE6B, TrackEntry = 0xAE, TrackType = 0x83, TrackUid = 0x73C5;
    private const long TagsElement = 0x1254C367, Tag = 0x7373, Targets = 0x63C0, TargetTypeValue = 0x68CA, TagTrackUid = 0x63C5;
    private const long TagEditionUid = 0x63C9, TagChapterUid = 0x63C4, TagAttachmentUid = 0x63C6, SimpleTag = 0x67C8, TagName = 0x45A3, TagString = 0x4487;
    private const int MaxElementBytes = 16 << 20;

    /// <summary>Reads the tags of a Matroska file (seekable, positioned at its start). Throws <see cref="NotSupportedException"/> for other files.</summary>
    public static MatroskaTags Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek) throw new NotSupportedException("Matroska tag reading needs a seekable stream.");
        long origin = stream.Position;
        EbmlReader reader = new(stream, origin);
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

        // The top-level elements, clusters skipped by their size (Tags are often written after them), then those the SeekHead points at when a
        // cluster of unknown size stopped the walk.
        byte[]? info = null, tracks = null;
        List<byte[]> tags = [];
        List<long> sought = [];
        HashSet<long> read = [];
        void Take(long id, long position, long size)
        {
            if (!read.Add(position)) return;
            if (id == Info) info = reader.ReadBody(size, MaxElementBytes);
            else if (id == Tracks) tracks = reader.ReadBody(size, MaxElementBytes);
            else if (id == TagsElement) tags.Add(reader.ReadBody(size, MaxElementBytes));
            else if (id == SeekHead) sought.AddRange(SeekTargets(reader.ReadBody(size, MaxElementBytes), segmentStart));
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
            long id = reader.ReadId();
            if (id is not (Info or Tracks or TagsElement)) continue;
            long size = reader.ReadSize();
            if (size < 0 || reader.Position + size > reader.Length) continue;
            Take(id, position, size);
        }

        (string? segmentTitle, TimeSpan segmentDuration) = ReadInfo(info);
        ulong audioUid = AudioTrackUid(tracks);
        Dictionary<string, string> track = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> album = new(StringComparer.OrdinalIgnoreCase);
        foreach (byte[] body in tags) ReadTags(body, audioUid, track, album);

        TimeSpan duration = segmentDuration;
        int sampleRate = 0, channels = 0;
        try
        {
            stream.Seek(origin, SeekOrigin.Begin);
            using IAudioDecoder decoder = MatroskaDecoder.Open(new NonClosingStream(stream));
            sampleRate = decoder.SampleRate;
            channels = decoder.Channels;
            if (decoder.TotalFrames > 0) duration = TimeSpan.FromSeconds((double)decoder.TotalFrames / decoder.SampleRate);
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidDataException or EndOfStreamException)
        {
            // A codec this player does not decode: the segment duration stands.
        }

        string? Track(params string[] names) => names.Select(n => track.GetValueOrDefault(n)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        string? Album(params string[] names) => names.Select(n => album.GetValueOrDefault(n)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        return new MatroskaTags(
            Track("TITLE") ?? NullIfBlank(segmentTitle),
            Track("ARTIST") ?? Album("ARTIST"),
            Track("ALBUM") ?? Album("TITLE", "ALBUM"),
            Track("ALBUM_ARTIST", "ALBUMARTIST") ?? Album("ARTIST", "ALBUM_ARTIST"),
            Track("GENRE") ?? Album("GENRE"),
            Track("COMPOSER") ?? Album("COMPOSER"),
            Track("COMMENT", "DESCRIPTION") ?? Album("COMMENT"),
            Number(Track("PART_NUMBER", "TRACKNUMBER", "TRACK_NUMBER", "TRACK")),
            Number(Track("DISC", "DISCNUMBER", "DISC_NUMBER") ?? Album("PART_NUMBER", "DISC", "DISCNUMBER")),
            ParseYear(Track("DATE_RELEASED", "DATE_RECORDED", "DATE", "YEAR") ?? Album("DATE_RELEASED", "DATE_RECORDED", "DATE", "YEAR")),
            duration,
            sampleRate,
            channels);
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    // "3" or "3/9": the leading number.
    private static int Number(string? value)
    {
        if (value is null) return 0;
        string digits = new([.. value.Trim().TakeWhile(char.IsAsciiDigit)]);
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : 0;
    }

    // "2001", "2001-05-17" or "2001-05-17T10:00:00": the year.
    private static int ParseYear(string? value)
    {
        int year = value is { Length: >= 4 } ? Number(value[..4]) : 0;
        return year is >= 1 and <= 9999 ? year : 0;
    }

    // SeekHead: Seek entries naming an element ID and its position from the start of the segment's data.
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
            if (position >= 0 && target is Info or Tracks or TagsElement) yield return segmentStart + position;
        }
    }

    private static (string? Title, TimeSpan Duration) ReadInfo(byte[]? info)
    {
        if (info is null) return (null, TimeSpan.Zero);
        string? title = null;
        double duration = 0;
        ulong scale = 1_000_000;
        foreach (var (id, start, end) in EbmlReader.Children(info))
        {
            ReadOnlySpan<byte> data = info.AsSpan(start, end - start);
            if (id == SegmentTitle) title = System.Text.Encoding.UTF8.GetString(data).TrimEnd('\0');
            else if (id == DurationElement) duration = EbmlReader.Float(data);
            else if (id == TimestampScale) scale = EbmlReader.UInt(data);
        }
        double seconds = duration * scale / 1e9;
        return (title, double.IsFinite(seconds) && seconds > 0 && seconds < 1e7 ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero);
    }

    // The TrackUID of the first audio track (0 when there is none), so tags aimed at other tracks are left out.
    private static ulong AudioTrackUid(byte[]? tracks)
    {
        if (tracks is null) return 0;
        foreach (var (id, start, end) in EbmlReader.Children(tracks))
        {
            if (id != TrackEntry) continue;
            ulong type = 0, uid = 0;
            foreach (var (childId, s, e) in EbmlReader.Children(tracks.AsSpan(start, end - start)))
            {
                ReadOnlySpan<byte> data = tracks.AsSpan(start + s, e - s);
                if (childId == TrackType) type = EbmlReader.UInt(data);
                else if (childId == TrackUid) uid = EbmlReader.UInt(data);
            }
            if (type == 2) return uid;
        }
        return 0;
    }

    // Tags that target the whole file or the audio track: track-level (30, or no TargetTypeValue) into `track`, album-level (50) into `album`.
    // Tags aimed at chapters, editions, attachments or other tracks, and other levels, are left out. The first value of a name wins.
    private static void ReadTags(byte[] body, ulong audioUid, Dictionary<string, string> track, Dictionary<string, string> album)
    {
        foreach (var (id, start, end) in EbmlReader.Children(body))
        {
            if (id != Tag) continue;
            ReadOnlySpan<byte> tag = body.AsSpan(start, end - start);
            ulong level = 0;
            bool applies = true;
            List<(string, string)> values = [];
            foreach (var (childId, s, e) in EbmlReader.Children(tag))
            {
                ReadOnlySpan<byte> data = tag[s..e];
                if (childId == Targets)
                {
                    foreach (var (targetId, ts, te) in EbmlReader.Children(data))
                    {
                        ReadOnlySpan<byte> value = data[ts..te];
                        if (targetId == TargetTypeValue) level = EbmlReader.UInt(value);
                        else if (targetId == TagTrackUid && EbmlReader.UInt(value) is var uid && uid != 0 && uid != audioUid) applies = false;
                        else if (targetId is TagEditionUid or TagChapterUid or TagAttachmentUid && EbmlReader.UInt(value) != 0) applies = false;
                    }
                }
                else if (childId == SimpleTag) ReadSimpleTag(data, values);
            }
            Dictionary<string, string>? into = level switch
            {
                0 or 30 => track,
                50 => album,
                _ => null
            };
            if (!applies || into is null) continue;
            foreach ((string name, string value) in values) into.TryAdd(name, value);
        }
    }

    private static void ReadSimpleTag(ReadOnlySpan<byte> simple, List<(string, string)> values)
    {
        string? name = null, text = null;
        foreach (var (id, start, end) in EbmlReader.Children(simple))
        {
            if (id == TagName) name = System.Text.Encoding.UTF8.GetString(simple[start..end]).TrimEnd('\0').Trim();
            else if (id == TagString) text = System.Text.Encoding.UTF8.GetString(simple[start..end]).TrimEnd('\0').Trim();
        }
        if (name is { Length: > 0 } && text is not null) values.Add((name, text));
    }

    // Lets the decoder be disposed without closing the caller's stream.
    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
