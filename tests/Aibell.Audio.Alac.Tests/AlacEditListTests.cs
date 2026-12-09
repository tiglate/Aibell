using System.Buffers.Binary;

namespace Aibell.Audio.Alac.Tests;

/// <summary>Edit lists on an ALAC track: the fixture's own one-entry list (the whole media at a movie time scale of 1000) is replaced.</summary>
public class AlacEditListTests
{
    private const int Rate = 44100;
    private const int Channels = 2;

    /// <summary>
    /// The fixture with its 'elst' replaced by <paramref name="entries"/> (segment_duration in milliseconds, media_time in samples, media rate).
    /// The movie box ends the file, so only the sizes of 'moov', 'trak' and 'edts' change.
    /// </summary>
    internal static byte[] WithEdits(params (long Duration, long MediaTime, short Rate)[] entries)
    {
        byte[] file = File.ReadAllBytes(AlacFixtureTests.Path("s16_stereo_44k.m4a"));
        int elst = IndexOf(file, "elst") - 4;
        int oldSize = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(elst));
        byte[] box = new byte[16 + entries.Length * 12];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        "elst"u8.CopyTo(box.AsSpan(4));
        BinaryPrimitives.WriteInt32BigEndian(box.AsSpan(12), entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            Span<byte> e = box.AsSpan(16 + i * 12);
            BinaryPrimitives.WriteUInt32BigEndian(e, (uint)entries[i].Duration);
            BinaryPrimitives.WriteInt32BigEndian(e[4..], (int)entries[i].MediaTime);
            BinaryPrimitives.WriteInt16BigEndian(e[8..], entries[i].Rate);
        }
        int growth = box.Length - oldSize;
        byte[] result = [.. file.AsSpan(0, elst), .. box, .. file.AsSpan(elst + oldSize)];
        foreach (string parent in new[] { "moov", "trak", "edts" })
        {
            int at = IndexOf(result, parent) - 4;
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(at), BinaryPrimitives.ReadInt32BigEndian(result.AsSpan(at)) + growth);
        }
        return result;
    }

    private static int IndexOf(byte[] data, string type) => data.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(type));

    private static float[] Source()
    {
        using AlacDecoder decoder = AlacDecoder.Open(File.OpenRead(AlacFixtureTests.Path("s16_stereo_44k.m4a")));
        return AlacFixtureTests.DecodeAll(decoder);
    }

    private static float[] Frames(float[] source, long from, long count) => source.AsSpan((int)from * Channels, (int)count * Channels).ToArray();

    [Test]
    public void AMediaEdit_TrimsTheStartAndTheEnd()
    {
        float[] source = Source();
        using AlacDecoder decoder = AlacDecoder.Open(new MemoryStream(WithEdits((200, 1000, 1))));
        Assert.That(decoder.TotalFrames, Is.EqualTo(Rate / 5));
        Assert.That(AlacFixtureTests.DecodeAll(decoder, 333), Is.EqualTo(Frames(source, 1000, Rate / 5)));
    }

    [Test]
    public void AnEmptyEdit_IsSilenceBeforeTheMedia()
    {
        float[] source = Source();
        using AlacDecoder decoder = AlacDecoder.Open(new MemoryStream(WithEdits((100, -1, 1), (0, 0, 1))));
        float[] decoded = AlacFixtureTests.DecodeAll(decoder);
        Assert.That(decoder.TotalFrames, Is.EqualTo(Rate / 10 + source.Length / Channels));
        Assert.That(decoded, Has.Length.EqualTo(decoder.TotalFrames * Channels));
        Assert.That(decoded.AsSpan(0, Rate / 10 * Channels).ToArray(), Is.All.EqualTo(0f));
        Assert.That(decoded.AsSpan(Rate / 10 * Channels).ToArray(), Is.EqualTo(source));
    }

    [Test]
    public void SeveralMediaEdits_PlayInOrder()
    {
        float[] source = Source();
        byte[] file = WithEdits((100, 0, 1), (200, 13230, 1), (50, 2000, 1));
        float[] expected = [.. Frames(source, 0, 4410), .. Frames(source, 13230, 8820), .. Frames(source, 2000, 2205)];
        using AlacDecoder decoder = AlacDecoder.Open(new MemoryStream(file));
        Assert.That(decoder.TotalFrames, Is.EqualTo(4410 + 8820 + 2205));
        Assert.That(AlacFixtureTests.DecodeAll(decoder, 1000), Is.EqualTo(expected));

        float[] buffer = new float[700 * Channels];
        foreach (long target in new long[] { 0, 4409, 4410, 4411, 13000, 13229, 13230, 15434, 3 })
        {
            Assert.That(decoder.Seek(target), Is.True, $"seek {target}");
            int got = decoder.Read(buffer, 700);
            Assert.That(got, Is.EqualTo((int)Math.Min(700, decoder.TotalFrames - target)), $"seek {target}");
            Assert.That(buffer.AsSpan(0, got * Channels).ToArray(), Is.EqualTo(expected.AsSpan((int)target * Channels, got * Channels).ToArray()), $"seek {target}");
        }
        Assert.That(decoder.Seek(decoder.TotalFrames), Is.True);
        Assert.That(decoder.Read(buffer, 700), Is.EqualTo(0));
        Assert.That(decoder.Seek(decoder.TotalFrames + 1), Is.False);
    }

    [Test]
    public void AnEditPastTheMedia_EndsWithTheMedia()
    {
        float[] source = Source();
        using AlacDecoder decoder = AlacDecoder.Open(new MemoryStream(WithEdits((900, 11025, 1))));
        Assert.That(decoder.TotalFrames, Is.EqualTo(source.Length / Channels - 11025));
        Assert.That(AlacFixtureTests.DecodeAll(decoder), Is.EqualTo(Frames(source, 11025, source.Length / Channels - 11025)));
    }

    [Test]
    public void ADurationRoundedToTheMovieTimeScale_StillPlaysToTheEnd()
    {
        // 22050 frames are 500 ms; 499.5 ms rounds to 500, and any duration within one movie tick of the end plays the whole media.
        float[] source = Source();
        using AlacDecoder decoder = AlacDecoder.Open(new MemoryStream(WithEdits((499, 30, 1))));
        Assert.That(AlacFixtureTests.DecodeAll(decoder), Is.EqualTo(Frames(source, 30, source.Length / Channels - 30)));
    }

    [Test]
    public void ADwell_IsSetAside()
    {
        float[] source = Source();
        using AlacDecoder decoder = AlacDecoder.Open(new MemoryStream(WithEdits((100, 1000, 0), (400, 0, 1))));
        Assert.That(decoder.TotalFrames, Is.EqualTo(source.Length / Channels));
        Assert.That(AlacFixtureTests.DecodeAll(decoder), Is.EqualTo(source));
    }
}
