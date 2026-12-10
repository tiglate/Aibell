using System.Security.Cryptography;

namespace Aibell.Audio.Matroska.Tests;

/// <summary>
/// Pictures as Matroska attachments: tests/fixtures/matroska-codecs/cover_vorbis.mka is FFmpeg's layout (the Attachments element before the
/// clusters, a SeekHead entry for it) with "cover.jpg" and "back.png" attached (generate-matroska-codecs.sh). Every change must keep the audio
/// and the tags, and read back as written.
/// </summary>
public class MatroskaPicturesTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static byte[] Image(string name) => File.ReadAllBytes(Fixture("artwork/" + name));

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

    private static IReadOnlyList<MatroskaPicture> Pictures(byte[] file) => MatroskaPictures.Read(new MemoryStream(file));

    private static byte[] Covered() => File.ReadAllBytes(Fixture("matroska-codecs/cover_vorbis.mka"));

    [Test]
    public void Read_FindsTheAttachedPicturesInStorageOrder()
    {
        IReadOnlyList<MatroskaPicture> pictures = Pictures(Covered());
        Assert.That(pictures.Select(p => p.FileName), Is.EqualTo(new[] { "cover.jpg", "back.png" }));
        Assert.That(pictures.Select(p => p.MediaType), Is.EqualTo(new[] { "image/jpeg", "image/png" }));
        Assert.That(pictures[0].IsFrontCover, Is.True);
        Assert.That(pictures[1].IsFrontCover, Is.False);
        Assert.That(pictures[0].Data, Is.EqualTo(Image("cover.jpg")));
        Assert.That(pictures[1].Data, Is.EqualTo(Image("back.png")));
        Assert.That(Pictures(File.ReadAllBytes(Fixture("xiph-containers/vorbis_stereo.mka"))), Is.Empty);
    }

    [Test]
    public void Replace_WithASmallerImage_StaysInPlace()
    {
        byte[] file = Covered();
        byte[] written = Written(file, new MatroskaTagEdit(Artwork: new MatroskaArtworkEdit(0, Image("cover.png"))));
        Assert.That(written, Has.Length.EqualTo(file.Length));
        IReadOnlyList<MatroskaPicture> pictures = Pictures(written);
        Assert.That(pictures.Select(p => p.FileName), Is.EqualTo(new[] { "cover.png", "back.png" }));
        Assert.That(pictures[0].MediaType, Is.EqualTo("image/png"));
        Assert.That(pictures[0].Data, Is.EqualTo(Image("cover.png")));
        Assert.That(Decode(written), Is.EqualTo(Decode(file)));
    }

    [Test]
    public void Replace_WithALargerImage_IsAppendedAndTheSeekHeadFollows()
    {
        byte[] file = Covered();
        byte[] large = [.. Image("cover.jpg")[..^2], .. new byte[20000], 0xFF, 0xD9];
        byte[] written = Written(file, new MatroskaTagEdit(Title: "New Title", Artwork: new MatroskaArtworkEdit(1, large)));
        Assert.That(written.Length, Is.GreaterThan(file.Length + 20000));
        IReadOnlyList<MatroskaPicture> pictures = Pictures(written);
        Assert.That(pictures.Select(p => p.FileName), Is.EqualTo(new[] { "cover.jpg", "back.jpg" }));
        Assert.That(pictures[1].Data, Is.EqualTo(large));
        Assert.That(MatroskaTags.Read(new MemoryStream(written)).Title, Is.EqualTo("New Title"));
        Assert.That(Decode(written), Is.EqualTo(Decode(file)));
        // Only the SeekHead leads to the moved attachments: a reader that stops at the first cluster still finds them.
        long at = SegmentData(written) + SeekTarget(written, 0x1941A469);
        Assert.That(written.AsSpan((int)at, 4).ToArray(), Is.EqualTo(new byte[] { 0x19, 0x41, 0xA4, 0x69 }));
        Assert.That(at, Is.GreaterThan(file.Length - 100));
    }

    [Test]
    public void Remove_DropsOnlyThatPicture_AndTheLastLeavesNoAttachments()
    {
        byte[] file = Covered();
        byte[] once = Written(file, new MatroskaTagEdit(Artwork: new MatroskaArtworkEdit(0, null)));
        Assert.That(Pictures(once).Select(p => p.FileName), Is.EqualTo(new[] { "back.png" }));
        byte[] twice = Written(once, new MatroskaTagEdit(Artwork: new MatroskaArtworkEdit(0, null)));
        Assert.That(Pictures(twice), Is.Empty);
        Assert.That(twice.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x19, 0x41, 0xA4, 0x69]), Is.EqualTo(-1).Or.EqualTo(SeekEntryIdAt(twice)));
        Assert.That(Decode(twice), Is.EqualTo(Decode(file)));
    }

    [Test]
    public void Add_ToAFileWithoutPictures_StoresTheNormalCover()
    {
        byte[] file = File.ReadAllBytes(Fixture("xiph-containers/tagged_vorbis.mka"));
        byte[] written = Written(file, new MatroskaTagEdit(Artwork: new MatroskaArtworkEdit(null, Image("cover.jpg"))));
        IReadOnlyList<MatroskaPicture> pictures = Pictures(written);
        Assert.That(pictures, Has.Count.EqualTo(1));
        Assert.That(pictures[0].FileName, Is.EqualTo("cover.jpg"));
        Assert.That(pictures[0].IsFrontCover, Is.True);
        Assert.That(MatroskaTags.Read(new MemoryStream(written)).Title, Is.EqualTo(MatroskaTags.Read(new MemoryStream(file)).Title));
        Assert.That(Decode(written), Is.EqualTo(Decode(file)));
        byte[] again = Written(written, new MatroskaTagEdit(Artwork: new MatroskaArtworkEdit(null, Image("back.png"))));
        Assert.That(Pictures(again).Select(p => p.FileName), Is.EqualTo(new[] { "cover.jpg", "picture2.png" }));
    }

    [Test]
    public void Add_KeepsOtherAttachmentsByteForByte()
    {
        byte[] file = Covered();
        byte[] written = Written(file, new MatroskaTagEdit(Artwork: new MatroskaArtworkEdit(null, Image("cover.png"))));
        Assert.That(Pictures(written).Select(p => Convert.ToHexString(SHA256.HashData(p.Data))),
            Is.EqualTo(new[] { Image("cover.jpg"), Image("back.png"), Image("cover.png") }.Select(i => Convert.ToHexString(SHA256.HashData(i)))));
    }

    [Test]
    public void WebM_RefusesPictureChanges()
    {
        byte[] file = File.ReadAllBytes(Fixture("xiph-containers/opus_stereo.webm"));
        Assert.That(MatroskaTagWriter.ArtworkRestriction(new MemoryStream(file)), Is.Not.Null);
        Assert.That(MatroskaTagWriter.ArtworkRestriction(new MemoryStream(Covered())), Is.Null);
        MemoryStream stream = new();
        stream.Write(file);
        Assert.Throws<NotSupportedException>(() => MatroskaTagWriter.Write(stream, new MatroskaTagEdit(Artwork: new MatroskaArtworkEdit(null, Image("cover.jpg")))));
        Assert.That(stream.ToArray(), Is.EqualTo(file));
    }

    [Test]
    public void Write_AMissingPictureOrANonImage_IsRefusedBeforeAnythingChanges()
    {
        byte[] file = Covered();
        MemoryStream stream = new();
        stream.Write(file);
        Assert.Throws<ArgumentOutOfRangeException>(() => MatroskaTagWriter.Write(stream, new MatroskaTagEdit(Title: "x", Artwork: new MatroskaArtworkEdit(5, null))));
        Assert.Throws<NotSupportedException>(() => MatroskaTagWriter.Write(stream, new MatroskaTagEdit(Title: "x", Artwork: new MatroskaArtworkEdit(null, [1, 2, 3, 4]))));
        Assert.That(stream.ToArray(), Is.EqualTo(file));
    }

    // The data start of the Segment.
    private static long SegmentData(byte[] file)
    {
        int at = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x18, 0x53, 0x80, 0x67]) + 4;
        int width = System.Numerics.BitOperations.LeadingZeroCount((uint)file[at]) - 23;
        return at + width;
    }

    // The SeekPosition of the SeekHead entry for `id`.
    private static long SeekTarget(byte[] file, uint id)
    {
        byte[] idBytes = [(byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id];
        int at = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x53, 0xAB, 0x84, .. idBytes]) + 7;
        Assert.That(file[at], Is.EqualTo(0x53));
        Assert.That(file[at + 1], Is.EqualTo(0xAC));
        int length = file[at + 2] & 0x7F;
        long position = 0;
        for (int i = 0; i < length; i++) position = position << 8 | file[at + 3 + i];
        return position;
    }

    private static int SeekEntryIdAt(byte[] file) => file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x53, 0xAB, 0x84, 0x19, 0x41, 0xA4, 0x69]) + 3;
}
