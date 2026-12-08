using System.Buffers.Binary;
using Aibell.Audio.Ogg;
using Aibell.Audio.Ogg.Tests;

namespace Aibell.Audio.Flac.Tests;

public class OggFlacTests
{
    /// <summary>Repackages a native FLAC stream as Ogg FLAC (mapping 1.0): the opening packet, one packet per further metadata block, then one frame per packet.</summary>
    private static byte[] Wrap(byte[] native, int framesPerPage = 4, uint serial = 0x464C4143, int headerCount = -1, byte majorVersion = 1, OggTestWriter? writer = null,
        Func<int, byte[], byte[]>? alterFrame = null)
    {
        (List<byte[]> blocks, List<byte[]> frames) = Split(native);
        byte[] head = new byte[13 + blocks[0].Length];
        head[0] = 0x7F;
        "FLAC"u8.CopyTo(head.AsSpan(1));
        head[5] = majorVersion;
        head[6] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(7), (ushort)(headerCount >= 0 ? headerCount : blocks.Count - 1));
        "fLaC"u8.CopyTo(head.AsSpan(9));
        blocks[0].CopyTo(head, 13);

        OggTestWriter ogg = writer ?? new OggTestWriter(serial);
        ogg.Page([head], 0, OggPageKind.BeginOfStream);
        if (blocks.Count > 1) ogg.Page([.. blocks.Skip(1)], 0);

