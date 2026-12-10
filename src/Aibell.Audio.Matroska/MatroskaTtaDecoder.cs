using Aibell.Audio.Tta;

namespace Aibell.Audio.Matroska;

/// <summary>
/// A Matroska A_TTA1 track: each block is one TTA1 frame (payload and frame_crc32), with the format from the Audio element (rate, channels, bit
/// depth). Every frame but the last holds F_std samples (TTA1 specification clause 4.3); the last one's length comes from the segment Duration.
/// Frames decode on their own, so seeking is exact. A frame whose CRC fails plays as silence. Password-protected TTA is not supported here.
/// </summary>
internal sealed class MatroskaTtaDecoder : IAudioDecoder
{
    private readonly Stream stream;
    private readonly long[] offsets;
    private readonly int[] sizes;
    private readonly TtaFrameDecoder frames;
    private readonly int frameLength;
    private readonly long total;
    private readonly byte[] packet;
    private readonly int[] samples;
    private readonly float scale;
    private int next;
    private int frameSamples;
    private int consumed;

    public int SampleRate { get; }

    public int Channels { get; }

    public long TotalFrames => total;

    private MatroskaTtaDecoder(Stream stream, MatroskaTrack track, long[] offsets, int[] sizes)
    {
        this.stream = stream;
        this.offsets = offsets;
        this.sizes = sizes;
        SampleRate = (int)Math.Round(track.SampleRate);
        Channels = track.Channels;
        int bits = track.BitDepth;
        if (SampleRate <= 0 || SampleRate > 0xFFFFFF) throw new InvalidDataException("The Matroska TTA track has no valid sample rate.");
        if (Channels is < 1 or > 6 || bits is < 16 or > 24) throw new NotSupportedException("The Matroska TTA track is out of the TTA1 limits.");
        frames = new TtaFrameDecoder(Channels, bits, password: null);
        frameLength = TtaHeader.FrameLengthFor(SampleRate);
        long full = (long)(offsets.Length - 1) * frameLength;
        long fromDuration = track.DurationNanoseconds < 0 ? -1 : (long)Math.Round(track.DurationNanoseconds * (double)SampleRate / 1e9);
        // Without a usable Duration the last frame is taken as full; its data then runs out and the frame plays as silence.
        total = fromDuration > full && fromDuration <= full + frameLength ? fromDuration : full + frameLength;
        packet = new byte[sizes.Max()];
        samples = new int[frameLength * Channels];
        scale = 1f / (1 << (bits - 1));
    }

    public static MatroskaTtaDecoder Open(Stream stream, MatroskaTrack track, long[] offsets, int[] sizes)
    {
        if (track.Prefix.Length > 0) throw new NotSupportedException("Header-stripped Matroska TTA is not supported.");
        return new MatroskaTtaDecoder(stream, track, offsets, sizes);
    }

    private int FrameSamples(int index) => (int)Math.Min(frameLength, total - (long)index * frameLength);

    public int Read(Span<float> destination, int count)
    {
        int written = 0;
        while (written < count)
        {
            if (consumed == frameSamples)
            {
                if (next >= offsets.Length) break;
                DecodeFrame();
            }
            int take = Math.Min(count - written, frameSamples - consumed);
            ReadOnlySpan<int> source = samples.AsSpan(consumed * Channels, take * Channels);
            Span<float> target = destination.Slice(written * Channels, take * Channels);
            for (int i = 0; i < source.Length; i++) target[i] = source[i] * scale;
            consumed += take;
            written += take;
        }
        return written;
    }

    private void DecodeFrame()
    {
        int length = FrameSamples(next);
        Span<byte> data = packet.AsSpan(0, sizes[next]);
        stream.Seek(offsets[next], SeekOrigin.Begin);
        stream.ReadExactly(data);
        Span<int> output = samples.AsSpan(0, length * Channels);
        if (frames.Decode(data, length, output, out _) != TtaFrameResult.Ok) output.Clear();
        next++;
        frameSamples = length;
        consumed = 0;
    }

    public bool Seek(long frame)
    {
        if (frame < 0 || frame > total) return false;
        next = (int)Math.Min(frame / frameLength, offsets.Length);
        frameSamples = consumed = 0;
        int skip = (int)(frame - (long)next * frameLength);
        if (next < offsets.Length && skip > 0)
        {
            DecodeFrame();
            consumed = skip;
        }
        return true;
    }

    public void Dispose() => stream.Dispose();
}
