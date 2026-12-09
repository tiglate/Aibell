namespace Aibell.Audio.Dsd;

/// <summary>
/// Decodes one DST (Direct Stream Transfer) frame: ISO/IEC 14496-3 Subpart 10, the lossless coding of SACD DSD. A frame is 1/75 s and stands
/// alone. It is either plain DSD (Processing_Mode 0) or the side information (segmentation, mapping, prediction filters and probability tables)
/// followed by an arithmetic code of the prediction errors, one bit at a time, with the channels taking turns (10.7). Output is per channel,
/// most significant bit first, in the file's channel order.
/// </summary>
internal sealed class DstFrameDecoder
{
    private const int MaxOrder = 128;
    private const int Groups = MaxOrder / 8;

    // 8 × CCPC (Table 10.20) and PCPC (Table 10.22) per coding method.
    private static readonly int[][] CoefficientPrediction8 = [[-8], [-16, 8], [-9, -5, 6]];
    private static readonly int[][] PtablePrediction = [[-1], [-2, 1], [-3, 3, -1]];

    private readonly int channels;
    private readonly int frameLength;

    public DstFrameDecoder(int channels, int frameLength)
    {
        this.channels = channels;
        this.frameLength = frameLength;
    }

    /// <summary>
    /// Decodes <paramref name="frame"/> into <paramref name="output"/>[channel][0..frameLength). A damaged frame throws
    /// <see cref="InvalidDataException"/>.
    /// </summary>
    public void Decode(ReadOnlySpan<byte> frame, byte[][] output)
    {
        if (frame.Length == 0) throw new InvalidDataException("The DST frame is empty.");
        if ((frame[0] & 0x80) == 0)
        {
            // Processing_Mode 0: DST_X_Bit and six reserved bits, then the plain DSD of Table 10.3, one byte per channel in turn.
            if (frame.Length < 1 + (long)frameLength * channels) throw new InvalidDataException("The plain DST frame is too short.");
            for (int b = 0; b < frameLength; b++)
            {
                for (int c = 0; c < channels; c++) output[c][b] = frame[1 + b * channels + c];
            }
            return;
        }

        BitReader reader = new(frame) { Position = 1 };
        // Segmentation (Table 10.5): with Same_Segmentation the filters and the Ptables share one; MINSEGLEN and MAXNRSEGS from 10.6.2.1.2.5.2.2.
        int[][] filterStarts, ptableStarts;
        if (reader.Bit() == 1)
        {
            filterStarts = ReadSegmentation(ref reader, 128, 4);
            ptableStarts = filterStarts;
        }
        else
        {
            filterStarts = ReadSegmentation(ref reader, 128, 4);
            ptableStarts = ReadSegmentation(ref reader, 4, 8);
        }

        // Mapping (Table 10.8): the filter and Ptable number of every segment.
        int[][] filterMap, ptableMap;
        int filterCount, ptableCount;
        if (reader.Bit() == 1)
        {
            for (int c = 0; c < channels; c++)
            {
                if (filterStarts[c].Length != ptableStarts[c].Length) throw new InvalidDataException("A shared DST mapping needs equal segment counts.");
            }
            filterMap = ReadMaps(ref reader, filterStarts, out filterCount);
            ptableMap = filterMap;
            ptableCount = filterCount;
        }
        else
        {
            filterMap = ReadMaps(ref reader, filterStarts, out filterCount);
            ptableMap = ReadMaps(ref reader, ptableStarts, out ptableCount);
        }

        bool[] halfProbability = new bool[channels];
        for (int c = 0; c < channels; c++) halfProbability[c] = reader.Bit() == 1;

        int[][] coefficients = new int[filterCount][];
        for (int f = 0; f < filterCount; f++) coefficients[f] = ReadFilter(ref reader);
        int[][] ptables = new int[ptableCount][];
        for (int p = 0; p < ptableCount; p++) ptables[p] = ReadPtable(ref reader);

        // The filter output for eight history bits at a time: table[g * 256 + b] = Σ over bit k of b of ±H[8g + k] (+ for a one).
        int[][] tables = new int[filterCount][];
        for (int f = 0; f < filterCount; f++) tables[f] = BuildTable(coefficients[f]);

        Decode(frame, reader.Position, filterStarts, ptableStarts, filterMap, ptableMap, halfProbability, coefficients, tables, ptables, output);
    }

