using Aibell.Application.Library;
using Aibell.Domain.Media;
using Aibell.Infrastructure.Metadata;
using NUnit.Framework;

namespace Aibell.Infrastructure.Tests.Metadata;

/// <summary>Opus and Vorbis outside Ogg (tests/fixtures/xiph-containers) can be imported: their metadata reads without throwing, and Matroska tags fill the library fields.</summary>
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
}
