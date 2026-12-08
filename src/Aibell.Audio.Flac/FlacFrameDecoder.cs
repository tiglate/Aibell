using System.Numerics;
using System.Runtime.CompilerServices;

namespace Aibell.Audio.Flac;

/// <summary>
/// Decodes single FLAC frames (RFC 9639 section 9) into per-channel sample buffers: the frame header with its CRC-8, every subframe type, partitioned Rice
/// residuals, wasted bits, stereo decorrelation (with the 33-bit side channel of 32-bit stereo) and the CRC-16. The native FLAC reader and the Ogg FLAC
/// reader both feed it; neither the buffers nor the decoding allocate once a block of the largest size has been seen.
/// </summary>
internal sealed class FlacFrameDecoder
{
    private readonly int channels;
    private readonly int streamBitsPerSample;
    private readonly int[] coefficients = new int[32];
    private int[][] channelData;
    // The 33-bit side channel of a 32-bit stereo frame, decoded apart so the 32-bit paths stay in int.
    private long[] wideSide = [];
    private bool wideFrame;
    private int blockCapacity;

    public FlacFrameDecoder(int channels, int bitsPerSample, int maxBlockSize)
    {
        this.channels = channels;
        streamBitsPerSample = bitsPerSample;
        BitsPerSample = bitsPerSample;
        blockCapacity = Math.Max(maxBlockSize, 4608);
        channelData = new int[channels][];
        for (int c = 0; c < channelData.Length; c++) channelData[c] = new int[blockCapacity];
    }

    /// <summary>The sample size of the last block decoded.</summary>
    public int BitsPerSample { get; private set; }

    /// <summary>The header of the last frame decoded.</summary>
    public FrameHeader Header { get; private set; }

    /// <summary>Reads the header of the frame at the start of <paramref name="data"/>, checking its CRC-8, and reports its block size.</summary>
    public bool TryPeekBlockSize(ReadOnlySpan<byte> data, out int blockSize)
    {
        blockSize = 0;
        try
        {
            FlacBitReader reader = new(data);
            ParseHeader(ref reader, data, out FrameHeader header);
            blockSize = header.BlockSize;
            return true;
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or FlacUnderflowException)
        {
            return false;
        }
    }

    /// <summary>Fills the sample buffers with a block of silence (in place of a damaged frame).</summary>
    public void Silence(int blockSize)
    {
        EnsureCapacity(blockSize);
        foreach (int[] channel in channelData) Array.Clear(channel, 0, blockSize);
    }

    public readonly record struct FrameHeader(int BlockSize, int Channels, int BitsPerSample, int Assignment, bool Variable, long Number);

    /// <summary>Decodes the frame at the start of <paramref name="data"/> into the sample buffers and returns its length in bytes. Throws <see cref="InvalidDataException"/>,
    /// <see cref="NotSupportedException"/> or <see cref="FlacUnderflowException"/> (the frame continues past <paramref name="data"/>).</summary>
    public int Decode(ReadOnlySpan<byte> data, out int blockSize)
    {
        FlacBitReader reader = new(data);
        ParseHeader(ref reader, data, out FrameHeader header);
        blockSize = header.BlockSize;
        EnsureCapacity(blockSize);
        wideFrame = false;
        for (int c = 0; c < header.Channels; c++)
        {
            int depth = header.BitsPerSample;
            if (header.Assignment switch { 8 => c == 1, 9 => c == 0, 10 => c == 1, _ => false }) depth++;
            if (depth > 32)
            {
                if (wideSide.Length < blockCapacity) wideSide = new long[blockCapacity];
                DecodeWideSubframe(ref reader, wideSide.AsSpan(0, blockSize), channelData[c].AsSpan(0, blockSize), depth);
                wideFrame = true;
            }
            else DecodeSubframe(ref reader, channelData[c], blockSize, depth);
        }
        reader.AlignToByte();
        int end = reader.BytePosition;
        uint stored = reader.ReadBits(16);
        if (Crc.Crc16(data[..end]) != stored) throw new InvalidDataException("A FLAC frame failed its CRC.");
        Decorrelate(header.Assignment, blockSize);
        BitsPerSample = header.BitsPerSample;
        Header = header;
        return reader.BytePosition;
    }

