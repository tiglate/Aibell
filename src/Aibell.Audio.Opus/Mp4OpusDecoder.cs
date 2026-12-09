using System.Buffers.Binary;

namespace Aibell.Audio.Opus;

/// <summary>
/// Opus in MP4 (the Opus encapsulation in ISO base media files: an 'Opus' sample entry with a 'dOps' box). The 'dOps' fields are the Ogg Opus
/// identification header's, big-endian, so mono, stereo and the multistream families 1 and 255 play as in Ogg. The presentation comes from the
/// edit list when it has a single media edit (its media_time covers the pre-skip, its duration ends the audio); without one, the pre-skip of
/// 'dOps' is dropped and the media plays to its end. Output is 48 kHz, in the WAVE channel order. Fragmented files play
/// their fragments' samples after the sample table's; a fragment sample without a duration is measured from its packet's TOC.
/// </summary>
public static class Mp4OpusDecoder
{
    private static readonly uint OpusEntry = Mp4AudioTrack.Tag("Opus");

    /// <summary>Opens the first Opus track of an MP4 file (seekable). Throws <see cref="NotSupportedException"/> when the file has none.</summary>
    public static IAudioDecoder Open(Stream stream)
    {
        Mp4AudioTrack track = Mp4AudioTrack.Read(stream, type => type == OpusEntry);
        OpusHead head = OpusHead.Parse(ReadDops(track.Entry));
        long[] starts = new long[track.Offsets.Length + 1];
        Span<byte> toc = stackalloc byte[2];
        for (int i = 0; i < track.Durations.Length; i++)
        {
            long frames = Scale(track.Durations[i], track.MediaTimescale);
            if (frames == 0 && track.Sizes[i] > 0)
            {
                // A fragment sample with no duration anywhere (trun, tfhd, trex): the packet's TOC and frame count say how long it is.
                stream.Seek(track.Offsets[i], SeekOrigin.Begin);
                int read = stream.ReadAtLeast(toc[..Math.Min(2, track.Sizes[i])], 1, throwOnEndOfStream: false);
                frames = Math.Max(0, OpusDecoder.PacketSamples(toc[..read]));
            }
            starts[i + 1] = starts[i] + frames;
        }
        long mediaEnd = starts[^1];

        long start = head.PreSkip, length = mediaEnd - head.PreSkip;
        Mp4EditListEntry[] media = [.. track.Edits.Where(e => e.MediaTime >= 0)];
        if (track.Edits.Length == 1 && media.Length == 1 && media[0].RateInteger == 1 && media[0].RateFraction == 0 && track.MovieTimescale != 0)
        {
            start = Scale(media[0].MediaTime, track.MediaTimescale);
            length = media[0].SegmentDuration == 0 ? mediaEnd - start : Scale(media[0].SegmentDuration, track.MovieTimescale);
        }
        return new PacketTrackDecoder(stream, new OpusPacketCodec(head), track.Offsets, track.Sizes, starts, start, length);
    }

    // Ticks at a track's time scale to 48 kHz frames, to the nearest frame.
    private static long Scale(long ticks, uint timescale) =>
        timescale == OpusDecoder.SampleRate ? ticks : (long)Math.Round((double)ticks * OpusDecoder.SampleRate / timescale, MidpointRounding.ToEven);

    // The 'Opus' sample entry: the audio sample entry fields (28 bytes), then its boxes, 'dOps' among them. 'dOps' holds Version (0),
    // OutputChannelCount, PreSkip, InputSampleRate, OutputGain, ChannelMappingFamily and, for families other than 0, StreamCount, CoupledCount
    // and the mapping: an Ogg identification header without its magic and version, big-endian. It is rewritten as one for OpusHead.Parse.
    private static byte[] ReadDops(byte[] entry)
    {
        int position = 28;
        while (entry.Length - position >= 8)
        {
            int size = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(entry.AsSpan(position)), int.MaxValue);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(entry.AsSpan(position + 4));
            if (size < 8 || size > entry.Length - position) break;
            if (type == Mp4AudioTrack.Tag("dOps"))
            {
                ReadOnlySpan<byte> dops = entry.AsSpan(position + 8, size - 8);
                if (dops.Length < 11) throw new InvalidDataException("The 'dOps' box is truncated.");
                if (dops[0] != 0) throw new NotSupportedException("Unsupported 'dOps' version.");
                byte[] head = new byte[8 + dops.Length];
                "OpusHead"u8.CopyTo(head);
                head[8] = 1;
                head[9] = dops[1];
                BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), BinaryPrimitives.ReadUInt16BigEndian(dops[2..]));
                BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), BinaryPrimitives.ReadUInt32BigEndian(dops[4..]));
                BinaryPrimitives.WriteInt16LittleEndian(head.AsSpan(16), BinaryPrimitives.ReadInt16BigEndian(dops[8..]));
                dops[10..].CopyTo(head.AsSpan(18));
                return head;
            }
            position += size;
        }
        throw new InvalidDataException("The Opus sample entry has no 'dOps' box.");
    }
}
