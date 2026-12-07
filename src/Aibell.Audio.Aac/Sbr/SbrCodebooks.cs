namespace Aibell.Audio.Aac;

/// <summary>The SBR envelope and noise Huffman codebooks of Table 4.A.78 (p825) as decoders.</summary>
internal static class SbrCodebooks
{
    public const int EnvelopeTime15 = 0;
    public const int EnvelopeFrequency15 = 1;
    public const int EnvelopeBalanceTime15 = 2;
    public const int EnvelopeBalanceFrequency15 = 3;
    public const int EnvelopeTime30 = 4;
    public const int EnvelopeFrequency30 = 5;
    public const int EnvelopeBalanceTime30 = 6;
    public const int EnvelopeBalanceFrequency30 = 7;
    public const int NoiseTime30 = 8;
    public const int NoiseBalanceTime30 = 9;

    // Table 4.A.78 Note 2: f_huffman_noise_3_0dB = f_huffman_env_3_0dB and f_huffman_noise_bal_3_0dB = f_huffman_env_bal_3_0dB.
    public const int NoiseFrequency30 = EnvelopeFrequency30;
    public const int NoiseBalanceFrequency30 = EnvelopeBalanceFrequency30;

    private static readonly HuffmanDecoder[] Decoders =
    [
        new(SbrTables.EnvelopeTime15), new(SbrTables.EnvelopeFrequency15), new(SbrTables.EnvelopeBalanceTime15),
        new(SbrTables.EnvelopeBalanceFrequency15), new(SbrTables.EnvelopeTime30), new(SbrTables.EnvelopeFrequency30),
        new(SbrTables.EnvelopeBalanceTime30), new(SbrTables.EnvelopeBalanceFrequency30), new(SbrTables.NoiseTime30),
        new(SbrTables.NoiseBalanceTime30)
    ];

    /// <summary>Decodes one value of <paramref name="book"/>: the table index minus the book's LAV.</summary>
    public static int Decode(int book, ref BitReader reader) => Decoders[book].Decode(ref reader) - SbrConstants.CodebookLav[book];

    /// <summary>Decodes one value of <paramref name="book"/> without throwing; false for a pattern that is no codeword.</summary>
    public static bool TryDecode(int book, ref BitReader reader, out int value)
    {
        bool ok = Decoders[book].TryDecode(ref reader, out int symbol);
        value = symbol - SbrConstants.CodebookLav[book];
        return ok;
    }
}