    public void ParseHeader(ref FlacBitReader reader, ReadOnlySpan<byte> data, out FrameHeader header)
    {
        if (reader.ReadBits(14) != 0x3FFE || reader.ReadBits(1) != 0) throw new InvalidDataException("This is not a FLAC frame header.");
        bool variable = reader.ReadBits(1) == 1;
        int blockCode = (int)reader.ReadBits(4);
        int rateCode = (int)reader.ReadBits(4);
        int channelCode = (int)reader.ReadBits(4);
        int depthCode = (int)reader.ReadBits(3);
        if (reader.ReadBits(1) != 0) throw new InvalidDataException("The FLAC frame header has a reserved bit set.");

        uint first = reader.ReadBits(8);
        long number;
        if (first < 0x80) number = first;
        else
        {
            int ones = BitOperations.LeadingZeroCount(~first << 24);
            if (ones is < 2 or > 7) throw new InvalidDataException("The FLAC frame number is invalid.");
            number = first & (0x7Fu >> ones);
            for (int i = 1; i < ones; i++)
            {
                uint next = reader.ReadBits(8);
                if ((next & 0xC0) != 0x80) throw new InvalidDataException("The FLAC frame number is invalid.");
                number = number << 6 | (next & 0x3F);
            }
        }

        int blockSize = blockCode switch
        {
            0 => throw new InvalidDataException("The FLAC block size is reserved."),
            1 => 192,
            >= 2 and <= 5 => 576 << (blockCode - 2),
            6 => (int)reader.ReadBits(8) + 1,
            7 => (int)reader.ReadBits(16) + 1,
            _ => 256 << (blockCode - 8)
        };
        if (rateCode == 12) reader.ReadBits(8);
        else if (rateCode is 13 or 14) reader.ReadBits(16);
        else if (rateCode == 15) throw new InvalidDataException("The FLAC sample rate code is invalid.");

        int channels, assignment = 0;
        if (channelCode <= 7) channels = channelCode + 1;
        else if (channelCode <= 10)
        {
            channels = 2;
            assignment = channelCode;
        }
        else throw new InvalidDataException("The FLAC channel assignment is reserved.");
        if (channels != this.channels) throw new InvalidDataException("The FLAC channel count changed.");

        int depth = depthCode switch
        {
            0 => streamBitsPerSample,
            1 => 8,
            2 => 12,
            4 => 16,
            5 => 20,
            6 => 24,
            7 => 32,
            _ => throw new InvalidDataException("The FLAC sample size is reserved.")
        };

        int headerEnd = reader.BytePosition;
        uint crc = reader.ReadBits(8);
        if (Crc.Crc8(data[..headerEnd]) != crc) throw new InvalidDataException("A FLAC frame header failed its CRC.");
        header = new FrameHeader(blockSize, channels, depth, assignment, variable, number);
    }

    private void EnsureCapacity(int blockSize)
    {
        if (blockSize <= blockCapacity) return;
        blockCapacity = blockSize;
        for (int c = 0; c < channelData.Length; c++) channelData[c] = new int[blockCapacity];
    }

    private void DecodeSubframe(ref FlacBitReader reader, int[] output, int blockSize, int depth)
    {
        if (reader.ReadBits(1) != 0) throw new InvalidDataException("The FLAC subframe header is invalid.");
        int type = (int)reader.ReadBits(6);
        int wasted = 0;
        if (reader.ReadBits(1) == 1) wasted = reader.ReadUnary() + 1;
        depth -= wasted;
        if (depth is < 1 or > 32) throw new InvalidDataException("The FLAC subframe has no usable bits.");
        Span<int> data = output.AsSpan(0, blockSize);

        if (type == 0) data.Fill(reader.ReadSigned(depth));
        else if (type == 1)
        {
            for (int i = 0; i < data.Length; i++) data[i] = reader.ReadSigned(depth);
        }
        else if (type is >= 8 and <= 12)
        {
            int order = type - 8;
            if (order > blockSize) throw new InvalidDataException("The FLAC predictor order exceeds the block size.");
            for (int i = 0; i < order; i++) data[i] = reader.ReadSigned(depth);
            DecodeResidual(ref reader, data, order);
            RestoreFixed(data, order);
        }
        else if (type >= 32)
        {
            int order = type - 31;
            if (order > blockSize) throw new InvalidDataException("The FLAC predictor order exceeds the block size.");
            for (int i = 0; i < order; i++) data[i] = reader.ReadSigned(depth);
            int precision = (int)reader.ReadBits(4) + 1;
            if (precision == 16) throw new InvalidDataException("The FLAC coefficient precision is invalid.");
            int shift = reader.ReadSigned(5);
            // The standard forbids a negative shift; old encoders produced it as a left shift, which is how it is read here.
            for (int i = 0; i < order; i++) coefficients[order - 1 - i] = reader.ReadSigned(precision);
            DecodeResidual(ref reader, data, order);
            RestoreLpc(data, order, shift);
        }
        else throw new InvalidDataException("The FLAC subframe type is reserved.");

        if (wasted > 0)
        {
            for (int i = 0; i < data.Length; i++) data[i] <<= wasted;
        }
    }

