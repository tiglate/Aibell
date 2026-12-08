using System.Text;

namespace Aibell.Audio.Wma.Tests;

/// <summary>
/// The bit reservoir (6.2, Table 12) and variable block sizes (6.1, Table 13) on a synthetic stream: the Annex B basis frame (Table 32) between
/// silent frames, two of them split into short blocks, written with option word 0x000F and packed into superframes for many packet sizes, so
/// frames continue across packets, packets carry several frames and some packets complete none (K = 0). Every packing must decode to the basis
/// PCM of the reservoir-free Annex B stream.
/// </summary>
public class ReservoirTests
{
    // v2, mono, 44.1 kHz, 128 kbit/s: F = 2048, J = 743, W = 14 continuation bits; options 0x000F give H = 4 and three-bit block indices.
    private const int ContinuationBits = 14;
    private const int IndexBits = 3;

    // Table 32 after the block indices: coded channel, gain 19 + 1, 25 zero exponent deltas, symbol 2, positive, end.
    private static readonly string BasisBlock = "1" + "0010011" + new string('0', 25) + "00" + "1" + "011110";

    // A long coded block that still decodes to silence: the same header, then six escapes (Table 30's code, magnitude 0 in 12 bits, run 0 in
    // 11 bits, sign) and the end symbol. It makes frames long enough for packets that complete none.
    private static readonly string SilentBlock = "1" + "0010011" + new string('0', 25) + string.Concat(Enumerable.Repeat("111100000001" + new string('0', 23) + "1", 6)) + "011110";

    // Frames as block size indices (h: 2048 >> h); frame 2 is the basis frame, frame 4 the long silent one, the others are uncoded (one zero
    // coded-channel bit per block).
    private static readonly int[][] Frames = [[1, 2, 2], [0], [0], [0], [0], [2, 2, 1]];

    private static WmaFormat Format(int blockAlign)
    {
        byte[] descriptor = new byte[24];
        BitConverter.TryWriteBytes(descriptor.AsSpan(0), (ushort)WmaFormat.TagStandardV2);
        BitConverter.TryWriteBytes(descriptor.AsSpan(2), (ushort)1);
        BitConverter.TryWriteBytes(descriptor.AsSpan(4), 44100);
        BitConverter.TryWriteBytes(descriptor.AsSpan(8), 16000);
        BitConverter.TryWriteBytes(descriptor.AsSpan(12), (ushort)blockAlign);
        BitConverter.TryWriteBytes(descriptor.AsSpan(14), (ushort)16);
        BitConverter.TryWriteBytes(descriptor.AsSpan(16), (ushort)6);
        descriptor[22] = 0x0F;
        return WmaFormat.Parse(descriptor);
    }

    private static string Bits(int value, int width) => Convert.ToString(value, 2).PadLeft(width, '0');

    // Table 13: a frame read with a length reset starts with the previous and current indices; every block then reads the next index.
    private static string FrameBits(int frame, bool reset)
    {
        List<int> all = [.. Frames.SelectMany(f => f)];
        int first = Frames.Take(frame).Sum(f => f.Length);
        StringBuilder bits = new();
        if (reset) bits.Append(Bits(first > 0 ? all[first - 1] : 0, IndexBits)).Append(Bits(all[first], IndexBits));
        for (int j = first; j < first + Frames[frame].Length; j++)
        {
            bits.Append(Bits(j + 1 < all.Count ? all[j + 1] : 0, IndexBits));
            bits.Append(frame switch { 2 => BasisBlock, 4 => SilentBlock, _ => "0" });
        }
        return bits.ToString();
    }

    /// <summary>
    /// Packs frames into B-byte superframes; null for the geometries this simple packer cannot express (a packet ending exactly at a frame
    /// boundary, or a frame end that leaves no room for the continuation length).
    /// </summary>
    private static (List<byte[]> Packets, bool[] Resets, bool SawEmpty, bool SawSeveral)? Pack(int blockAlign, bool[] resets)
    {
        string[] frames = [.. Enumerable.Range(0, Frames.Length).Select(f => FrameBits(f, resets[f]))];
        bool[] used = new bool[frames.Length];
        List<byte[]> packets = [];
        string? pending = null;
        int next = 0, sequence = 0;
        bool sawEmpty = false, sawSeveral = false;
        int capacity = blockAlign * 8 - 8;
        while (next < frames.Length || pending is not null)
        {
            StringBuilder packet = new(Bits(sequence++ & 15, 4));
            if (pending is not null && pending.Length + ContinuationBits > capacity)
            {
                // A packet that completes no frame is continuation bits only; a remainder too short to fill it cannot be written so.
                if (pending.Length < capacity) return null;
                packet.Append("0000").Append(pending[..capacity]);
                pending = pending[capacity..];
                packets.Add(ToBytes(packet.ToString(), blockAlign));
                sawEmpty = true;
                continue;
            }
            int count = 1;
            string continuation = pending ?? "";
            int room = capacity - ContinuationBits - continuation.Length;
            StringBuilder body = new(continuation);
            bool firstNew = true;
            while (next < frames.Length && frames[next].Length <= room && count < 15)
            {
                used[next] = firstNew;
                firstNew = false;
                body.Append(frames[next]);
                room -= frames[next].Length;
                next++;
                count++;
            }
            if (count > 2) sawSeveral = true;
            pending = null;
            if (next < frames.Length && count < 15)
            {
                if (room == 0) return null;
                used[next] = false;
                body.Append(frames[next][..room]);
                pending = frames[next][room..];
                next++;
            }
            packet.Append(Bits(count, 4)).Append(Bits(continuation.Length, ContinuationBits)).Append(body);
            packets.Add(ToBytes(packet.ToString(), blockAlign));
        }
        return (packets, used, sawEmpty, sawSeveral);
    }

