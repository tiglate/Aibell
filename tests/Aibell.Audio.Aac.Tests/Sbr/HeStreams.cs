namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// ADTS streams for the S2b format/state tests, built on the fly from the LC fixtures: HE variants (an SBR fill before END in every block, see
/// <see cref="SbrInjector"/>) and single-field corruptions at known bit positions of a mono frame's first SCE. Shared with the playback tests.
/// </summary>
internal static class HeStreams
{
    // Bit offsets inside the raw data block of a frame whose first element is an SCE (ISO/IEC 14496-3 Tables 4.4, 4.6): id 3, element tag 4,
    // global_gain 8, ics_reserved_bit 1, window_sequence 2, window_shape 1, then, for a long window, max_sfb 6 and predictor_data_present 1.
    private const int WindowSequenceBit = 3 + 4 + 8 + 1;
    private const int MaxSfbBit = WindowSequenceBit + 2 + 1;
    private const int PredictorFlagBit = MaxSfbBit + 6;

    private static string LcPath(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", "aac", name + ".aac");

    /// <summary>The ADTS frames of an LC fixture, unchanged.</summary>
    internal static List<byte[]> Lc(string name) => Split(File.ReadAllBytes(LcPath(name)));

    /// <summary>The ADTS frames of an LC fixture with a headerless SBR fill before END in every block (implicit SBR from block 0).</summary>
    internal static List<byte[]> He(string name) => SbrInjector.BeforeEnd(File.ReadAllBytes(LcPath(name)), _ => [SbrInjector.Sbr()]);

    internal static List<byte[]> Split(byte[] adts)
    {
        List<byte[]> frames = [];
        AdtsFrameReader reader = new();
        adts.CopyTo(reader.GetWriteBuffer());
        reader.Advance(adts.Length);
        reader.Complete();
        while (reader.TryRead(out _, out _)) frames.Add(reader.LastFrame.ToArray());
        return frames;
    }

    internal static byte[] Join(IEnumerable<byte[]> frames) => [.. frames.SelectMany(f => f)];

    private static int HeaderLength(byte[] frame) => (frame[1] & 1) == 0 ? 9 : 7;

    private static int ReadBits(byte[] frame, int bit, int width)
    {
        int value = 0;
        for (int i = 0; i < width; i++) value = value << 1 | frame[(bit + i) >> 3] >> (7 - ((bit + i) & 7)) & 1;
        return value;
    }

    private static byte[] WriteBits(byte[] frame, int bit, int width, int value)
    {
        byte[] copy = (byte[])frame.Clone();
        for (int i = 0; i < width; i++)
        {
            int at = bit + i, mask = 0x80 >> (at & 7);
            if ((value >> (width - 1 - i) & 1) != 0) copy[at >> 3] |= (byte)mask;
            else copy[at >> 3] &= (byte)~mask;
        }
        return copy;
    }

    /// <summary>True when the frame's first element is an SCE with a long window (so max_sfb and predictor_data_present sit at fixed bits).</summary>
    internal static bool FirstSceIsLong(byte[] frame)
    {
        int start = 8 * HeaderLength(frame);
        return ReadBits(frame, start, 3) == 0 && ReadBits(frame, start + WindowSequenceBit, 2) != 2;
    }

    /// <summary>The first index ≥ <paramref name="from"/> whose frame has a long-window first SCE.</summary>
    internal static int FirstLongSce(List<byte[]> frames, int from) => Enumerable.Range(from, frames.Count - from).First(i => FirstSceIsLong(frames[i]));

    /// <summary>A copy with max_sfb of the first SCE set to 63, more bands than any rate has: the block fails before any later element.</summary>
    internal static byte[] DamageMaxSfb(byte[] frame) => WriteBits(frame, 8 * HeaderLength(frame) + MaxSfbBit, 6, 63);

    /// <summary>A copy with predictor_data_present set in the first SCE (forbidden in AAC-LC, P5).</summary>
    internal static byte[] SetPredictorFlag(byte[] frame) => WriteBits(frame, 8 * HeaderLength(frame) + PredictorFlagBit, 1, 1);

    /// <summary>A copy with the ADTS profile field set to <paramref name="profile"/> (audio object type − 1).</summary>
    internal static byte[] SetProfile(byte[] frame, int profile) => WriteBits(frame, 16, 2, profile);

    /// <summary>A copy with the ADTS ID bit set to <paramref name="mpeg2"/> (1 = MPEG-2).</summary>
    internal static byte[] SetMpegId(byte[] frame, bool mpeg2) => WriteBits(frame, 12, 1, mpeg2 ? 1 : 0);
}