    // DecodeSubframe for a channel of 33 bits; residuals still fit 32 bits (RFC 9639 section 9.2.7), so they are read into `scratch` first.
    private void DecodeWideSubframe(ref FlacBitReader reader, Span<long> data, Span<int> scratch, int depth)
    {
        if (reader.ReadBits(1) != 0) throw new InvalidDataException("The FLAC subframe header is invalid.");
        int type = (int)reader.ReadBits(6);
        int wasted = 0;
        if (reader.ReadBits(1) == 1) wasted = reader.ReadUnary() + 1;
        depth -= wasted;
        if (depth < 1) throw new InvalidDataException("The FLAC subframe has no usable bits.");
        int blockSize = data.Length;

        if (type == 0) data.Fill(reader.ReadSigned64(depth));
        else if (type == 1)
        {
            for (int i = 0; i < blockSize; i++) data[i] = reader.ReadSigned64(depth);
        }
        else if (type is >= 8 and <= 12)
        {
            int order = type - 8;
            if (order > blockSize) throw new InvalidDataException("The FLAC predictor order exceeds the block size.");
            for (int i = 0; i < order; i++) data[i] = reader.ReadSigned64(depth);
            DecodeResidual(ref reader, scratch, order);
            for (int i = order; i < blockSize; i++)
            {
                long prediction = order switch
                {
                    0 => 0,
                    1 => data[i - 1],
                    2 => 2 * data[i - 1] - data[i - 2],
                    3 => 3 * (data[i - 1] - data[i - 2]) + data[i - 3],
                    _ => 4 * (data[i - 1] + data[i - 3]) - 6 * data[i - 2] - data[i - 4]
                };
                data[i] = prediction + scratch[i];
            }
        }
        else if (type >= 32)
        {
            int order = type - 31;
            if (order > blockSize) throw new InvalidDataException("The FLAC predictor order exceeds the block size.");
            for (int i = 0; i < order; i++) data[i] = reader.ReadSigned64(depth);
            int precision = (int)reader.ReadBits(4) + 1;
            if (precision == 16) throw new InvalidDataException("The FLAC coefficient precision is invalid.");
            int shift = reader.ReadSigned(5);
            for (int i = 0; i < order; i++) coefficients[order - 1 - i] = reader.ReadSigned(precision);
            DecodeResidual(ref reader, scratch, order);
            // 15-bit coefficients times 33-bit samples over 32 taps stay well inside 64 bits.
            for (int i = order; i < blockSize; i++)
            {
                long sum = 0;
                for (int j = 0; j < order; j++) sum += coefficients[j] * data[i - order + j];
                data[i] = (shift >= 0 ? sum >> shift : sum << -shift) + scratch[i];
            }
        }
        else throw new InvalidDataException("The FLAC subframe type is reserved.");

        if (wasted > 0)
        {
            for (int i = 0; i < blockSize; i++) data[i] <<= wasted;
        }
    }

    private static void DecodeResidual(ref FlacBitReader reader, Span<int> data, int predictorOrder)
    {
        uint method = reader.ReadBits(2);
        if (method > 1) throw new InvalidDataException("The FLAC residual coding method is reserved.");
        int parameterBits = method == 0 ? 4 : 5;
        int escape = (1 << parameterBits) - 1;
        int partitionOrder = (int)reader.ReadBits(4);
        int partitions = 1 << partitionOrder;
        int blockSize = data.Length;
        if ((blockSize & (partitions - 1)) != 0) throw new InvalidDataException("The FLAC block size does not divide into the partitions.");
        int partitionSize = blockSize >> partitionOrder;
        if (partitionSize < predictorOrder) throw new InvalidDataException("A FLAC residual partition is smaller than the predictor order.");
        int at = predictorOrder;
        for (int p = 0; p < partitions; p++)
        {
            int count = p == 0 ? partitionSize - predictorOrder : partitionSize;
            int parameter = (int)reader.ReadBits(parameterBits);
            Span<int> part = data.Slice(at, count);
            at += count;
            if (parameter == escape)
            {
                int width = (int)reader.ReadBits(5);
                if (width == 0) part.Clear();
                else
                {
                    for (int i = 0; i < part.Length; i++) part[i] = reader.ReadSigned(width);
                }
                continue;
            }
            for (int i = 0; i < part.Length; i++)
            {
                uint folded = ((uint)reader.ReadUnary() << parameter) | reader.ReadBits(parameter);
                part[i] = (int)(folded >> 1) ^ -(int)(folded & 1);
            }
        }
    }

