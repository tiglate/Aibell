namespace Aibell.Audio.Dsd.Tests;

/// <summary>The choices a <see cref="DstTestEncoder"/> frame makes, so that tests can reach every branch of the DST syntax.</summary>
public sealed record DstEncoderOptions
{
    /// <summary>Prediction order of every filter, 1..128.</summary>
    public int Order { get; init; } = 32;

    /// <summary>Per channel, the start bytes of the filter segments after the first (none: one segment).</summary>
    public Func<int, int[]> FilterCuts { get; init; } = _ => [];

    /// <summary>Per channel, the start bytes of the Ptable segments after the first; null: the filter segmentation (Same_Segmentation).</summary>
    public Func<int, int[]>? PtableCuts { get; init; }

    /// <summary>Write two equal maps (Same_Mapping 0) even when one would do.</summary>
    public bool SeparateMapping { get; init; }

    /// <summary>Channels segmented like channel 0 reuse its filters and Ptables (Same_Maps_For_All_Channels when all do).</summary>
    public bool ShareAcrossChannels { get; init; }

    /// <summary>-1: coefficients stored directly; 0..2: CC_Method (predicted and Rice coded).</summary>
    public int CoefficientMethod { get; init; } = -1;

    /// <summary>-1: Ptable entries stored directly; 0..2: PC_Method.</summary>
    public int PtableMethod { get; init; } = -1;

    /// <summary>Ptable length, 1..64.</summary>
    public int PtableLength { get; init; } = 24;

    public Func<int, bool> HalfProbability { get; init; } = _ => false;

    /// <summary>Processing_Mode 0: the frame carries plain DSD.</summary>
    public bool Plain { get; init; }

    /// <summary>Leave out the arithmetic code's trailing zero bits (allowed by 10.6.2.1.2.10.1).</summary>
    public bool TrimTrailingZeros { get; init; } = true;
}

/// <summary>
/// A DST encoder for tests, written from ISO/IEC 14496-3 Subpart 10 (the syntax of 10.5, the source model of 10.7.2.3, Annex 10.A's
/// least-squares filters and the Ptable rule of 10.7.3.2) and sharing no code with the decoder. The prediction is computed directly from the
/// formula, not through tables, and the arithmetic coder is the mirror of Figures 10.8 to 10.11 with carries added back into the written bits.
/// </summary>
internal static class DstTestEncoder
{
    private static readonly int[][] Ccpc8 = [[-8], [-16, 8], [-9, -5, 6]];
    private static readonly int[][] Pcpc = [[-1], [-2, 1], [-3, 3, -1]];

