using System.Buffers.Binary;

namespace Aibell.Audio.Matroska;

/// <summary>
/// The PCM codec IDs of Matroska: A_PCM/INT/LIT (little-endian integers; 8 bits are unsigned, as in WAVE), A_PCM/INT/BIG (big-endian, signed)
/// and A_PCM/FLOAT/IEEE (little-endian 32 or 64-bit floats). A frame is whole samples of every channel; integers become floats in [−1, 1).
/// </summary>
internal sealed class PcmPacketCodec : IPacketCodec
{
    private readonly int bytes;
    private readonly bool bigEndian;
    private readonly bool floating;

    public PcmPacketCodec(string codecId, int sampleRate, int channels, int bitDepth, int maxFrameBytes)
    {
        if (sampleRate <= 0 || channels is < 1 or > 32) throw new InvalidDataException("The Matroska PCM track has no valid format.");
        floating = codecId == "A_PCM/FLOAT/IEEE";
        bigEndian = codecId == "A_PCM/INT/BIG";
        if (floating ? bitDepth is not (32 or 64) : bitDepth is not (8 or 16 or 24 or 32)) throw new NotSupportedException($"{bitDepth}-bit Matroska PCM is not supported.");
        bytes = bitDepth / 8;
        SampleRate = sampleRate;
        Channels = channels;
        MaxPacketFrames = Math.Max(1, maxFrameBytes / (bytes * channels));
    }

    public int SampleRate { get; }

    public int Channels { get; }

    public int MaxPacketFrames { get; }

    public int PreRollPackets => 0;

    public int PreRollFrames => 0;

    /// <summary>The frames a packet of <paramref name="size"/> bytes holds.</summary>
    public int Frames(int size) => size / (bytes * Channels);

    public void Reset()
    {
    }

    public int Decode(ReadOnlySpan<byte> packet, Span<float> output)
    {
        int count = Frames(packet.Length) * Channels;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> s = packet.Slice(i * bytes, bytes);
            output[i] = (bytes, floating, bigEndian) switch
            {
                (4, true, _) => BinaryPrimitives.ReadSingleLittleEndian(s),
                (8, true, _) => (float)BinaryPrimitives.ReadDoubleLittleEndian(s),
                (1, _, _) => (s[0] - 128) / 128f,
                (2, _, false) => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
                (2, _, true) => BinaryPrimitives.ReadInt16BigEndian(s) / 32768f,
                (3, _, false) => (s[0] << 8 | s[1] << 16 | s[2] << 24) / 2147483648f,
                (3, _, true) => (s[2] << 8 | s[1] << 16 | s[0] << 24) / 2147483648f,
                (4, _, false) => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
                _ => BinaryPrimitives.ReadInt32BigEndian(s) / 2147483648f
            };
        }
        return count / Channels;
    }
}