        long position = 0;
        for (int i = 0; i < frames.Count; i += framesPerPage)
        {
            List<byte[]> group = [];
            for (int f = i; f < Math.Min(frames.Count, i + framesPerPage); f++)
            {
                position += BlockSizeOf(frames[f]);
                group.Add(alterFrame is null ? frames[f] : alterFrame(f, frames[f]));
            }
            bool last = i + framesPerPage >= frames.Count;
            ogg.Page(group, position, last ? OggPageKind.EndOfStream : OggPageKind.None);
        }
        return writer is null ? ogg.ToArray() : [];
    }

    /// <summary>The byte ranges of the Ogg pages in <paramref name="ogg"/>.</summary>
    private static List<Range> Pages(byte[] ogg)
    {
        List<Range> pages = [];
        int at = 0;
        while (at < ogg.Length)
        {
            int segments = ogg[at + 26];
            int length = 27 + segments;
            for (int i = 0; i < segments; i++) length += ogg[at + 27 + i];
            pages.Add(at..(at + length));
            at += length;
        }
        return pages;
    }

    // Native FLAC: "fLaC", metadata blocks (4-byte header each), then frames at the (absolute) offsets the test encoder recorded.
    private static (List<byte[]> Blocks, List<byte[]> Frames) Split(byte[] native)
    {
        List<int> frameOffsets = [.. FlacTestEncoder.LastFrameOffsets];
        List<byte[]> blocks = [];
        int at = 4;
        bool last;
        do
        {
            last = (native[at] & 0x80) != 0;
            int length = native[at + 1] << 16 | native[at + 2] << 8 | native[at + 3];
            blocks.Add(native[at..(at + 4 + length)]);
            at += 4 + length;
        }
        while (!last);
        // The opening packet must not carry the "last block" flag unless STREAMINFO is the only block; the rest keep theirs.
        if (blocks.Count > 1) blocks[0][0] &= 0x7F;
        List<byte[]> frames = [];
        for (int i = 0; i < frameOffsets.Count; i++)
        {
            int start = frameOffsets[i];
            int end = i + 1 < frameOffsets.Count ? frameOffsets[i + 1] : native.Length;
            frames.Add(native[start..end]);
        }
        return (blocks, frames);
    }

    private static int BlockSizeOf(byte[] frame)
    {
        int code = frame[2] >> 4;
        return code switch
        {
            1 => 192,
            >= 2 and <= 5 => 576 << (code - 2),
            6 => -1,
            7 => -1,
            _ => 256 << (code - 8)
        } is int size and > 0 ? size : ExplicitBlockSize(frame, code);
    }

    // Block size codes 6 and 7 put the size after the UTF-8 coded frame number.
    private static int ExplicitBlockSize(byte[] frame, int code)
    {
        int at = 4;
        int first = frame[at];
        int extra = first < 0x80 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)~first << 24) - 1;
        at += 1 + extra;
        return code == 6 ? frame[at] + 1 : (frame[at] << 8 | frame[at + 1]) + 1;
    }

    private static int[][] Signal(int frames, int channels = 2, int seed = 5)
    {
        Random random = new(seed);
        int[][] data = new int[channels][];
        for (int c = 0; c < channels; c++)
        {
            data[c] = new int[frames];
            for (int i = 0; i < frames; i++) data[c][i] = (int)(Math.Sin(i * (0.011 + c * 0.004)) * 9000 + random.Next(-2000, 2000));
        }
        return data;
    }

    private static float[] Expected(int[][] data, int bits = 16)
    {
        float scale = 1f / (1 << (bits - 1));
        float[] all = new float[data[0].Length * data.Length];
        for (int i = 0; i < data[0].Length; i++)
        {
            for (int c = 0; c < data.Length; c++) all[i * data.Length + c] = data[c][i] * scale;
        }
        return all;
    }

    private static float[] DecodeAll(OggFlacDecoder decoder)
    {
        List<float> all = [];
        float[] block = new float[decoder.Channels * 1000];
        int got;
        while ((got = decoder.Read(block, 1000)) > 0) all.AddRange(block.AsSpan(0, got * decoder.Channels).ToArray());
        return [.. all];
    }

    [TestCase("s16_stereo_44k_mid_side", "s16_stereo_44k")]
    [TestCase("s16_stereo_44k_block1000", "s16_stereo_44k")]
    [TestCase("s16_mono_8k", "s16_mono_8k")]
    [TestCase("s24_stereo_96k", "s24_stereo_96k")]
    [TestCase("s16_surround_48k", "s16_surround_48k")]
    [TestCase("s32_stereo_48k_mid_side", "s32_stereo_48k")]
    public void FFmpegFixtures_ReproduceTheSourceBitForBit(string name, string source)
    {
        using OggFlacDecoder decoder = OggFlacDecoder.Open(File.OpenRead(FlacFixtureTests.Path(name + ".oga")));
        int[] reference = FlacFixtureTests.Reference(source);
        Assert.That(decoder.TotalFrames * decoder.Channels, Is.EqualTo(reference.Length));
        FlacFixtureTests.AssertBitExact(DecodeAll(decoder), reference);
    }

    [TestCase(1)]
    [TestCase(4)]
    [TestCase(9)]
    public void WrappedStream_MatchesTheNativeDecode(int framesPerPage)
    {
        int[][] data = Signal(30_000);
        byte[] native = FlacTestEncoder.Encode(data, new FlacEncodeOptions { BlockSizes = [1152], Stereo = StereoMode.MidSide });
        using OggFlacDecoder decoder = OggFlacDecoder.Open(new MemoryStream(Wrap(native, framesPerPage)));
        Assert.Multiple(() =>
        {
            Assert.That(decoder.SampleRate, Is.EqualTo(44100));
            Assert.That(decoder.Channels, Is.EqualTo(2));
            Assert.That(decoder.BitsPerSample, Is.EqualTo(16));
            Assert.That(decoder.TotalFrames, Is.EqualTo(30_000));
        });
        Assert.That(DecodeAll(decoder), Is.EqualTo(Expected(data)));
    }

    [Test]
    public void ExtraMetadataPackets_AndAnUnknownHeaderCount_AreSkipped()
    {
        int[][] data = Signal(5000, 1);
        // The test encoder takes each extra block as its type followed by its body.
        byte[] comment = [4, .. "abcdefgh"u8.ToArray()];
        byte[] padding = [1, .. new byte[16]];
        byte[] native = FlacTestEncoder.Encode(data, new FlacEncodeOptions { ExtraMetadata = [comment, padding], SeekTable = true });
        float[] expected = Expected(data);
        foreach (int count in new[] { -1, 0 })
        {
            using OggFlacDecoder decoder = OggFlacDecoder.Open(new MemoryStream(Wrap(native, headerCount: count)));
            Assert.That(DecodeAll(decoder), Is.EqualTo(expected), $"header count {count}");
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Seek_LandsOnTheExactSample(bool variableBlocks)
    {
        const int Length = 400_000;
        int[][] data = Signal(Length);
        byte[] native = FlacTestEncoder.Encode(data, new FlacEncodeOptions
        {
            VariableBlockSize = variableBlocks,
            BlockSizes = variableBlocks ? [4096, 3000, 1000, 4608] : [4096],
            Kind = SubframeKind.Fixed2
        });
        float[] all = Expected(data);
        using OggFlacDecoder decoder = OggFlacDecoder.Open(new MemoryStream(Wrap(native, framesPerPage: 3)));
        Random random = new(11);
        float[] block = new float[2 * 500];
        foreach (long target in new long[] { 0, 1, 4095, 4096, 200_000, Length - 1, 12_345, 300_001 }.Concat(Enumerable.Range(0, 12).Select(_ => (long)random.Next(Length))))
        {
            Assert.That(decoder.Seek(target), Is.True);
            int got = decoder.Read(block, 500);
            Assert.That(got, Is.EqualTo((int)Math.Min(500, Length - target)), $"target {target}");
            Assert.That(block.AsSpan(0, got * 2).ToArray(), Is.EqualTo(all.AsSpan((int)(target * 2), got * 2).ToArray()), $"target {target}");
        }
        Assert.That(decoder.Seek(Length), Is.True);
        Assert.That(decoder.Read(block, 500), Is.Zero);
        Assert.That(decoder.Seek(-1), Is.False);
        Assert.That(decoder.Seek(0), Is.True);
        Assert.That(DecodeAll(decoder), Is.EqualTo(all));
    }

    [Test]
    public void UnknownLengthInStreamInfo_IsTakenFromTheLastGranule()
    {
        int[][] data = Signal(20_000);
        byte[] native = FlacTestEncoder.Encode(data, new FlacEncodeOptions { KnownLength = false });
        using OggFlacDecoder decoder = OggFlacDecoder.Open(new MemoryStream(Wrap(native)));
        Assert.That(decoder.TotalFrames, Is.EqualTo(20_000));
        Assert.That(DecodeAll(decoder), Is.EqualTo(Expected(data)));
    }

    [Test]
    public void ForwardOnlyStream_DecodesEverything_ButCannotSeek()
    {
        int[][] data = Signal(20_000);
        byte[] ogg = Wrap(FlacTestEncoder.Encode(data, new FlacEncodeOptions { KnownLength = false }));
        using OggFlacDecoder decoder = OggFlacDecoder.Open(new ForwardOnlyStream(ogg));
        Assert.That(decoder.TotalFrames, Is.EqualTo(-1));
        Assert.That(decoder.Seek(0), Is.False);
        Assert.That(DecodeAll(decoder), Is.EqualTo(Expected(data)));
    }

    [Test]
    public void ADamagedFrame_BecomesSilenceOfItsLength()
    {
        int[][] data = Signal(11_520, 1);
        byte[] native = FlacTestEncoder.Encode(data, new FlacEncodeOptions { BlockSizes = [1152] });
        byte[] ogg = Wrap(native, alterFrame: (index, frame) =>
        {
            if (index != 3) return frame;
            byte[] copy = [.. frame];
            copy[copy.Length / 2] ^= 0x55;
            return copy;
        });
        using OggFlacDecoder decoder = OggFlacDecoder.Open(new MemoryStream(ogg));
        float[] decoded = DecodeAll(decoder);
        float[] expected = Expected(data);
        Array.Clear(expected, 3 * 1152, 1152);
        Assert.That(decoded, Is.EqualTo(expected));
    }

    [Test]
    public void ALostPage_DropsItsFrames_AndPlaybackGoesOn()
    {
        int[][] data = Signal(11_520, 1);
        byte[] native = FlacTestEncoder.Encode(data, new FlacEncodeOptions { BlockSizes = [1152] });
        byte[] ogg = Wrap(native, framesPerPage: 2);
        // Pages: the opening packet, then two frames a page; the third page (frames 2 and 3) goes missing.
        Range lost = Pages(ogg)[2];
        byte[] cut = [.. ogg[..lost.Start], .. ogg[lost.End..]];
        using OggFlacDecoder decoder = OggFlacDecoder.Open(new MemoryStream(cut));
        float[] decoded = DecodeAll(decoder);
        float[] expected = Expected(data);
        Assert.That(decoded, Is.EqualTo(expected[..(2 * 1152)].Concat(expected[(4 * 1152)..]).ToArray()));
    }

    [Test]
    public void ChainedLinkOfTheSameFormat_PlaysOn_ButAnotherFormatEndsTheStream()
    {
        int[][] first = Signal(6000, 2, 1);
        int[][] second = Signal(5000, 2, 2);
        OggTestWriter writer = new(1);
        Wrap(FlacTestEncoder.Encode(first, new FlacEncodeOptions()), writer: writer);
        OggTestWriter link = new(2);
        Wrap(FlacTestEncoder.Encode(second, new FlacEncodeOptions()), writer: link);
        byte[] same = [.. writer.ToArray(), .. link.ToArray()];
        using (OggFlacDecoder decoder = OggFlacDecoder.Open(new MemoryStream(same)))
            Assert.That(DecodeAll(decoder), Is.EqualTo(Expected(first).Concat(Expected(second)).ToArray()));

        OggTestWriter other = new(3);
        Wrap(FlacTestEncoder.Encode(second, new FlacEncodeOptions { SampleRate = 48000 }), writer: other);
        byte[] differing = [.. writer.ToArray(), .. other.ToArray()];
        using OggFlacDecoder stopping = OggFlacDecoder.Open(new MemoryStream(differing));
        Assert.That(DecodeAll(stopping), Is.EqualTo(Expected(first)));
    }

    [Test]
    public void OtherMappingVersions_AreNotSupported_AndOtherDataIsRefused()
    {
        byte[] native = FlacTestEncoder.Encode(Signal(2000, 1), new FlacEncodeOptions());
        Assert.Throws<NotSupportedException>(() => OggFlacDecoder.Open(new MemoryStream(Wrap(native, majorVersion: 2))));
        Assert.Throws<InvalidDataException>(() => OggFlacDecoder.Open(new MemoryStream(native)));
        Assert.Throws<InvalidDataException>(() => OggFlacDecoder.Open(new MemoryStream(new byte[100])));

        // Headers but no audio.
        byte[] ogg = Wrap(native);
        byte[] onlyHeaders = ogg[..Pages(ogg)[0].End];
        Assert.Throws<InvalidDataException>(() => OggFlacDecoder.Open(new MemoryStream(onlyHeaders)));
    }

    [Test]
    public void Sniffing_RecognizesOggFlac_AndNothingElse()
    {
        byte[] ogg = Wrap(FlacTestEncoder.Encode(Signal(2000, 1), new FlacEncodeOptions()));
        Assert.Multiple(() =>
        {
            Assert.That(OggFlacDecoder.Sniff(ogg), Is.True);
            Assert.That(AudioSniffer.Detect(ogg), Is.EqualTo(AudioContainer.OggFlac));
            Assert.That(OggFlacDecoder.Sniff(File.ReadAllBytes(FlacFixtureTests.Path("s16_mono_8k.flac"))), Is.False);
            Assert.That(OggFlacDecoder.Sniff("OggS"u8), Is.False);
        });
    }

    [Test]
    public void Decoding_AllocatesNothingOnceRunning()
    {
        byte[] ogg = Wrap(FlacTestEncoder.Encode(Signal(50_000), new FlacEncodeOptions { BlockSizes = [4096] }));
        using OggFlacDecoder decoder = OggFlacDecoder.Open(new MemoryStream(ogg));
        float[] block = new float[2 * 1024];
        decoder.Read(block, 1024);
        long before = GC.GetAllocatedBytesForCurrentThread();
        while (decoder.Read(block, 1024) > 0) { }
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    private sealed class ForwardOnlyStream(byte[] data) : Stream
    {
        private readonly MemoryStream inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