    /// <summary>Encodes one frame of <paramref name="bits"/>[channel] (Frame_Length bytes each, most significant bit first).</summary>
    public static byte[] Encode(byte[][] bits, DstEncoderOptions options)
    {
        int channels = bits.Length, frameLength = bits[0].Length;
        if (options.Plain)
        {
            byte[] plain = new byte[1 + frameLength * channels];
            for (int b = 0; b < frameLength; b++)
            {
                for (int c = 0; c < channels; c++) plain[1 + b * channels + c] = bits[c][b];
            }
            return plain;
        }

        int[][] filterCuts = [.. Enumerable.Range(0, channels).Select(options.FilterCuts)];
        int[][] ptableCuts = options.PtableCuts is null ? filterCuts : [.. Enumerable.Range(0, channels).Select(options.PtableCuts)];
        bool sameSegmentation = options.PtableCuts is null;
        int[][] filterMap = Map(filterCuts, options.ShareAcrossChannels, out int filterCount);
        int[][] ptableMap = Map(ptableCuts, options.ShareAcrossChannels, out int ptableCount);
        bool sameMapping = sameSegmentation && !options.SeparateMapping;

        // A least-squares filter for each filter number, designed on the first segment that uses it; DST_Y_Bit (the lsb of Coef[0][0]) is one.
        int[][] coefficients = new int[filterCount][];
        for (int c = 0; c < channels; c++)
        {
            for (int s = 0; s < filterMap[c].Length; s++)
            {
                int f = filterMap[c][s];
                if (coefficients[f] is not null) continue;
                int start = s == 0 ? 0 : filterCuts[c][s - 1], end = s < filterCuts[c].Length ? filterCuts[c][s] : frameLength;
                coefficients[f] = Design(bits[c], start * 8, end * 8, options.Order);
            }
        }
        coefficients[0][0] |= 1;

        // The source model, straight from 10.7.2.3: Z, the predicted bit F and the error E = X xor F, per channel and bit.
        int samples = frameLength * 8;
        int[][] z = new int[channels][];
        int[][] e = new int[channels][];
        int[] halfUntil = new int[channels];
        for (int c = 0; c < channels; c++)
        {
            z[c] = new int[samples];
            e[c] = new int[samples];
            halfUntil[c] = options.HalfProbability(c) ? coefficients[filterMap[c][0]].Length : 0;
            for (int n = 0; n < samples; n++)
            {
                int[] h = coefficients[filterMap[c][Segment(filterCuts[c], n / 8)]];
                int sum = 0;
                for (int i = 0; i < h.Length; i++)
                {
                    int m = n - 1 - i;
                    int y = m >= 0 ? (Bit(bits[c], m) == 1 ? 1 : -1) : (m % 2 == 0 ? 1 : -1);
                    sum += y * h[i];
                }
                z[c][n] = sum;
                int f = sum >= 0 ? 1 : 0;
                e[c][n] = Bit(bits[c], n) ^ f;
            }
        }

        // Ptables at the minimum the rule of 10.7.3.2 allows: from how often each entry is used, and how often its prediction is wrong.
        int length = options.PtableLength;
        long[][] used = [.. Enumerable.Range(0, ptableCount).Select(_ => new long[length])];
        long[][] wrong = [.. Enumerable.Range(0, ptableCount).Select(_ => new long[length])];
        for (int c = 0; c < channels; c++)
        {
            for (int n = halfUntil[c]; n < samples; n++)
            {
                int p = ptableMap[c][Segment(ptableCuts[c], n / 8)];
                int entry = Math.Min(Math.Abs(z[c][n]) >> 3, length - 1);
                used[p][entry]++;
                wrong[p][entry] += e[c][n];
            }
        }
        int[][] ptables = new int[ptableCount][];
        for (int p = 0; p < ptableCount; p++)
        {
            ptables[p] = new int[length];
            for (int i = 0; i < length; i++)
            {
                ptables[p][i] = length == 1 ? 128
                    : used[p][i] == 0 ? 1
                    : (int)Math.Min(Math.Max((512 * wrong[p][i] + used[p][i]) / (2 * used[p][i]), 1), 128);
            }
        }

        BitWriter w = new();
        w.Write(1, 1);
        w.Write(sameSegmentation ? 1 : 0, 1);
        WriteSegmentation(w, filterCuts, frameLength, 128);
        if (!sameSegmentation) WriteSegmentation(w, ptableCuts, frameLength, 4);
        w.Write(sameMapping ? 1 : 0, 1);
        WriteMaps(w, filterMap);
        if (!sameMapping) WriteMaps(w, ptableMap);
        for (int c = 0; c < channels; c++) w.Write(options.HalfProbability(c) ? 1 : 0, 1);
        foreach (int[] h in coefficients) WriteFilter(w, h, options.CoefficientMethod);
        foreach (int[] t in ptables) WritePtable(w, t, options.PtableMethod);

        // The arithmetic code: DST_X_Bit (zero) first, then bit n of every channel in turn.
        ArithmeticEncoder coder = new();
        int x = coefficients[0][0] & 0x1FF, xProbability = 0;
        for (int k = 0; k < 7; k++)
        {
            if ((x & 1 << k) != 0) xProbability |= 1 << (6 - k);
        }
        coder.Encode(0, xProbability + 1);
        for (int n = 0; n < samples; n++)
        {
            for (int c = 0; c < channels; c++)
            {
                int probability = n < halfUntil[c] ? 128
                    : ptables[ptableMap[c][Segment(ptableCuts[c], n / 8)]][Math.Min(Math.Abs(z[c][n]) >> 3, length - 1)];
                coder.Encode(e[c][n], probability);
            }
        }
        List<int> code = coder.Finish();
        if (options.TrimTrailingZeros)
        {
            while (code.Count > 0 && code[^1] == 0) code.RemoveAt(code.Count - 1);
        }
        foreach (int bit in code) w.Write(bit, 1);
        return w.ToArray();
    }

