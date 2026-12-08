using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Aibell.Audio.Flac;

/// <summary>
/// Native FLAC decoder written from RFC 9639: STREAMINFO and SEEKTABLE metadata, every subframe type (constant, verbatim, fixed, LPC), partitioned
/// Rice residuals, wasted bits, the three stereo decorrelation modes, CRC-8 and CRC-16 checks, and seeking by seek table or by bisecting the
/// frame headers. A damaged frame is replaced by silence and decoding resumes at the next valid frame header. The decoder keeps one fixed input
/// buffer and one set of sample buffers, so decoding allocates nothing. Samples of up to 32 bits are supported in every channel mode.
/// </summary>
public sealed class FlacDecoder : IAudioDecoder
{
    private const int MinimumBufferBytes = 64 * 1024;
    private const int MaximumFrameBytes = 16 * 1024 * 1024;
    private const int MaximumHeaderBytes = 24;

    private readonly Stream stream;
    private readonly FlacStreamInfo info;
    private readonly long[] seekSamples;
    private readonly long[] seekOffsets;
    private readonly long firstFrameOffset;
    private readonly bool canSeek;
    private byte[] buffer;
    private int bufferStart;
    private int bufferEnd;
    private long bufferOrigin;
    private bool endOfInput;
    private int lookahead;
    private readonly FlacFrameDecoder frameDecoder;
    private int frameLength;
    private int frameRead;
    private bool inFailure;
    private bool disposed;

    private FlacDecoder(Stream stream, FlacStreamInfo info, long[] seekSamples, long[] seekOffsets, long firstFrameOffset)
    {
        this.stream = stream;
        this.info = info;
        this.seekSamples = seekSamples;
        this.seekOffsets = seekOffsets;
        this.firstFrameOffset = firstFrameOffset;
        canSeek = firstFrameOffset >= 0 && StreamLength.TryGet(stream, out _);
        bufferOrigin = firstFrameOffset;
        lookahead = Math.Clamp(info.MaxFrameSize, 4096, MaximumFrameBytes);
        buffer = new byte[Math.Max(MinimumBufferBytes, lookahead * 2)];
        frameDecoder = new FlacFrameDecoder(info.Channels, info.BitsPerSample, info.MaxBlockSize);
    }

    public int SampleRate => info.SampleRate;

    public int Channels => info.Channels;

    public long TotalFrames => info.TotalSamples > 0 ? info.TotalSamples : -1;

    /// <summary>The MD5 signature of the unencoded audio stored in STREAMINFO (all zero when the encoder did not compute it).</summary>
    public ReadOnlySpan<byte> AudioMd5 => info.Md5;

    public int BitsPerSample => info.BitsPerSample;

    /// <summary>True when the bytes start a native FLAC stream.</summary>
    public static bool Sniff(ReadOnlySpan<byte> head) => head.Length >= 4 && head[..4].SequenceEqual("fLaC"u8);

    /// <summary>Reads the metadata blocks and leaves the stream at the first frame. Throws <see cref="InvalidDataException"/> or <see cref="NotSupportedException"/>.</summary>
    public static FlacDecoder Open(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> header = stackalloc byte[4];
        ReadExactly(stream, header);
        if (!Sniff(header)) throw new InvalidDataException("This is not a FLAC stream.");
        FlacStreamInfo? info = null;
        long[] seekSamples = [];
        long[] seekOffsets = [];
        bool last;
        do
        {
            ReadExactly(stream, header);
            last = (header[0] & 0x80) != 0;
            int type = header[0] & 0x7F;
            int length = header[1] << 16 | header[2] << 8 | header[3];
            if (info is null && type != 0) throw new InvalidDataException("The FLAC STREAMINFO block is missing.");
            switch (type)
            {
                case 0 when info is null:
                    {
                        if (length < FlacStreamInfo.Length) throw new InvalidDataException("The FLAC STREAMINFO block is too short.");
                        byte[] block = new byte[length];
                        ReadExactly(stream, block);
                        info = FlacStreamInfo.Parse(block);
                        break;
                    }
                case 3:
                    {
                        byte[] block = new byte[length];
                        ReadExactly(stream, block);
                        int points = length / 18;
                        List<long> samples = new(points);
                        List<long> offsets = new(points);
                        for (int i = 0; i < points; i++)
                        {
                            ulong sample = BinaryPrimitives.ReadUInt64BigEndian(block.AsSpan(i * 18));
                            if (sample == ulong.MaxValue) break;
                            samples.Add((long)sample);
                            offsets.Add((long)BinaryPrimitives.ReadUInt64BigEndian(block.AsSpan(i * 18 + 8)));
                        }
                        seekSamples = [.. samples];
                        seekOffsets = [.. offsets];
                        break;
                    }
                case 127:
                    throw new InvalidDataException("The FLAC metadata block type is invalid.");
                default:
                    Skip(stream, length);
                    break;
            }
        }
        while (!last);
        FlacStreamInfo parsed = info ?? throw new InvalidDataException("The FLAC STREAMINFO block is missing.");
        if (parsed.Channels > 8 || parsed.BitsPerSample > 32) throw new NotSupportedException("This FLAC stream's format is not supported.");
        long firstFrame = StreamLength.TryGet(stream, out _) ? stream.Position : -1;
        FlacDecoder decoder = new(stream, parsed, seekSamples, seekOffsets, firstFrame);
        decoder.Prime();
        return decoder;
    }

