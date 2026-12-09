using System.Buffers.Binary;

namespace Aibell.Audio.Core.Tests;

public class Mp4SampleDescriptionsTests
{
    // An 'stsc' box's content: version and flags, entry count, then (first_chunk, samples_per_chunk, sample_description_index) runs.
    private static byte[] Stsc(params (uint First, uint PerChunk, uint Index)[] runs)
    {
        byte[] data = new byte[8 + runs.Length * 12];
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), (uint)runs.Length);
        for (int i = 0; i < runs.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8 + i * 12), runs[i].First);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12 + i * 12), runs[i].PerChunk);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16 + i * 12), runs[i].Index);
        }
        return data;
    }

    [Test]
    public void FromChunks_GivesEachSampleItsChunksEntry()
    {
        // Chunks 1 and 2 hold 2 samples of entry 1; chunk 3 holds 3 of entry 2; chunks 4 and 5 hold 1 of entry 1.
        byte[] stsc = Stsc((1, 2, 1), (3, 3, 2), (4, 1, 1));
        Assert.That(Mp4SampleDescriptions.FromChunks(stsc, 5, 9), Is.EqualTo(new[] { 1, 1, 1, 1, 2, 2, 2, 1, 1 }));
        // Samples past the table keep the last index; a shorter count stops early.
        Assert.That(Mp4SampleDescriptions.FromChunks(stsc, 5, 11), Is.EqualTo(new[] { 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1 }));
        Assert.That(Mp4SampleDescriptions.FromChunks(stsc, 5, 5), Is.EqualTo(new[] { 1, 1, 1, 1, 2 }));
        Assert.That(Mp4SampleDescriptions.FromChunks([], 0, 2), Is.EqualTo(new[] { 1, 1 }));
        Assert.That(Mp4SampleDescriptions.Used([2, 2, 1, 2, 3]), Is.EqualTo(new[] { 2, 1, 3 }));
    }
}
