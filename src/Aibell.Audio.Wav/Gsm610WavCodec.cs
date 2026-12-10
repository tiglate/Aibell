namespace Aibell.Audio.Wav;

/// <summary>
/// WAVE_FORMAT_GSM610 (0x0031): Microsoft's packing of GSM 06.10 frames, two frames (320 samples) in a 65-byte block (see
/// <see cref="Gsm610Frames.UnpackMicrosoft"/>).
/// </summary>
internal sealed class Gsm610WavCodec() : BlockCodec(1, 2 * Gsm610Decoder.FrameSamples)
{
    public const int BlockBytes = Gsm610Frames.MicrosoftBytes;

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
        for (int frame = 0; frame < 2; frame++)
        {
            Gsm610Frames.UnpackMicrosoft(block, frame, parameters);
            decoder.Decode(parameters, output.Slice(frame * Gsm610Decoder.FrameSamples, Gsm610Decoder.FrameSamples));
        }
        return FramesPerBlock;
    }
}