    public int Read(Span<float> destination, int frames)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int produced = 0;
        int channels = info.Channels;
        while (produced < frames)
        {
            if (frameRead >= frameLength && !DecodeNextFrame()) break;
            int count = Math.Min(frameLength - frameRead, frames - produced);
            frameDecoder.Interleave(destination.Slice(produced * channels, count * channels), frameRead, count);
            frameRead += count;
            produced += count;
        }
        return produced;
    }

    public bool Seek(long frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!canSeek || frame < 0) return false;
        long total = info.TotalSamples;
        if (total > 0 && frame >= total)
        {
            stream.Seek(0, SeekOrigin.End);
            bufferOrigin = stream.Position;
            bufferStart = bufferEnd = 0;
            endOfInput = true;
            frameLength = frameRead = 0;
            return true;
        }
        (long offset, long sample) = LocateStart(frame);
        Reposition(offset);
        frameLength = frameRead = 0;
        inFailure = false;
        long running = sample;
        while (true)
        {
            if (!DecodeNextFrame()) return true;
            if (running + frameLength > frame)
            {
                frameRead = (int)Math.Max(0, frame - running);
                return true;
            }
            running += frameLength;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stream.Dispose();
    }

    // Decodes the first frame now so that a file with valid metadata but no audio is refused up front.
    private void Prime()
    {
        if (!DecodeNextFrame()) throw new InvalidDataException("The FLAC stream has no audio frames.");
        frameRead = 0;
    }

    // ---- input buffering -----------------------------------------------------------------------------------------------------------------

    private void EnsureBuffered(int minimum)
    {
        int have = bufferEnd - bufferStart;
        if (have >= minimum || endOfInput) return;
        if (buffer.Length < minimum + MaximumHeaderBytes)
        {
            byte[] bigger = new byte[Math.Max(buffer.Length * 2, minimum + MaximumHeaderBytes)];
            Buffer.BlockCopy(buffer, bufferStart, bigger, 0, have);
            buffer = bigger;
            bufferOrigin += bufferStart;
            bufferStart = 0;
            bufferEnd = have;
        }
        else if (bufferStart > 0 && buffer.Length - bufferStart < minimum + MaximumHeaderBytes)
        {
            Buffer.BlockCopy(buffer, bufferStart, buffer, 0, have);
            bufferOrigin += bufferStart;
            bufferStart = 0;
            bufferEnd = have;
        }
        while (bufferEnd - bufferStart < minimum)
        {
            int read = stream.Read(buffer, bufferEnd, buffer.Length - bufferEnd);
            if (read <= 0)
            {
                endOfInput = true;
                break;
            }
            bufferEnd += read;
        }
    }

    private void Reposition(long absoluteOffset)
    {
        stream.Seek(absoluteOffset, SeekOrigin.Begin);
        bufferOrigin = absoluteOffset;
        bufferStart = bufferEnd = 0;
        endOfInput = false;
    }

    // ---- frame decoding ------------------------------------------------------------------------------------------------------------------

    /// <summary>Decodes the next good frame into the sample buffers. False at the end of the stream.</summary>
    private bool DecodeNextFrame()
    {
        frameLength = frameRead = 0;
        while (true)
        {
            EnsureBuffered(lookahead);
            int available = bufferEnd - bufferStart;
            if (available < 6) return false;
            ReadOnlySpan<byte> window = buffer.AsSpan(bufferStart, available);
            if (window[0] != 0xFF || (window[1] & 0xFE) != 0xF8)
            {
                int next = FindSync(window[1..]);
                if (next < 0)
                {
                    bufferStart = bufferEnd - 1;
                    if (endOfInput) return false;
                    continue;
                }
                bufferStart += next + 1;
                continue;
            }
            try
            {
                int consumed = frameDecoder.Decode(window, out int blockSize);
                bufferStart += consumed;
                frameLength = blockSize;
                inFailure = false;
                return true;
            }
            catch (FlacUnderflowException)
            {
                if (!endOfInput)
                {
                    if (lookahead >= MaximumFrameBytes) throw new InvalidDataException("A FLAC frame is too large.");
                    lookahead = Math.Min(lookahead * 2, MaximumFrameBytes);
                    continue;
                }
                // The file ends inside a frame.
                bufferStart = bufferEnd;
                return false;
            }
            catch (InvalidDataException)
            {
                // Damaged frame: the first failure of a run is replaced by silence of the frame's length, then the search for the next frame header goes on.
                if (!inFailure && frameDecoder.TryPeekBlockSize(window, out int silent))
                {
                    inFailure = true;
                    bufferStart++;
                    PrepareSilence(silent);
                    return true;
                }
                inFailure = true;
                bufferStart++;
            }
        }
    }

    private static int FindSync(ReadOnlySpan<byte> data)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int at = data[offset..].IndexOf((byte)0xFF);
            if (at < 0) return -1;
            offset += at;
            if (offset + 1 >= data.Length) return -1;
            if ((data[offset + 1] & 0xFE) == 0xF8) return offset;
            offset++;
        }
        return -1;
    }

    private void PrepareSilence(int blockSize)
    {
        frameDecoder.Silence(blockSize);
        frameLength = blockSize;
        frameRead = 0;
    }


    // ---- seeking -------------------------------------------------------------------------------------------------------------------------

    // Finds a stream offset at or before the frame holding `target`, with the sample number that frame starts at.
    private (long Offset, long Sample) LocateStart(long target)
    {
        long loOffset = firstFrameOffset;
        long loSample = 0;
        for (int i = 0; i < seekSamples.Length; i++)
        {
            if (seekSamples[i] > target) break;
            loOffset = firstFrameOffset + seekOffsets[i];
            loSample = seekSamples[i];
        }
        if (seekSamples.Length > 0 || info.TotalSamples <= 0) return (loOffset, loSample);

        long hiOffset = stream.Length;
        long hiSample = info.TotalSamples;
        for (int round = 0; round < 24 && hiOffset - loOffset > 128 * 1024 && hiSample > loSample; round++)
        {
            double fraction = (double)(target - loSample) / (hiSample - loSample);
            long guess = loOffset + (long)(fraction * (hiOffset - loOffset)) - 32 * 1024;
            guess = Math.Clamp(guess, loOffset + 1, hiOffset - 1);
            if (!ScanForHeader(guess, out long headerOffset, out long sample, out int blockSize) || headerOffset >= hiOffset)
            {
                hiOffset = guess;
                continue;
            }
            if (sample > target)
            {
                hiOffset = Math.Min(headerOffset, guess + 1);
                hiSample = sample;
            }
            else if (sample + blockSize <= target)
            {
                loOffset = headerOffset;
                loSample = sample;
            }
            else return (headerOffset, sample);
        }
        return (loOffset, loSample);
    }

    // Looks for a frame header with a valid CRC-8 at or after `offset`; reports where it is and the sample it starts at.
    private bool ScanForHeader(long offset, out long headerOffset, out long sample, out int blockSize)
    {
        headerOffset = sample = 0;
        blockSize = 0;
        Reposition(offset);
        while (true)
        {
            EnsureBuffered(MaximumHeaderBytes);
            int available = bufferEnd - bufferStart;
            if (available < 6) return false;
            ReadOnlySpan<byte> window = buffer.AsSpan(bufferStart, available);
            int at = window[0] == 0xFF && (window[1] & 0xFE) == 0xF8 ? 0 : FindSync(window[1..]) + 1;
            if (at <= 0 && !(window[0] == 0xFF && (window[1] & 0xFE) == 0xF8))
            {
                bufferStart = bufferEnd - 1;
                if (endOfInput) return false;
                continue;
            }
            bufferStart += at;
            window = buffer.AsSpan(bufferStart, bufferEnd - bufferStart);
            try
            {
                FlacBitReader reader = new(window);
                frameDecoder.ParseHeader(ref reader, window, out FlacFrameDecoder.FrameHeader header);
                headerOffset = bufferOrigin + bufferStart;
                blockSize = header.BlockSize;
                sample = header.Variable ? header.Number : header.Number * (info.MinBlockSize == info.MaxBlockSize && info.MinBlockSize > 0 ? info.MinBlockSize : header.BlockSize);
                return true;
            }
            catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or FlacUnderflowException)
            {
                bufferStart++;
            }
        }
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------------------

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read <= 0) throw new InvalidDataException("The FLAC stream ends inside its metadata.");
            total += read;
        }
    }

    private static void Skip(Stream stream, long count)
    {
        if (count <= 0) return;
        if (StreamLength.TryGet(stream, out _))
        {
            stream.Seek(count, SeekOrigin.Current);
            return;
        }
        Span<byte> trash = stackalloc byte[512];
        while (count > 0)
        {
            int read = stream.Read(trash[..(int)Math.Min(count, trash.Length)]);
            if (read <= 0) throw new InvalidDataException("The FLAC stream ends inside its metadata.");
            count -= read;
        }
    }
}
