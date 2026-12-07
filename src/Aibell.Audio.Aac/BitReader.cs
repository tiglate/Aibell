namespace Aibell.Audio.Aac;

/// <summary>
/// MSB-first bit reader over a byte span. Reading past the end throws <see cref="AacException"/>; it never reads outside the span. A bounded reader
/// covers [startBit, endBit) only; a soft one does not throw at the bound but sets <see cref="Overrun"/> and stops at it (the SBR payload reader,
/// plan D8).
/// </summary>
internal ref struct BitReader
{
    private readonly ReadOnlySpan<byte> data;
    private readonly int end;
    private readonly bool soft;
    private int position;

    public BitReader(ReadOnlySpan<byte> data)
    {
        this.data = data;
        end = data.Length * 8;
        position = 0;
    }

    /// <summary>A reader over bits [<paramref name="startBit"/>, <paramref name="endBit"/>) of <paramref name="data"/>.</summary>
    public BitReader(ReadOnlySpan<byte> data, int startBit, int endBit, bool soft)
    {
        if (startBit < 0 || endBit < startBit || endBit > data.Length * 8) throw new ArgumentOutOfRangeException(nameof(endBit));
        this.data = data;
        end = endBit;
        this.soft = soft;
        position = startBit;
    }

    public readonly int BitPosition => position;

    /// <summary>The bit position the reader stops at.</summary>
    public readonly int EndBit => end;

    /// <summary>True once a soft reader was asked for bits past its end (the values read there are not trustworthy).</summary>
    public bool Overrun { get; private set; }

    public readonly int BitsLeft => end - position;

    /// <summary>A soft reader over the next <paramref name="bits"/> bits (clipped to this reader's end), for a nested bounded syntax element.</summary>
    public readonly BitReader Slice(int bits) => new(data, position, Math.Min(end, position + Math.Max(0, bits)), soft: true);

    public uint ReadBits(int count)
    {
        if (count == 0) return 0;
        uint value = Peek(count);
        Skip(count);
        return value;
    }

    public int ReadBit() => (int)ReadBits(1);

    public bool ReadFlag() => ReadBits(1) != 0;

    /// <summary>Returns the next <paramref name="count"/> (1..25) bits without consuming them; bits past the end read as zero.</summary>
    public readonly uint Peek(int count)
    {
        int byteIndex = position >> 3;
        uint window = 0;
        for (int i = 0; i < 4; i++)
        {
            int index = byteIndex + i;
            window = window << 8 | (index < data.Length ? data[index] : 0u);
        }
        // 32 bits loaded, of which (position & 7) are already consumed; up to 25 bits remain guaranteed.
        if (count > 25) return PeekWide(count);
        return window << (position & 7) >> (32 - count);
    }

    private readonly uint PeekWide(int count)
    {
        BitReader copy = this;
        uint high = copy.ReadBits(count - 16);
        return high << 16 | copy.ReadBits(16);
    }

    public void Skip(int count)
    {
        if (count > BitsLeft)
        {
            if (!soft) throw new AacException("The AAC data ended inside a frame.");
            Overrun = true;
            position = end;
            return;
        }
        position += count;
    }

    public void ByteAlign() => position = position + 7 & ~7;
}
