using Aibell.Application.Playback;
using Aibell.Playback.Core;
using NUnit.Framework;
using static Aibell.Playback.Core.Tests.EngineTestSupport;

namespace Aibell.Playback.Core.Tests;

/// <summary>Live streams whose format changes part way (here a chained Ogg Vorbis stream: mono 22 kHz, then stereo 44.1 kHz).</summary>
[TestFixture]
public sealed class FormatChangeTests
{
    private static byte[] Chained() =>
        [.. File.ReadAllBytes(Fixture("vorbis/mono_22k_q4.ogg")), .. File.ReadAllBytes(Fixture("vorbis/stereo_44k_q3.ogg"))];

    private static float[] DrainAll(IPcmSource source)
    {
        List<float> all = [];
        float[] buffer = new float[1000 * 2];
        int read;
        while ((read = source.Read(buffer, 1000)) > 0) all.AddRange(buffer.AsSpan(0, read * 2).ToArray());
        return [.. all];
    }

    private static int LengthOf(string fixture)
    {
        using ManagedPcmSource source = ManagedPcmSource.TryOpen(File.OpenRead(Fixture(fixture)), 48000)!;
        return DrainAll(source).Length / 2;
    }

    // The second link is stereo with different channels; converted to the first link's mono format they would be equal.
    private static bool StereoInLastSecond(float[] stereo)
    {
        int frames = stereo.Length / 2;
        for (int frame = Math.Max(0, frames - 48000); frame < frames; frame++)
            if (Math.Abs(stereo[frame * 2] - stereo[frame * 2 + 1]) > 1e-3f) return true;
        return false;
    }

    [Test]
    public void Following_PlaysEachLinkInItsOwnFormat_WithoutLosingAudio()
    {
        using ManagedPcmSource source = ManagedPcmSource.TryOpen(new MemoryStream(Chained()), 48000, followFormatChanges: true)!;
        float[] all = DrainAll(source);
        int expected = LengthOf("vorbis/mono_22k_q4.ogg") + LengthOf("vorbis/stereo_44k_q3.ogg");
        Assert.Multiple(() =>
        {
            Assert.That(source.FormatChanges, Is.EqualTo(1));
            Assert.That(all.Length / 2, Is.EqualTo(expected).Within(64), "each link's audio comes out whole");
            Assert.That(StereoInLastSecond(all), Is.True, "the stereo link stays stereo");
        });
    }

    [Test]
    public void NotFollowing_ConvertsLaterLinksToTheFirstFormat()
    {
        using ManagedPcmSource source = ManagedPcmSource.TryOpen(new MemoryStream(Chained()), 48000)!;
        float[] all = DrainAll(source);
        Assert.That(source.FormatChanges, Is.Zero);
        Assert.That(StereoInLastSecond(all), Is.False, "folded to the first link's mono");
    }

    [Test]
    public async Task Factory_FollowsFormatChangesInARadioStream()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"chained-{Guid.NewGuid():N}.ogg");
        await File.WriteAllBytesAsync(path, Chained());
        try
        {
            using AudioTestServer server = new(path, live: false);
            using HttpClient client = new();
            using IPcmSource source = await new AudioSourceFactory(client).OpenAsync(server.Address, 48000, CancellationToken.None);
            Assert.That(StereoInLastSecond(DrainAll(source)), Is.True);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
