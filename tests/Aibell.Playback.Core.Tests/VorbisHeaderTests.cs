using Aibell.Application.Playback;
using static Aibell.Playback.Core.Tests.EngineTestSupport;
using NUnit.Framework;

namespace Aibell.Playback.Core.Tests;

/// <summary>
/// Regression tests for a crash found on a real file: a Vorbis comment header that spans several Ogg pages made stb_vorbis (push mode)
/// allocate with a garbage length and free uninitialized pointers, killing the whole process with no message. The managed Vorbis
/// decoder that replaced it must cope with the same files.
/// </summary>
[TestFixture]
public sealed class VorbisHeaderTests
{
    private static byte[] Fixture() => File.ReadAllBytes(EngineTestSupport.Fixture("fixture.ogg"));

    private static long ReadAll(IPcmSource source)
    {
        float[] buffer = new float[4096 * 2];
        long frames = 0;
        int read;
        while ((read = source.Read(buffer, 4096)) > 0) frames += read;
        return frames;
    }

    // A damaged header is either not recognized or refused as bad data; it must never be followed into a crash or a huge allocation.
    private static IPcmSource? TryDecode(Stream stream)
    {
        try
        {
            return Decode(stream, 48000);
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or EndOfStreamException)
        {
            return null;
        }
    }

    [Test]
    public void Open_CommentHeaderOverSeveralPages_DecodesTheWholeFile()
    {
        byte[] plain = Fixture(), long_ = OggTestFiles.WithLongCommentHeader(plain);
        long expected;
        using (IPcmSource baseline = Decode(new MemoryStream(plain), 48000)!) expected = ReadAll(baseline);

        using IPcmSource? source = Decode(new MemoryStream(long_), 48000);

        Assert.That(source, Is.Not.Null);
        Assert.That(ReadAll(source!), Is.EqualTo(expected), "the audio is the same whatever the comment header holds");
    }

    [Test]
    public void Open_EveryTruncationOfALongHeader_FailsCleanlyInsteadOfCrashing()
    {
        byte[] file = OggTestFiles.WithLongCommentHeader(Fixture());
        int headerEnd = OggTestFiles.HeaderLength(file);
        int refused = 0;

        // A crash here would take the test host down, which is how the original bug showed itself.
        for (int cut = 0; cut <= headerEnd + 300; cut += cut < 600 ? 1 : 29)
        {
            using IPcmSource? source = TryDecode(new MemoryStream(file, 0, cut));
            if (source is null) refused++;
        }

        Assert.That(refused, Is.GreaterThan(0));
        using IPcmSource? whole = TryDecode(new MemoryStream(file));
        Assert.That(whole, Is.Not.Null, "the untruncated file opens");
    }

    [Test]
    public void Open_CorruptedCommentLengths_AreRefusedNotFollowed()
    {
        byte[] file = OggTestFiles.WithLongCommentHeader(Fixture());
        byte[] vendorLength = BitConverter.GetBytes(int.MaxValue);
        int vendorAt = Array.IndexOf(file, (byte)'v', 40); // the "vorbis" tag of the comment packet follows its packet type byte
        Assert.That(vendorAt, Is.GreaterThan(0));
        Array.Copy(vendorLength, 0, file, vendorAt + 6, 4);

        using IPcmSource? source = TryDecode(new MemoryStream(file));

        Assert.That(source, Is.Null);
    }

    [Test]
    public async Task Engine_PlaysAFileWithALongCommentHeaderToTheEnd()
    {
        string path = Path.Combine(Path.GetTempPath(), "aibell-long-comment-" + Guid.NewGuid().ToString("N") + ".ogg");
        await File.WriteAllBytesAsync(path, OggTestFiles.WithLongCommentHeader(Fixture()));
        try
        {
            using PcmPlaybackEngine engine = EngineTestSupport.NewEngine();
            await engine.LoadAsync(EngineTestSupport.TrackFor(new Uri(path)));

            await engine.PlayAsync();

            PlaybackSnapshot ended = await EngineTestSupport.WaitForAsync(engine, state => state.Status is PlaybackStatus.Ended or PlaybackStatus.Faulted);
            Assert.That(ended.Status, Is.EqualTo(PlaybackStatus.Ended), ended.Error);
        }
        finally { File.Delete(path); }
    }
}