    // Element numbers in the order Maps reads them: new ones count up; shared channels repeat channel 0's.
    private static int[][] Map(int[][] cuts, bool share, out int count)
    {
        count = 0;
        int[][] map = new int[cuts.Length][];
        for (int c = 0; c < cuts.Length; c++)
        {
            if (share && c > 0 && cuts[c].SequenceEqual(cuts[0]))
            {
                map[c] = map[0];
                continue;
            }
            // At most 2 × N_Channels filters or Ptables (10.6.2.1.2.6.2): past that, segments reuse earlier ones.
            map[c] = new int[cuts[c].Length + 1];
            for (int s = 0; s < map[c].Length; s++) map[c][s] = count < 2 * cuts.Length ? count++ : s % count;
        }
        return map;
    }

    private static int Segment(int[] cuts, int bytePosition)
    {
        int s = 0;
        while (s < cuts.Length && cuts[s] <= bytePosition) s++;
        return s;
    }

    private static int Bit(byte[] channel, int n) => channel[n >> 3] >> (7 - (n & 7)) & 1;

    // Annex 10.A.1.2: the minimum mean squared error predictor of order `order` (autocorrelation method, Levinson–Durbin), × 256 and rounded.
    private static int[] Design(byte[] channel, int start, int end, int order)
    {
        double[] r = new double[order + 1];
        for (int lag = 0; lag <= order; lag++)
        {
            double sum = 0;
            for (int n = start + lag; n < end; n++) sum += (Bit(channel, n) * 2 - 1) * (Bit(channel, n - lag) * 2 - 1);
            r[lag] = sum;
        }
        double[] a = new double[order + 1];
        double error = r[0];
        for (int i = 1; i <= order; i++)
        {
            double acc = r[i];
            for (int j = 1; j < i; j++) acc -= a[j] * r[i - j];
            double k = error == 0 ? 0 : acc / error;
            double[] previous = (double[])a.Clone();
            a[i] = k;
            for (int j = 1; j < i; j++) a[j] = previous[j] - k * previous[i - j];
            error *= 1 - k * k;
        }
        int[] h = new int[order];
        for (int i = 0; i < order; i++) h[i] = (int)Math.Clamp(Math.Round(a[i + 1] * 256), -256, 255);
        return h;
    }

    private static int Bits(int value)
    {
        int n = 0;
        while (value >> n != 0) n++;
        return n;
    }

    private static void WriteSegmentation(BitWriter w, int[][] cuts, int frameLength, int minimum)
    {
        bool sameForAll = cuts.All(c => c.SequenceEqual(cuts[0]));
        w.Write(sameForAll ? 1 : 0, 1);
        // One Resolution for the whole Segment_Alloc: the greatest common divisor of the coded lengths.
        int resolution = 0;
        foreach (int[] channel in sameForAll ? cuts[..1] : cuts)
        {
            int previous = 0;
            foreach (int cut in channel)
            {
                resolution = Gcd(resolution, cut - previous);
                previous = cut;
            }
        }
        bool written = false;
        foreach (int[] channel in sameForAll ? cuts[..1] : cuts)
        {
            int start = 0;
            foreach (int cut in channel)
            {
                w.Write(0, 1);
                if (!written)
                {
                    w.Write(resolution, 13);
                    written = true;
                }
                int range = (frameLength - start - minimum) / resolution;
                w.Write((cut - start) / resolution, Bits(range));
                start = cut;
            }
            w.Write(1, 1);
        }
    }

