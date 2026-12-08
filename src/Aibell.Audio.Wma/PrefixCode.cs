namespace Aibell.Audio.Wma;

/// <summary>
/// A prefix (variable-length) code decoder built from explicit code words, as Annex A supplies them: symbol i has code Codes[i] of Lengths[i]
/// bits. Two lookup levels: a root table indexed by the first <see cref="RootBits"/> bits, and per-prefix subtables for longer words.
/// </summary>
internal sealed class PrefixCode
{
    private const int RootBits = 10;
    private const int SubtableFlag = 0x80;

    // Entries: (symbol << 8) | length for a word; (offset << 8) | SubtableFlag | extraBits for a subtable; -1 where no word starts.
    private readonly int[] table;

    public PrefixCode(uint[] codes, byte[] lengths)
    {
        if (codes.Length != lengths.Length || codes.Length == 0) throw new ArgumentException("Codes and lengths differ.", nameof(lengths));
        int maxLength = 0;
        foreach (byte length in lengths) maxLength = Math.Max(maxLength, length);
        MaxLength = maxLength;

        int rootSize = 1 << RootBits;
        // The longest word under each root prefix sizes that prefix's subtable.
        int[] longest = new int[rootSize];
        for (int s = 0; s < codes.Length; s++)
        {
            int length = lengths[s];
            if (length <= RootBits) continue;
            int prefix = (int)(codes[s] >> (length - RootBits));
            longest[prefix] = Math.Max(longest[prefix], length - RootBits);
        }
        int total = rootSize;
        for (int p = 0; p < rootSize; p++)
        {
            if (longest[p] > 0) total += 1 << longest[p];
        }
        table = new int[total];
        Array.Fill(table, -1);
        int next = rootSize;
        for (int p = 0; p < rootSize; p++)
        {
            if (longest[p] == 0) continue;
            table[p] = next << 8 | SubtableFlag | longest[p];
            next += 1 << longest[p];
        }
        for (int s = 0; s < codes.Length; s++)
        {
            int length = lengths[s];
            uint code = codes[s];
            if (length <= RootBits)
            {
                int first = (int)(code << (RootBits - length));
                int count = 1 << (RootBits - length);
                for (int i = 0; i < count; i++)
                {
                    if (table[first + i] != -1) throw new ArgumentException($"Code {s} is not prefix free.", nameof(codes));
                    table[first + i] = s << 8 | length;
                }
            }
            else
            {
                int prefix = (int)(code >> (length - RootBits));
                int entry = table[prefix];
                int extra = entry & 0x1F;
                int offset = entry >> 8;
                int rest = length - RootBits;
                int low = (int)(code & ((1u << rest) - 1));
                int first = offset + (low << (extra - rest));
                int count = 1 << (extra - rest);
                for (int i = 0; i < count; i++)
                {
                    if (table[first + i] != -1) throw new ArgumentException($"Code {s} is not prefix free.", nameof(codes));
                    table[first + i] = s << 8 | length;
                }
            }
        }
    }

    /// <summary>The longest code word, in bits.</summary>
    public int MaxLength { get; }

    /// <summary>Reads one code word and returns its symbol. Throws <see cref="InvalidDataException"/> on a bit pattern no word starts with.</summary>
    public int Read(ref WmaBitReader reader)
    {
        uint bits = reader.Peek(RootBits);
        int entry = table[bits];
        if (entry >= 0 && (entry & SubtableFlag) != 0)
        {
            int extra = entry & 0x1F;
            uint all = reader.Peek(RootBits + extra);
            entry = table[(entry >> 8) + (int)(all & ((1u << extra) - 1))];
        }
        if (entry < 0) throw new InvalidDataException("WMA: invalid prefix code.");
        reader.Skip(entry & 0x1F);
        return entry >> 8;
    }
}
