using Aibell.Domain.Media;
using Aibell.Infrastructure.Metadata;
using NUnit.Framework;

namespace Aibell.Infrastructure.Tests.Metadata;

/// <summary>Opus and Vorbis outside Ogg (tests/fixtures/xiph-containers) can be imported: their metadata reads without throwing.</summary>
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
}