    private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);

    private static void WriteMaps(BitWriter w, int[][] map)
    {
        bool sameForAll = map.All(m => m.SequenceEqual(map[0]));
        w.Write(sameForAll ? 1 : 0, 1);
        int count = 0;
        foreach (int[] channel in sameForAll ? map[..1] : map)
        {
            foreach (int element in channel)
            {
                w.Write(element, Bits(count));
                if (element == count) count++;
            }
        }
    }

    private static void WriteFilter(BitWriter w, int[] h, int method)
    {
        w.Write(h.Length - 1, 7);
        if (method < 0 || Ccpc8[method].Length >= h.Length)
        {
            w.Write(0, 1);
            foreach (int coefficient in h) w.Write(coefficient & 0x1FF, 9);
            return;
        }
        int[] ccpc = Ccpc8[method];
        int[] residuals = new int[h.Length - ccpc.Length];
        for (int i = ccpc.Length; i < h.Length; i++)
        {
            int delta8 = 0;
            for (int t = 0; t < ccpc.Length; t++) delta8 += ccpc[t] * h[i - t - 1];
            residuals[i - ccpc.Length] = delta8 >= 0 ? h[i] + (delta8 + 4) / 8 : h[i] - (-delta8 + 3) / 8;
        }
        int m = BestRice(residuals, 6);
        w.Write(1, 1);
        w.Write(method, 2);
        for (int i = 0; i < ccpc.Length; i++) w.Write(h[i] & 0x1FF, 9);
        w.Write(m, 3);
        foreach (int residual in residuals) WriteRice(w, residual, m);
    }

    private static void WritePtable(BitWriter w, int[] table, int method)
    {
        w.Write(table.Length - 1, 6);
        if (table.Length == 1) return;
        if (method < 0 || Pcpc[method].Length >= table.Length)
        {
            w.Write(0, 1);
            foreach (int entry in table) w.Write(entry - 1, 7);
            return;
        }
        int[] pcpc = Pcpc[method];
        int[] residuals = new int[table.Length - pcpc.Length];
        for (int i = pcpc.Length; i < table.Length; i++)
        {
            int value = table[i];
            for (int t = 0; t < pcpc.Length; t++) value += pcpc[t] * table[i - t - 1];
            residuals[i - pcpc.Length] = value;
        }
        int m = BestRice(residuals, 4);
        w.Write(1, 1);
        w.Write(method, 2);
        for (int i = 0; i < pcpc.Length; i++) w.Write(table[i] - 1, 7);
        w.Write(m, 3);
        foreach (int residual in residuals) WriteRice(w, residual, m);
    }

    private static int BestRice(int[] values, int maximum)
    {
        int best = 0;
        long bestBits = long.MaxValue;
        for (int m = 0; m <= maximum; m++)
        {
            long bits = values.Sum(v => (long)(Math.Abs(v) >> m) + 1 + m + (v != 0 ? 1 : 0));
            if (bits < bestBits)
            {
                bestBits = bits;
                best = m;
            }
        }
        return best;
    }

    private static void WriteRice(BitWriter w, int value, int m)
    {
        int magnitude = Math.Abs(value);
        for (int i = 0; i < magnitude >> m; i++) w.Write(0, 1);
        w.Write(1, 1);
        w.Write(magnitude & ((1 << m) - 1), m);
        if (value != 0) w.Write(value < 0 ? 1 : 0, 1);
    }

    private sealed class BitWriter
    {
        private readonly List<int> bits = [];

        public void Write(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--) bits.Add(value >> i & 1);
        }

        public byte[] ToArray()
        {
            byte[] bytes = new byte[(bits.Count + 7) / 8];
            for (int i = 0; i < bits.Count; i++) bytes[i / 8] |= (byte)(bits[i] << (7 - i % 8));
            return bytes;
        }
    }

    // The encoder the decoder of 10.7.2.2 mirrors. `low` is the 12-bit window of the code that the decoder's C register faces; the bits before
    // it are final except for carries, which are added back into them. The first bit is the one the decoder drops: it must stay zero.
    private sealed class ArithmeticEncoder
    {
        private readonly List<int> written = [0];
        private int a = 4095;
        private int low;

        public void Encode(int e, int probability)
        {
            int k = a >> 8 | (a >> 7 & 1);
            int q = k * probability;
            if (e == 1)
            {
                low += a - q;
                a = q;
            }
            else
            {
                a -= q;
            }
            if (low >= 4096)
            {
                low -= 4096;
                int i = written.Count - 1;
                while (written[i] == 1) written[i--] = 0;
                written[i] = 1;
            }
            while (a < 2048)
            {
                a <<= 1;
                low <<= 1;
                written.Add(low >> 12 & 1);
                low &= 0xFFF;
            }
        }

        public List<int> Finish()
        {
            for (int i = 11; i >= 0; i--) written.Add(low >> i & 1);
            if (written[0] != 0) throw new InvalidOperationException("The arithmetic code carried into its first bit.");
            return written;
        }
    }
}
