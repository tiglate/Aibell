namespace Aibell.Audio.Tta;

/// <summary>The TTA1 checksums (TTA1 specification clause 5): the reflected CRC-32 of every header, seek table and frame, and the CRC-64/WE password key.</summary>
internal static class TtaChecksums
{
    // Table 15: the reflected CRC-32 table of the IEEE 802.3 polynomial (reflected form 0xEDB88320).
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    // Table 16: the MSB-first CRC-64 table of the ECMA-182 polynomial.
    private static readonly ulong[] Crc64Table = BuildCrc64Table();

    public const uint Crc32Start = 0xFFFFFFFF;

    public static uint Crc32Update(uint crc, byte value) => Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = Crc32Start;
        foreach (byte value in data) crc = Crc32Update(crc, value);
        return crc ^ 0xFFFFFFFF;
    }

    /// <summary>The CRC-64/WE digest K64 of the key octets (clause 5.2).</summary>
    public static ulong Crc64(ReadOnlySpan<byte> key)
    {
        ulong crc = ulong.MaxValue;
        foreach (byte value in key) crc = Crc64Table[((crc >> 56) ^ value) & 0xFF] ^ (crc << 8);
        return crc ^ ulong.MaxValue;
    }

    /// <summary>The filter seed weights d[0..7] of a password (clause 5.2): its digest's bytes, least significant first, as signed 8-bit values.</summary>
    public static int[] SeedWeights(string password) => SeedWeights(NormalizePassword(password));

    /// <summary>
    /// The seeds to try for a password: its Table 7 key, then (when it has non-ASCII characters, where the two differ) its raw UTF-8 bytes, which
    /// FFmpeg uses.
    /// </summary>
    public static IEnumerable<int[]> SeedCandidates(string password)
    {
        yield return SeedWeights(password);
        if (!System.Text.Ascii.IsValid(password)) yield return SeedWeights(System.Text.Encoding.UTF8.GetBytes(password));
    }

    public static int[] SeedWeights(byte[] key)
    {
        ulong digest = Crc64(key);
        int[] weights = new int[8];
        for (int j = 0; j < 8; j++) weights[j] = (sbyte)(byte)(digest >> (8 * j));
        return weights;
    }

    /// <summary>
    /// Table 7: each Unicode scalar value becomes the payload bits of its UTF-8 bytes, without their prefix bits (so ASCII is unchanged).
    /// </summary>
    public static byte[] NormalizePassword(string password)
    {
        List<byte> octets = [];
        foreach (System.Text.Rune rune in password.EnumerateRunes())
        {
            int u = rune.Value;
            if (u < 0x80)
            {
                octets.Add((byte)(u & 0x7F));
            }
            else if (u < 0x800)
            {
                octets.Add((byte)((u >> 6) & 0x1F));
                octets.Add((byte)(u & 0x3F));
            }
            else if (u < 0x10000)
            {
                octets.Add((byte)((u >> 12) & 0x0F));
                octets.Add((byte)((u >> 6) & 0x3F));
                octets.Add((byte)(u & 0x3F));
            }
            else
            {
                octets.Add((byte)((u >> 18) & 0x07));
                octets.Add((byte)((u >> 12) & 0x3F));
                octets.Add((byte)((u >> 6) & 0x3F));
                octets.Add((byte)(u & 0x3F));
            }
        }
        return [.. octets];
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int i = 0; i < 8; i++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320 : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static ulong[] BuildCrc64Table()
    {
        ulong[] table = new ulong[256];
        for (ulong n = 0; n < 256; n++)
        {
            ulong c = n << 56;
            for (int i = 0; i < 8; i++) c = (c & (1UL << 63)) != 0 ? (c << 1) ^ 0x42F0E1EBA9EA3693 : c << 1;
            table[n] = c;
        }
        return table;
    }
}