    private static void RestoreFixed(Span<int> data, int order)
    {
        switch (order)
        {
            case 1:
                for (int i = 1; i < data.Length; i++) data[i] += data[i - 1];
                break;
            case 2:
                for (int i = 2; i < data.Length; i++) data[i] += 2 * data[i - 1] - data[i - 2];
                break;
            case 3:
                for (int i = 3; i < data.Length; i++) data[i] += 3 * (data[i - 1] - data[i - 2]) + data[i - 3];
                break;
            case 4:
                for (int i = 4; i < data.Length; i++) data[i] += 4 * (data[i - 1] + data[i - 3]) - 6 * data[i - 2] - data[i - 4];
                break;
        }
    }

    // The coefficients are stored in reverse (oldest sample first) so the dot product walks both arrays forward.
    private void RestoreLpc(Span<int> data, int order, int shift)
    {
        ref int d = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(data);
        ref int c = ref coefficients[0];
        if (shift >= 0)
        {
            for (int i = order; i < data.Length; i++)
            {
                long sum = 0;
                ref int window = ref Unsafe.Add(ref d, i - order);
                int j = 0;
                for (; j + 4 <= order; j += 4)
                {
                    sum += (long)Unsafe.Add(ref c, j) * Unsafe.Add(ref window, j) + (long)Unsafe.Add(ref c, j + 1) * Unsafe.Add(ref window, j + 1)
                        + (long)Unsafe.Add(ref c, j + 2) * Unsafe.Add(ref window, j + 2) + (long)Unsafe.Add(ref c, j + 3) * Unsafe.Add(ref window, j + 3);
                }
                for (; j < order; j++) sum += (long)Unsafe.Add(ref c, j) * Unsafe.Add(ref window, j);
                Unsafe.Add(ref d, i) += (int)(sum >> shift);
            }
            return;
        }
        for (int i = order; i < data.Length; i++)
        {
            long sum = 0;
            for (int j = 0; j < order; j++) sum += (long)coefficients[j] * data[i - order + j];
            data[i] += (int)(sum << -shift);
        }
    }

    private void Decorrelate(int assignment, int blockSize)
    {
        if (assignment == 0) return;
        Span<int> a = channelData[0].AsSpan(0, blockSize);
        Span<int> b = channelData[1].AsSpan(0, blockSize);
        if (wideFrame)
        {
            DecorrelateWide(assignment, a, b, wideSide.AsSpan(0, blockSize));
            return;
        }
        switch (assignment)
        {
            case 8: // left + side
                for (int i = 0; i < blockSize; i++) b[i] = a[i] - b[i];
                break;
            case 9: // side + right
                for (int i = 0; i < blockSize; i++) a[i] += b[i];
                break;
            default: // mid + side
                for (int i = 0; i < blockSize; i++)
                {
                    int side = b[i];
                    int mid = (a[i] << 1) | (side & 1);
                    a[i] = (mid + side) >> 1;
                    b[i] = (mid - side) >> 1;
                }
                break;
        }
    }

    // The same as Decorrelate with a 33-bit side channel; every result is a 32-bit sample again.
    private static void DecorrelateWide(int assignment, Span<int> a, Span<int> b, ReadOnlySpan<long> side)
    {
        switch (assignment)
        {
            case 8: // left + side
                for (int i = 0; i < a.Length; i++) b[i] = (int)(a[i] - side[i]);
                break;
            case 9: // side + right
                for (int i = 0; i < a.Length; i++) a[i] = (int)(side[i] + b[i]);
                break;
            default: // mid + side
                for (int i = 0; i < a.Length; i++)
                {
                    long mid = (long)a[i] << 1 | (side[i] & 1);
                    a[i] = (int)((mid + side[i]) >> 1);
                    b[i] = (int)((mid - side[i]) >> 1);
                }
                break;
        }
    }

    /// <summary>Writes <paramref name="count"/> frames of the decoded block, from frame <paramref name="start"/>, as interleaved floats.</summary>
    public void Interleave(Span<float> destination, int start, int count)
    {
        float scale = 1f / (1L << (BitsPerSample - 1));
        if (channels == 2)
        {
            ReadOnlySpan<int> left = channelData[0].AsSpan(start, count);
            ReadOnlySpan<int> right = channelData[1].AsSpan(start, count);
            for (int i = 0; i < count; i++)
            {
                destination[2 * i] = left[i] * scale;
                destination[2 * i + 1] = right[i] * scale;
            }
            return;
        }
        for (int c = 0; c < channels; c++)
        {
            ReadOnlySpan<int> source = channelData[c].AsSpan(start, count);
            for (int i = 0; i < count; i++) destination[i * channels + c] = source[i] * scale;
        }
    }
}
