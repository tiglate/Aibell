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
}
