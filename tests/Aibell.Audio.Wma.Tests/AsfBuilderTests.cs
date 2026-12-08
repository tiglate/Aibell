using System.Buffers.Binary;

namespace Aibell.Audio.Wma.Tests;

/// <summary>
/// ASF carriage (spec clause 5, ASF specification clauses 3 and 5) with files written here: media objects fragmented across data packets,
/// compressed payloads, the Audio Spread correction, and the refusals (protected files, WMA Professional). Each file must decode exactly as
/// its codec packets do when fed to the codec directly.
/// </summary>
public class AsfBuilderTests
{
    private static readonly Guid HeaderObject = new("75B22630-668E-11CF-A6D9-00AA0062CE6C");
    private static readonly Guid DataObject = new("75B22636-668E-11CF-A6D9-00AA0062CE6C");
    private static readonly Guid FileProperties = new("8CABDCA1-A947-11CF-8EE4-00C00C205365");
    private static readonly Guid StreamProperties = new("B7DC0791-A9B7-11CF-8EE6-00C00C205365");
    private static readonly Guid ContentEncryption = new("2211B3FB-BD23-11D2-B4B7-00A0C955FC6E");
    private static readonly Guid AudioMedia = new("F8699E40-5B4D-11CF-A8FD-00805F5C442B");
    private static readonly Guid NoCorrection = new("20FB5700-5B55-11CF-A8FD-00805F5C442B");
    private static readonly Guid AudioSpread = new("BFC3CD50-618F-11CF-8BB2-00AA00B4E220");

    internal sealed record Options(int PacketSize = 512, int StreamFlags = 1, bool Encryption = false, int Span = 1, int ObjectPackets = 1, bool Compressed = false,
        byte[]? Descriptor = null);

