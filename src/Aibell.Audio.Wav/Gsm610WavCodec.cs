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

    // Seeking starts this many blocks (2.56 s) early and drops their output, so the decoder's state (the long-term predictor's 120 past samples
    // above all) can catch up with the encoder's. Measured on FFmpeg encodes, by seeking to every block boundary: speech-like and noisy signals
    // are sample-exact after 8 blocks, loud limited music after 48 (busy_8k needs 40). One kind of signal never catches up: a steady periodic
    // tone, which the encoder carries almost wholly in the long-term predictor (gain near 1, tiny residual). From empty history it stays near
    // silence at any pre-roll; only decoding from the start of the stream plays it right after a seek.
    public override int PreRollBlocks => 64;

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