    private void Decode(ReadOnlySpan<byte> frame, long codeStart, int[][] filterStarts, int[][] ptableStarts, int[][] filterMap,
        int[][] ptableMap, bool[] halfProbability, int[][] coefficients, int[][] tables, int[][] ptables, byte[][] output)
    {
        // The history of each channel: bit i is X[n - 1 - i]. It starts as Y[m] = (-1)^m (10.7.2.3.1): X[-1] = 0, X[-2] = 1, and so on.
        ulong[] low = new ulong[channels], high = new ulong[channels];
        int[] filterSegment = new int[channels], ptableSegment = new int[channels];
        int[] halfUntil = new int[channels];
        int[] table = new int[channels];
        int[] groups = new int[channels];
        int[] ptable = new int[channels];
        for (int c = 0; c < channels; c++)
        {
            low[c] = high[c] = 0xAAAA_AAAA_AAAA_AAAAUL;
            // Half_Prob covers the first Pred_Order bits of the channel's first filter (Table 10.18).
            halfUntil[c] = halfProbability[c] ? coefficients[filterMap[c][0]].Length : 0;
            Array.Clear(output[c], 0, frameLength);
        }

        // The arithmetic decoder (10.7.2.2): A is the interval, C the code register; 13 bits load C, the first (always zero) falls out.
        long bitIndex = codeStart, bitEnd = frame.Length * 8L;
        int a = 4095, code = 0;
        for (int i = 0; i <= 12; i++) code = (code << 1 | NextBit(frame, ref bitIndex, bitEnd)) & 0xFFF;

        // P(DST_X_Bit): the low seven bits of Coef[0][0], reversed, plus one (10.7.2.4). The decoder uses Coef[0][0] as read, DST_Y_Bit
        // included, and ignores the decoded bit.
        int c0 = coefficients[0][0] & 0x1FF, xProbability = 1;
        for (int k = 0; k < 7; k++) xProbability += (c0 >> k & 1) << (6 - k);
        DecodeBit(xProbability, ref a, ref code, frame, ref bitIndex, bitEnd);

        int bits = frameLength * 8;
        for (int n = 0; n < bits; n++)
        {
            int bytePosition = n >> 3;
            if ((n & 7) == 0)
            {
                for (int c = 0; c < channels; c++)
                {
                    int[] fs = filterStarts[c], ps = ptableStarts[c];
                    while (filterSegment[c] + 1 < fs.Length && fs[filterSegment[c] + 1] <= bytePosition) filterSegment[c]++;
                    while (ptableSegment[c] + 1 < ps.Length && ps[ptableSegment[c] + 1] <= bytePosition) ptableSegment[c]++;
                    int filter = filterMap[c][filterSegment[c]];
                    table[c] = filter;
                    groups[c] = (coefficients[filter].Length + 7) >> 3;
                    ptable[c] = ptableMap[c][ptableSegment[c]];
                }
            }
            int mask = 0x80 >> (n & 7);
            for (int c = 0; c < channels; c++)
            {
                int[] t = tables[table[c]];
                ulong lo = low[c], hi = high[c];
                int z = 0, g = 0, count = groups[c];
                for (; g < count && g < 8; g++) z += t[g << 8 | (int)(lo >> (g << 3) & 0xFF)];
                for (; g < count; g++) z += t[g << 8 | (int)(hi >> ((g - 8) << 3) & 0xFF)];
                int f = z >= 0 ? 1 : 0;
                int probability;
                if (n < halfUntil[c]) probability = 128;
                else
                {
                    int[] entries = ptables[ptable[c]];
                    probability = entries[Math.Min(Math.Abs(z) >> 3, entries.Length - 1)];
                }
                int x = DecodeBit(probability, ref a, ref code, frame, ref bitIndex, bitEnd) ^ f;
                if (x != 0) output[c][bytePosition] |= (byte)mask;
                high[c] = hi << 1 | lo >> 63;
                low[c] = lo << 1 | (uint)x;
            }
        }
    }

