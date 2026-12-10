using System.Buffers.Binary;

namespace Aibell.Audio.Tta;

/// <summary>What became of one frame.</summary>
public enum TtaFrameResult
{
    /// <summary>Decoded, and its frame_crc32 matched.</summary>
    Ok,

    /// <summary>Decoded to the end, but its frame_crc32 did not match: the samples must not be used (clause 5.1).</summary>
    CrcMismatch,

    /// <summary>The bytes ended before the frame did.</summary>
    Truncated
}

/// <summary>
/// Decodes TTA1 frames (TTA1 specification clauses 6 to 8): the two-level adaptive Rice code, the 8-tap sign-LMS hybrid filter, the fixed
/// first-order predictor and the inverse inter-channel decorrelation. Every frame starts from the state of Table 8, so frames decode on their own.
/// </summary>
public sealed class TtaFrameDecoder
{
    private readonly int channels;
    private readonly int shift;
    private readonly int round;
    private readonly int[] seed;
    private readonly ChannelState[] states;
    private readonly int[] vector;

    /// <summary>A decoder for frames of <paramref name="channels"/> channels of <paramref name="bitsPerSample"/>-bit samples; a password-protected stream needs its <paramref name="password"/>.</summary>
    public TtaFrameDecoder(int channels, int bitsPerSample, string? password)
        : this(channels, bitsPerSample, password is null ? null : TtaChecksums.SeedWeights(password))
    {
    }

    internal TtaFrameDecoder(int channels, int bitsPerSample, int[]? seedWeights = null)
    {
        if (channels is < 1 or > 6 || bitsPerSample is < 16 or > 24) throw new NotSupportedException("The TTA format is out of the TTA1 limits.");
        this.channels = channels;
        // Table 8 / Table 14: S = 9 for 2-byte containers, 10 for 3-byte ones.
        shift = (bitsPerSample + 7) / 8 == 2 ? 9 : 10;
        round = 1 << (shift - 1);
        seed = seedWeights ?? new int[8];
        states = new ChannelState[channels];
        for (int c = 0; c < channels; c++) states[c] = new ChannelState();
        vector = new int[channels];
    }

    private sealed class ChannelState
    {
        public int Previous;
        public int Error;
        public readonly int[] Weights = new int[8];
        public readonly int[] Steps = new int[8];
        public readonly int[] History = new int[8];
        public int K0, K1;
        public uint Sum0, Sum1;
    }

