namespace Aibell.Audio.Opus;

/// <summary>
/// The coded streams of one Opus track (RFC 7845 section 5.1.1): one decoder per stream, the coupled (stereo) streams first, put together into the
/// output channels by the channel mapping, surround layouts in WAVE order. Shared by the Ogg, MP4 and Matroska decoders.
/// </summary>
internal sealed class OpusMultistream
{
    private readonly OpusHead head;
    private readonly OpusDecoder[] decoders;
    private readonly float[][] streamPcm = [];
    private readonly bool direct;
    private readonly int[] waveOrder;

    // Sets up one decoder per coded stream: the coupled (stereo) streams come first, then the mono ones.
    public OpusMultistream(OpusHead layout)
    {
        head = layout;
        decoders = new OpusDecoder[layout.Streams];
        for (int i = 0; i < decoders.Length; i++) decoders[i] = new OpusDecoder(i < layout.Coupled ? 2 : 1);
        direct = layout.Streams == 1 && layout.Mapping.AsSpan().SequenceEqual(layout.Channels == 2 ? (byte[])[0, 1] : [0]);
        waveOrder = layout.Surround ? WaveOrder(layout.Channels) : [.. Enumerable.Range(0, layout.Channels)];
        if (!direct)
        {
            streamPcm = new float[layout.Streams][];
            for (int i = 0; i < streamPcm.Length; i++) streamPcm[i] = new float[OpusDecoder.MaxPacketFrames * (i < layout.Coupled ? 2 : 1)];
        }
    }

    public void Reset()
    {
        foreach (OpusDecoder decoder in decoders) decoder.Reset();
    }

    // Decodes the Opus packet in packetBuffer into pcm (interleaved, the output channel order). The packet of a multistream layout holds one self-delimited packet per stream, the last one plain.
    public int Decode(byte[] packetBuffer, int length, float[] pcm)
    {
        if (direct) return decoders[0].Decode(packetBuffer, 0, length, pcm, 0, OpusDecoder.MaxPacketFrames);
        int offset = 0;
        int frames = -1;
        for (int s = 0; s < decoders.Length; s++)
        {
            if (offset >= length) return -1;
            int decoded;
            if (s < decoders.Length - 1)
            {
                decoded = decoders[s].DecodeSelfDelimited(packetBuffer, offset, length - offset, out int used, streamPcm[s], 0, OpusDecoder.MaxPacketFrames);
                offset += used;
            }
            else decoded = decoders[s].Decode(packetBuffer, offset, length - offset, streamPcm[s], 0, OpusDecoder.MaxPacketFrames);
            if (decoded <= 0 || (frames >= 0 && decoded != frames)) return -1;
            frames = decoded;
        }
        Assemble(frames, pcm);
        return frames;
    }

    // Conceals a lost stretch in every stream.
    public int Conceal(int chunk, float[] pcm)
    {
        if (direct) return decoders[0].Decode(null, 0, 0, pcm, 0, chunk);
        int frames = chunk;
        for (int s = 0; s < decoders.Length; s++)
        {
            frames = decoders[s].Decode(null, 0, 0, streamPcm[s], 0, chunk);
            if (frames <= 0) return frames;
        }
        Assemble(frames, pcm);
        return frames;
    }

    // Interleaves the decoded streams into the output channels: channel c takes the stream channel the mapping table names (255 is silence), and
    // surround layouts are put in WAVE order.
    private void Assemble(int frames, float[] pcm)
    {
        int channels = head.Channels;
        int coupled = head.Coupled;
        for (int c = 0; c < channels; c++)
        {
            int target = waveOrder[c];
            int m = head.Mapping[c];
            if (m == 255)
            {
                for (int i = 0; i < frames; i++) pcm[i * channels + target] = 0f;
                continue;
            }
            int stream = m < 2 * coupled ? m / 2 : coupled + (m - 2 * coupled);
            int width = stream < coupled ? 2 : 1;
            int offset = stream < coupled ? m & 1 : 0;
            float[] source = streamPcm[stream];
            for (int i = 0; i < frames; i++) pcm[i * channels + target] = source[i * width + offset];
        }
    }

    // Vorbis channel order (which Ogg Opus uses for mapping family 1) to WAVE order: where channel c goes.
    private static int[] WaveOrder(int channels) => channels switch
    {
        3 => [0, 2, 1],
        5 => [0, 2, 1, 3, 4],
        6 => [0, 2, 1, 4, 5, 3],
        7 => [0, 2, 1, 5, 6, 4, 3],
        8 => [0, 2, 1, 6, 7, 4, 5, 3],
        _ => [.. Enumerable.Range(0, channels)]
    };

}

/// <summary>The identification header (RFC 7845 section 5.1) with the channel mapping.</summary>
internal readonly record struct OpusHead(int Channels, int PreSkip, float Gain, int Streams, int Coupled, byte[] Mapping, bool Surround)
{
    public static bool IsHead(ReadOnlySpan<byte> data) => data.Length >= 8 && data[..8].SequenceEqual("OpusHead"u8);

    public static OpusHead Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 19) throw new InvalidDataException("The Opus identification header is truncated.");
        if (data[8] >> 4 != 0) throw new NotSupportedException("Unsupported Opus header version.");
        int channels = data[9];
        int preSkip = data[10] | data[11] << 8;
        short gainQ8 = (short)(data[16] | data[17] << 8);
        float gain = (float)Math.Pow(10.0, gainQ8 / (20.0 * 256.0));
        int family = data[18];
        if (family == 0)
        {
            if (channels is not (1 or 2)) throw new InvalidDataException("Opus mapping family 0 carries one or two channels.");
            return new OpusHead(channels, preSkip, gain, 1, channels - 1, channels == 2 ? [0, 1] : [0], false);
        }
        if (family is not (1 or 255)) throw new NotSupportedException("Opus channel mapping families other than 0, 1 and 255 are not supported.");
        if (channels < 1 || (family == 1 && channels > 8)) throw new InvalidDataException("The Opus channel count does not fit the mapping family.");
        if (data.Length < 21 + channels) throw new InvalidDataException("The Opus channel mapping table is truncated.");
        int streams = data[19];
        int coupled = data[20];
        if (streams < 1 || coupled > streams || streams + coupled > 255) throw new InvalidDataException("The Opus stream counts are invalid.");
        byte[] mapping = data.Slice(21, channels).ToArray();
        foreach (byte entry in mapping)
        {
            if (entry != 255 && entry >= streams + coupled) throw new InvalidDataException("The Opus channel mapping names a missing stream.");
        }
        return new OpusHead(channels, preSkip, gain, streams, coupled, mapping, family == 1);
    }
}