    private static byte[] Object(Guid id, ReadOnlySpan<byte> body)
    {
        byte[] result = new byte[24 + body.Length];
        id.TryWriteBytes(result);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(16), (ulong)result.Length);
        body.CopyTo(result.AsSpan(24));
        return result;
    }

    private static byte[] Descriptor(WmaFormat format)
    {
        byte[] d = new byte[18 + format.Extension.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)format.Tag);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2), (ushort)format.Channels);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4), format.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(8), format.AverageBytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(12), (ushort)format.BlockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(14), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(16), (ushort)format.Extension.Length);
        format.Extension.CopyTo(d.AsSpan(18));
        return d;
    }

    /// <summary>Writes an ASF file carrying <paramref name="codecPackets"/> as stream 1.</summary>
    internal static byte[] Build(WmaFormat format, byte[] codecPackets, Options options)
    {
        int b = format.BlockAlign;
        int objectSize = b * options.ObjectPackets;
        List<byte[]> objects = [];
        for (int p = 0; p + objectSize <= codecPackets.Length; p += objectSize) objects.Add(codecPackets.AsSpan(p, objectSize).ToArray());
        int spreadPacket = 0, spreadChunk = 0;
        if (options.Span > 1)
        {
            // Audio Spread: objects of S x P bytes in chunks of K; the reader puts output chunk i at input chunk floor(i / S) + (i mod S) Q.
            spreadPacket = objectSize / options.Span;
            spreadChunk = b;
            int q = spreadPacket / spreadChunk;
            for (int o = 0; o < objects.Count; o++)
            {
                byte[] scrambled = new byte[objectSize];
                for (int i = 0; i < objectSize / spreadChunk; i++)
                {
                    objects[o].AsSpan(i * spreadChunk, spreadChunk).CopyTo(scrambled.AsSpan((i / options.Span + i % options.Span * q) * spreadChunk));
                }
                objects[o] = scrambled;
            }
        }

        List<byte[]> packets = options.Compressed ? CompressedPackets(objects, options.PacketSize) : FragmentedPackets(objects, options.PacketSize);

        byte[] fileProperties = new byte[80];
        BinaryPrimitives.WriteUInt64LittleEndian(fileProperties.AsSpan(32), (ulong)packets.Count);
        long samples = (long)codecPackets.Length / b * 2048;
        BinaryPrimitives.WriteUInt64LittleEndian(fileProperties.AsSpan(40), (ulong)(samples * 10_000_000 / format.SampleRate + 30_000_000));
        BinaryPrimitives.WriteUInt64LittleEndian(fileProperties.AsSpan(56), 3000);
        BinaryPrimitives.WriteUInt32LittleEndian(fileProperties.AsSpan(64), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(fileProperties.AsSpan(68), (uint)options.PacketSize);
        BinaryPrimitives.WriteUInt32LittleEndian(fileProperties.AsSpan(72), (uint)options.PacketSize);

        byte[] typeData = options.Descriptor ?? Descriptor(format);
        byte[] correction = options.Span > 1 ? new byte[8] : [];
        if (options.Span > 1)
        {
            correction[0] = (byte)options.Span;
            BinaryPrimitives.WriteUInt16LittleEndian(correction.AsSpan(1), (ushort)spreadPacket);
            BinaryPrimitives.WriteUInt16LittleEndian(correction.AsSpan(3), (ushort)spreadChunk);
        }
        byte[] streamProperties = new byte[54 + typeData.Length + correction.Length];
        AudioMedia.TryWriteBytes(streamProperties);
        (options.Span > 1 ? AudioSpread : NoCorrection).TryWriteBytes(streamProperties.AsSpan(16));
        BinaryPrimitives.WriteUInt32LittleEndian(streamProperties.AsSpan(40), (uint)typeData.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(streamProperties.AsSpan(44), (uint)correction.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(streamProperties.AsSpan(48), (ushort)options.StreamFlags);
        typeData.CopyTo(streamProperties.AsSpan(54));
        correction.CopyTo(streamProperties.AsSpan(54 + typeData.Length));

        List<byte[]> children = [Object(FileProperties, fileProperties), Object(StreamProperties, streamProperties)];
        if (options.Encryption) children.Add(Object(ContentEncryption, new byte[16]));
        int childBytes = children.Sum(c => c.Length);
        byte[] header = new byte[30 + childBytes];
        HeaderObject.TryWriteBytes(header);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16), (ulong)header.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)children.Count);
        header[28] = 1;
        header[29] = 2;
        int offset = 30;
        foreach (byte[] child in children)
        {
            child.CopyTo(header.AsSpan(offset));
            offset += child.Length;
        }

        byte[] data = new byte[50 + packets.Count * options.PacketSize];
        DataObject.TryWriteBytes(data);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16), (ulong)data.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(40), (ulong)packets.Count);
        data[48] = 1;
        data[49] = 1;
        for (int p = 0; p < packets.Count; p++) packets[p].CopyTo(data.AsSpan(50 + p * options.PacketSize));
        return [.. header, .. data];
    }

    // One payload per packet (error correction, word padding length, byte/dword/byte/byte property widths), objects split across packets.
    private static List<byte[]> FragmentedPackets(List<byte[]> objects, int packetSize)
    {
        const int overhead = 3 + 2 + 2 + 6 + 1 + 1 + 4 + 1 + 8;
        List<byte[]> packets = [];
        for (int o = 0; o < objects.Count; o++)
        {
            for (int at = 0; at < objects[o].Length;)
            {
                int length = Math.Min(packetSize - overhead, objects[o].Length - at);
                byte[] packet = new byte[packetSize];
                int p = 0;
                packet[p++] = 0x82;
                p += 2;
                packet[p++] = 0x10;
                packet[p++] = 0x5D;
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(p), (ushort)(packetSize - overhead - length));
                p += 2 + 6;
                packet[p++] = 0x81;
                packet[p++] = (byte)o;
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(p), (uint)at);
                p += 4;
                packet[p++] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(p), (uint)objects[o].Length);
                p += 8;
                objects[o].AsSpan(at, length).CopyTo(packet.AsSpan(p));
                at += length;
                packets.Add(packet);
            }
        }
        return packets;
    }

    // Multiple payloads per packet, each a compressed payload (replicated length 1) of as many whole objects as fit, each led by its length.
    private static List<byte[]> CompressedPackets(List<byte[]> objects, int packetSize)
    {
        List<byte[]> packets = [];
        for (int o = 0; o < objects.Count;)
        {
            byte[] packet = new byte[packetSize];
            int p = 0;
            packet[p++] = 0x82;
            p += 2;
            packet[p++] = 0x11;
            packet[p++] = 0x5D;
            int padding = p;
            p += 2 + 6;
            int flags = p++;
            int count = 0;
            while (o < objects.Count && count < 2)
            {
                int take = Math.Min(objects.Count - o, 3);
                int body = take * (1 + objects[o].Length);
                if (p + 1 + 1 + 4 + 1 + 1 + 2 + body > packetSize) break;
                packet[p++] = 0x01;
                packet[p++] = (byte)o;
                p += 4;
                // Replicated data length 1: the one byte is the presentation time delta, then the payload length.
                packet[p++] = 1;
                packet[p++] = 0;
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(p), (ushort)body);
                p += 2;
                for (int i = 0; i < take; i++)
                {
                    packet[p++] = (byte)objects[o].Length;
                    objects[o].CopyTo(packet.AsSpan(p));
                    p += objects[o].Length;
                    o++;
                }
                count++;
            }
            if (count == 0) throw new InvalidOperationException("Packet too small.");
            packet[flags] = (byte)(0x80 | count);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(padding), (ushort)(packetSize - p));
            packets.Add(packet);
        }
        return packets;
    }

    private static (WmaFormat Format, byte[] Packets) Basis(int extraUncoded)
    {
        (WmaFormat format, byte[] data) = SpecVectorTests.ReadRiff(SpecVectorTests.FixturePath("wma-spec", "std-basis.wav"));
        byte[] uncoded = data.AsSpan(0, format.BlockAlign).ToArray();
        for (int i = 0; i < extraUncoded; i++) data = [.. data, .. uncoded];
        return (format, data);
    }

    private static float[] DecodeAsf(byte[] file)
    {
        using WmaDecoder decoder = WmaDecoder.Open(new MemoryStream(file));
        return SpecVectorTests.DecodeAll(decoder, 512);
    }

    [TestCase(300, 1)]
    [TestCase(512, 1)]
    [TestCase(1000, 2)]
    public void FragmentedObjectsReassemble(int packetSize, int objectPackets)
    {
        (WmaFormat format, byte[] packets) = Basis(objectPackets == 2 ? 1 : 0);
        float[] expected = SpecVectorTests.DecodePackets(format, packets)[0];
        float[] decoded = DecodeAsf(Build(format, packets, new Options(packetSize, ObjectPackets: objectPackets)));
        Assert.That(decoded, Is.EqualTo(expected));
    }

    [Test]
    public void AudioSpreadIsUndone()
    {
        (WmaFormat format, byte[] packets) = Basis(3);
        float[] expected = SpecVectorTests.DecodePackets(format, packets)[0];
        float[] decoded = DecodeAsf(Build(format, packets, new Options(1200, Span: 2, ObjectPackets: 4)));
        Assert.That(decoded, Is.EqualTo(expected));
    }

    [Test]
    public void CompressedPayloadsCarrySmallObjects()
    {
        // Twelve 20-byte reservoir-free packets of a mono 8 kHz stream that are all uncoded except one: compressed payloads need objects under 256 bytes.
        byte[] descriptor = new byte[24];
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor, WmaFormat.TagStandardV2);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(descriptor.AsSpan(4), 8000);
        BinaryPrimitives.WriteInt32LittleEndian(descriptor.AsSpan(8), 2000);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(12), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(16), 6);
        descriptor[22] = 1;
        WmaFormat format = WmaFormat.Parse(descriptor);
        byte[] packets = new byte[12 * 20];
        // Packet 5: coded, gain 20, a zero exponent delta for each of the 18 bands (512 bins at 8 kHz: critical edges rounded to multiples of
        // four), symbol 2 (run 0, magnitude 1) positive, end (bank 2, table 4).
        string bits = "1" + "0010011" + new string('0', 18) + "00" + "1" + "011110";
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i] == '1') packets[5 * 20 + (i >> 3)] |= (byte)(0x80 >> (i & 7));
        }
        float[] expected = SpecVectorTests.DecodePackets(format, packets)[0];
        Assert.That(expected.Max(Math.Abs), Is.GreaterThan(0f));
        float[] decoded = DecodeAsf(Build(format, packets, new Options(200, Compressed: true)));
        Assert.That(decoded, Is.EqualTo(expected));
    }

    [Test]
    public void ProtectedFilesAreRefused()
    {
        (WmaFormat format, byte[] packets) = Basis(0);
        Assert.Throws<NotSupportedException>(() => WmaDecoder.Open(new MemoryStream(Build(format, packets, new Options(Encryption: true)))));
        Assert.Throws<NotSupportedException>(() => WmaDecoder.Open(new MemoryStream(Build(format, packets, new Options(StreamFlags: 0x8001)))));
    }

    [TestCase(WmaFormat.TagProfessional)]
    [TestCase(WmaFormat.TagLossless)]
    [TestCase(WmaFormat.TagVoice)]
    public void OtherWmaFamiliesAreRefused(int tag)
    {
        (WmaFormat format, byte[] packets) = Basis(0);
        byte[] descriptor = Descriptor(format);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor, (ushort)tag);
        NotSupportedException? refused = Assert.Throws<NotSupportedException>(() => WmaDecoder.Open(new MemoryStream(Build(format, packets, new Options(Descriptor: descriptor)))));
        Assert.That(refused!.Message, Does.Contain("not supported"));
    }

    [Test]
    public void NonAsfDataIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => WmaDecoder.Open(new MemoryStream(new byte[100])));
        Assert.Throws<NotSupportedException>(() => WmaDecoder.Open(new NonSeekable()));
    }

    [Test]
    public void DamagedPacketsAreSkipped()
    {
        (WmaFormat format, byte[] packets) = Basis(0);
        byte[] file = Build(format, packets, new Options(512));
        // Garble the payload parsing information of a later data packet: decoding continues and ends normally.
        int dataStart = file.Length - (file.Length - 50) / 512 * 512;
        file[dataStart + 3 * 512 + 3] = 0x7F;
        using WmaDecoder decoder = WmaDecoder.Open(new MemoryStream(file));
        float[] decoded = SpecVectorTests.DecodeAll(decoder);
        Assert.That(decoded, Is.Not.Empty);
    }

    private sealed class NonSeekable : MemoryStream
    {
        public override bool CanSeek => false;
    }
}
