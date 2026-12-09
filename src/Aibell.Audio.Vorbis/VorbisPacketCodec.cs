namespace Aibell.Audio.Vorbis;

/// <summary>
/// A Vorbis track for <see cref="PacketTrackDecoder"/>, built from its three header packets (identification, comment, setup) as a container other
/// than Ogg carries them. After a reset the first packet only fills the overlap, so one packet of pre-roll makes a seek exact.
/// </summary>
internal sealed class VorbisPacketCodec : IPacketCodec
{
    private readonly VorbisIdentification identification;
    private readonly VorbisSetup setup;
    private readonly VorbisSynthesizer synthesizer;
    private readonly int modeBits;

    public VorbisPacketCodec(ReadOnlySpan<byte> identificationPacket, ReadOnlySpan<byte> commentPacket, ReadOnlySpan<byte> setupPacket)
    {
        if (!VorbisIdentification.IsIdentification(identificationPacket)) throw new InvalidDataException("The Vorbis identification header is missing.");
        identification = VorbisIdentification.Parse(identificationPacket);
        if (commentPacket.Length < 7 || commentPacket[0] != 3 || !commentPacket.Slice(1, 6).SequenceEqual("vorbis"u8)) throw new InvalidDataException("The Vorbis comment header is missing.");
        if (!VorbisSetup.IsSetup(setupPacket)) throw new InvalidDataException("The Vorbis setup header is missing.");
        setup = VorbisSetup.Parse(setupPacket, identification.Channels);
        synthesizer = new VorbisSynthesizer(identification, setup);
        modeBits = VorbisCodebook.Ilog(setup.Modes.Length - 1);
    }

    public int SampleRate => identification.SampleRate;

    public int Channels => identification.Channels;

    public int MaxPacketFrames => synthesizer.MaximumFrames;

    public int PreRollPackets => 1;

    public int PreRollFrames => 0;

    public void Reset() => synthesizer.Reset();

    public int Decode(ReadOnlySpan<byte> packet, Span<float> output)
    {
        int frames = synthesizer.Decode(packet);
        if (frames < 0) return -1;
        synthesizer.Output.AsSpan(0, frames * identification.Channels).CopyTo(output);
        return frames;
    }

    /// <summary>
    /// The block size of an audio packet, from its first bits (the packet type and the mode number), or 0 when it is not an audio packet. A packet
    /// gives a quarter of the previous block plus a quarter of its own (the first gives nothing).
    /// </summary>
    public int BlockSize(ReadOnlySpan<byte> start)
    {
        if (start.IsEmpty || (start[0] & 1) != 0) return 0;
        int mode = 0;
        for (int bit = 0; bit < modeBits; bit++)
        {
            int at = 1 + bit;
            if (at / 8 >= start.Length) return 0;
            mode |= (start[at / 8] >> (at % 8) & 1) << bit;
        }
        if (mode >= setup.Modes.Length) return 0;
        return setup.Modes[mode].LongBlock ? identification.BlockSize1 : identification.BlockSize0;
    }
}
