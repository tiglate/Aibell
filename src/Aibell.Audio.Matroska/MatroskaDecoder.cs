using Aibell.Audio.Opus;
using Aibell.Audio.Vorbis;

namespace Aibell.Audio.Matroska;

/// <summary>
/// Plays the first Opus or Vorbis audio track of a Matroska (.mka, .mkv) or WebM file, from the Matroska codec mappings: A_OPUS carries the Ogg Opus
/// identification header as its private data (its pre-skip is dropped, which CodecDelay restates), A_VORBIS the three Vorbis headers Xiph-laced.
/// The DiscardPadding of the last block trims the end, as the granule position does in Ogg. Output is in the WAVE channel order; Opus at 48 kHz,
/// Vorbis at its own rate. Seeking is exact for Vorbis and decodes 160 ms of pre-roll for Opus. The file is scanned once when it is opened.
/// </summary>
public static class MatroskaDecoder
{
    /// <summary>True when the bytes start an EBML document, as Matroska and WebM files do.</summary>
    public static bool Sniff(ReadOnlySpan<byte> head) => MatroskaTrack.Sniff(head);

    /// <summary>
    /// Opens a Matroska or WebM file (seekable, positioned at its start). Throws <see cref="NotSupportedException"/> when it holds no Opus or Vorbis
    /// track and <see cref="InvalidDataException"/> when it is damaged.
    /// </summary>
    public static IAudioDecoder Open(Stream stream)
    {
        MatroskaTrack track = MatroskaTrack.Read(stream);
        long[] offsets = [.. track.Offsets];
        int[] sizes = [.. track.Sizes];
        long[] starts = new long[offsets.Length + 1];
        IPacketCodec codec;
        long presentStart = 0;
        int firstVorbisBlock = 0;
        if (track.CodecId == "A_OPUS")
        {
            OpusPacketCodec opus = new(OpusHead.Parse(track.Private));
            codec = opus;
            Span<byte> head = stackalloc byte[2];
            for (int i = 0; i < offsets.Length; i++)
            {
                head[0] = (byte)(track.Starts[i] >> 8);
                head[1] = (byte)track.Starts[i];
                starts[i + 1] = starts[i] + Math.Max(0, OpusPacketCodec.PacketFrames(head));
            }
            presentStart = opus.Head.PreSkip;
        }
        else
        {
            (byte[] identification, byte[] comment, byte[] setup) = SplitVorbisHeaders(track.Private);
            VorbisPacketCodec vorbis = new(identification, comment, setup);
            codec = vorbis;
            Span<byte> head = stackalloc byte[2];
            int previous = 0;
            int firstBlock = 0;
            for (int i = 0; i < offsets.Length; i++)
            {
                head[0] = (byte)(track.Starts[i] >> 8);
                head[1] = (byte)track.Starts[i];
                int block = vorbis.BlockSize(head);
                long frames = 0;
                if (block > 0)
                {
                    if (previous > 0) frames = previous / 4 + block / 4;
                    else firstBlock = block;
                    previous = block;
                }
                starts[i + 1] = starts[i] + frames;
            }
            // The block timeline DiscardPadding is measured on gives the first packet half its block (as if the one before it were as long), though
            // it only primes the overlap and plays nothing (Vorbis I section 4.3.8): that half is not in the decoded audio.
            firstVorbisBlock = firstBlock;
        }
        long padding = (long)Math.Round(track.EndPaddingNanoseconds * (double)codec.SampleRate / 1e9, MidpointRounding.ToEven);
        long length = starts[^1] - presentStart - Math.Max(0, padding - firstVorbisBlock / 2);
        return new PacketTrackDecoder(stream, codec, offsets, sizes, starts, presentStart, length, track.Prefix.Length == 0 ? null : track.Prefix);
    }

    // A_VORBIS private data: the number of packets less one (2), the sizes of the first two Xiph-laced, then the three packets.
    private static (byte[], byte[], byte[]) SplitVorbisHeaders(byte[] data)
    {
        if (data.Length < 3 || data[0] != 2) throw new InvalidDataException("The Matroska Vorbis headers are damaged.");
        int position = 1;
        int[] sizes = new int[2];
        for (int i = 0; i < 2; i++)
        {
            int b;
            do
            {
                if (position >= data.Length) throw new InvalidDataException("The Matroska Vorbis headers are damaged.");
                b = data[position++];
                sizes[i] += b;
            } while (b == 255);
        }
        if (data.Length - position < sizes[0] + sizes[1]) throw new InvalidDataException("The Matroska Vorbis headers are damaged.");
        byte[] identification = data[position..(position + sizes[0])];
        byte[] comment = data[(position + sizes[0])..(position + sizes[0] + sizes[1])];
        byte[] setup = data[(position + sizes[0] + sizes[1])..];
        return (identification, comment, setup);
    }
}
