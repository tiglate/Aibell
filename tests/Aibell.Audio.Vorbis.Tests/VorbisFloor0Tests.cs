using Aibell.Audio.Ogg;
using Aibell.Audio.Ogg.Tests;
using Aibell.Audio.Wav.Tests;

namespace Aibell.Audio.Vorbis.Tests;

/// <summary>
/// Floor type 0 (section 6), which no encoder has written since libVorbis 1.0. The fixture is built here from the specification and its reference
/// output comes from libvorbis (GStreamer's vorbisdec, as a black box); see tests/fixtures/README.md.
/// </summary>
public class VorbisFloor0Tests
{
    private const string FixtureName = "floor0_stereo";

    /// <summary>
    /// A stereo floor-0 stream with random LSP vectors, amplitudes, residues and block sizes. Like the encoders of that time, it puts the first audio
    /// packets on the page of the setup header, which therefore has a granule position.
    /// </summary>
    internal static byte[] BuildFixture()
    {
        Random random = new(20000508);
        VorbisTestStream stream = new() { Channels = 2, FloorType = 0, ResidueType = 1 };
        const int count = 400;
        bool[] longBlocks = new bool[count];
        for (int k = 0; k < count; k++) longBlocks[k] = random.Next(4) != 0;
        List<byte[]> packets = [];
        List<long> granules = [];
        long granule = 0;
        for (int k = 0; k < count; k++)
        {
            bool isLong = longBlocks[k];
            int half = (isLong ? VorbisTestStream.LongSize : VorbisTestStream.ShortSize) / 2;
            int partitions = half / stream.PartitionSize;
            int[] floorY = new int[2];
            int[] books = new int[2];
            int[][] lsp = new int[2][];
            int[][] classes = new int[2][];
            int[][][] entries = new int[2][][];
            for (int c = 0; c < 2; c++)
            {
                // About one channel in ten is unused in a packet.
                floorY[c] = random.Next(10) == 0 ? -1 : random.Next(1, 1 << VorbisTestStream.Floor0AmplitudeBits);
                books[c] = random.Next(2);
                lsp[c] = [random.Next(4), random.Next(4)];
                classes[c] = [.. Enumerable.Range(0, partitions).Select(_ => random.Next(2))];
                entries[c] = [.. Enumerable.Range(0, partitions * 2).Select(_ => new[] { random.Next(4), random.Next(4) })];
            }
            VorbisTestStream.Frame frame = new(isLong, k == 0 || longBlocks[k - 1], k == count - 1 || longBlocks[k + 1], floorY, classes, entries)
            {
                Floor0Book = books,
                Floor0Entries = lsp,
            };
            packets.Add(stream.Packet(frame, out _));
            if (k > 0) granule += (longBlocks[k - 1] ? VorbisTestStream.LongSize : VorbisTestStream.ShortSize) / 4 + half / 2;
            granules.Add(granule);
        }

        OggTestWriter writer = new(0x7bef4771);
        writer.Page([stream.Identification()], 0, OggPageKind.BeginOfStream);
        const int onSetupPage = 4;
        writer.Page([VorbisTestStream.Comment(), stream.Setup(), .. packets.Take(onSetupPage)], granules[onSetupPage - 1]);
        for (int i = onSetupPage; i < count; i += 16)
        {
            int last = Math.Min(count, i + 16) - 1;
            writer.Page([.. packets.Skip(i).Take(last - i + 1)], granules[last], last == count - 1 ? OggPageKind.EndOfStream : OggPageKind.None);
        }
        return writer.ToArray();
    }

    [Test]
    public void Fixture_IsWhatTheBuilderWrites()
    {
        // Keeps the committed stream tied to the code above, so the reference output stays meaningful.
        Assert.That(File.ReadAllBytes(VorbisFixtureTests.Path(FixtureName + ".ogg")), Is.EqualTo(BuildFixture()));
    }

    [Test]
    public void Decoding_AgreesWithLibvorbis()
    {
        using VorbisDecoder decoder = VorbisDecoder.Open(File.OpenRead(VorbisFixtureTests.Path(FixtureName + ".ogg")));
        float[] pcm = VorbisFixtureTests.DecodeAll(decoder);
        float[] reference = VorbisFixtureTests.Reference(FixtureName);
        double snr = VorbisFixtureTests.SnrDb(pcm, reference);
        TestContext.Out.WriteLine($"frames {pcm.Length / 2} vs {reference.Length / 2}, total {decoder.TotalFrames}, SNR {snr:F1} dB");
        Assert.That(pcm, Has.All.Matches<float>(float.IsFinite));
        Assert.That(pcm.Length / 2, Is.EqualTo(decoder.TotalFrames));
        Assert.That(pcm, Has.Length.EqualTo(reference.Length));
        Assert.That(snr, Is.GreaterThan(80));
    }

    [Test]
    public void AudioOnTheSetupPage_IsDecodedWhetherOrNotTheStreamCanSeek()
    {
        // The decoder primes itself and then goes back to the start of the audio when it can: the packets that share the setup header's page are part of it.
        byte[] bytes = File.ReadAllBytes(VorbisFixtureTests.Path(FixtureName + ".ogg"));
        using VorbisDecoder seekable = VorbisDecoder.Open(new MemoryStream(bytes));
        using VorbisDecoder forwardOnly = VorbisDecoder.Open(new ForwardOnlyStream(bytes));
        float[] fromSeekable = VorbisFixtureTests.DecodeAll(seekable);
        Assert.That(fromSeekable, Is.EqualTo(VorbisFixtureTests.DecodeAll(forwardOnly)));

        seekable.Seek(0);
        float[] again = VorbisFixtureTests.DecodeAll(seekable);
        Assert.That(again, Is.EqualTo(fromSeekable));
    }

    [Test]
    public void Seeking_LandsOnTheSamplesOfAPlainDecode()
    {
        byte[] bytes = File.ReadAllBytes(VorbisFixtureTests.Path(FixtureName + ".ogg"));
        using VorbisDecoder decoder = VorbisDecoder.Open(new MemoryStream(bytes));
        float[] all = VorbisFixtureTests.DecodeAll(decoder);
        // 600 and 1000 land between the setup page's granule and the next page's: the seek starts on the setup page and skips its header packets.
        foreach (long target in new long[] { 100, 600, 1000, 5000, 20000 })
        {
            decoder.Seek(target);
            float[] block = new float[2 * 256];
            int got = decoder.Read(block, 256);
            Assert.That(got, Is.EqualTo(256));
            for (int i = 0; i < 2 * got; i++) Assert.That(block[i], Is.EqualTo(all[2 * target + i]).Within(1e-4 * (1 + Math.Abs(all[2 * target + i]))), $"target {target}, sample {i}");
        }
    }
}
