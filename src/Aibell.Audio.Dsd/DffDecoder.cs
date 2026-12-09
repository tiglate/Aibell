using System.Buffers.Binary;

namespace Aibell.Audio.Dsd;

/// <summary>
/// DSDIFF files (.dff, Philips' DSDIFF 1.5): big-endian "FRM8" form of type "DSD " whose "PROP"/"SND " chunk gives the rate ("FS  "), the
/// channels ("CHNL") and the compression ("CMPR"), followed by the "DSD " sound chunk, one byte per channel in turn, most significant bit first.
/// DST-compressed sound ("DST ") is not supported. Channels are put in WAVE order (left, right, centre, LFE, surround left, surround right).
/// </summary>
public sealed class DffDecoder : DsdDecoder
{
    private const int ReadBlock = 8192;

    private readonly Stream stream;
    private readonly long dataStart;
    private readonly int[] sourceOf;
    private readonly byte[] interleaved;

    private DffDecoder(Stream stream, int rate, int[] sourceOf, long sampleCount, long dataStart)
        : base(rate, sourceOf.Length, sampleCount)
    {
        this.stream = stream;
        this.dataStart = dataStart;
        this.sourceOf = sourceOf;
        interleaved = new byte[ReadBlock * sourceOf.Length];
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
        bool compressed = false;
        long dataStart = -1, dataLength = 0;
        Span<byte> chunk = stackalloc byte[12];
        while (stream.Position + 12 <= formEnd)
        {
            stream.ReadExactly(chunk);
            ReadOnlySpan<byte> id = chunk[..4];
            long size = BinaryPrimitives.ReadInt64BigEndian(chunk[4..]);
            if (size < 0) throw new InvalidDataException("A DSDIFF chunk has a negative size.");
            long start = stream.Position;
            if (id.SequenceEqual("PROP"u8)) ReadProperties(stream, start + size, ref rate, ref ids, ref compressed);
            else if (id.SequenceEqual("DST "u8)) compressed = true;
            else if (id.SequenceEqual("DSD "u8))
            {
                dataStart = start;
                dataLength = Math.Min(size, stream.Length - start);
                break;
            }
            stream.Position = start + size + (size & 1);
        }
        if (compressed) throw new NotSupportedException("DST-compressed DSDIFF files are not supported.");
        if (rate == 0 || ids is null) throw new InvalidDataException("The DSDIFF properties are missing.");
        if (dataStart < 0) throw new InvalidDataException("The DSDIFF sound data is missing.");
        int[] order = WaveOrder(ids);
        long sampleCount = dataLength / ids.Length * 8;
        return new DffDecoder(stream, rate, order, sampleCount, dataStart);
    }

    private static void ReadProperties(Stream stream, long end, ref int rate, ref string[]? ids, ref bool compressed)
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
                compressed = !value.SequenceEqual("DSD "u8);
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

    protected override void DisposeStream() => stream.Dispose();
}
