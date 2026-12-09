using System.Buffers.Binary;

namespace Aibell.Audio.Dsd;

/// <summary>
/// DSDIFF files (.dff, Philips' DSDIFF 1.5): big-endian "FRM8" form of type "DSD " whose "PROP"/"SND " chunk gives the rate ("FS  "), the
/// channels ("CHNL") and the compression ("CMPR"), followed by the "DSD " sound chunk, one byte per channel in turn, most significant bit first.
/// DST-compressed sound ("DST " sound chunk: an "FRTE" frame count, then one "DSTF" chunk per 1/75 s frame, each optionally followed by a
/// "DSTC" CRC) is decoded frame by frame (<see cref="DstFrameDecoder"/>); a damaged frame plays as silence. Channels are put in WAVE order
/// (left, right, centre, LFE, surround left, surround right).
/// </summary>
public sealed class DffDecoder : DsdDecoder
{
    private const int ReadBlock = 8192;

    private readonly Stream stream;
    private readonly long dataStart;
    private readonly int[] sourceOf;
    private readonly byte[] interleaved;

    // DST: each frame's data position and size, the frame decoder, and the last frame decoded (per file channel).
    private readonly long[]? frameOffsets;
    private readonly int[]? frameSizes;
    private readonly DstFrameDecoder? dst;
    private readonly int frameLength;
    private readonly byte[][]? frame;
    private byte[] frameData = [];
    private long decodedFrame = -1;

    private DffDecoder(Stream stream, int rate, int[] sourceOf, long sampleCount, long dataStart)
        : base(rate, sourceOf.Length, sampleCount)
    {
        this.stream = stream;
        this.dataStart = dataStart;
        this.sourceOf = sourceOf;
        interleaved = new byte[ReadBlock * sourceOf.Length];
    }

    private DffDecoder(Stream stream, int rate, int[] sourceOf, int frameLength, long[] frameOffsets, int[] frameSizes)
        : base(rate, sourceOf.Length, (long)frameOffsets.Length * frameLength * 8)
    {
        this.stream = stream;
        this.sourceOf = sourceOf;
        interleaved = [];
        this.frameLength = frameLength;
        this.frameOffsets = frameOffsets;
        this.frameSizes = frameSizes;
        dst = new DstFrameDecoder(sourceOf.Length, frameLength);
        frame = new byte[sourceOf.Length][];
        for (int c = 0; c < frame.Length; c++) frame[c] = new byte[frameLength];
    }

    /// <summary>True when the bytes start a DSDIFF file.</summary>
    public static bool Sniff(ReadOnlySpan<byte> head) =>
        head.Length >= 16 && head[..4].SequenceEqual("FRM8"u8) && head.Slice(12, 4).SequenceEqual("DSD "u8);

