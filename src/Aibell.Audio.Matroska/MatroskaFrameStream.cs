namespace Aibell.Audio.Matroska;

/// <summary>
/// A read-only, seekable view of a track's frames one after another, as the elementary stream they were cut from: <c>head</c> bytes first (a FLAC
/// stream's "fLaC" and metadata blocks), then every frame with the bytes header stripping removed put back in front. A decoder written for the
/// elementary stream (FLAC, MPEG audio) reads it unchanged. Disposing it disposes the file.
/// </summary>
internal sealed class MatroskaFrameStream : Stream
{
    private readonly Stream file;
    private readonly byte[] head;
    private readonly byte[] prefix;
    private readonly long[] offsets;
    private readonly int[] sizes;
    // Where each frame starts in this stream (one more entry: the length).
    private readonly long[] starts;
    private long position;

    public MatroskaFrameStream(Stream file, byte[] head, byte[] prefix, long[] offsets, int[] sizes)
    {
        this.file = file;
        this.head = head;
        this.prefix = prefix;
        this.offsets = offsets;
        this.sizes = sizes;
        starts = new long[offsets.Length + 1];
        starts[0] = head.Length;
        for (int i = 0; i < sizes.Length; i++) starts[i + 1] = starts[i] + prefix.Length + sizes[i];
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => starts[^1];

    public override long Position
    {
        get => position;
        set => position = Math.Clamp(value, 0, Length);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int done = 0;
        while (done < buffer.Length && position < Length)
        {
            Span<byte> target = buffer[done..];
            int got;
            if (position < head.Length)
            {
                got = Math.Min(target.Length, (int)(head.Length - position));
                head.AsSpan((int)position, got).CopyTo(target);
            }
            else
            {
                int frame = Array.BinarySearch(starts, position);
                if (frame < 0) frame = ~frame - 1;
                while (frame + 1 < starts.Length - 1 && starts[frame + 1] <= position) frame++;
                long within = position - starts[frame];
                if (within < prefix.Length)
                {
                    got = Math.Min(target.Length, (int)(prefix.Length - within));
                    prefix.AsSpan((int)within, got).CopyTo(target);
                }
                else
                {
                    long inFrame = within - prefix.Length;
                    got = (int)Math.Min(target.Length, sizes[frame] - inFrame);
                    long at = offsets[frame] + inFrame;
                    if (file.Position != at) file.Seek(at, SeekOrigin.Begin);
                    got = file.ReadAtLeast(target[..got], got, throwOnEndOfStream: false);
                    if (got == 0) break;
                }
            }
            position += got;
            done += got;
        }
        return done;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            _ => Length + offset
        };
        return position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) file.Dispose();
        base.Dispose(disposing);
    }
}
