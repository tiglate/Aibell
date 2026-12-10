using Aibell.Audio.Alac;

namespace Aibell.Audio.Matroska;

/// <summary>A_ALAC blocks: each is one ALAC packet, decoded with the ALACSpecificConfig the track's private data holds.</summary>
internal sealed class AlacPacketCodec : IPacketCodec
{
    private readonly AlacFrameDecoder decoder;

    public AlacPacketCodec(ReadOnlySpan<byte> config)
    {
        decoder = new AlacFrameDecoder(config);
        MaxPacketFrames = decoder.Config.FrameLength;
    }

    public AlacConfig Config => decoder.Config;

    public int SampleRate => decoder.Config.SampleRate;

    public int Channels => decoder.Config.Channels;

    public int MaxPacketFrames { get; }

    // Every ALAC packet stands alone.
    public int PreRollPackets => 0;

    public int PreRollFrames => 0;

    public void Reset()
    {
    }

    public int Decode(ReadOnlySpan<byte> packet, Span<float> output)
    {
        try
        {
            return decoder.Decode(packet, output);
        }
        catch (InvalidDataException)
        {
            return -1;
        }
    }
}
