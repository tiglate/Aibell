using Aibell.Application.Library;
using Aibell.Domain.Media;
using Aibell.Infrastructure.Metadata;
using NUnit.Framework;

namespace Aibell.Infrastructure.Tests.Metadata;

/// <summary>Opus and Vorbis outside Ogg (external/libaibell/tests/fixtures/xiph-containers) can be imported: their metadata reads without throwing, and Matroska tags fill the library fields.</summary>
[TestFixture]
public sealed class XiphContainerMetadataTests
{
    [TestCase("opus_stereo.webm")]
    [TestCase("vorbis_stereo.mka")]
    [TestCase("opus_stereo.mp4")]
    public async Task Read_GivesADuration(string name)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "xiph-containers", name);
        MediaMetadata metadata = await new AtlMediaMetadataReader().ReadAsync(new Uri(path));
        Assert.That(metadata.Duration, Is.GreaterThan(TimeSpan.FromMilliseconds(400)));
    }

    [Test]
    public async Task Read_MatroskaTags_FillTheLibraryFields()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "xiph-containers", "tagged_vorbis.mka");
        MediaMetadata metadata = await new AtlMediaMetadataReader().ReadAsync(new Uri(path));

        Assert.That((metadata.Title, metadata.Artist, metadata.Album, metadata.AlbumArtist), Is.EqualTo(("Tagged Title", "Tagged Artist", "Tagged Album", "Tagged Album Artist")));
        Assert.That((metadata.Genre, metadata.Composer, metadata.Comment), Is.EqualTo(("Tagged Genre", "Tagged Composer", "Tagged Comment")));
        Assert.That((metadata.TrackNumber, metadata.DiscNumber, metadata.Year), Is.EqualTo((3, 2, 2001)));
        Assert.That((metadata.Duration, metadata.SampleRate, metadata.Channels), Is.EqualTo((TimeSpan.FromSeconds(0.5), 44100, 2)));
        Assert.That(metadata.BitRate, Is.GreaterThan(0));
    }

    [Test]
    public async Task StageAsync_Matroska_WritesTheMainFieldsAndKeepsTheAudio()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"aibell-mka-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string source = Path.Combine(directory, "tagged.mka");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "xiph-containers", "tagged_vorbis.mka"), source);
            TrackFileDetails details = await new AtlTrackFileDetailsReader().ReadAsync(new Uri(source));
            Assert.That((details.Metadata.Title, details.Metadata.TrackNumber, details.FileWriteRestriction), Is.EqualTo(("Tagged Title", 3, (string?)null)));
            await using IStagedMetadataEdit staged = await new AtlMetadataEditStager().StageAsync(new Uri(source),
                new MetadataEdit(Title: "Título novo", AlbumArtist: "Outra banda", Year: 1999, TrackNumber: 7, Comment: ""));
            string preview = Path.Combine(directory, "preview.mka");
            File.Copy(staged.StagedFile.LocalPath, preview);
            MediaMetadata metadata = await new AtlMediaMetadataReader().ReadAsync(new Uri(preview));
            Assert.That((metadata.Title, metadata.Artist, metadata.AlbumArtist, metadata.Year, metadata.TrackNumber, metadata.Comment),
                Is.EqualTo(("Título novo", "Tagged Artist", "Outra banda", 1999, 7, (string?)null)));
            Assert.That((metadata.Duration, metadata.SampleRate, metadata.Channels), Is.EqualTo((TimeSpan.FromSeconds(0.5), 44100, 2)));
            Assert.That(async () => await new AtlMetadataEditStager().StageAsync(new Uri(source), new MetadataEdit(Conductor: "X")),
                Throws.TypeOf<NotSupportedException>());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task StageAsync_Matroska_AddsReplacesAndRemovesCoverArt()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"aibell-mka-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string source = Path.Combine(directory, "tagged.mka");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "xiph-containers", "tagged_vorbis.mka"), source);
            byte[] jpeg = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "artwork", "cover.jpg"));
            byte[] png = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "artwork", "cover.png"));
            Assert.That((await new AtlTrackFileDetailsReader().ReadAsync(new Uri(source))).EmbeddedArtwork, Is.Empty);

            async Task<TrackFileDetails> Apply(MetadataEdit edit)
            {
                await using IStagedMetadataEdit staged = await new AtlMetadataEditStager().StageAsync(new Uri(source), edit);
                await File.WriteAllBytesAsync(source, await File.ReadAllBytesAsync(staged.StagedFile.LocalPath));
                return await new AtlTrackFileDetailsReader().ReadAsync(new Uri(source));
            }

            TrackFileDetails added = await Apply(new MetadataEdit(Artwork: new ArtworkChange(ImageData: jpeg)));
            EmbeddedArtworkInfo cover = added.EmbeddedArtwork!.Single();
            Assert.That((cover.IsFront, cover.Kind, cover.Size), Is.EqualTo((true, "cover.jpg", jpeg.LongLength)));
            Assert.That(added.Metadata.Title, Is.EqualTo("Tagged Title"));

            TrackFileDetails replaced = await Apply(new MetadataEdit(Title: "New", Artwork: new ArtworkChange(0, cover.Hash, png)));
            Assert.That(replaced.EmbeddedArtwork!.Select(a => (a.Kind, a.Hash)),
                Is.EqualTo(new[] { ("cover.png", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png))) }));
            Assert.That(replaced.Metadata.Title, Is.EqualTo("New"));
            Assert.That(async () => await new AtlMetadataEditStager().StageAsync(new Uri(source), new MetadataEdit(Artwork: new ArtworkChange(0, cover.Hash))),
                Throws.TypeOf<IOException>());

            TrackFileDetails removed = await Apply(new MetadataEdit(Artwork: new ArtworkChange(0, replaced.EmbeddedArtwork![0].Hash)));
            Assert.That(removed.EmbeddedArtwork, Is.Empty);
            MediaMetadata metadata = await new AtlMediaMetadataReader().ReadAsync(new Uri(source));
            Assert.That((metadata.Duration, metadata.SampleRate, metadata.Channels), Is.EqualTo((TimeSpan.FromSeconds(0.5), 44100, 2)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
