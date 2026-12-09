using System.Buffers.Binary;

namespace Aibell.Audio.Matroska;

/// <summary>
/// Reads EBML (RFC 8794) from a seekable stream front to back through one buffer, so that scanning a file costs one sequential read: element IDs
/// (with their length marker), element data sizes (marker removed; all ones is "unknown"), and skips that stay inside the buffer when they can.
/// </summary>
internal sealed class EbmlReader
{
    private const int BufferSize = 1 << 16;

    private readonly Stream stream;
    private readonly byte[] buffer = new byte[BufferSize];
    private long bufferStart;
    private int bufferLength;
    private int index;

    public EbmlReader(Stream stream, long position)
    {
        this.stream = stream;
        Length = stream.Length;
        bufferStart = position;
    }

    public long Length { get; }

    public long Position => bufferStart + index;

    public bool AtEnd => Position >= Length;

    public void Seek(long position)
    {
        if (position >= bufferStart && position <= bufferStart + bufferLength)
        {
            index = (int)(position - bufferStart);
            return;
        }
        bufferStart = position;
        bufferLength = index = 0;
    }

    public void Skip(long count) => Seek(Position + count);

    public int ReadByte()
    {
        if (index >= bufferLength && !Fill()) return -1;
        return buffer[index++];
    }

    /// <summary>Reads up to <c>destination.Length</c> bytes; fewer at the end of the stream.</summary>
    public int Read(Span<byte> destination)
    {
        int done = 0;
        while (done < destination.Length)
        {
            if (index >= bufferLength && !Fill()) break;
            int take = Math.Min(destination.Length - done, bufferLength - index);
            buffer.AsSpan(index, take).CopyTo(destination[done..]);
            index += take;
            done += take;
        }
        return done;
    }

    public void ReadExactly(Span<byte> destination)
    {
        if (Read(destination) != destination.Length) throw new EndOfStreamException("The Matroska file ends inside an element.");
    }

    /// <summary>An element ID with its length marker kept (0x1A45DFA3 for the EBML header), or −1 at the end of the stream.</summary>
    public long ReadId()
    {
        int first = ReadByte();
        if (first < 0) return -1;
        int length = LeadingLength(first);
        if (length > 4) throw new InvalidDataException("A Matroska element ID is invalid.");
        long id = first;
        for (int i = 1; i < length; i++)
        {
            int next = ReadByte();
            if (next < 0) return -1;
            id = id << 8 | (uint)next;
        }
        return id;
    }

    /// <summary>An element data size; −1 for an unknown size (all value bits set).</summary>
    public long ReadSize()
    {
        int first = ReadByte();
        if (first < 0) throw new EndOfStreamException("The Matroska file ends inside an element header.");
        int length = LeadingLength(first);
        if (length > 8) throw new InvalidDataException("A Matroska element size is invalid.");
        long value = first & (0xFF >> length);
        bool allOnes = value == 0xFF >> length;
        for (int i = 1; i < length; i++)
        {
            int next = ReadByte();
            if (next < 0) throw new EndOfStreamException("The Matroska file ends inside an element header.");
            value = value << 8 | (uint)next;
            allOnes &= next == 0xFF;
        }
        return allOnes ? -1 : value;
    }

    /// <summary>Reads a whole element body (known size, at most <paramref name="limit"/> bytes).</summary>
    public byte[] ReadBody(long size, int limit)
    {
        if (size < 0 || size > limit) throw new InvalidDataException("A Matroska element is too large.");
        byte[] body = new byte[size];
        ReadExactly(body);
        return body;
    }

    // The length of a variable-size integer: one more than the leading zero bits of its first byte (9 when the byte is zero).
    public static int LeadingLength(int first) => first == 0 ? 9 : System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;

    private bool Fill()
    {
        bufferStart += bufferLength;
        index = 0;
        bufferLength = 0;
        if (bufferStart >= Length) return false;
        stream.Seek(bufferStart, SeekOrigin.Begin);
        int read = stream.Read(buffer, 0, (int)Math.Min(BufferSize, Length - bufferStart));
        bufferLength = Math.Max(0, read);
        return bufferLength > 0;
    }

    /// <summary>The children of an element body held in memory: (ID, data start, data end). Unknown sizes run to the end of the body.</summary>
    public static List<(long Id, int Start, int End)> Children(ReadOnlySpan<byte> body)
    {
        List<(long, int, int)> children = [];
        int position = 0;
        while (position < body.Length)
        {
            int idLength = LeadingLength(body[position]);
            if (idLength > 4 || position + idLength >= body.Length) break;
            long id = 0;
            for (int i = 0; i < idLength; i++) id = id << 8 | body[position + i];
            position += idLength;
            int sizeLength = LeadingLength(body[position]);
            if (sizeLength > 8 || position + sizeLength > body.Length) break;
            long size = body[position] & (0xFF >> sizeLength);
            bool allOnes = size == 0xFF >> sizeLength;
            for (int i = 1; i < sizeLength; i++)
            {
                size = size << 8 | body[position + i];
                allOnes &= body[position + i] == 0xFF;
            }
            position += sizeLength;
            if (allOnes) size = body.Length - position;
            if (size > body.Length - position) break;
            children.Add((id, position, position + (int)size));
            position += (int)size;
        }
        return children;
    }

    /// <summary>An unsigned integer element (0 to 8 bytes, big-endian).</summary>
    public static ulong UInt(ReadOnlySpan<byte> data)
    {
        ulong value = 0;
        foreach (byte b in data[..Math.Min(8, data.Length)]) value = value << 8 | b;
        return value;
    }

    /// <summary>A signed integer element (0 to 8 bytes, big-endian two's complement).</summary>
    public static long Int(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return 0;
        long value = (sbyte)data[0];
        foreach (byte b in data[1..Math.Min(8, data.Length)]) value = value << 8 | b;
        return value;
    }

    /// <summary>A 4- or 8-byte float element.</summary>
    public static double Float(ReadOnlySpan<byte> data) => data.Length switch
    {
        4 => BinaryPrimitives.ReadSingleBigEndian(data),
        8 => BinaryPrimitives.ReadDoubleBigEndian(data),
        _ => 0
    };
}
