using System.Buffers.Binary;

namespace Aibell.Audio.Aiff;

/// <summary>
/// Apple's IMA 4:1 ADPCM ('ima4' in AIFF-C), as Apple's Sound Manager documentation lays it out: 64 frames per packet, one 34-byte packet per
/// channel in turn. A packet starts with a big-endian 16-bit word whose top nine bits are the predictor (the low seven bits of the 16-bit
/// predictor are zero) and whose low seven bits are the step index, followed by 64 codes, low nibble first. The header word is state only; all
/// 64 samples come from the codes. The step decoding is <see cref="ImaAdpcm.Decode"/>.
/// </summary>
/// <remarks>
/// As in the reference decoder, a channel keeps its full-precision predictor and step index from the previous packet when the header agrees
/// with them (the same top nine predictor bits and the same index), and takes the header's otherwise. After a seek the first packet starts from
/// its header, so its low predictor bits may differ from an uninterrupted decode until a header disagrees.
/// </remarks>
internal sealed class Ima4Codec(int channels) : BlockCodec(channels, FramesPerPacket)
{
    public const int FramesPerPacket = 64;
    public const int PacketBytes = 34;

    private readonly ImaAdpcm[] states = new ImaAdpcm[channels];
    private bool carried;

    protected override void OnReset() => carried = false;

    public override int FramesIn(int bytes) => bytes >= PacketBytes * Channels ? FramesPerPacket : 0;

    protected override int Decode(ReadOnlySpan<byte> block, Span<short> output)
    {
        if (FramesIn(block.Length) == 0) return 0;
        int channels = Channels;
        for (int c = 0; c < channels; c++)
        {
            ReadOnlySpan<byte> packet = block.Slice(c * PacketBytes, PacketBytes);
            int header = BinaryPrimitives.ReadUInt16BigEndian(packet);
            if ((header & 0x7F) > 88) throw new InvalidDataException("An IMA4 packet has an invalid step index.");
            short predictor = (short)(header & 0xFF80);
            ref ImaAdpcm state = ref states[c];
            if (!carried || (state.Predictor & ~0x7F) != predictor || state.StepIndex != (header & 0x7F)) state = new ImaAdpcm(predictor, header & 0x7F);
            for (int i = 0; i < FramesPerPacket; i++)
            {
                int code = packet[2 + (i >> 1)] >> ((i & 1) * 4) & 0xF;
                output[i * channels + c] = state.Decode(code);
            }
        }
        carried = true;
        return FramesPerPacket;
    }
}