    public static DffDecoder Open(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek) throw new NotSupportedException("DSDIFF decoding needs a seekable stream.");
        Span<byte> head = stackalloc byte[16];
        stream.ReadExactly(head);
        if (!Sniff(head)) throw new InvalidDataException("This is not a DSDIFF file.");
        long formEnd = Math.Min(stream.Length, stream.Position - 4 + BinaryPrimitives.ReadInt64BigEndian(head[4..]));
        int rate = 0;
        string[]? ids = null;
        string? compression = null;
        long dataStart = -1, dataLength = 0, dstStart = -1, dstEnd = 0;
        Span<byte> chunk = stackalloc byte[12];
        while (stream.Position + 12 <= formEnd)
        {
            stream.ReadExactly(chunk);
            ReadOnlySpan<byte> id = chunk[..4];
            long size = BinaryPrimitives.ReadInt64BigEndian(chunk[4..]);
            if (size < 0) throw new InvalidDataException("A DSDIFF chunk has a negative size.");
            long start = stream.Position;
            if (id.SequenceEqual("PROP"u8)) ReadProperties(stream, start + size, ref rate, ref ids, ref compression);
            else if (id.SequenceEqual("DST "u8))
            {
                dstStart = start;
                dstEnd = Math.Min(start + size, formEnd);
                break;
            }
            else if (id.SequenceEqual("DSD "u8))
            {
                dataStart = start;
                dataLength = Math.Min(size, stream.Length - start);
                break;
            }
            stream.Position = start + size + (size & 1);
        }
        if (rate == 0 || ids is null) throw new InvalidDataException("The DSDIFF properties are missing.");
        bool dst = compression == "DST " || (compression is null && dstStart >= 0);
        if (compression is not null and not "DSD " and not "DST ") throw new NotSupportedException($"DSDIFF compression \"{compression}\" is not supported.");
        int[] order = WaveOrder(ids);
        if (dst)
        {
            if (dstStart < 0) throw new InvalidDataException("The DSDIFF DST sound data is missing.");
            return OpenDst(stream, rate, order, dstStart, dstEnd);
        }
        if (dataStart < 0) throw new InvalidDataException("The DSDIFF sound data is missing.");
        long sampleCount = dataLength / ids.Length * 8;
        return new DffDecoder(stream, rate, order, sampleCount, dataStart);
    }

    // The DST sound chunk: "FRTE" first, then the "DSTF" frames in order ("DSTC" CRCs and unknown chunks are skipped).
    private static DffDecoder OpenDst(Stream stream, int rate, int[] order, long start, long end)
    {
        // Frame_Length (Table 10.15): DST is defined for 64, 128 and 256 × 44.1 kHz only.
        if (rate is not (64 * 44100 or 128 * 44100 or 256 * 44100)) throw new NotSupportedException($"DST at {rate} Hz is not supported.");
        int frameLength = rate / 75 / 8;
        long maximum = 1 + (long)frameLength * order.Length;
        List<long> offsets = [];
        List<int> sizes = [];
        Span<byte> chunk = stackalloc byte[12];
        stream.Position = start;
        while (stream.Position + 12 <= end)
        {
            stream.ReadExactly(chunk);
            long size = BinaryPrimitives.ReadInt64BigEndian(chunk[4..]);
            if (size < 0) throw new InvalidDataException("A DSDIFF chunk has a negative size.");
            long at = stream.Position;
            if (chunk[..4].SequenceEqual("DSTF"u8))
            {
                if (at + size > end) break;
                offsets.Add(at);
                // A frame can be at most plain DSD plus one byte (10.6.1.3); a longer one is damaged and plays as silence.
                sizes.Add((int)Math.Min(size, maximum + 1));
            }
            stream.Position = at + size + (size & 1);
        }
        if (offsets.Count == 0) throw new InvalidDataException("The DSDIFF DST sound data holds no frames.");
        return new DffDecoder(stream, rate, order, frameLength, [.. offsets], [.. sizes]);
    }

    private static void ReadProperties(Stream stream, long end, ref int rate, ref string[]? ids, ref string? compression)
    {
        Span<byte> type = stackalloc byte[4];
        stream.ReadExactly(type);
        if (!type.SequenceEqual("SND "u8)) return;
        Span<byte> chunk = stackalloc byte[12];
        Span<byte> value = stackalloc byte[4];
        while (stream.Position + 12 <= end)
        {
            stream.ReadExactly(chunk);
            long size = BinaryPrimitives.ReadInt64BigEndian(chunk[4..]);
            if (size < 0) throw new InvalidDataException("A DSDIFF chunk has a negative size.");
            long start = stream.Position;
            ReadOnlySpan<byte> id = chunk[..4];
            if (id.SequenceEqual("FS  "u8) && size >= 4)
            {
                stream.ReadExactly(value);
                rate = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(value));
            }
            else if (id.SequenceEqual("CHNL"u8) && size >= 2)
            {
                stream.ReadExactly(value[..2]);
                int channels = BinaryPrimitives.ReadUInt16BigEndian(value);
                if (channels == 0 || size < 2 + 4L * channels) throw new InvalidDataException("The DSDIFF channel list is invalid.");
                ids = new string[channels];
                byte[] name = new byte[4];
                for (int c = 0; c < channels; c++)
                {
                    stream.ReadExactly(name);
                    ids[c] = System.Text.Encoding.ASCII.GetString(name);
                }
            }
            else if (id.SequenceEqual("CMPR"u8) && size >= 4)
            {
                stream.ReadExactly(value);
                compression = System.Text.Encoding.ASCII.GetString(value);
            }
            stream.Position = start + size + (size & 1);
        }
    }

    // sourceOf[output channel] = channel in the file. Known loudspeaker IDs go to their WAVE position; others keep their order after them.
    private static int[] WaveOrder(string[] ids)
    {
        static int Rank(string id) => id switch
        {
            "SLFT" or "MLFT" => 0,
            "SRGT" or "MRGT" => 1,
            "C   " => 2,
            "LFE " => 3,
            "LS  " => 4,
            "RS  " => 5,
            _ => 6
        };
        return [.. Enumerable.Range(0, ids.Length).OrderBy(c => Rank(ids[c])).ThenBy(c => c)];
    }

    protected override void ReadBytes(long index, int count, byte[][] destination, int offset)
    {
        if (dst is not null)
        {
            ReadDst(index, count, destination, offset);
            return;
        }
        int channels = Channels;
        while (count > 0)
        {
            int run = Math.Min(count, ReadBlock);
            stream.Position = dataStart + index * channels;
            stream.ReadExactly(interleaved, 0, run * channels);
            for (int c = 0; c < channels; c++)
            {
                byte[] target = destination[c];
                int source = sourceOf[c];
                for (int i = 0; i < run; i++) target[offset + i] = interleaved[i * channels + source];
            }
            index += run;
            offset += run;
            count -= run;
        }
    }

    private void ReadDst(long index, int count, byte[][] destination, int offset)
    {
        while (count > 0)
        {
            long number = index / frameLength;
            int within = (int)(index % frameLength);
            Load(number);
            int run = Math.Min(count, frameLength - within);
            for (int c = 0; c < frame!.Length; c++) Array.Copy(frame[sourceOf[c]], within, destination[c], offset, run);
            index += run;
            offset += run;
            count -= run;
        }
    }

    private void Load(long number)
    {
        if (number == decodedFrame) return;
        decodedFrame = number;
        int size = frameSizes![number];
        if (frameData.Length < size) frameData = new byte[size];
        try
        {
            if (size > 1 + (long)frameLength * frame!.Length) throw new InvalidDataException("The DST frame is longer than plain DSD.");
            stream.Position = frameOffsets![number];
            stream.ReadExactly(frameData, 0, size);
            dst!.Decode(frameData.AsSpan(0, size), frame!);
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
        {
            // Frames stand alone: a damaged one is silent, and the next decodes as usual.
            foreach (byte[] channel in frame!) Array.Fill(channel, Silence);
        }
    }

    protected override void DisposeStream() => stream.Dispose();
}
