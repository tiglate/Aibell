namespace Aibell.Audio.Opus;

/// <summary>
/// An Opus track for <see cref="PacketTrackDecoder"/>: the streams the identification header describes, with its output gain applied. Seeking
/// decodes 160 ms before the target: RFC 7845 section 4.6 asks for at least 80 ms, but the energy state then still differs audibly at times
/// (24 dB SNR measured), which the Ogg decoder hides by restarting at a page boundary; 160 ms gives over 45 dB.
/// </summary>
internal sealed class OpusPacketCodec : IPacketCodec
{
    private readonly OpusMultistream multistream;
    private readonly float gain;
    private readonly float[] pcm;
    private byte[] buffer = new byte[4096];

    public OpusPacketCodec(OpusHead head)
    {
        Head = head;
        multistream = new OpusMultistream(head);
        gain = head.Gain;
        pcm = new float[OpusDecoder.MaxPacketFrames * head.Channels];
    }

    public OpusHead Head { get; }

    public int SampleRate => OpusDecoder.SampleRate;

    public int Channels => Head.Channels;

    public int MaxPacketFrames => OpusDecoder.MaxPacketFrames;

    public int PreRollPackets => 1;

    public int PreRollFrames => 7680;

    public void Reset() => multistream.Reset();

    public int Decode(ReadOnlySpan<byte> packet, Span<float> output)
    {
        if (packet.Length == 0) return -1;
        if (packet.Length > buffer.Length) buffer = new byte[packet.Length];
        packet.CopyTo(buffer);
        int frames = multistream.Decode(buffer, packet.Length, pcm);
        if (frames <= 0) return -1;
        Span<float> target = output[..(frames * Head.Channels)];
        pcm.AsSpan(0, target.Length).CopyTo(target);
        if (gain != 1f)
        {
            for (int i = 0; i < target.Length; i++) target[i] *= gain;
        }
        return frames;
    }

    /// <summary>The frames (48 kHz) a packet holds, from its first two bytes (the TOC and, for code 3, the frame count), or −1.</summary>
    public static int PacketFrames(ReadOnlySpan<byte> start) => OpusDecoder.PacketSamples(start);
}
