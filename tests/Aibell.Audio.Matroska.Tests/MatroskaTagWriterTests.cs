namespace Aibell.Audio.Matroska.Tests;

/// <summary>
/// Tag writing on FFmpeg's layout (tests/fixtures/xiph-containers/tagged_vorbis.mka: SeekHead, Tags before the clusters, CRC-32 elements) and on layouts made by
/// <see cref="MatroskaBuilder"/>: Tags before the clusters with or without room, and a SeekHead that must follow them when they move.
/// </summary>
public class MatroskaTagWriterTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static float[] Decode(byte[] file)
    {
        using IAudioDecoder decoder = MatroskaDecoder.Open(new MemoryStream(file));
        List<float> samples = [];
        float[] buffer = new float[4096 * decoder.Channels];
        int frames;
        while ((frames = decoder.Read(buffer, 4096)) > 0) samples.AddRange(buffer.AsSpan(0, frames * decoder.Channels).ToArray());
        return [.. samples];
    }

    private static byte[] Written(byte[] file, MatroskaTagEdit edit)
    {
        MemoryStream stream = new();
        stream.Write(file);
        MatroskaTagWriter.Write(stream, edit);
        return stream.ToArray();
    }

    private static MatroskaTags Tags(byte[] file) => MatroskaTags.Read(new MemoryStream(file));

    private static (List<byte[]> Frames, byte[] Private) VorbisFrames()
    {
        using FileStream stream = File.OpenRead(Fixture("xiph-containers/vorbis_stereo.mka"));
        MatroskaTrack track = MatroskaTrack.Read(stream);
        List<byte[]> frames = [];
        for (int i = 0; i < track.Offsets.Count; i++)
        {
            byte[] frame = new byte[track.Sizes[i]];
            stream.Seek(track.Offsets[i], SeekOrigin.Begin);
            stream.ReadExactly(frame);
            frames.Add(frame);
        }
        return (frames, track.Private);
    }

    private static MatroskaBuilder Built(bool tagsFirst = false, int voidAfterTags = 0, bool seekHead = false, bool seekHeadOmitsTags = false, int voidAfterSeekHead = 0)
    {
        (List<byte[]> frames, byte[] codecPrivate) = VorbisFrames();
        return new MatroskaBuilder
        {
            CodecId = "A_VORBIS",
            CodecPrivate = codecPrivate,
            Frames = frames,
            DocType = "matroska",
            Tags = [(0, 0, [("TITLE", "Old Title"), ("ARTIST", "Old Artist"), ("ENCODER", "Lavf")]), (50, 0, [("TITLE", "Old Album")])],
            TagsFirst = tagsFirst,
            VoidAfterTags = voidAfterTags,
            WithSeekHead = seekHead,
            SeekHeadOmitsTags = seekHeadOmitsTags,
            VoidAfterSeekHead = voidAfterSeekHead
        };
    }

    [Test]
    public void FfmpegFile_ChangedFieldsReadBackAndTheRestIsKept()
    {
        byte[] original = File.ReadAllBytes(Fixture("xiph-containers/tagged_vorbis.mka"));
        byte[] written = Written(original, new MatroskaTagEdit(Title: "Nova Faixa ção", Artist: "Someone Else", TrackNumber: 4, DiscNumber: 1, Year: 1999));
        MatroskaTags before = Tags(original), after = Tags(written);
        Assert.That(after.Title, Is.EqualTo("Nova Faixa ção"));
        Assert.That(after.Artist, Is.EqualTo("Someone Else"));
        Assert.That(after.TrackNumber, Is.EqualTo(4));
        Assert.That(after.DiscNumber, Is.EqualTo(1));
        Assert.That(after.Year, Is.EqualTo(1999));
        Assert.That(after with { Title = null, Artist = null, TrackNumber = 0, DiscNumber = 0, Year = 0 },
            Is.EqualTo(before with { Title = null, Artist = null, TrackNumber = 0, DiscNumber = 0, Year = 0 }));
        Assert.That(Decode(written), Is.EqualTo(Decode(original)));
        // FFmpeg puts the Tags before the clusters with no room to grow: they move to the end, and the clusters and cues stay where they were.
        int clusters = original.AsSpan().IndexOf(new byte[] { 0x1F, 0x43, 0xB6, 0x75 });
        Assert.That(written.AsSpan(clusters, original.Length - clusters).SequenceEqual(original.AsSpan(clusters)), Is.True);
        Assert.That(written.AsSpan(original.Length, 4).ToArray(), Is.EqualTo(new byte[] { 0x12, 0x54, 0xC3, 0x67 }));
        // The SeekHead lost its CRC-32 (it changed) and the old Tags are a Void now.
        Assert.That(EbmlReader.Children(written.AsSpan(57, written[56] & 0x7F)).Select(c => c.Id), Does.Not.Contain(0xBFL).And.Contain(0x4DBBL));
        // The totals "3/9" and "2/2" are kept.
        string text = System.Text.Encoding.UTF8.GetString(written);
        Assert.That(text, Does.Contain("4/9").And.Contain("1/2"));
    }

    [Test]
    public void EmptyValues_RemoveTheFields()
    {
        byte[] original = File.ReadAllBytes(Fixture("xiph-containers/tagged_vorbis.mka"));
        MatroskaTags after = Tags(Written(original, new MatroskaTagEdit(Artist: "", Genre: "", Composer: "", TrackNumber: 0, Year: 0)));
        Assert.That(after.Artist, Is.Null);
        Assert.That(after.Genre, Is.Null);
        Assert.That(after.Composer, Is.Null);
        Assert.That(after.TrackNumber, Is.Zero);
        Assert.That(after.Year, Is.Zero);
        Assert.That(after.Album, Is.EqualTo("Tagged Album"));
    }

    [Test]
    public void AFileWithoutTags_GetsThem()
    {
        byte[] original = new MatroskaBuilder { CodecId = "A_VORBIS", CodecPrivate = VorbisFrames().Private, Frames = VorbisFrames().Frames, DocType = "matroska" }.Build();
        byte[] written = Written(original, new MatroskaTagEdit(Title: "Fresh", Album: "Album", AlbumArtist: "Band", Comment: "Hi"));
        MatroskaTags after = Tags(written);
        Assert.That((after.Title, after.Album, after.AlbumArtist, after.Comment), Is.EqualTo(("Fresh", "Album", "Band", "Hi")));
        Assert.That(Decode(written), Is.EqualTo(Decode(original)));
    }

    [Test]
    public void TagsBeforeTheClusters_AreRewrittenInTheirRoom()
    {
        byte[] original = Built(tagsFirst: true, voidAfterTags: 200).Build();
        byte[] written = Written(original, new MatroskaTagEdit(Title: "A somewhat longer title than before", Genre: "Jazz"));
        Assert.That(written, Has.Length.EqualTo(original.Length));
        MatroskaTags after = Tags(written);
        Assert.That((after.Title, after.Artist, after.Genre, after.Album), Is.EqualTo(("A somewhat longer title than before", "Old Artist", "Jazz", "Old Album")));
        Assert.That(Decode(written), Is.EqualTo(Decode(original)));
    }

    [Test]
    public void TagsWithoutRoom_MoveToTheEndAndTheSeekHeadFollows()
    {
        byte[] original = Built(tagsFirst: true, seekHead: true).Build();
        byte[] written = Written(original, new MatroskaTagEdit(Title: new string('x', 300)));
        Assert.That(written.Length, Is.GreaterThan(original.Length));
        Assert.That(Tags(written).Title, Is.EqualTo(new string('x', 300)));
        Assert.That(Tags(written).Artist, Is.EqualTo("Old Artist"));
        Assert.That(Decode(written), Is.EqualTo(Decode(original)));
        // The SeekHead (at the segment's start) now points at the appended Tags.
        int segmentData = written.AsSpan().IndexOf(new byte[] { 0x18, 0x53, 0x80, 0x67 }) + 4 + 8;
        int seekPosition = written.AsSpan().IndexOf(new byte[] { 0x53, 0xAC });
        int length = written[seekPosition + 2] & 0x7F;
        long position = 0;
        for (int i = 0; i < length; i++) position = position << 8 | written[seekPosition + 3 + i];
        Assert.That(written.AsSpan((int)(segmentData + position), 4).ToArray(), Is.EqualTo(new byte[] { 0x12, 0x54, 0xC3, 0x67 }));
        Assert.That(segmentData + position, Is.GreaterThan(original.Length - 20));
    }

    [Test]
    public void ASeekHeadWithoutATagsEntry_GetsOneInItsVoid()
    {
        byte[] original = Built(tagsFirst: true, seekHead: true, seekHeadOmitsTags: true, voidAfterSeekHead: 40).Build();
        byte[] written = Written(original, new MatroskaTagEdit(Title: new string('y', 300)));
        Assert.That(Tags(written).Title, Is.EqualTo(new string('y', 300)));
        Assert.That(written.AsSpan(0, 200).IndexOf(new byte[] { 0x53, 0xAB, 0x84, 0x12, 0x54, 0xC3, 0x67 }), Is.GreaterThan(0));
    }

    [Test]
    public void ASeekHeadWithoutRoom_IsRefusedUntouched()
    {
        byte[] original = Built(tagsFirst: true, seekHead: true, seekHeadOmitsTags: true).Build();
        MemoryStream stream = new();
        stream.Write(original);
        Assert.Throws<NotSupportedException>(() => MatroskaTagWriter.Write(stream, new MatroskaTagEdit(Title: new string('z', 300))));
        Assert.That(stream.ToArray(), Is.EqualTo(original));
    }

    [Test]
    public void LiveFiles_AreRefused()
    {
        byte[] live = Built() is var builder ? new MatroskaBuilder
        {
            CodecId = builder.CodecId,
            CodecPrivate = builder.CodecPrivate,
            Frames = builder.Frames,
            UnknownSizes = true,
            DocType = "matroska"
        }.Build() : [];
        Assert.That(MatroskaTagWriter.Restriction(new MemoryStream(live)), Is.Not.Null);
        Assert.That(MatroskaTagWriter.Restriction(File.OpenRead(Fixture("xiph-containers/tagged_vorbis.mka"))), Is.Null);
        Assert.Throws<NotSupportedException>(() => MatroskaTagWriter.Write(new MemoryStream(live), new MatroskaTagEdit(Title: "x")));
    }
}
