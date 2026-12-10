using System.Buffers.Binary;

namespace Aibell.Audio.Tta;

/// <summary>
/// Plays TTA1 (True Audio) files, simple or password-protected, from the TTA1 specification (first edition, 2026): an optional leading ID3v2 tag,
/// the 22-byte header, the seek table and the frames. Frames decode on their own, so seeking is exact and needs no pre-roll; with a damaged seek
/// table the file still plays from the start but cannot seek (clause 4.4). A current whose CRC fails plays as silence (clause 5.1). Output is
/// interleaved float in the WAVE channel order, which TTA keeps from its source.
/// </summary>
public sealed class TtaDecoder : IAudioDecoder
{
    // Frames longer than this (samples times channels) are refused rather than buffered: about 4 seconds of 6-channel audio at 192 kHz.
    private const int MaxFrameValues = 1 << 23;

    private readonly Stream stream;
    private readonly TtaHeader header;
    private readonly TtaFrameDecoder frames;
    private readonly long[]? positions;
    private readonly long firstFrame;
    private readonly int[] samples;
    private readonly float scale;
    private byte[] buffer;
    private int current;
    private int frameSamples;
    private int consumedSamples;
    private long nextFramePosition;

    public int SampleRate => header.SampleRate;

    public int Channels => header.Channels;

    public long TotalFrames => header.TotalSamples;

    /// <summary>The stream header.</summary>
    public TtaHeader Header => header;

    /// <summary>False when the seek table's CRC failed: the file plays from the start only.</summary>
    public bool CanSeek => positions is not null;

    /// <summary>Frames whose CRC failed and played as silence.</summary>
    public long DamagedFrames { get; private set; }

    private TtaDecoder(Stream stream, TtaHeader header, int[]? seed, long[]? positions, long firstFrame, int maxFrameBytes)
    {
        this.stream = stream;
        this.header = header;
        this.positions = positions;
        this.firstFrame = firstFrame;
        frames = new TtaFrameDecoder(header.Channels, header.BitsPerSample, seed);
        samples = new int[header.FrameLength * header.Channels];
        scale = 1f / (1 << (header.BitsPerSample - 1));
        buffer = new byte[maxFrameBytes];
        current = 0;
        frameSamples = 0;
        consumedSamples = 0;
        nextFramePosition = firstFrame;
    }

    /// <summary>True when the bytes (after any ID3v2 tag) start a TTA1 header.</summary>
    public static bool Sniff(ReadOnlySpan<byte> head) => TtaHeader.Sniff(head);

