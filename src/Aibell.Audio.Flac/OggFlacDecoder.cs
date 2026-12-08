using System.Buffers.Binary;
using Aibell.Audio.Ogg;

namespace Aibell.Audio.Flac;

/// <summary>
/// FLAC carried in Ogg (the Xiph "FLAC to Ogg" mapping, version 1.0, over RFC 3533): the 51-byte opening packet holding STREAMINFO, one packet per further
/// metadata block, then one FLAC frame per packet, decoded by the same frame decoder as native FLAC. Chained links of the same format play on; seeking
/// bisects the pages by granule position and finishes on the sample numbers in the frame headers. A damaged frame is replaced by silence of its length
/// when its header survives, and dropped otherwise. Decoding allocates nothing once the stream is open.
/// </summary>
public sealed class OggFlacDecoder : IAudioDecoder
{
    /// <summary>The length of the opening packet: 0x7F, "FLAC", the mapping version, the header count, "fLaC", and the STREAMINFO block with its header.</summary>
    private const int HeadLength = 13 + 4 + FlacStreamInfo.Length;

    private readonly Stream stream;
    private readonly OggPacketReader packets;
    private readonly FlacStreamInfo info;
    private readonly FlacFrameDecoder frameDecoder;
    private readonly long audioStart;
    private readonly long streamEnd;
    private int frameLength;
    private int frameRead;
    private long seekTarget = -1;
    private bool inFailure;
    private bool ended;
    private bool disposed;

    private OggFlacDecoder(Stream stream, OggPacketReader packets, FlacStreamInfo info, long audioStart, long totalFrames)
    {
        this.stream = stream;
        this.packets = packets;
        this.info = info;
        this.audioStart = audioStart;
        TotalFrames = totalFrames;
        streamEnd = packets.CanSeek ? packets.Pages.Length : -1;
        frameDecoder = new FlacFrameDecoder(info.Channels, info.BitsPerSample, info.MaxBlockSize);
    }

    public int SampleRate => info.SampleRate;

    public int Channels => info.Channels;

    public long TotalFrames { get; }

    public int BitsPerSample => info.BitsPerSample;

    /// <summary>True when the bytes start an Ogg stream carrying FLAC.</summary>
    public static bool Sniff(ReadOnlySpan<byte> head)
    {
        if (head.Length < 28 || !head[..4].SequenceEqual("OggS"u8)) return false;
        int start = 27 + head[26];
        return start < head.Length && IsHead(head[start..]);
    }

    /// <summary>True when <paramref name="packet"/> is the opening packet of an Ogg FLAC stream (of any mapping version).</summary>
    public static bool IsHead(ReadOnlySpan<byte> packet) =>
        packet.Length >= 13 && packet[0] == 0x7F && packet.Slice(1, 4).SequenceEqual("FLAC"u8) && packet.Slice(9, 4).SequenceEqual("fLaC"u8);

    /// <summary>Reads the header packets and decodes the first frame. Throws <see cref="InvalidDataException"/> or <see cref="NotSupportedException"/>.</summary>
    public static OggFlacDecoder Open(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        OggPacketReader packets = new(stream, IsHead);
        if (!packets.ReadPacket(out OggPacket first) || !IsHead(first.Data)) throw new InvalidDataException("This is not an Ogg FLAC stream.");
        FlacStreamInfo info = ReadHeaders(packets, first.Data);
        if (info.Channels > 8 || info.BitsPerSample > 32) throw new NotSupportedException("This FLAC stream's format is not supported.");
        long audioStart = packets.CanSeek ? packets.Pages.Position : -1;
        long total = info.TotalSamples > 0 ? info.TotalSamples : -1;
        if (total < 0 && packets.CanSeek)
        {
            if (OggSeeker.FindLastPage(packets.Pages, packets.SerialNumber, audioStart, packets.Pages.Length, out OggPageHeader last, out bool foreignAfter) && !foreignAfter && last.Granule > 0)
                total = last.Granule;
            packets.SeekToPage(audioStart);
        }
        OggFlacDecoder decoder = new(stream, packets, info, audioStart, total);
        if (!decoder.DecodeNext()) throw new InvalidDataException("The Ogg FLAC stream has no audio frames.");
        return decoder;
    }