    // Figure 10.10 and 10.11: decode E with probability P (out of 256) of a one, then renormalize.
    private static int DecodeBit(int probability, ref int a, ref int code, ReadOnlySpan<byte> frame, ref long bitIndex, long bitEnd)
    {
        int k = a >> 8 | (a >> 7 & 1);
        int q = k * probability;
        int e;
        if (code >= a - q)
        {
            e = 1;
            code -= a - q;
            a = q;
        }
        else
        {
            e = 0;
            a -= q;
        }
        while (a < 2048)
        {
            a <<= 1;
            code = code << 1 | NextBit(frame, ref bitIndex, bitEnd);
        }
        return e;
    }

    // "Input next bit D": the arithmetic code, then zeros once it runs out.
    private static int NextBit(ReadOnlySpan<byte> frame, ref long bitIndex, long bitEnd)
    {
        if (bitIndex >= bitEnd) return 0;
        long index = bitIndex++;
        return frame[(int)(index >> 3)] >> (7 - (int)(index & 7)) & 1;
    }

    // Segment_Alloc (Tables 10.6 and 10.7): the start byte of every segment of every channel.
    private int[][] ReadSegmentation(ref BitReader reader, int minimumLength, int maximumSegments)
    {
        bool sameForAll = reader.Bit() == 1;
        int resolution = 0;
        int[][] starts = new int[channels][];
        for (int c = 0; c < (sameForAll ? 1 : channels); c++)
        {
            List<int> list = [0];
            while (reader.Bit() == 0)
            {
                if (resolution == 0)
                {
                    resolution = reader.Read(13);
                    if (resolution < 1 || resolution > frameLength - minimumLength) throw new InvalidDataException("The DST segment resolution is invalid.");
                }
                int start = list[^1];
                int range = (frameLength - start - minimumLength) / resolution;
                if (range < 1) throw new InvalidDataException("A DST segment leaves no room for the next.");
                int length = resolution * reader.Read(BitLength(range));
                if (length < 1 || start + length >= frameLength) throw new InvalidDataException("A DST segment length is invalid.");
                list.Add(start + length);
                if (list.Count > maximumSegments) throw new InvalidDataException("A DST channel has too many segments.");
            }
            starts[c] = [.. list];
        }
        if (sameForAll)
        {
            for (int c = 1; c < channels; c++) starts[c] = starts[0];
        }
        return starts;
    }

    // Maps (Tables 10.9 and 10.10): each element is at most the count so far; that count is the number of filters or Ptables.
    private int[][] ReadMaps(ref BitReader reader, int[][] starts, out int count)
    {
        bool sameForAll = reader.Bit() == 1;
        if (sameForAll && starts.Any(s => s.Length != starts[0].Length)) throw new InvalidDataException("A shared DST map needs equal segment counts.");
        count = 0;
        int[][] map = new int[channels][];
        for (int c = 0; c < (sameForAll ? 1 : channels); c++)
        {
            map[c] = new int[starts[c].Length];
            for (int s = 0; s < map[c].Length; s++)
            {
                int element = reader.Read(BitLength(count));
                if (element > count) throw new InvalidDataException("A DST map names a filter or Ptable out of order.");
                if (element == count) count++;
                map[c][s] = element;
            }
        }
        if (sameForAll)
        {
            for (int c = 1; c < channels; c++) map[c] = map[0];
        }
        if (count > 2 * channels) throw new InvalidDataException("The DST frame has too many filters or Ptables.");
        return map;
    }