    /// <summary>
    /// Opens a TTA1 file (seekable, positioned at its start or at an ID3v2 tag before it). Throws <see cref="InvalidDataException"/> when the file
    /// is damaged.
    /// <para>
    /// A password-protected file needs its <paramref name="password"/>; without one this throws <see cref="AudioPasswordException"/>. The frame CRCs
    /// cover the coded bytes, so they cannot tell a wrong password. Instead the first frame is decoded: a wrong seed makes the filters diverge
    /// (clause 5.2) and the samples leave the stream's bit depth, and then this throws <see cref="AudioPasswordException"/> with
    /// <see cref="AudioPasswordException.WrongPassword"/> set. On test streams of a second or more no wrong password passed this check. A very short
    /// first frame (the spec's 64-sample vector) lets about one wrong password in five through, which then plays as noise.
    /// </para>
    /// <para>
    /// The key is first the spec's Table 7 normalization of the password. For a password with non-ASCII characters, the raw UTF-8 bytes are tried
    /// next: FFmpeg, tested as a black box, derives the key from them, so files it protects play too.
    /// </para>
    /// </summary>
    public static TtaDecoder Open(Stream stream, string? password = null)
    {
        long start = stream.Position;
        Span<byte> head = stackalloc byte[TtaHeader.Length];
        stream.ReadExactly(head[..10]);
        long headerStart = start;
        // Clause 4.1: skip a leading ID3v2 tag (its footer too when the flag says so).
        if (head[..3].SequenceEqual("ID3"u8))
        {
            long size = ((head[6] & 0x7F) << 21) | ((head[7] & 0x7F) << 14) | ((head[8] & 0x7F) << 7) | (head[9] & 0x7F);
            headerStart = start + 10 + size + ((head[5] & 0x10) != 0 ? 10 : 0);
            stream.Seek(headerStart, SeekOrigin.Begin);
            stream.ReadExactly(head);
        }
        else
        {
            stream.ReadExactly(head[10..]);
        }
        TtaHeader header = TtaHeader.Parse(head);
        if (header.Format == 2 && password is null) throw new AudioPasswordException(false);
        if ((long)header.FrameLength * header.Channels > MaxFrameValues) throw new NotSupportedException("The TTA frames are too long to play.");

        // Clause 4.4: the frame sizes, then their CRC; a bad table leaves the file playable from the start.
        int count = header.FrameCount;
        byte[] table = new byte[4L * (count + 1) <= int.MaxValue ? 4 * (count + 1) : throw new InvalidDataException("The TTA seek table is too large.")];
        stream.ReadExactly(table);
        long firstFrame = headerStart + TtaHeader.Length + table.Length;
        long[]? positions = null;
        int maxFrameBytes = 0;
        if (TtaChecksums.Crc32(table.AsSpan(0, 4 * count)) == BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(4 * count)))
        {
            positions = new long[count + 1];
            positions[0] = firstFrame;
            for (int m = 0; m < count; m++)
            {
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(4 * m));
                if (size < 4 || size > int.MaxValue / 2) throw new InvalidDataException("The TTA seek table holds an impossible frame size.");
                positions[m + 1] = positions[m] + size;
                maxFrameBytes = Math.Max(maxFrameBytes, (int)size);
            }
        }
        else
        {
            // Without frame sizes, a frame is read until its decoding ends; start with about the size of its PCM.
            maxFrameBytes = header.FrameLength * header.Channels * ((header.BitsPerSample + 7) / 8) + 1024;
        }
        if (header.Format != 2) return new TtaDecoder(stream, header, null, positions, firstFrame, maxFrameBytes);
        foreach (int[] seed in TtaChecksums.SeedCandidates(password!))
        {
            TtaDecoder decoder = new(stream, header, seed, positions, firstFrame, maxFrameBytes);
            if (decoder.FirstFrameFits()) return decoder;
        }
        throw new AudioPasswordException(true);
    }

    // Decodes the first frame and checks every sample is within the stream's bit depth, then goes back to the start.
    private bool FirstFrameFits()
    {
        if (header.FrameCount == 0 || !DecodeNextFrame()) return true;
        int limit = 1 << (header.BitsPerSample - 1);
        bool fits = true;
        foreach (int sample in samples.AsSpan(0, frameSamples * header.Channels))
        {
            if (sample < -limit || sample >= limit)
            {
                fits = false;
                break;
            }
        }
        current = 0;
        nextFramePosition = firstFrame;
        frameSamples = consumedSamples = 0;
        DamagedFrames = 0;
        return fits;
    }

    public int Read(Span<float> destination, int frames)
    {
        int channels = header.Channels;
        int written = 0;
        while (written < frames)
        {
            if (consumedSamples == frameSamples)
            {
                if (current >= header.FrameCount || !DecodeNextFrame()) break;
            }
            int take = Math.Min(frames - written, frameSamples - consumedSamples);
            ReadOnlySpan<int> source = samples.AsSpan(consumedSamples * channels, take * channels);
            Span<float> target = destination.Slice(written * channels, take * channels);
            for (int i = 0; i < source.Length; i++) target[i] = source[i] * scale;
            consumedSamples += take;
            written += take;
        }
        return written;
    }

    // Decodes frame `current` from nextFramePosition. False at the end of the data.
    private bool DecodeNextFrame()
    {
        int count = header.FrameSamples(current);
        Span<int> output = samples.AsSpan(0, count * header.Channels);
        stream.Seek(nextFramePosition, SeekOrigin.Begin);
        TtaFrameResult result;
        int consumed;
        if (positions is not null)
        {
            int size = (int)(positions[current + 1] - positions[current]);
            int filled = Fill(buffer.AsSpan(0, size));
            result = frames.Decode(buffer.AsSpan(0, filled), count, output, out consumed);
            // The table's size wins: the next frame starts there whatever this one held (clause 5.1).
            nextFramePosition = positions[current + 1];
            if (result == TtaFrameResult.Truncated && filled < size) throw new InvalidDataException("The TTA file ends inside a frame.");
        }
        else
        {
            int filled = Fill(buffer);
            while ((result = frames.Decode(buffer.AsSpan(0, filled), count, output, out consumed)) == TtaFrameResult.Truncated)
            {
                if (filled < buffer.Length) throw new InvalidDataException("The TTA file ends inside a frame.");
                Array.Resize(ref buffer, buffer.Length * 2);
                filled += Fill(buffer.AsSpan(filled));
            }
            nextFramePosition += consumed;
        }
        if (result != TtaFrameResult.Ok)
        {
            output.Clear();
            DamagedFrames++;
            // With no seek table there is no next frame to find: decoding ends here (clause 5.1).
            if (positions is null) current = header.FrameCount - 1;
        }
        current++;
        frameSamples = count;
        consumedSamples = 0;
        return true;
    }

    private int Fill(Span<byte> target)
    {
        int filled = 0;
        while (filled < target.Length)
        {
            int read = stream.Read(target[filled..]);
            if (read <= 0) break;
            filled += read;
        }
        return filled;
    }

    public bool Seek(long frame)
    {
        if (frame < 0 || frame > header.TotalSamples) return false;
        if (positions is null && frame != 0) return false;
        current = (int)Math.Min(frame / header.FrameLength, header.FrameCount);
        nextFramePosition = positions?[current] ?? firstFrame;
        frameSamples = consumedSamples = 0;
        if (current >= header.FrameCount) return true;
        int skip = (int)(frame - (long)current * header.FrameLength);
        if (skip > 0)
        {
            DecodeNextFrame();
            consumedSamples = skip;
        }
        return true;
    }

    public void Dispose() => stream.Dispose();
}
