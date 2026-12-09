using System.Buffers.Binary;
using System.Text;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Writes minimal MP4 files around ADTS frames for the presentation-mapping tests (ffmpeg's remux writes its own edit list, so exact integers
/// need our own boxes): ftyp, mdat, then moov with mvhd and one trak (edts/elst, mdia/mdhd, stbl with stsd/stts/stsc/stsz/stco) and an
/// optional iTunSMPB under moov/udta/meta/ilst.
/// </summary>
internal sealed class Mp4Builder
{
    public required List<byte[]> Frames { get; init; }

    public uint MediaTimescale { get; init; }

    public uint MovieTimescale { get; init; } = 1000;

    /// <summary>Ticks per AU in the time-to-sample table.</summary>
    public uint SampleDelta { get; init; } = 1024;

    /// <summary>Edit list entries (segment_duration in movie ticks, media_time in media ticks; −1 for an empty edit), or null for no edts.</summary>
    public (long Duration, long MediaTime)[]? Edits { get; init; }

    /// <summary>The media_rate_integer written for every media edit (1; 0 is a dwell).</summary>
    public int EditRate { get; init; } = 1;

    /// <summary>iTunSMPB priming, padding and length (written as the usual hexadecimal string), or null for none.</summary>
    public (long Priming, long Padding, long Length)? Gapless { get; init; }

    /// <summary>A second sample description's ASC and the first AU that refers to it (−1: a single description).</summary>
    public byte[]? SecondAsc { get; init; }

    public int SecondFrom { get; init; } = -1;

    /// <summary>The ASC of the sample description, or null for the 2-byte ASC of the first frame's ADTS header.</summary>
    public byte[]? Asc { get; init; }

    /// <summary>AUs at the end whose bytes are cut from the file (a truncated download): the tables still list them.</summary>
    public int TruncatedPackets { get; init; }

    private static byte[] Box(string type, params byte[][] parts)
    {
        int length = 8 + parts.Sum(p => p.Length);
        byte[] box = new byte[length];
        BinaryPrimitives.WriteInt32BigEndian(box, length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        int at = 8;
        foreach (byte[] part in parts)
        {
            part.CopyTo(box, at);
            at += part.Length;
        }
        return box;
    }

    private static byte[] U32(params long[] values)
    {
        byte[] data = new byte[4 * values.Length];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4 * i), (uint)values[i]);
        return data;
    }

    private static byte[] Zeros(int count) => new byte[count];

    /// <summary>The 2-byte ASC of an ADTS frame's header: AOT = profile + 1, sampling index, channel configuration.</summary>
    internal static byte[] AscOf(byte[] adts)
    {
        Assert.That(AdtsHeader.TryParse(adts, out AdtsHeader header), Is.True);
        return AacTestData.Pack([(header.ObjectType, 5), (header.SamplingIndex, 4), (header.ChannelConfiguration, 4), (0, 3)]);
    }

    private static byte[] Esds(byte[] asc)
    {
        byte[] decoderSpecific = [0x05, (byte)asc.Length, .. asc];
        byte[] decoderConfig = [0x04, (byte)(13 + decoderSpecific.Length), 0x40, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. decoderSpecific];
        byte[] sl = [0x06, 1, 2];
        byte[] es = [0x03, (byte)(3 + decoderConfig.Length + sl.Length), 0, 1, 0, .. decoderConfig, .. sl];
        return Box("esds", Zeros(4), es);
    }

    private static byte[] Mp4a(byte[] asc, int channels) =>
        Box("mp4a", Zeros(6), [0, 1], Zeros(8), [0, (byte)channels, 0, 16], Zeros(4), U32(44100L << 16), Esds(asc));

    public byte[] Build()
    {
        List<byte[]> payloads = [];
        foreach (byte[] frame in Frames)
        {
            Assert.That(AdtsHeader.TryParse(frame, out AdtsHeader header), Is.True);
            payloads.Add(frame[header.HeaderLength..header.FrameLength]);
        }
        byte[] ftyp = Box("ftyp", Encoding.ASCII.GetBytes("M4A "), U32(0), Encoding.ASCII.GetBytes("isomM4A "));
        // moov comes first; 32-bit chunk offsets keep its length independent of their values, so build it once to measure, then for real.
        int moovLength = Movie(payloads, 0).Length;
        byte[] moov = Movie(payloads, ftyp.Length + moovLength + 8);
        Assert.That(moov, Has.Length.EqualTo(moovLength));
        // A truncated download: the tables still list the last AUs, but their bytes are missing.
        byte[] data = [.. payloads.Take(payloads.Count - TruncatedPackets).SelectMany(p => p)];
        return [.. ftyp, .. moov, .. Box("mdat", data)];
    }

    private byte[] Movie(List<byte[]> payloads, long dataStart)
    {
        Assert.That(AdtsHeader.TryParse(Frames[0], out AdtsHeader first), Is.True);
        byte[] asc = Asc ?? AscOf(Frames[0]);
        int channels = first.ChannelConfiguration;
        long[] offsets = new long[payloads.Count];
        long offset = dataStart;
        for (int i = 0; i < payloads.Count; i++)
        {
            offsets[i] = offset;
            offset += payloads[i].Length;
        }
        long ticks = (long)SampleDelta * payloads.Count;
        List<byte[]> descriptions = [Mp4a(asc, channels)];
        if (SecondAsc is not null) descriptions.Add(Mp4a(SecondAsc, channels));
        byte[] stsc = SecondFrom < 0
            ? Box("stsc", Zeros(4), U32(1, 1, payloads.Count, 1))
            : Box("stsc", Zeros(4), U32(2, 1, SecondFrom, 1, 2, payloads.Count - SecondFrom, 2));
        long[] chunkOffsets = SecondFrom < 0 ? [offsets[0]] : [offsets[0], offsets[SecondFrom]];
        byte[] stbl = Box("stbl",
            Box("stsd", [Zeros(4), U32(descriptions.Count), .. descriptions]),
            Box("stts", Zeros(4), U32(1, payloads.Count, SampleDelta)),
            stsc,
            Box("stsz", Zeros(4), U32(0, payloads.Count), U32([.. payloads.Select(p => (long)p.Length)])),
            Box("stco", Zeros(4), U32(chunkOffsets.Length), U32(chunkOffsets)));
        byte[] mdia = Box("mdia", Box("mdhd", Zeros(12), U32(MediaTimescale, ticks), Zeros(4)),
            Box("hdlr", Zeros(8), Encoding.ASCII.GetBytes("soun"), Zeros(13)), Box("minf", stbl));
        List<byte[]> trak = [];
        if (Edits is not null)
        {
            byte[] entries = [.. Edits.SelectMany(e => U32(e.Duration, e.MediaTime, e.MediaTime < 0 ? 0x10000 : (long)EditRate << 16))];
            trak.Add(Box("edts", Box("elst", Zeros(4), U32(Edits.Length), entries)));
        }
        trak.Add(mdia);
        long movieDuration = ticks * MovieTimescale / MediaTimescale;
        List<byte[]> moov = [Box("mvhd", Zeros(12), U32(MovieTimescale, movieDuration), Zeros(80)), Box("trak", [.. trak])];
        if (Gapless is { } g)
        {
            string text = $" 00000000 {g.Priming:X8} {g.Padding:X8} {g.Length:X16} 00000000 00000000";
            byte[] item = Box("----",
                Box("mean", Zeros(4), Encoding.ASCII.GetBytes("com.apple.iTunes")),
                Box("name", Zeros(4), Encoding.ASCII.GetBytes("iTunSMPB")),
                Box("data", U32(1, 0), Encoding.ASCII.GetBytes(text)));
            moov.Add(Box("udta", Box("meta", Zeros(4), Box("hdlr", Zeros(4), Encoding.ASCII.GetBytes("mdirappl"), Zeros(13)), Box("ilst", item))));
        }
        return Box("moov", [.. moov]);
    }
}
