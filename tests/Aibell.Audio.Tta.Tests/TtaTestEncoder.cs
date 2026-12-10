using System.Buffers.Binary;

namespace Aibell.Audio.Tta.Tests;

/// <summary>
/// A TTA1 encoder written from the specification's encoder-side clauses (6.1 forward decorrelation, 7.2 the fixed predictor, 7.3 the hybrid filter's
/// residual, 8 the Rice code, 4 and 9 the header, seek table and frame CRCs), for tests only: it makes password-protected streams, which FFmpeg's
/// encoder cannot. Its output is checked against FFmpeg's decoder (a black box) in the tests.
/// </summary>
internal static class TtaTestEncoder
{
    /// <summary>A TTA1 file of <paramref name="samples"/> (interleaved, 16-bit range) at <paramref name="rate"/>, protected by <paramref name="password"/> when given.</summary>
    public static byte[] Encode(short[] samples, int channels, int rate, string? password = null) =>
        Encode(samples, channels, rate, password is null ? null : TtaChecksums.SeedWeights(password));

    /// <summary>A TTA1 file whose filters start from <paramref name="seed"/> (format 2), or from zero weights (format 1) when it is null.</summary>
    public static byte[] Encode(short[] samples, int channels, int rate, int[]? seed)
    {
        int total = samples.Length / channels;
        int frameLength = TtaHeader.FrameLengthFor(rate);
        int frames = (total + frameLength - 1) / frameLength;
        bool password = seed is not null;
        seed ??= new int[8];
        List<byte[]> encoded = [];
        for (int f = 0; f < frames; f++)
        {
            int count = Math.Min(frameLength, total - f * frameLength);
            encoded.Add(EncodeFrame(samples.AsSpan(f * frameLength * channels, count * channels), channels, seed));
        }

        using MemoryStream file = new();
        Span<byte> header = stackalloc byte[TtaHeader.Length];
        "TTA1"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)(password ? 2 : 1));
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)channels);
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], 16);
        BinaryPrimitives.WriteUInt32LittleEndian(header[10..], (uint)rate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[14..], (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(header[18..], TtaChecksums.Crc32(header[..18]));
        file.Write(header);
        byte[] table = new byte[4 * (frames + 1)];
        for (int f = 0; f < frames; f++) BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(4 * f), (uint)encoded[f].Length);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(4 * frames), TtaChecksums.Crc32(table.AsSpan(0, 4 * frames)));
        file.Write(table);
        foreach (byte[] frame in encoded) file.Write(frame);
        return file.ToArray();
    }

    private sealed class State
    {
        public int Previous, Error, K0 = 10, K1 = 10;
        public uint Sum0 = 16384, Sum1 = 16384;
        public int[] Weights = new int[8];
        public readonly int[] Steps = new int[8], History = new int[8];
    }

    private static byte[] EncodeFrame(ReadOnlySpan<short> pcm, int channels, int[] seed)
    {
        State[] states = new State[channels];
        for (int c = 0; c < channels; c++) states[c] = new State { Weights = (int[])seed.Clone() };
        List<byte> bytes = [];
        ulong cache = 0;
        int count = 0;
        void Put(ulong value, int bits)
        {
            for (int i = 0; i < bits; i++)
            {
                cache |= (value >> i & 1) << count;
                if (++count == 8)
                {
                    bytes.Add((byte)cache);
                    cache = 0;
                    count = 0;
                }
            }
        }
        int[] y = new int[channels];
        for (int t = 0; t < pcm.Length / channels; t++)
        {
            ReadOnlySpan<short> x = pcm.Slice(t * channels, channels);
            if (channels == 1) y[0] = x[0];
            else
            {
                for (int c = 0; c < channels - 1; c++) y[c] = x[c + 1] - x[c];
                y[channels - 1] = x[channels - 1] - y[channels - 2] / 2;
            }
            for (int c = 0; c < channels; c++)
            {
                State s = states[c];
                int z = unchecked(y[c] - ((31 * s.Previous) >> 5));
                s.Previous = y[c];
                int e = Residual(s, z);
                ulong u = e > 0 ? (ulong)(2L * e - 1) : (ulong)(-2L * e);
                ulong limit = PowerOfTwo(s.K0);
                if (u < limit)
                {
                    Put(0, 1);
                    Put(u, s.K0);
                }
                else
                {
                    ulong u1 = u - limit;
                    ulong q = (u1 >> s.K1) + 1;
                    for (ulong i = 0; i < q; i++) Put(1, 1);
                    Put(0, 1);
                    Put(u1, s.K1);
                    s.Sum1 = unchecked((uint)(s.Sum1 + u1 - (s.Sum1 >> 4)));
                    s.K1 = Adapt(s.K1, s.Sum1);
                }
                s.Sum0 = unchecked((uint)(s.Sum0 + u - (s.Sum0 >> 4)));
                s.K0 = Adapt(s.K0, s.Sum0);
            }
        }
        if (count > 0) bytes.Add((byte)cache);
        uint crc = TtaChecksums.Crc32([.. bytes]);
        byte[] frame = new byte[bytes.Count + 4];
        bytes.CopyTo(frame);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(bytes.Count), crc);
        return frame;
    }

    // Table 9 on the encoder side: the same prediction and updates as the decoder, the residual taken from the known Z.
    private static int Residual(State s, int z)
    {
        unchecked
        {
            int[] qm = s.Weights, dx = s.Steps, dl = s.History;
            if (s.Error < 0) for (int i = 0; i < 8; i++) qm[i] -= dx[i];
            else if (s.Error > 0) for (int i = 0; i < 8; i++) qm[i] += dx[i];
            int sum = 1 << 8;
            for (int i = 0; i < 8; i++) sum += dl[i] * qm[i];
            int prediction = sum >> 9;
            for (int i = 0; i < 4; i++)
            {
                dx[i] = dx[i + 1];
                dl[i] = dl[i + 1];
            }
            dx[4] = (dl[4] >> 30) | 1;
            dx[5] = ((dl[5] >> 30) | 2) & ~1;
            dx[6] = ((dl[6] >> 30) | 2) & ~1;
            dx[7] = ((dl[7] >> 30) | 4) & ~3;
            int e = z - prediction;
            s.Error = e;
            dl[4] = -dl[5];
            dl[5] = -dl[6];
            dl[6] = z - dl[7];
            dl[7] = z;
            dl[5] += dl[6];
            dl[4] += dl[5];
            return e;
        }
    }

    private static ulong PowerOfTwo(int i) => i >= 31 ? 0x80000000UL : 1UL << i;

    private static int Adapt(int k, uint sum)
    {
        if (k > 0 && sum < PowerOfTwo(k + 4)) return k - 1;
        if (sum > PowerOfTwo(k + 5)) return k + 1;
        return k;
    }
}
