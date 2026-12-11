namespace Aibell.Audio.Wav;

/// <summary>
/// WAVE_FORMAT_GSM610 (0x0031): Microsoft's packing of GSM 06.10 frames, two frames (320 samples) in a 65-byte block (see
/// <see cref="Gsm610Frames.UnpackMicrosoft"/>).
/// </summary>
internal sealed class Gsm610WavCodec : BlockCodec, IDisposable
{
    public const int BlockBytes = Gsm610Frames.MicrosoftBytes;

    private readonly Gsm610Decoder decoder = new();
    private readonly short[] parameters = new short[Gsm610Decoder.Parameters];
    private readonly Gsm610SeekPoints points;

    public Gsm610WavCodec()
        : base(1, 2 * Gsm610Decoder.FrameSamples)
    {
        points = new Gsm610SeekPoints(decoder, 2);
    }

    // Seeks restore a state saved while decoding and decode on from it (Gsm610SeekPoints), which is exact. A target more than three minutes past
    // every saved state starts this many blocks (2.56 s) early instead and drops their output, so the decoder's state (the long-term predictor's
    // 120 past samples above all) can catch up with the encoder's. Measured on FFmpeg encodes, by seeking to every block boundary: speech-like and
    // noisy signals are sample-exact after 8 blocks, loud limited music after 48 (busy_8k needs 40). One kind of signal never catches up: a steady
    // periodic tone, which the encoder carries almost wholly in the long-term predictor (gain near 1, tiny residual). From empty history it stays
    // off at any pre-roll (a pure 440 Hz tone, sine_8k.gsm, about 30 dB).
    public override int PreRollBlocks => 64;

    protected override long StartBlock(long targetBlock) => points.Resume(targetBlock) is long from and >= 0 ? from : targetBlock - PreRollBlocks;

    protected override void BeforeBlock(long block) => points.Before(block);

    /// <summary>The background scan of the seek points (tests), once started.</summary>
    public Task? Scan => points.Scan;

    /// <summary>Lets <see cref="Gsm610SeekPoints"/> scan the blocks of the data at <paramref name="dataStart"/>.</summary>
    public void ScanLater(Stream stream, long dataStart, long dataLength) =>
        points.ScanLater(stream, dataStart, dataLength, BlockBytes, static (decoder, unit, parameters, pcm) =>
        {
            for (int frame = 0; frame < 2; frame++)
            {
                Gsm610Frames.UnpackMicrosoft(unit, frame, parameters);
                decoder.Decode(parameters, pcm[..Gsm610Decoder.FrameSamples]);
            }
            return true;
        });

    public void Dispose() => points.Dispose();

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
