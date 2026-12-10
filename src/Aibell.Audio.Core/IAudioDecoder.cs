namespace Aibell.Audio;

/// <summary>
/// A decoder producing interleaved float samples in +/-1 at the stream's own sample rate and channel count. Channels are always in
/// the WAVE order (front left, front right, front centre, LFE, back left, back right, ...), whatever the container uses.
/// Implementations allocate nothing while decoding once they are open.
/// </summary>
public interface IAudioDecoder : IDisposable
{
    int SampleRate { get; }

    int Channels { get; }

    /// <summary>
    /// The speakers of the channels as a WAVE speaker mask (dwChannelMask: bit 0 front left, 1 front right, 2 front centre, 3 LFE, 4 back left, 5 back
    /// right, 6 front left of centre, 7 front right of centre, 8 back centre, 9 side left, 10 side right, and the top speakers after them), the channels
    /// in the order of their bits; or 0 for the canonical layout of the channel count (see <see cref="ChannelMixer"/>). It may change while decoding
    /// (an AAC program config element), never with the channel count.
    /// </summary>
    int ChannelMask => 0;

    /// <summary>Length in frames, or -1 when the stream does not say.</summary>
    long TotalFrames { get; }

    /// <summary>Decodes up to <paramref name="frames"/> frames into <paramref name="destination"/> (at least frames * Channels floats). Returns 0 at the end of the stream; throws <see cref="InvalidDataException"/> on damaged data.</summary>
    int Read(Span<float> destination, int frames);

    /// <summary>Moves to <paramref name="frame"/>; false when the source cannot seek there.</summary>
    bool Seek(long frame);
}