    public int Read(Span<float> destination, int frames)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int channels = info.Channels;
        int produced = 0;
        while (produced < frames)
        {
            if (frameRead >= frameLength && !DecodeNext()) break;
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
        if (!packets.CanSeek || frame < 0 || audioStart < 0) return false;
        frameLength = frameRead = 0;
        inFailure = false;
        ended = false;
        if (TotalFrames >= 0 && frame >= TotalFrames)
        {
            ended = true;
            return true;
        }
        // The page found ends at or before the target, so the frame holding it starts on that page or after it.
        long offset = audioStart;
        if (frame > 0 && OggSeeker.FindLastPageAtOrBefore(packets.Pages, packets.SerialNumber, audioStart, streamEnd, frame, out long found, out _)) offset = found;
        packets.SeekToPage(offset);
        seekTarget = frame;
        DecodeNext();
        return true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stream.Dispose();
    }

    // Parses the opening packet and reads the metadata packets after it, leaving the reader at the first audio packet.
    private static FlacStreamInfo ReadHeaders(OggPacketReader packets, ReadOnlySpan<byte> head)
    {
        if (head[5] != 1) throw new NotSupportedException($"Ogg FLAC mapping version {head[5]}.{head[6]} is not supported.");
        if (head.Length < HeadLength || (head[13] & 0x7F) != 0) throw new InvalidDataException("The Ogg FLAC STREAMINFO block is missing.");
        FlacStreamInfo info = FlacStreamInfo.Parse(head.Slice(17, FlacStreamInfo.Length));
        // The count of further header packets; zero means unknown, in which case the metadata ends at the block flagged as the last.
        int count = BinaryPrimitives.ReadUInt16BigEndian(head.Slice(7, 2));
        bool last = (head[13] & 0x80) != 0;
        for (int read = 0; !last && (count == 0 || read < count); read++)
        {
            if (!packets.ReadPacket(out OggPacket block) || block.Data.Length < 4) throw new InvalidDataException("An Ogg FLAC metadata packet is missing.");
            if ((block.Data[0] & 0x7F) == 127) throw new InvalidDataException("The FLAC metadata block type is invalid.");
            last = (block.Data[0] & 0x80) != 0;
        }
        return info;
    }

    /// <summary>Decodes packets until a block with audio at or past the seek target is ready. False at the end of the stream.</summary>
    private bool DecodeNext()
    {
        frameLength = frameRead = 0;
        if (ended) return false;
        while (packets.ReadPacket(out OggPacket packet))
        {
            if (packet.BeginOfStream)
            {
                if (ContinueChain(packet.Data)) continue;
                break;
            }
            if (packet.Data.Length == 0) continue;
            int blockSize;
            long start = -1;
            try
            {
                frameDecoder.Decode(packet.Data, out blockSize);
                FlacFrameDecoder.FrameHeader header = frameDecoder.Header;
                // With a fixed block size every frame but the last has the largest size, so the frame number counts blocks of that size.
                start = header.Variable ? header.Number : header.Number * (info.MaxBlockSize > 0 ? info.MaxBlockSize : blockSize);
                inFailure = false;
            }
            catch (Exception exception) when (exception is InvalidDataException or FlacUnderflowException)
            {
                // A damaged frame: the first of a run becomes silence of its length (when its header can still be read), the rest are dropped.
                if (inFailure || seekTarget >= 0 || !frameDecoder.TryPeekBlockSize(packet.Data, out blockSize))
                {
                    inFailure = true;
                    continue;
                }
                inFailure = true;
                frameDecoder.Silence(blockSize);
            }
            if (seekTarget >= 0)
            {
                if (start + blockSize <= seekTarget) continue;
                frameRead = (int)Math.Clamp(seekTarget - start, 0, blockSize);
                seekTarget = -1;
                if (frameRead >= blockSize) continue;
            }
            frameLength = blockSize;
            return true;
        }
        seekTarget = -1;
        ended = true;
        return false;
    }

    // A chained link plays on when it is Ogg FLAC of the same format, since the output format cannot change mid-stream.
    private bool ContinueChain(ReadOnlySpan<byte> head)
    {
        if (!IsHead(head)) return false;
        try
        {
            FlacStreamInfo next = ReadHeaders(packets, head);
            return next.Channels == info.Channels && next.SampleRate == info.SampleRate && next.BitsPerSample == info.BitsPerSample;
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }
}
