namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Splices fill elements into real single-block AAC-LC ADTS frames and rewrites the ADTS frame length. Element boundaries come from the
/// decoder's own <see cref="AacDecoder.ElementEnds"/> hook, never from guessing where END sits in the trailing bits (Review §Test gates).
/// </summary>
internal static class SbrInjector
{
    /// <summary>An element to insert: raw bits (MSB first), as (value, width) fields.</summary>
    internal sealed record Element((int Value, int Bits)[] Fields)
    {
        public int BitCount => Fields.Sum(f => f.Bits);
    }

    /// <summary>A FIL element (id 6) whose payload starts with <paramref name="extensionType"/> and holds <paramref name="payloadBits"/> after it.</summary>
    internal static Element Fill(int extensionType, (int Value, int Bits)[]? payloadBits = null, int minimumBytes = 1)
    {
        (int Value, int Bits)[] payload = payloadBits ?? [];
        int bits = 4 + payload.Sum(f => f.Bits);
        int count = Math.Max(minimumBytes, (bits + 7) / 8);
        List<(int, int)> fields = [(6, 3)];
        if (count < 15) fields.Add((count, 4));
        else
        {
            fields.Add((15, 4));
            fields.Add((count - 14, 8));
        }
        fields.Add((extensionType, 4));
        fields.AddRange(payload);
        int pad = 8 * count - bits;
        while (pad > 0)
        {
            int take = Math.Min(pad, 16);
            fields.Add((0, take));
            pad -= take;
        }
        return new Element([.. fields]);
    }

    /// <summary>An SBR fill (extension type 13) with bs_header_flag <paramref name="headerFlag"/>; the rest of the payload is zero.</summary>
    internal static Element Sbr(bool headerFlag = false, int bytes = 1) => Fill(13, [(headerFlag ? 1 : 0, 1)], bytes);

    /// <summary>A data stream element (id 4) with no data bytes.</summary>
    internal static Element EmptyDse() => new([(4, 3), (0, 4), (0, 1), (0, 8)]);

    /// <summary>
    /// The ADTS frames of <paramref name="adts"/> (single raw block, no CRC), each with <paramref name="insert"/> applied. The callback gets the
    /// frame index and the elements of that frame (the END element last) and returns, per element position, what to put before it.
    /// </summary>
    internal static List<byte[]> Inject(byte[] adts, Func<int, IReadOnlyList<ElementSpan>, IReadOnlyDictionary<int, Element[]>> insert)
    {
        List<byte[]> result = [];
        AdtsFrameReader reader = new();
        adts.CopyTo(reader.GetWriteBuffer());
        reader.Advance(adts.Length);
        reader.Complete();
        AacDecoder decoder = new() { SbrHandling = SbrHandling.CoreOnly };
        int index = 0;
        while (reader.TryRead(out AdtsHeader header, out ReadOnlySpan<byte> payload))
        {
            if (header.HasCrc || header.RawBlocks != 1) throw new InvalidOperationException("The injector takes single-block frames without CRC.");
            decoder.Decode(header, payload);
            ElementSpan[] spans = decoder.ElementEnds.ToArray();
            if (spans.Length == 0 || spans[^1].Id != 7) throw new InvalidOperationException("The block has no END element.");
            IReadOnlyDictionary<int, Element[]> plan = insert(index++, spans);
            result.Add(Rebuild(reader.LastFrame, header, spans, plan));
        }
        return result;
    }

    /// <summary>Inserts <paramref name="element"/> before END in every frame.</summary>
    internal static List<byte[]> BeforeEnd(byte[] adts, Func<int, Element[]> perFrame) =>
        Inject(adts, (frame, spans) => new Dictionary<int, Element[]> { [spans.Count - 1] = perFrame(frame) });

    private static byte[] Rebuild(ReadOnlySpan<byte> frame, AdtsHeader header, ElementSpan[] spans, IReadOnlyDictionary<int, Element[]> plan)
    {
        ReadOnlySpan<byte> payload = frame[header.HeaderLength..header.FrameLength];
        BitList bits = new();
        int position = 0;
        for (int i = 0; i < spans.Length; i++)
        {
            if (plan.TryGetValue(i, out Element[]? elements))
            {
                bits.Copy(payload, position, spans[i].StartBit);
                position = spans[i].StartBit;
                foreach (Element element in elements) bits.Add(element.Fields);
            }
        }
        // Everything from the last insertion point through the END id; alignment bits are rewritten as zeros.
        bits.Copy(payload, position, spans[^1].EndBit);
        byte[] body = bits.ToBytes();
        byte[] result = new byte[header.HeaderLength + body.Length];
        frame[..header.HeaderLength].CopyTo(result);
        body.CopyTo(result, header.HeaderLength);
        int length = result.Length;
        result[3] = (byte)(result[3] & 0xfc | length >> 11);
        result[4] = (byte)(length >> 3 & 0xff);
        result[5] = (byte)((length & 7) << 5 | result[5] & 0x1f);
        return result;
    }

    /// <summary>Concatenates frames into one ADTS stream.</summary>
    internal static byte[] Join(IEnumerable<byte[]> frames) => [.. frames.SelectMany(f => f)];

    private sealed class BitList
    {
        private readonly List<bool> bits = [];

        public void Add((int Value, int Bits)[] fields)
        {
            foreach ((int value, int count) in fields)
            {
                for (int b = count - 1; b >= 0; b--) bits.Add((value >> b & 1) != 0);
            }
        }

        public void Copy(ReadOnlySpan<byte> data, int from, int to)
        {
            for (int i = from; i < to; i++) bits.Add((data[i >> 3] >> (7 - (i & 7)) & 1) != 0);
        }

        public byte[] ToBytes()
        {
            byte[] bytes = new byte[(bits.Count + 7) / 8];
            for (int i = 0; i < bits.Count; i++)
            {
                if (bits[i]) bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
            return bytes;
        }
    }
}
