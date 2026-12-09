namespace Aibell.Audio.Alac.Tests;

/// <summary>
/// A track that switches sample entries (tests/fixtures/alac-splice.py): Apple's 1000-frame stream with its cookie, then its 16384-frame stream
/// with another, as two entries of one track; in the sample table (chunk 2 names entry 2) and as movie fragments whose 'tfhd' names the entry.
/// </summary>
public class AlacSampleEntryTests
{
    private static int[] Expected() => [.. AlacFixtureTests.Reference("a16_stereo_frame1000", apple: true), .. AlacFixtureTests.Reference("a16_stereo_frame16384", apple: true)];

    [TestCase("a16_stereo_switch")]
    [TestCase("a16_stereo_switch_frag")]
    public void EachPacket_DecodesWithItsOwnCookie(string name)
    {
        int[] reference = Expected();
        using AlacDecoder decoder = AlacDecoder.Open(File.OpenRead(AlacFixtureTests.ApplePath(name + ".m4a")));
        Assert.That((decoder.SampleRate, decoder.Channels), Is.EqualTo((44100, 2)));
        Assert.That(decoder.TotalFrames, Is.EqualTo(45300));
        int[] decoded = AlacFixtureTests.ToInteger(AlacFixtureTests.DecodeAll(decoder, 777), 16);
        Assert.That(decoded, Has.Length.EqualTo(reference.Length));
        for (int i = 0; i < reference.Length; i++)
        {
            if (decoded[i] != reference[i] >> 16) Assert.Fail($"Sample {i} (frame {i / 2}): {decoded[i]} instead of {reference[i] >> 16}.");
        }
    }

    [TestCase("a16_stereo_switch")]
    [TestCase("a16_stereo_switch_frag")]
    public void Seek_AcrossTheSwitch_LandsOnTheExactFrame(string name)
    {
        int[] reference = Expected();
        using AlacDecoder decoder = AlacDecoder.Open(File.OpenRead(AlacFixtureTests.ApplePath(name + ".m4a")));
        float[] buffer = new float[2 * 700];
        foreach (long target in new long[] { 5299, 5300, 4999, 30000, 0, 45299, 5301 })
        {
            Assert.That(decoder.Seek(target), Is.True, $"seek {target}");
            int got = decoder.Read(buffer, 700);
            Assert.That(got, Is.EqualTo((int)Math.Min(700, 45300 - target)), $"seek {target}");
            int[] decoded = AlacFixtureTests.ToInteger(buffer.AsSpan(0, got * 2).ToArray(), 16);
            for (int i = 0; i < decoded.Length; i++)
            {
                if (decoded[i] != reference[target * 2 + i] >> 16) Assert.Fail($"Seek {target}: sample {i} differs.");
            }
        }
    }
}
