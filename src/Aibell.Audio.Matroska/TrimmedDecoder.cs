namespace Aibell.Audio.Matroska;

/// <summary>Presents frames [start, start + length) of a decoder that seeks exactly: Matroska's CodecDelay and DiscardPadding on a stream decoder.</summary>
internal sealed class TrimmedDecoder : IAudioDecoder
{
    private readonly IAudioDecoder inner;
    private readonly long start;
    private long position;

    public TrimmedDecoder(IAudioDecoder inner, long start, long length)
    {
        this.inner = inner;
        this.start = start;
        TotalFrames = Math.Max(0, length);
        if (!Seek(0)) TotalFrames = 0;
    }

    public int SampleRate => inner.SampleRate;

    public int Channels => inner.Channels;

    public int ChannelMask => inner.ChannelMask;

    public long TotalFrames { get; }

    public int Read(Span<float> destination, int frames)
    {
        int got = inner.Read(destination, (int)Math.Min(frames, TotalFrames - position));
        position += got;
        return got;
    }

    public bool Seek(long frame)
    {
        if (frame < 0 || frame > TotalFrames || !inner.Seek(start + frame)) return false;
        position = frame;
        return true;
    }

    public void Dispose() => inner.Dispose();
}
