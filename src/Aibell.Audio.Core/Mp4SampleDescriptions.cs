using System.Buffers.Binary;

namespace Aibell.Audio;

/// <summary>
/// Which sample entry of a track's sample description box ('stsd') each sample uses (ISO/IEC 14496-12 8.7.4): the sample-to-chunk table gives a
/// sample_description_index per run of chunks, counted from 1. A track that switches between entries decodes each sample with its own entry.
/// </summary>
public static class Mp4SampleDescriptions
{
    /// <summary>
    /// The 1-based sample_description_index of each of the first <paramref name="count"/> samples, from the content of an 'stsc' box (after its box
    /// header) and the number of chunks the chunk offset table lists. Samples the table does not reach get the last index it gives (1 when empty).
    /// </summary>
    public static int[] FromChunks(ReadOnlySpan<byte> stsc, long chunkCount, int count)
    {
        int[] indices = new int[count];
        int sample = 0, index = 1;
        if (stsc.Length >= 8)
        {
            long runs = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(stsc[4..]), (stsc.Length - 8) / 12);
            for (int run = 0; run < runs && sample < count; run++)
            {
                uint firstChunk = BinaryPrimitives.ReadUInt32BigEndian(stsc[(8 + run * 12)..]);
                uint perChunk = BinaryPrimitives.ReadUInt32BigEndian(stsc[(12 + run * 12)..]);
                index = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(stsc[(16 + run * 12)..]), int.MaxValue);
                long lastChunk = run + 1 < runs ? BinaryPrimitives.ReadUInt32BigEndian(stsc[(8 + (run + 1) * 12)..]) - 1L : chunkCount;
                for (long chunk = Math.Max(1, firstChunk); chunk <= Math.Min(lastChunk, chunkCount) && sample < count; chunk++)
                {
                    for (uint i = 0; i < perChunk && sample < count; i++) indices[sample++] = index;
                }
            }
        }
        for (; sample < count; sample++) indices[sample] = index;
        return indices;
    }

    /// <summary>The distinct indices in use, in order of first use.</summary>
    public static int[] Used(IEnumerable<int> indices) => [.. indices.Distinct()];
}