    private static byte[] ToBytes(string bits, int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i] == '1') bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
        }
        return bytes;
    }

    [Test]
    public void EveryPackingDecodesToTheBasis()
    {
        float[] basis = SpecVectorTests.ReadF32(SpecVectorTests.FixturePath("wma-spec", "std-basis.f32le"));
        float[] expected = [.. basis, .. new float[2048]];
        int packings = 0;
        bool anyEmpty = false, anySeveral = false;
        for (int blockAlign = 4; blockAlign <= 40; blockAlign++)
        {
            // The length-reset fields depend on where frames land, which depends on their lengths: iterate to a fixed point.
            bool[] resets = new bool[Frames.Length];
            (List<byte[]> Packets, bool[] Resets, bool SawEmpty, bool SawSeveral)? packed = null;
            bool stable = false;
            for (int round = 0; round < 10 && !stable; round++)
            {
                packed = Pack(blockAlign, resets);
                if (packed is null) break;
                stable = packed.Value.Resets.SequenceEqual(resets);
                resets = packed.Value.Resets;
            }
            if (packed is null || !stable) continue;
            packings++;
            anyEmpty |= packed.Value.SawEmpty;
            anySeveral |= packed.Value.SawSeveral;

            WmaFormat format = Format(blockAlign);
            float[] pcm;
            try
            {
                pcm = SpecVectorTests.DecodePackets(format, [.. packed.Value.Packets.SelectMany(p => p)])[0];
            }
            catch (InvalidDataException exception)
            {
                Assert.Fail($"B = {blockAlign}: {exception.Message}");
                return;
            }
            Assert.That(pcm, Has.Length.EqualTo(expected.Length), $"B = {blockAlign}");
            for (int i = 0; i < expected.Length; i++)
            {
                if (Math.Abs(pcm[i] - expected[i]) > 1e-12) Assert.Fail($"B = {blockAlign}: sample {i} is {pcm[i]:E4} instead of {expected[i]:E4}");
            }
        }
        Assert.That(packings, Is.GreaterThan(20));
        Assert.That(anyEmpty, Is.True, "no packing had a packet that completes no frame");
        Assert.That(anySeveral, Is.True, "no packing had a packet with several new frames");
    }

    [Test]
    public void ReservoirGeometryFollowsExampleOne()
    {
        // 6.2 Example 1: v2, stereo, 44.1 kHz, 128 kbit/s gives J = 372 and W = 13; K = 3 and L = 20 start the first new frame at bit 41.
        byte[] descriptor = new byte[24];
        BitConverter.TryWriteBytes(descriptor.AsSpan(0), (ushort)WmaFormat.TagStandardV2);
        BitConverter.TryWriteBytes(descriptor.AsSpan(2), (ushort)2);
        BitConverter.TryWriteBytes(descriptor.AsSpan(4), 44100);
        BitConverter.TryWriteBytes(descriptor.AsSpan(8), 16000);
        BitConverter.TryWriteBytes(descriptor.AsSpan(12), (ushort)743);
        BitConverter.TryWriteBytes(descriptor.AsSpan(16), (ushort)6);
        descriptor[22] = 0x02;
        WmaStandardDecoder decoder = new(WmaFormat.Parse(descriptor));
        Assert.Multiple(() =>
        {
            Assert.That(decoder.ContinuationBits, Is.EqualTo(13));
            Assert.That(decoder.UsesReservoir, Is.True);
            Assert.That(decoder.FrameLength, Is.EqualTo(2048));
            Assert.That(4 + 4 + decoder.ContinuationBits + 20, Is.EqualTo(41));
        });
    }
}