    // Filter_Coef_Sets for one filter (Table 10.13).
    private static int[] ReadFilter(ref BitReader reader)
    {
        int order = reader.Read(7) + 1;
        int[] coefficients = new int[order];
        if (reader.Bit() == 0)
        {
            for (int i = 0; i < order; i++) coefficients[i] = reader.ReadSigned(9);
            return coefficients;
        }
        int method = reader.Read(2);
        if (method == 3) throw new InvalidDataException("The DST coefficient coding method is reserved.");
        int[] prediction = CoefficientPrediction8[method];
        if (prediction.Length >= order) throw new InvalidDataException("The DST coefficient prediction is longer than the filter.");
        for (int i = 0; i < prediction.Length; i++) coefficients[i] = reader.ReadSigned(9);
        int m = reader.Read(3);
        if (m > 6) throw new InvalidDataException("The DST coefficient Rice parameter is out of range.");
        for (int i = prediction.Length; i < order; i++)
        {
            int delta = ReadRice(ref reader, m);
            int delta8 = 0;
            for (int t = 0; t < prediction.Length; t++) delta8 += prediction[t] * coefficients[i - t - 1];
            int value = delta8 >= 0 ? delta - (delta8 + 4) / 8 : delta + (-delta8 + 3) / 8;
            if (value is < -256 or > 255) throw new InvalidDataException("A DST filter coefficient is out of range.");
            coefficients[i] = value;
        }
        return coefficients;
    }

    // Probability_Tables for one Ptable (Table 10.14): entries 1..128, the chance out of 256 that the prediction is wrong.
    private static int[] ReadPtable(ref BitReader reader)
    {
        int length = reader.Read(6) + 1;
        int[] entries = new int[length];
        if (length == 1)
        {
            entries[0] = 128;
            return entries;
        }
        if (reader.Bit() == 0)
        {
            for (int i = 0; i < length; i++) entries[i] = reader.Read(7) + 1;
            return entries;
        }
        int method = reader.Read(2);
        if (method == 3) throw new InvalidDataException("The DST Ptable coding method is reserved.");
        int[] prediction = PtablePrediction[method];
        if (prediction.Length >= length) throw new InvalidDataException("The DST Ptable prediction is longer than the table.");
        for (int i = 0; i < prediction.Length; i++) entries[i] = reader.Read(7) + 1;
        int m = reader.Read(3);
        if (m > 4) throw new InvalidDataException("The DST Ptable Rice parameter is out of range.");
        for (int i = prediction.Length; i < length; i++)
        {
            int value = ReadRice(ref reader, m);
            for (int t = 0; t < prediction.Length; t++) value -= prediction[t] * entries[i - t - 1];
            if (value is < 1 or > 128) throw new InvalidDataException("A DST Ptable entry is out of range.");
            entries[i] = value;
        }
        return entries;
    }

    // A run of zeros ended by a one, m low bits, then a sign bit when the value is not zero.
    private static int ReadRice(ref BitReader reader, int m)
    {
        int run = 0;
        while (reader.Bit() == 0)
        {
            if (++run > 1024) throw new InvalidDataException("A DST Rice code runs away.");
        }
        int value = (run << m) + reader.Read(m);
        if (value != 0 && reader.Bit() == 1) value = -value;
        return value;
    }

    private static int[] BuildTable(int[] coefficients)
    {
        int[] table = new int[Groups * 256];
        for (int g = 0; g < Groups; g++)
        {
            for (int b = 0; b < 256; b++)
            {
                int sum = 0;
                for (int k = 0; k < 8; k++)
                {
                    int tap = g * 8 + k;
                    if (tap < coefficients.Length) sum += (b >> k & 1) != 0 ? coefficients[tap] : -coefficients[tap];
                }
                table[g << 8 | b] = sum;
            }
        }
        return table;
    }

    private static int BitLength(int value) => 32 - int.LeadingZeroCount(value);

    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> data = data;

        public long Position;

        public int Bit()
        {
            if (Position >= data.Length * 8L) throw new InvalidDataException("The DST frame ends inside its side information.");
            long index = Position++;
            return data[(int)(index >> 3)] >> (7 - (int)(index & 7)) & 1;
        }

        public int Read(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++) value = value << 1 | Bit();
            return value;
        }

        public int ReadSigned(int count)
        {
            int value = Read(count);
            return value >= 1 << (count - 1) ? value - (1 << count) : value;
        }
    }
}
