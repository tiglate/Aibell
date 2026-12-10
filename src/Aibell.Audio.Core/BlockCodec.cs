namespace Aibell.Audio;

/// <summary>
/// A codec that packs a fixed number of frames into each block of the container's block size, every block decodable on its own (the ADPCM
/// family). It keeps the frames of the last block it decoded; the WAVE and AIFF-C readers feed it whole blocks and take frames out, and seek by
/// starting at a block and skipping into it.
/// </summary>
public abstract class BlockCodec
{
    private readonly short[] pcm;
    private int frames;
    private int offset;
    private long pendingSkip;

    protected BlockCodec(int channels, int framesPerBlock)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(framesPerBlock, 1);
        Channels = channels;
        FramesPerBlock = framesPerBlock;
        pcm = new short[framesPerBlock * channels];
    }

    public int Channels { get; }

    /// <summary>The frames a full block holds.</summary>
    public int FramesPerBlock { get; }

    /// <summary>
    /// Blocks to decode and drop before the one a seek lands in, for a codec whose state carries from block to block (0 for blocks that decode
    /// on their own).
    /// </summary>
    public virtual int PreRollBlocks => 0;

    /// <summary>Frames of the current block not taken yet.</summary>
    public int Available => frames - offset;

    /// <summary>The frames a block of <paramref name="bytes"/> bytes holds (a file's last block may be short); 0 when it is too short for its header.</summary>
    public abstract int FramesIn(int bytes);

    /// <summary>Decodes one block into interleaved 16-bit samples (room for FramesIn(block.Length) frames) and returns the frame count.</summary>
    protected abstract int Decode(ReadOnlySpan<byte> block, Span<short> output);

    /// <summary>Drops the current block; the next <paramref name="skipFrames"/> decoded frames are discarded (a seek into a block).</summary>
    public void Reset(long skipFrames = 0)
    {
        frames = offset = 0;
        pendingSkip = skipFrames;
        OnReset();
    }

    /// <summary>Forgets state carried from one block to the next (the next block is not the one after the last).</summary>
    protected virtual void OnReset()
    {
    }

    /// <summary>Decodes <paramref name="block"/>; false when it holds no frames (the data ended inside a block header).</summary>
    public bool Load(ReadOnlySpan<byte> block)
    {
        frames = Decode(block, pcm);
        offset = 0;
        if (frames == 0) return false;
        int skip = (int)Math.Min(pendingSkip, frames);
        offset = skip;
        pendingSkip -= skip;
        return true;
    }

    /// <summary>Copies up to <paramref name="maxFrames"/> frames of the current block to <paramref name="destination"/> as floats in ±1.</summary>
    public int Take(Span<float> destination, int maxFrames)
    {
        int count = Math.Min(maxFrames, Available);
        ReadOnlySpan<short> source = pcm.AsSpan(offset * Channels, count * Channels);
        for (int i = 0; i < source.Length; i++) destination[i] = source[i] * (1f / 32768f);
        offset += count;
        return count;
    }
}
