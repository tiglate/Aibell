namespace Aibell.Audio.Wav;

/// <summary>
/// WAVE_FORMAT_GSM610 (0x0031): Microsoft's packing of GSM 06.10 frames, two frames (320 samples) in a 65-byte block. The 520 bits are read
/// least significant bit first from each byte, and each parameter of table 1.1 takes its bits least significant first, the first frame's 76
/// parameters then the second's. No written description of this packing was found: it was worked out by comparing this decoder's output with
/// FFmpeg's decode of FFmpeg-encoded files (black-box testing), which it matches sample for sample.
/// </summary>
internal sealed class Gsm610WavCodec() : BlockCodec(1, 2 * Gsm610Decoder.FrameSamples)
{
    public const int BlockBytes = 65;

    private readonly Gsm610Decoder decoder = new();
    private readonly short[] parameters = new short[Gsm610Decoder.Parameters];

    // The decoder's state settles within a few frames; seeking starts this many blocks early and drops their output.
    public override int PreRollBlocks => 4;

    public override int FramesIn(int bytes) => bytes >= BlockBytes ? FramesPerBlock : 0;

    protected override void OnReset() => decoder.Reset();

    protected override int Decode(ReadOnlySpan<byte> block, Span<short> output)
    {
        if (block.Length < BlockBytes) return 0;
        int bit = 0;
        for (int frame = 0; frame < 2; frame++)
        {
            ReadOnlySpan<byte> widths = Gsm610Decoder.ParameterBits;
            for (int p = 0; p < Gsm610Decoder.Parameters; p++)
            {
                int value = 0;
                for (int j = 0; j < widths[p]; j++, bit++) value |= (block[bit >> 3] >> (bit & 7) & 1) << j;
                parameters[p] = (short)value;
            }
            decoder.Decode(parameters, output.Slice(frame * Gsm610Decoder.FrameSamples, Gsm610Decoder.FrameSamples));
        }
        return FramesPerBlock;
    }
}
