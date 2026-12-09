using System.Buffers.Binary;
using System.Text;

namespace Aibell.Audio.Dsd.Tests;

/// <summary>Writes DSD signals and wraps them in DSF and DSDIFF files, from the two formats' specifications.</summary>
internal static class DsdTestFiles
{
    public const int Dsd64 = 2822400;

    /// <summary>
    /// A second-order sigma-delta modulator: per channel, one bit per sample of <paramref name="signal"/>(channel, time in seconds), packed most
    /// significant bit first (the earliest sample in bit 7). <paramref name="samples"/> is a multiple of 8.
    /// </summary>
    public static byte[][] Modulate(int rate, int channels, long samples, Func<int, double, double> signal)
    {
        byte[][] bits = new byte[channels][];
        for (int c = 0; c < channels; c++)
        {
            bits[c] = new byte[samples / 8];
            double v1 = 0, v2 = 0, y = -1;
            for (long n = 0; n < samples; n++)
            {
                double x = signal(c, (double)n / rate);
                v1 += x - y;
                v2 += v1 - y;
                y = v2 >= 0 ? 1 : -1;
                if (y > 0) bits[c][n >> 3] |= (byte)(0x80 >> (int)(n & 7));
            }
        }
        return bits;
    }

    public static byte[] Dsf(int rate, byte[][] bits, bool eightBit = false, int blockSize = 4096, uint channelType = 0)
    {
        int channels = bits.Length;
        long channelBytes = bits[0].Length;
        long blocks = (channelBytes + blockSize - 1) / blockSize;
        long dataSize = 12 + blocks * blockSize * channels;
        using MemoryStream output = new();
        using BinaryWriter w = new(output);
        w.Write("DSD "u8);
        w.Write(28L);
        w.Write(28 + 52 + dataSize);
        w.Write(0L);
        w.Write("fmt "u8);
        w.Write(52L);
        w.Write(1u);
        w.Write(0u);
        w.Write(channelType != 0 ? channelType : channels == 1 ? 1u : channels == 2 ? 2u : 0u);
        w.Write((uint)channels);
        w.Write((uint)rate);
        w.Write(eightBit ? 8u : 1u);
        w.Write(channelBytes * 8);
        w.Write((uint)blockSize);
        w.Write(0u);
        w.Write("data"u8);
        w.Write(dataSize);
        for (long b = 0; b < blocks; b++)
        {
            for (int c = 0; c < channels; c++)
            {
                for (int i = 0; i < blockSize; i++)
                {
                    long index = b * blockSize + i;
                    byte value = index < channelBytes ? bits[c][index] : (byte)0;
                    w.Write(eightBit ? value : ReverseBits(value));
                }
            }
        }
        return output.ToArray();
    }

    public static byte[] Dff(int rate, byte[][] bits, string[]? channelIds = null, string compression = "DSD ")
    {
        int channels = bits.Length;
        channelIds ??= channels == 2 ? ["SLFT", "SRGT"] : [.. Enumerable.Range(0, channels).Select(c => $"C{c:D3}")];
        List<byte> prop = [.. "SND "u8];
        prop.AddRange(Chunk("FS  ", BigEndian32((uint)rate)));
        List<byte> chnl = [(byte)(channels >> 8), (byte)channels];
        foreach (string id in channelIds) chnl.AddRange(Encoding.ASCII.GetBytes(id));
        prop.AddRange(Chunk("CHNL", [.. chnl]));
        prop.AddRange(Chunk("CMPR", [.. Encoding.ASCII.GetBytes(compression), 14, .. "not compressed"u8, 0]));
        byte[] sound = new byte[bits[0].Length * channels];
        for (int i = 0; i < bits[0].Length; i++)
        {
            for (int c = 0; c < channels; c++) sound[i * channels + c] = bits[c][i];
        }
        List<byte> body = [.. "DSD "u8];
        body.AddRange(Chunk("FVER", BigEndian32(0x01050000)));
        body.AddRange(Chunk("PROP", [.. prop]));
        body.AddRange(Chunk(compression == "DSD " ? "DSD " : "DST ", sound));
        return Chunk("FRM8", [.. body]);
    }

    private static byte[] Chunk(string id, byte[] data)
    {
        byte[] chunk = new byte[12 + data.Length + (data.Length & 1)];
        Encoding.ASCII.GetBytes(id).CopyTo(chunk, 0);
        BinaryPrimitives.WriteInt64BigEndian(chunk.AsSpan(4), data.Length);
        data.CopyTo(chunk, 12);
        return chunk;
    }

    private static byte[] BigEndian32(uint value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte ReverseBits(byte value)
    {
        int r = 0;
        for (int i = 0; i < 8; i++) r |= (value >> i & 1) << (7 - i);
        return (byte)r;
    }
}