    /// <summary>
    /// Decodes a frame of <paramref name="samples"/> sample vectors from <paramref name="data"/> (payload then frame_crc32) into
    /// <paramref name="output"/>, interleaved. <paramref name="consumed"/> is the frame's size in bytes, its CRC included.
    /// </summary>
    public TtaFrameResult Decode(ReadOnlySpan<byte> data, int samples, Span<int> output, out int consumed)
    {
        consumed = 0;
        foreach (ChannelState state in states) Reset(state);
        int position = 0;
        ulong cache = 0;
        int count = 0;
        uint crc = TtaChecksums.Crc32Start;
        int at = 0;
        for (int t = 0; t < samples; t++)
        {
            for (int c = 0; c < channels; c++)
            {
                ChannelState state = states[c];
                // Clause 8.2: the unary prefix (ones ended by a zero), LSB first.
                int q = 0;
                while (true)
                {
                    if (count == 0)
                    {
                        if (position >= data.Length) return TtaFrameResult.Truncated;
                        byte next = data[position++];
                        crc = TtaChecksums.Crc32Update(crc, next);
                        cache = next;
                        count = 8;
                    }
                    bool one = (cache & 1) != 0;
                    cache >>= 1;
                    count--;
                    if (!one) break;
                    q++;
                }
                int k = q == 0 ? state.K0 : state.K1;
                while (count < k)
                {
                    if (position >= data.Length) return TtaFrameResult.Truncated;
                    byte next = data[position++];
                    crc = TtaChecksums.Crc32Update(crc, next);
                    cache |= (ulong)next << count;
                    count += 8;
                }
                ulong remainder = k == 0 ? 0 : cache & ((1UL << k) - 1);
                cache >>= k;
                count -= k;
                ulong u;
                if (q == 0)
                {
                    u = remainder;
                }
                else
                {
                    ulong u1 = ((ulong)(q - 1) << state.K1) + remainder;
                    u = u1 + PowerOfTwo(state.K0);
                    state.Sum1 = unchecked((uint)(state.Sum1 + u1 - (state.Sum1 >> 4)));
                    state.K1 = Adapt(state.K1, state.Sum1);
                }
                state.Sum0 = unchecked((uint)(state.Sum0 + u - (state.Sum0 >> 4)));
                state.K0 = Adapt(state.K0, state.Sum0);

                // Clause 8.1: odd symbols are positive residuals, even ones zero or negative.
                int e = unchecked((int)((u & 1) != 0 ? (long)((u + 1) >> 1) : -(long)(u >> 1)));
                int z = Filter(state, e);
                // Clause 7.2: the fixed predictor, ASR(31 * prev, 5).
                int y = unchecked(z + ((31 * state.Previous) >> 5));
                state.Previous = y;
                vector[c] = y;
            }
            // Clause 6.2: undo the decorrelation from the last channel down.
            if (channels > 1)
            {
                vector[channels - 1] = unchecked(vector[channels - 1] + vector[channels - 2] / 2);
                for (int c = channels - 2; c >= 0; c--) vector[c] = unchecked(vector[c + 1] - vector[c]);
            }
            for (int c = 0; c < channels; c++) output[at++] = vector[c];
        }
        // Clause 8.4: the padding bits of the last octet are dropped; frame_crc32 follows.
        if (position + 4 > data.Length) return TtaFrameResult.Truncated;
        consumed = position + 4;
        return (crc ^ 0xFFFFFFFF) == BinaryPrimitives.ReadUInt32LittleEndian(data[position..]) ? TtaFrameResult.Ok : TtaFrameResult.CrcMismatch;
    }

    private void Reset(ChannelState state)
    {
        state.Previous = 0;
        state.Error = 0;
        seed.AsSpan().CopyTo(state.Weights);
        Array.Clear(state.Steps);
        Array.Clear(state.History);
        state.K0 = state.K1 = 10;
        state.Sum0 = state.Sum1 = 16384;
    }

    // Table 9, decoder side, with 32-bit wraparound throughout.
    private int Filter(ChannelState state, int residual)
    {
        unchecked
        {
            int[] qm = state.Weights, dx = state.Steps, dl = state.History;
            if (state.Error < 0)
            {
                for (int i = 0; i < 8; i++) qm[i] -= dx[i];
            }
            else if (state.Error > 0)
            {
                for (int i = 0; i < 8; i++) qm[i] += dx[i];
            }
            int sum = round;
            for (int i = 0; i < 8; i++) sum += dl[i] * qm[i];
            int prediction = sum >> shift;
            for (int i = 0; i < 4; i++)
            {
                dx[i] = dx[i + 1];
                dl[i] = dl[i + 1];
            }
            dx[4] = (dl[4] >> 30) | 1;
            dx[5] = ((dl[5] >> 30) | 2) & ~1;
            dx[6] = ((dl[6] >> 30) | 2) & ~1;
            dx[7] = ((dl[7] >> 30) | 4) & ~3;
            state.Error = residual;
            int z = residual + prediction;
            dl[4] = -dl[5];
            dl[5] = -dl[6];
            dl[6] = z - dl[7];
            dl[7] = z;
            dl[5] += dl[6];
            dl[4] += dl[5];
            return z;
        }
    }

    // Clause 8.3: P2 is clamped at 2^31, T16[k] = P2[k + 4]; at most one step per symbol.
    private static ulong PowerOfTwo(int i) => i >= 31 ? 0x80000000UL : 1UL << i;

    private static int Adapt(int k, uint sum)
    {
        if (k > 0 && sum < PowerOfTwo(k + 4)) return k - 1;
        if (sum > PowerOfTwo(k + 5)) return k + 1;
        return k;
    }
}
