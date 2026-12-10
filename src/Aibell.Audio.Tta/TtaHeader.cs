using System.Buffers.Binary;

namespace Aibell.Audio.Tta;

/// <summary>The 22-byte TTA1 stream header (TTA1 specification clause 4.2) and the frame partitioning it implies (clause 4.3).</summary>
public sealed class TtaHeader
{
    public const int Length = 22;

    /// <summary>1 for the simple profile, 2 for the password-protected one.</summary>
    public int Format { get; }

    public int Channels { get; }

    public int BitsPerSample { get; }

    public int SampleRate { get; }

    /// <summary>Samples per channel.</summary>
    public long TotalSamples { get; }

    /// <summary>F_std: samples per channel in every frame but the last.</summary>
    public int FrameLength { get; }

    /// <summary>M, the number of frames.</summary>
    public int FrameCount { get; }

    private TtaHeader(int format, int channels, int bits, int rate, long total)
    {
        Format = format;
        Channels = channels;
        BitsPerSample = bits;
        SampleRate = rate;
        TotalSamples = total;
        FrameLength = FrameLengthFor(rate);
        FrameCount = (int)((total + FrameLength - 1) / FrameLength);
    }

    /// <summary>F_std at <paramref name="sampleRate"/> Hz: floor(256 fs / 245), frames of about 1.045 s (clause 4.3).</summary>
    public static int FrameLengthFor(int sampleRate) => (int)(256L * sampleRate / 245);

    /// <summary>F_m, the samples per channel of frame <paramref name="frame"/>.</summary>
    public int FrameSamples(int frame) => frame < FrameCount - 1 ? FrameLength : (int)(TotalSamples - (long)(FrameCount - 1) * FrameLength);

    /// <summary>True when the bytes start a TTA1 header.</summary>
    public static bool Sniff(ReadOnlySpan<byte> head) => head.Length >= 4 && head[..4].SequenceEqual("TTA1"u8);

    /// <summary>Parses and checks a header. Throws <see cref="InvalidDataException"/> when it is damaged or out of the TTA1 limits.</summary>
    public static TtaHeader Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < Length || !Sniff(data)) throw new InvalidDataException("This is not a TTA1 stream.");
        if (TtaChecksums.Crc32(data[..18]) != BinaryPrimitives.ReadUInt32LittleEndian(data[18..])) throw new InvalidDataException("The TTA header is damaged (CRC mismatch).");
        int format = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
        uint rate = BinaryPrimitives.ReadUInt32LittleEndian(data[10..]);
        uint total = BinaryPrimitives.ReadUInt32LittleEndian(data[14..]);
        if (format is not (1 or 2)) throw new InvalidDataException($"TTA format {format} is not defined.");
        if (channels is < 1 or > 6) throw new InvalidDataException($"A TTA stream with {channels} channels is out of the format's limits.");
        if (bits is < 16 or > 24) throw new InvalidDataException($"A TTA stream with {bits}-bit samples is out of the format's limits.");
        if (rate == 0 || rate > 0xFFFFFF) throw new InvalidDataException($"A TTA sample rate of {rate} Hz is out of the format's limits.");
        if (total == 0) throw new InvalidDataException("The TTA stream holds no samples.");
        return new TtaHeader(format, channels, bits, (int)rate, total);
    }
}
