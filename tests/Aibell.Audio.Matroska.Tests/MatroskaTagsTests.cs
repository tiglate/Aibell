namespace Aibell.Audio.Matroska.Tests;

public class MatroskaTagsTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    [Test]
    public void FfmpegTags_AreRead()
    {
        MatroskaTags tags = MatroskaTags.Read(File.OpenRead(Fixture("xiph-containers/tagged_vorbis.mka")));

        Assert.That(tags, Is.EqualTo(new MatroskaTags(
            "Tagged Title", "Tagged Artist", "Tagged Album", "Tagged Album Artist", "Tagged Genre", "Tagged Composer", "Tagged Comment",
            3, 2, 2001, TimeSpan.FromSeconds(0.5), 44100, 2)));
    }

    [Test]
    public void UntaggedFile_GivesTheFormatAndExactDuration()
    {
        MatroskaTags tags = MatroskaTags.Read(File.OpenRead(Fixture("xiph-containers/opus_6ch.mka")));

        Assert.That((tags.Title, tags.Artist, tags.TrackNumber), Is.EqualTo(((string?)null, (string?)null, 0)));
        Assert.That((tags.SampleRate, tags.Channels), Is.EqualTo((48000, 6)));
        using IAudioDecoder decoder = MatroskaDecoder.Open(File.OpenRead(Fixture("xiph-containers/opus_6ch.mka")));
        Assert.That(tags.Duration, Is.EqualTo(TimeSpan.FromSeconds((double)decoder.TotalFrames / 48000)));
    }

    private static byte[] Build(List<(int, long, (string, string)[])> tags, string? segmentTitle = null)
    {
        byte[] file = File.ReadAllBytes(Fixture("xiph-containers/opus_stereo.webm"));
        MatroskaTrack track = MatroskaTrack.Read(new MemoryStream(file));
        List<byte[]> frames = [.. track.Offsets.Select((offset, i) => file.AsSpan((int)offset, track.Sizes[i]).ToArray())];
        return new MatroskaBuilder { CodecId = track.CodecId, CodecPrivate = track.Private, Frames = frames, Tags = tags, SegmentTitle = segmentTitle }.Build();
    }

    [Test]
    public void TargetLevels_SeparateTheTrackFromTheAlbum()
    {
        byte[] file = Build(
        [
            (50, 0, [("TITLE", "The Album"), ("ARTIST", "Album Band"), ("DATE_RELEASED", "1999"), ("PART_NUMBER", "2")]),
            (30, 77, [("TITLE", "The Song"), ("ARTIST", "Song Singer"), ("PART_NUMBER", "7")]),
            // A tag aimed at another track, and one at a chapter level, change nothing.
            (30, 99, [("TITLE", "Another Track")]),
            (10, 0, [("TITLE", "A Shot")])
        ], segmentTitle: "Segment Title");

        MatroskaTags tags = MatroskaTags.Read(new MemoryStream(file));

        Assert.That((tags.Title, tags.Artist, tags.Album, tags.AlbumArtist), Is.EqualTo(("The Song", "Song Singer", "The Album", "Album Band")));
        Assert.That((tags.TrackNumber, tags.DiscNumber, tags.Year), Is.EqualTo((7, 2, 1999)));
    }

    [Test]
    public void WithoutATitleTag_TheSegmentTitleIsUsed()
    {
        // The Tags element comes after the clusters and there is no SeekHead: the walk over the top level finds it.
        byte[] file = Build([(0, 0, [("ARTIST", "Somebody")])], segmentTitle: "Segment Title");

        MatroskaTags tags = MatroskaTags.Read(new MemoryStream(file));

        Assert.That((tags.Title, tags.Artist), Is.EqualTo(("Segment Title", "Somebody")));
    }

    [Test]
    public void NotMatroska_IsRefused()
    {
        Assert.Throws<NotSupportedException>(() => MatroskaTags.Read(File.OpenRead(Fixture("opus/long_48k.opus"))));
    }
}
