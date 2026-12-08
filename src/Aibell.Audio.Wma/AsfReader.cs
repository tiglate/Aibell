using System.Buffers.Binary;

namespace Aibell.Audio.Wma;

/// <summary>
/// Advanced Systems Format reader for one audio stream (spec clause 5, ASF specification revision 01.20.05 clauses 3, 5 and 9): it parses the
/// header, then reads the fixed-size data packets in order, reassembles the stream's media objects from their payload fragments (compressed
/// payloads included), undoes the Audio Spread correction and hands out B-byte codec packets. Seeking restarts from a recorded packet boundary.
/// </summary>
internal sealed class AsfReader
{
    private const int MaxHeaderBytes = 64 * 1024 * 1024;
    private const int DataObjectPrefix = 50;

    private static readonly Guid HeaderObject = new("75B22630-668E-11CF-A6D9-00AA0062CE6C");
    private static readonly Guid DataObject = new("75B22636-668E-11CF-A6D9-00AA0062CE6C");
    private static readonly Guid FilePropertiesObject = new("8CABDCA1-A947-11CF-8EE4-00C00C205365");
    private static readonly Guid StreamPropertiesObject = new("B7DC0791-A9B7-11CF-8EE6-00C00C205365");
    private static readonly Guid ContentEncryptionObject = new("2211B3FB-BD23-11D2-B4B7-00A0C955FC6E");
    private static readonly Guid ExtendedContentEncryptionObject = new("298AE614-2622-4C17-B935-DAE07EE9289C");
    private static readonly Guid AudioMedia = new("F8699E40-5B4D-11CF-A8FD-00805F5C442B");
    private static readonly Guid AudioSpread = new("BFC3CD50-618F-11CF-8BB2-00AA00B4E220");

    private readonly Stream stream;
    private readonly long dataStart;
    private readonly long dataEnd;
    private readonly int packetSize;
    private readonly int streamNumber;
    private readonly int spanCount;
    private readonly int spanPacket;
    private readonly int spanChunk;
    private readonly byte[] packet;
    private readonly byte[] descrambled;

    // The media object being assembled.
    private byte[] objectData = new byte[1 << 16];
    private bool objectActive;
    private int objectNumber;
    private int objectSize;
    private int objectFilled;

    // Bytes of completed media objects not yet handed out.
    private byte[] queue = new byte[1 << 16];
    private int queueStart;
    private int queueLength;

    private long nextPacket;
    private readonly List<(long Packet, long CodecPacket)> checkpoints = [(0, 0)];

    private AsfReader(Stream stream, WmaFormat format, int streamNumber, long dataStart, long dataEnd, int packetSize, (int Span, int Packet, int Chunk) spread,
        long durationFrames)
    {
        this.stream = stream;
        Format = format;
        this.streamNumber = streamNumber;
        this.dataStart = dataStart;
        this.dataEnd = dataEnd;
        this.packetSize = packetSize;
        spanCount = spread.Span;
        spanPacket = spread.Packet;
        spanChunk = spread.Chunk;
        packet = new byte[packetSize];
        descrambled = spanCount > 1 ? new byte[spanCount * spanPacket] : [];
        DurationFrames = durationFrames;
    }

    public WmaFormat Format { get; }

    /// <summary>Presentation length in sample frames from the File Properties (play duration less preroll), or -1.</summary>
    public long DurationFrames { get; }

    /// <summary>The index of the codec packet the next <see cref="ReadCodecPacket"/> returns.</summary>
    public long CodecPacketIndex { get; private set; }

    /// <summary>Set when data was lost before the next codec packet (a missing fragment); the codec should reset. The caller clears it.</summary>
    public bool Discontinuity { get; set; }

    /// <summary>True when the bytes start an ASF Header Object.</summary>
    public static bool Sniff(ReadOnlySpan<byte> head) => head.Length >= 16 && new Guid(head[..16]) == HeaderObject;

