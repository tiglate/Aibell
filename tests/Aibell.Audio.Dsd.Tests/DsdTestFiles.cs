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

    public static byte[] Dff(int rate, byte[][] bits, string[]? channelIds = null)
    {
        int channels = bits.Length;
        byte[] sound = new byte[bits[0].Length * channels];
        for (int i = 0; i < bits[0].Length; i++)
        {
            for (int c = 0; c < channels; c++) sound[i * channels + c] = bits[c][i];
        }
        return Form(rate, channels, channelIds, "DSD ", Chunk("DSD ", sound), []);
    }

    /// <summary>
    /// A DST-compressed DSDIFF file (DSDIFF 1.5, 3.4): the "DST " sound chunk holds "FRTE" (frame count, 75 frames per second) and a "DSTF"
    /// chunk per frame, each followed by a "DSTC" CRC of the plain frame when <paramref name="plainFrames"/> is given; "DSTI" indexes the frames.
    /// </summary>
    public static byte[] DstDff(int rate, int channels, IReadOnlyList<byte[]> frames, string[]? channelIds = null, IReadOnlyList<byte[][]>? plainFrames = null,
        bool index = true)
    {
        List<byte> sound = [];
        sound.AddRange(Chunk("FRTE", [.. BigEndian32((uint)frames.Count), 0, 75]));
        List<(int Offset, int Length)> positions = [];
        for (int f = 0; f < frames.Count; f++)
        {
            positions.Add((sound.Count + 12, frames[f].Length));
            sound.AddRange(Chunk("DSTF", frames[f]));
            if (plainFrames is not null) sound.AddRange(Chunk("DSTC", BigEndian32(Crc(plainFrames[f]))));
        }
        byte[] dst = Chunk("DST ", [.. sound]);
        // The index holds file offsets: the "DST " chunk follows FRM8's header (12 + 4 bytes), FVER (16) and PROP, then its own 12-byte header.
        int propLength = Form(rate, channels, channelIds, "DST ", [], []).Length - 16 - 16;
        long baseOffset = 16 + 16 + propLength + 12;
        List<byte> indexData = [];
        foreach ((int offset, int length) in positions)
        {
            byte[] entry = new byte[12];
            BinaryPrimitives.WriteInt64BigEndian(entry, baseOffset + offset);
            BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(8), (uint)length);
            indexData.AddRange(entry);
        }
        return Form(rate, channels, channelIds, "DST ", dst, index ? Chunk("DSTI", [.. indexData]) : []);
    }

    private static byte[] Form(int rate, int channels, string[]? channelIds, string compression, byte[] sound, byte[] after)
    {
        channelIds ??= channels == 2 ? ["SLFT", "SRGT"] : [.. Enumerable.Range(0, channels).Select(c => $"C{c:D3}")];
        List<byte> prop = [.. "SND "u8];
        prop.AddRange(Chunk("FS  ", BigEndian32((uint)rate)));
        List<byte> chnl = [(byte)(channels >> 8), (byte)channels];
        foreach (string id in channelIds) chnl.AddRange(Encoding.ASCII.GetBytes(id));
        prop.AddRange(Chunk("CHNL", [.. chnl]));
        byte[] name = compression == "DSD " ? "not compressed"u8.ToArray() : "DST Encoded"u8.ToArray();
        prop.AddRange(Chunk("CMPR", [.. Encoding.ASCII.GetBytes(compression), (byte)name.Length, .. name]));
        List<byte> body = [.. "DSD "u8];
        body.AddRange(Chunk("FVER", BigEndian32(0x01050000)));
        body.AddRange(Chunk("PROP", [.. prop]));
        body.AddRange(sound);
        body.AddRange(after);
        return Chunk("FRM8", [.. body]);
    }

    // DSDIFF 1.5, 3.4.3: G(x) = x^32 + x^31 + x^4 + 1 over the interleaved plain frame, most significant bit first, no preset or final xor.
    private static uint Crc(byte[][] plain)
    {
        uint crc = 0;
        for (int b = 0; b < plain[0].Length; b++)
        {
            foreach (byte[] channel in plain)
            {
                crc ^= (uint)channel[b] << 24;
                for (int i = 0; i < 8; i++) crc = (crc & 0x8000_0000) != 0 ? crc << 1 ^ 0x8000_0011 : crc << 1;
            }
        }
        return crc;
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
