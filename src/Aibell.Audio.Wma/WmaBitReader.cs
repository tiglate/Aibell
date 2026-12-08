namespace Aibell.Audio.Wma;

/// <summary>
/// MSB-first bit reader over [startBit, endBit) of a byte span (clause 3: bit p is bit 7 - (p mod 8) of byte floor(p / 8)). Reading past the end
/// throws <see cref="InvalidDataException"/>; peeking past it reads zeros.
/// </summary>
internal ref struct WmaBitReader
{
    private readonly ReadOnlySpan<byte> data;
    private readonly int end;
    private int position;

    public WmaBitReader(ReadOnlySpan<byte> data, int startBit, int endBit)
    {
        if (startBit < 0 || endBit < startBit || endBit > data.Length * 8) throw new ArgumentOutOfRangeException(nameof(endBit));
        this.data = data;
        end = endBit;
        position = startBit;
    }

    public readonly int Position => position;

    public readonly int End => end;

    public readonly int BitsLeft => end - position;

    /// <summary>The next <paramref name="count"/> (0..32) bits without consuming them; bits past the end read as zero.</summary>
    public readonly uint Peek(int count)
    {
        if (count == 0) return 0;
        ulong window = 0;
        int byteIndex = position >> 3;
        int lastByte = (end + 7) >> 3;
        for (int i = 0; i < 5; i++)
        {
            window <<= 8;
            if (byteIndex + i < lastByte) window |= data[byteIndex + i];
        }
        // window holds 40 bits starting at bit (byteIndex * 8).
        int shift = 40 - (position & 7) - count;
        uint value = (uint)((window >> shift) & ((1UL << count) - 1));
        int over = position + count - end;
        if (over >= count) return 0;
        if (over > 0) value &= ~((1u << over) - 1);
        return value;
    }

    public void Skip(int count)
    {
        if (count < 0 || count > end - position) throw new InvalidDataException("WMA: the frame reads past the end of its data.");
        position += count;
    }

    public uint Read(int count)
    {
        uint value = Peek(count);
        Skip(count);
        return value;
    }

    public bool ReadFlag() => Read(1) != 0;

    /// <summary>Moves to the next multiple of eight counted from <paramref name="origin"/>, without passing the end.</summary>
    public void AlignFrom(int origin)
    {
        int misalignment = (position - origin) & 7;
        if (misalignment != 0) position = Math.Min(end, position + 8 - misalignment);
    }
}