    /// <summary>Parses the header and chooses the first WMA Standard audio stream. Throws <see cref="InvalidDataException"/> or <see cref="NotSupportedException"/>.</summary>
    public static AsfReader Open(Stream stream)
    {
        long start = stream.Position;
        Span<byte> top = stackalloc byte[30];
        stream.ReadExactly(top);
        if (new Guid(top[..16]) != HeaderObject) throw new InvalidDataException("ASF: no header object.");
        ulong headerSize = BinaryPrimitives.ReadUInt64LittleEndian(top[16..]);
        if (headerSize < 30 || headerSize > MaxHeaderBytes) throw new InvalidDataException("ASF: bad header object size.");
        byte[] header = new byte[headerSize - 30];
        stream.ReadExactly(header);

        long packetCount = -1, playDuration = 0, preroll = 0;
        int packetSize = 0;
        bool broadcast = false, encrypted = false, otherWma = false;
        WmaFormat? chosen = null;
        int chosenStream = 0;
        (int, int, int) chosenSpread = (1, 0, 0);
        int position = 0;
        while (position + 24 <= header.Length)
        {
            ReadOnlySpan<byte> child = header.AsSpan(position);
            Guid id = new(child[..16]);
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(child[16..]);
            if (size < 24 || size > (ulong)(header.Length - position)) throw new InvalidDataException("ASF: a header child does not fit its parent.");
            ReadOnlySpan<byte> body = child[24..(int)size];
            if (id == FilePropertiesObject && body.Length >= 80)
            {
                packetCount = (long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(body[32..]), long.MaxValue);
                playDuration = (long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(body[40..]), long.MaxValue);
                preroll = (long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(body[56..]), long.MaxValue);
                broadcast = (BinaryPrimitives.ReadUInt32LittleEndian(body[64..]) & 1) != 0;
                uint minimum = BinaryPrimitives.ReadUInt32LittleEndian(body[68..]);
                uint maximum = BinaryPrimitives.ReadUInt32LittleEndian(body[72..]);
                if (minimum != maximum || minimum == 0 || minimum > 1 << 20) throw new NotSupportedException("ASF: variable-size data packets.");
                packetSize = (int)minimum;
            }
            else if (id == StreamPropertiesObject && body.Length >= 54)
            {
                Guid type = new(body[..16]);
                Guid correction = new(body[16..32]);
                int typeLength = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(body[40..]), int.MaxValue);
                int correctionLength = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(body[44..]), int.MaxValue);
                int flags = BinaryPrimitives.ReadUInt16LittleEndian(body[48..]);
                if (type == AudioMedia && 54L + typeLength + correctionLength <= body.Length)
                {
                    WmaFormat format = WmaFormat.Parse(body.Slice(54, typeLength));
                    if (format.IsStandard && chosen is null)
                    {
                        if ((flags & 0x8000) != 0)
                        {
                            encrypted = true;
                        }
                        else
                        {
                            chosen = format;
                            chosenStream = flags & 0x7F;
                            if (correction == AudioSpread) chosenSpread = ReadSpread(body.Slice(54 + typeLength, correctionLength));
                        }
                    }
                    else if (format.Tag is WmaFormat.TagProfessional or WmaFormat.TagLossless or WmaFormat.TagVoice)
                    {
                        otherWma = true;
                    }
                }
            }
            else if (id == ContentEncryptionObject || id == ExtendedContentEncryptionObject)
            {
                encrypted = true;
            }
            position += (int)size;
        }

        if (encrypted) throw new NotSupportedException("ASF: the file is protected (DRM).");
        if (chosen is null)
        {
            throw otherWma
                ? new NotSupportedException("WMA Professional, Lossless and Voice are not supported.")
                : new NotSupportedException("ASF: no WMA Standard audio stream.");
        }
        if (packetSize == 0) throw new InvalidDataException("ASF: no file properties.");

        Span<byte> data = stackalloc byte[DataObjectPrefix];
        stream.ReadExactly(data);
        if (new Guid(data[..16]) != DataObject) throw new InvalidDataException("ASF: the data object does not follow the header.");
        ulong dataSize = BinaryPrimitives.ReadUInt64LittleEndian(data[16..]);
        long dataPackets = (long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(data[40..]), long.MaxValue);
        long dataStart = start + (long)headerSize + DataObjectPrefix;
        long dataEnd = long.MaxValue;
        if (dataSize >= DataObjectPrefix && !broadcast) dataEnd = dataStart + (long)Math.Min(dataSize - DataObjectPrefix, (ulong)(long.MaxValue - dataStart));
        if (!broadcast && dataPackets > 0) dataEnd = Math.Min(dataEnd, dataStart + dataPackets * packetSize);
        else if (!broadcast && packetCount > 0) dataEnd = Math.Min(dataEnd, dataStart + packetCount * packetSize);

        long duration = -1;
        if (!broadcast && playDuration > 0)
        {
            double seconds = playDuration / 1e7 - preroll / 1e3;
            if (seconds > 0) duration = (long)Math.Round(seconds * chosen.SampleRate);
        }
        return new AsfReader(stream, chosen, chosenStream, dataStart, dataEnd, packetSize, chosenSpread, duration);
    }

    // 5.2: span S, virtual packet length P, virtual chunk length K.
    private static (int, int, int) ReadSpread(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5) return (1, 0, 0);
        int span = data[0];
        int virtualPacket = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
        int chunk = BinaryPrimitives.ReadUInt16LittleEndian(data[3..]);
        if (span <= 1) return (1, 0, 0);
        if (virtualPacket <= 0 || chunk <= 0 || virtualPacket % chunk != 0) throw new InvalidDataException("ASF: bad audio spread parameters.");
        return (span, virtualPacket, chunk);
    }

    /// <summary>Copies the next codec packet (B bytes) into <paramref name="destination"/>; false at the end of the data.</summary>
    public bool ReadCodecPacket(Span<byte> destination)
    {
        int size = Format.BlockAlign;
        while (queueLength < size)
        {
            if (queueLength == 0 && !objectActive) RecordCheckpoint();
            if (!ReadDataPacket()) return false;
        }
        queue.AsSpan(queueStart, size).CopyTo(destination);
        queueStart += size;
        queueLength -= size;
        CodecPacketIndex++;
        return true;
    }

    /// <summary>Positions the reader so the next <see cref="ReadCodecPacket"/> returns codec packet <paramref name="index"/>; false past the end.</summary>
    public bool SeekToCodecPacket(long index, Span<byte> scratch)
    {
        int found = 0;
        for (int i = 0; i < checkpoints.Count; i++)
        {
            if (checkpoints[i].CodecPacket <= index) found = i;
        }
        if (!(CodecPacketIndex <= index && CodecPacketIndex >= checkpoints[found].CodecPacket))
        {
            (long dataPacket, long codecPacket) = checkpoints[found];
            nextPacket = dataPacket;
            CodecPacketIndex = codecPacket;
            queueStart = queueLength = 0;
            objectActive = false;
        }
        while (CodecPacketIndex < index)
        {
            if (!ReadCodecPacket(scratch)) return false;
        }
        Discontinuity = false;
        return true;
    }

    private void RecordCheckpoint()
    {
        if (nextPacket > checkpoints[^1].Packet) checkpoints.Add((nextPacket, CodecPacketIndex));
    }

    private bool ReadDataPacket()
    {
        long offset = dataStart + nextPacket * packetSize;
        if (offset + packetSize > dataEnd) return false;
        stream.Seek(offset, SeekOrigin.Begin);
        int filled = 0;
        while (filled < packetSize)
        {
            int read = stream.Read(packet, filled, packetSize - filled);
            if (read <= 0) return false;
            filled += read;
        }
        nextPacket++;
        try
        {
            ParsePacket(packet);
        }
        catch (InvalidDataException)
        {
            // A damaged packet loses what it carried; the next complete media object starts clean.
            DropPartialObject();
        }
        return true;
    }

    // ASF 5.2: error correction data, payload parsing information, then one payload or several.
    private void ParsePacket(ReadOnlySpan<byte> data)
    {
        int p = 0;
        if ((data[0] & 0x80) != 0)
        {
            int ecLength = data[0] & 0x0F;
            if ((data[0] & 0x60) != 0) ecLength = 0;
            p = 1 + ecLength;
        }
        if (p + 2 > data.Length) throw new InvalidDataException("ASF: short packet.");
        int lengthFlags = data[p++];
        int propertyFlags = data[p++];
        int packetLength = (int)ReadVariable(data, ref p, (lengthFlags >> 5) & 3);
        ReadVariable(data, ref p, (lengthFlags >> 1) & 3);
        int padding = (int)ReadVariable(data, ref p, (lengthFlags >> 3) & 3);
        p += 6; // send time, duration
        if (packetLength == 0 || packetLength > data.Length) packetLength = data.Length;
        int end = packetLength - padding;
        if (end > data.Length || end < p) throw new InvalidDataException("ASF: bad packet padding.");

        int replicatedType = propertyFlags & 3;
        int offsetType = (propertyFlags >> 2) & 3;
        int objectType = (propertyFlags >> 4) & 3;
        int streamType = (propertyFlags >> 6) & 3;
        bool multiple = (lengthFlags & 1) != 0;
        int count = 1, payloadLengthType = 0;
        if (multiple)
        {
            if (p >= end) throw new InvalidDataException("ASF: short packet.");
            count = data[p] & 0x3F;
            payloadLengthType = (data[p] >> 6) & 3;
            p++;
        }
        for (int i = 0; i < count; i++)
        {
            int stream = (int)ReadVariable(data, ref p, streamType == 0 ? 1 : streamType) & 0x7F;
            int number = (int)ReadVariable(data, ref p, objectType);
            uint offsetField = ReadVariable(data, ref p, offsetType);
            int replicated = (int)ReadVariable(data, ref p, replicatedType);
            if (p + replicated > end) throw new InvalidDataException("ASF: replicated data runs past the packet.");
            ReadOnlySpan<byte> replicatedData = data.Slice(p, replicated);
            p += replicated;
            int length = multiple ? (int)ReadVariable(data, ref p, payloadLengthType) : end - p;
            if (length < 0 || p + length > end) throw new InvalidDataException("ASF: a payload runs past the packet.");
            ReadOnlySpan<byte> payload = data.Slice(p, length);
            p += length;
            if (stream != streamNumber) continue;
            if (replicated == 1)
            {
                // Compressed payload: a presentation time delta, then complete media objects each led by a one-byte length.
                int q = 0;
                while (q < payload.Length)
                {
                    int size = payload[q++];
                    if (q + size > payload.Length) throw new InvalidDataException("ASF: a compressed sub-payload runs past its payload.");
                    DropPartialObject();
                    CompleteObject(payload.Slice(q, size));
                    q += size;
                }
            }
            else
            {
                int size = replicated >= 8 ? (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(replicatedData), int.MaxValue) : length;
                Fragment(number, (int)Math.Min(offsetField, int.MaxValue), size, payload);
            }
        }
    }

    private static uint ReadVariable(ReadOnlySpan<byte> data, ref int p, int type)
    {
        int width = type switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };
        if (p + width > data.Length) throw new InvalidDataException("ASF: short packet.");
        uint value = width switch
        {
            0 => 0,
            1 => data[p],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data[p..]),
            _ => BinaryPrimitives.ReadUInt32LittleEndian(data[p..])
        };
        p += width;
        return value;
    }

    private void Fragment(int number, int offset, int size, ReadOnlySpan<byte> payload)
    {
        if (size <= 0 || size > 1 << 24) throw new InvalidDataException("ASF: bad media object size.");
        if (offset == 0)
        {
            DropPartialObject();
            objectActive = true;
            objectNumber = number;
            objectSize = size;
            objectFilled = 0;
            if (objectData.Length < size) objectData = new byte[Math.Max(size, objectData.Length * 2)];
        }
        else if (!objectActive || number != objectNumber || offset != objectFilled || size != objectSize)
        {
            // A fragment whose start was lost.
            DropPartialObject();
            Discontinuity = true;
            return;
        }
        if (objectFilled + payload.Length > objectSize) throw new InvalidDataException("ASF: a fragment overruns its media object.");
        payload.CopyTo(objectData.AsSpan(objectFilled));
        objectFilled += payload.Length;
        if (objectFilled == objectSize)
        {
            objectActive = false;
            CompleteObject(objectData.AsSpan(0, objectSize));
        }
    }

    private void DropPartialObject()
    {
        if (!objectActive) return;
        objectActive = false;
        Discontinuity = true;
        // Codec packets after the gap would not be aligned to the queue: drop the unaligned rest.
        queueLength -= queueLength % Format.BlockAlign;
    }

    private void CompleteObject(ReadOnlySpan<byte> data)
    {
        if (spanCount > 1 && data.Length == spanCount * spanPacket)
        {
            // Audio Spread: output chunk i comes from input chunk floor(i / S) + (i mod S) Q, with Q = P / K.
            int chunks = data.Length / spanChunk;
            int q = spanPacket / spanChunk;
            for (int i = 0; i < chunks; i++)
            {
                int source = i / spanCount + i % spanCount * q;
                data.Slice(source * spanChunk, spanChunk).CopyTo(descrambled.AsSpan(i * spanChunk));
            }
            data = descrambled;
        }
        if (queueStart + queueLength + data.Length > queue.Length)
        {
            queue.AsSpan(queueStart, queueLength).CopyTo(queue);
            queueStart = 0;
            if (queueLength + data.Length > queue.Length) Array.Resize(ref queue, Math.Max(queue.Length * 2, queueLength + data.Length));
        }
        data.CopyTo(queue.AsSpan(queueStart + queueLength));
        queueLength += data.Length;
    }
}
