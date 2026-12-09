namespace Aibell.Audio.Vorbis;

/// <summary>A floor (sections 6 and 7): decoded per channel and packet, then turned into a linear spectral envelope.</summary>
internal abstract class VorbisFloor
{
    /// <summary>Reads the floor of one channel. False when the channel is unused in this packet, or the packet ended (the reader then says so).</summary>
    public abstract bool Decode(ref VorbisBitReader reader, VorbisCodebook[] codebooks);

    /// <summary>Writes the curve of the last floor decoded, <paramref name="n"/> values (half the block size).</summary>
    public abstract void Synthesize(Span<float> curve, int n);
}

/// <summary>
/// Floor type 0 (section 6): an LSP (line spectral pair) representation of the spectral envelope, read as VQ vectors and evaluated on a Bark-scale
/// frequency map. Only the earliest encoders (before libVorbis 1.0) wrote it.
/// </summary>
internal sealed class VorbisFloor0 : VorbisFloor
{
    private readonly int order;
    private readonly int rate;
    private readonly int barkMapSize;
    private readonly int amplitudeBits;
    private readonly int amplitudeOffset;
    private readonly int[] books;
    private readonly int bookBits;
    // The decoded LSP coefficients; a vector may run past the order, so there is room for one more of the largest dimension.
    private float[] coefficients;
    private readonly double[] cosCoefficients;
    // cos(omega) for every value the map can take (omega = pi * map / bark_map_size).
    private readonly double[] cosOmega;
    // The Bark maps of the two block sizes, built on first use.
    private int[]? map0, map1;
    private long amplitude;

    private VorbisFloor0(int order, int rate, int barkMapSize, int amplitudeBits, int amplitudeOffset, int[] books)
    {
        this.order = order;
        this.rate = rate;
        this.barkMapSize = barkMapSize;
        this.amplitudeBits = amplitudeBits;
        this.amplitudeOffset = amplitudeOffset;
        this.books = books;
        bookBits = VorbisCodebook.Ilog(books.Length);
        coefficients = new float[order];
        cosCoefficients = new double[order];
        cosOmega = new double[barkMapSize];
        for (int m = 0; m < barkMapSize; m++) cosOmega[m] = Math.Cos(Math.PI * m / barkMapSize);
    }

    /// <summary>Reads the floor configuration (section 6.2.1).</summary>
    public static VorbisFloor0 Read(ref VorbisBitReader reader, VorbisCodebook[] codebooks)
    {
        int order = (int)reader.Read(8);
        int rate = (int)reader.Read(16);
        int barkMapSize = (int)reader.Read(16);
        int amplitudeBits = (int)reader.Read(6);
        int amplitudeOffset = (int)reader.Read(8);
        int[] books = new int[(int)reader.Read(4) + 1];
        for (int i = 0; i < books.Length; i++)
        {
            books[i] = (int)reader.Read(8);
            if (books[i] >= codebooks.Length) throw new InvalidDataException("A Vorbis floor refers to a missing codebook.");
            if (!codebooks[books[i]].HasVectors) throw new InvalidDataException("A Vorbis floor 0 codebook has no vectors.");
        }
        if (reader.EndOfPacket) throw new InvalidDataException("A Vorbis floor ends early.");
        if (order < 1 || rate < 1 || barkMapSize < 1) throw new InvalidDataException("A Vorbis floor 0 configuration is invalid.");
        VorbisFloor0 floor = new(order, rate, barkMapSize, amplitudeBits, amplitudeOffset, books);
        int widest = books.Max(b => codebooks[b].Dimensions);
        floor.coefficients = new float[order + widest];
        return floor;
    }

    /// <summary>Section 6.2.2: the amplitude, then LSP coefficients read as vectors, each offset by the last value of the vector before it.</summary>
    public override bool Decode(ref VorbisBitReader reader, VorbisCodebook[] codebooks)
    {
        amplitude = reader.Read(amplitudeBits);
        if (reader.EndOfPacket || amplitude == 0) return false;
        int book = (int)reader.Read(bookBits);
        if (reader.EndOfPacket) return false;
        if (book >= books.Length)
        {
            // An undecodable packet: it is treated like one that ends here.
            reader.MarkEndOfPacket();
            return false;
        }
        VorbisCodebook codebook = codebooks[books[book]];
        float last = 0;
        int count = 0;
        while (count < order)
        {
            ReadOnlySpan<float> vector = codebook.DecodeVector(ref reader);
            if (vector.IsEmpty) return false;
            foreach (float value in vector) coefficients[count++] = value + last;
            last = coefficients[count - 1];
        }
        return true;
    }

    /// <summary>Section 6.2.3: the LSP curve evaluated once per distinct Bark-map value and held across the bins that share it.</summary>
    public override void Synthesize(Span<float> curve, int n)
    {
        int[] map = Map(n);
        for (int j = 0; j < order; j++) cosCoefficients[j] = Math.Cos(coefficients[j]);
        double scale = amplitude * amplitudeOffset / (double)((1L << amplitudeBits) - 1);
        bool odd = (order & 1) == 1;
        int i = 0;
        while (i < n)
        {
            int m = map[i];
            double w = cosOmega[m];
            double p, q;
            if (odd)
            {
                p = 1 - w * w;
                for (int j = 1; j < order; j += 2) p *= 4 * (cosCoefficients[j] - w) * (cosCoefficients[j] - w);
                q = 0.25;
                for (int j = 0; j < order; j += 2) q *= 4 * (cosCoefficients[j] - w) * (cosCoefficients[j] - w);
            }
            else
            {
                p = (1 - w) / 2;
                for (int j = 1; j < order; j += 2) p *= 4 * (cosCoefficients[j] - w) * (cosCoefficients[j] - w);
                q = (1 + w) / 2;
                for (int j = 0; j < order; j += 2) q *= 4 * (cosCoefficients[j] - w) * (cosCoefficients[j] - w);
            }
            float value = (float)Math.Exp(.11512925 * (scale / Math.Sqrt(p + q) - amplitudeOffset));
            do curve[i++] = value;
            while (i < n && map[i] == m);
        }
    }

    // The Bark-scale map of section 6.2.3 for a curve of n values.
    private int[] Map(int n)
    {
        if (map0 is not null && map0.Length == n) return map0;
        if (map1 is not null && map1.Length == n) return map1;
        int[] map = new int[n];
        double factor = barkMapSize / Bark(.5 * rate);
        for (int i = 0; i < n; i++) map[i] = (int)Math.Min(barkMapSize - 1, Math.Floor(Bark(rate * (double)i / (2.0 * n)) * factor));
        if (map0 is null) map0 = map;
        else map1 = map;
        return map;
    }

    private static double Bark(double x) => 13.1 * Math.Atan(.00074 * x) + 2.24 * Math.Atan(.0000000185 * x * x) + .0001 * x;
}
