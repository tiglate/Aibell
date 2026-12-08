using System.Buffers.Binary;

namespace Aibell.Audio.Wav;

/// <summary>
/// Microsoft IMA ADPCM (WAVE format tag 0x0011), as Microsoft's multimedia format notes lay it out: per channel a 4-byte header (the first
/// sample, little-endian, then the step index and a reserved byte), then the codes in groups of four bytes per channel, eight samples per group,
/// low nibble first. The step decoding is <see cref="ImaAdpcm.DecodeExact"/>, the rounding of the reference decoder for this layout.
/// </summary>
internal sealed class ImaAdpcmWavCodec(int channels, int framesPerBlock) : BlockCodec(channels, framesPerBlock)
{
    /// <summary>The frames a full block of <paramref name="blockAlign"/> bytes holds by the layout (used when the format chunk does not say).</summary>
    public static int FramesFor(int blockAlign, int channels) => blockAlign < 4 * channels ? 0 : (blockAlign - 4 * channels) / (4 * channels) * 8 + 1;

    public override int FramesIn(int bytes) => Math.Min(FramesPerBlock, FramesFor(bytes, Channels));

    protected override int Decode(ReadOnlySpan<byte> block, Span<short> output)
    {
        int frames = FramesIn(block.Length);
        if (frames == 0) return 0;
        int channels = Channels;
        for (int c = 0; c < channels; c++)
        {
            ReadOnlySpan<byte> header = block.Slice(4 * c, 4);
            if (header[2] > 88) throw new InvalidDataException("An IMA ADPCM block has an invalid step index.");
            ImaAdpcm state = new(BinaryPrimitives.ReadInt16LittleEndian(header), header[2]);
            output[c] = (short)state.Predictor;
            int frame = 1;
            for (int group = 4 * channels + 4 * c; frame < frames; group += 4 * channels)
            {
                for (int i = 0; i < 8 && frame < frames; i++, frame++)
                {
                    int code = block[group + (i >> 1)] >> ((i & 1) * 4) & 0xF;
                    output[frame * channels + c] = state.DecodeExact(code);
                }
            }
        }
        return frames;
    }
}

/// <summary>
/// Microsoft ADPCM (WAVE format tag 0x0002), as Microsoft's multimedia format notes describe it: per block and channel a predictor index, an
/// initial delta and the two most recent samples (output oldest first), then one signed 4-bit code per sample, high nibble first, channels
/// interleaved code by code. Each code predicts from the two previous samples with a coefficient pair from the format chunk and adapts the delta.
/// </summary>
internal sealed class MsAdpcmCodec : BlockCodec
{
    private static readonly int[] Adaptation = [230, 230, 230, 230, 307, 409, 512, 614, 768, 614, 512, 409, 307, 230, 230, 230];

    private readonly short[] coefficients;

    /// <param name="coefficients">The coefficient pairs, first and second interleaved.</param>
    public MsAdpcmCodec(int channels, int framesPerBlock, short[] coefficients) : base(channels, framesPerBlock)
    {
        if (coefficients.Length < 2 || coefficients.Length % 2 != 0) throw new InvalidDataException("The Microsoft ADPCM format has no coefficients.");
        this.coefficients = coefficients;
    }

    /// <summary>The standard coefficient pairs, for a format chunk that leaves them out.</summary>
    public static short[] StandardCoefficients => [256, 0, 512, -256, 0, 0, 192, 64, 240, 0, 460, -208, 392, -232];

    /// <summary>The frames a full block of <paramref name="blockAlign"/> bytes holds by the layout (used when the format chunk does not say).</summary>
    public static int FramesFor(int blockAlign, int channels) => blockAlign < 7 * channels ? 0 : (blockAlign - 7 * channels) * 2 / channels + 2;

    public override int FramesIn(int bytes) => Math.Min(FramesPerBlock, FramesFor(bytes, Channels));

    protected override int Decode(ReadOnlySpan<byte> block, Span<short> output)
    {
        int frames = FramesIn(block.Length);
        if (frames == 0) return 0;
        int channels = Channels;
        Span<int> first = stackalloc int[channels];
        Span<int> second = stackalloc int[channels];
        Span<int> delta = stackalloc int[channels];
        Span<int> sample1 = stackalloc int[channels];
        Span<int> sample2 = stackalloc int[channels];
        for (int c = 0; c < channels; c++)
        {
            int predictor = block[c];
            if (2 * predictor + 1 >= coefficients.Length) throw new InvalidDataException("A Microsoft ADPCM block names a coefficient pair the format does not have.");
            first[c] = coefficients[2 * predictor];
            second[c] = coefficients[2 * predictor + 1];
            delta[c] = BinaryPrimitives.ReadInt16LittleEndian(block[(channels + 2 * c)..]);
            sample1[c] = BinaryPrimitives.ReadInt16LittleEndian(block[(3 * channels + 2 * c)..]);
            sample2[c] = BinaryPrimitives.ReadInt16LittleEndian(block[(5 * channels + 2 * c)..]);
            output[c] = (short)sample2[c];
            if (frames > 1) output[channels + c] = (short)sample1[c];
        }
        int at = 7 * channels;
        int total = (frames - 2) * channels;
        for (int n = 0; n < total; n++)
        {
            int c = n % channels;
            int code = (n & 1) == 0 ? block[at + (n >> 1)] >> 4 : block[at + (n >> 1)] & 0xF;
            int signed = code >= 8 ? code - 16 : code;
            int predicted = (sample1[c] * first[c] + sample2[c] * second[c]) >> 8;
            int value = Math.Clamp(predicted + signed * delta[c], short.MinValue, short.MaxValue);
            sample2[c] = sample1[c];
            sample1[c] = value;
            delta[c] = Math.Max(16, Adaptation[code] * delta[c] >> 8);
            output[2 * channels + n] = (short)value;
        }
        return frames;
    }
}
