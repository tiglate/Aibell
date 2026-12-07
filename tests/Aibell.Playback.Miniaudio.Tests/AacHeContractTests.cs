using Aibell.Audio.Aac;
using Aibell.Audio.Aac.Tests;
using Aibell.Playback.Core;
using NUnit.Framework;

namespace Aibell.Playback.Miniaudio.Tests;

/// <summary>
/// S2b through <see cref="AacPcmSource"/> (docs/he-aac-sbr-plan.md §5 S2b): format changes delivered without dropping PCM (P2), damaged AUs
/// concealed at the committed format (P4, P5), failed leading blocks that publish nothing (P6), the end of the stream (P15) and the AU-granular
/// ADTS seek index (P16). HE streams are LC fixtures with headerless SBR fills (upsample-only until the HF slices).
/// </summary>
[TestFixture]
public sealed class AacHeContractTests
{
    private static AacPcmSource Open(IEnumerable<byte[]> frames, uint deviceRate, bool transport = false) =>
        AacPcmSource.TryOpen(new MemoryStream(transport ? TestMpegTs.Mux([.. frames]) : HeStreams.Join(frames)), deviceRate, null,
            transport ? AacContainer.MpegTs : AacContainer.Adts, SbrHandling.Decode)!;

    private static float[] ReadAll(AacPcmSource source)
    {
        List<float> all = [];
        float[] buffer = new float[2 * 4096];
        int read;
        while ((read = source.Read(buffer, 4096)) > 0) all.AddRange(buffer.AsSpan(0, read * 2).ToArray());
        return [.. all];
    }

    [TestCase(48000u, 14880, false)]
    [TestCase(44100u, 13671, false)]
    [TestCase(48000u, 14880, true)]
    [TestCase(44100u, 13671, true)]
    public void Splice_22kTo24kCore_PresentsTheSumOfBothSegments(uint deviceRate, int expected, bool transport)
    {
        // Review G4 as ADTS and as MPEG-TS (the HLS path):
        // A = 3 AUs at 44100/2048, B = 4 AUs at 48000/2048: 3·2048/44100 + 4·2048/48000 = 0.309986 s (Review G4), not 7·2048/48000 = 0.29867 s.
        // At 48 kHz: ⌈6144·48000/44100⌉ + 8192 = 6688 + 8192; at 44.1 kHz: 6144 + ⌈8192·44100/48000⌉ = 6144 + 7527. The old converter is
        // played out to its last input frame before the new one starts, so nothing is lost at the switch.
        List<byte[]> frames = [.. HeStreams.He("rate_22050_mono").Take(3), .. HeStreams.He("rate_24000_mono").Take(4)];
        using AacPcmSource source = Open(frames, deviceRate, transport);

        float[] played = ReadAll(source);

        Assert.That(played.Length / 2, Is.EqualTo(expected));
        Assert.That((source.FormatChanges, source.ConverterRates), Is.EqualTo((1L, new List<int> { 44100, 48000 })));
    }

    [Test]
    public void Splice_Lc44kToHe22kCore_KeepsOneConverterAndDoublesTheAuDuration()
    {
        List<byte[]> frames = [.. HeStreams.Lc("rate_44100_mono").Take(3), .. HeStreams.He("rate_22050_mono").Take(4)];
        using AacPcmSource source = Open(frames, 44100);

        float[] played = ReadAll(source);

        Assert.That(played.Length / 2, Is.EqualTo(3 * 1024 + 4 * 2048));
        Assert.That((source.FormatChanges, source.ConverterRates), Is.EqualTo((1L, new List<int> { 44100 })));
    }

    [Test]
    public void DamagedAu_IsConcealedAtTheCommittedFormat_AndTheQmfTailDrainsIntoIt()
    {
        List<byte[]> he = HeStreams.He("rate_24000_mono");
        int k = HeStreams.FirstLongSce(he, 5);
        using AacPcmSource source = Open(he.Select((f, i) => i == k ? HeStreams.DamageMaxSfb(f) : f), 48000);

        float[] played = ReadAll(source);

        Assert.That(played.Length / 2, Is.EqualTo(he.Count * 2048), "frames × OutputFrameLength");
        Assert.That(source.Statistics.ConcealedFrames, Is.EqualTo(1));
        Assume.That(played.AsSpan(2 * 2048 * (k - 1), 2 * 2048).ToArray().Any(v => v != 0), "the frame before carries signal");
        Assert.That(played.AsSpan(2 * 2048 * k, 2 * 2048).ToArray().Any(v => v != 0), Is.True, "the concealed frame is not all zero");
    }

    [Test]
    public void ForbiddenLcPredictionFlag_KeepsPlaying()
    {
        List<byte[]> he = HeStreams.He("rate_24000_mono");
        int k = HeStreams.FirstLongSce(he, 5);
        using AacPcmSource source = Open(he.Select((f, i) => i == k ? HeStreams.SetPredictorFlag(f) : f), 48000);

        float[] played = ReadAll(source);

        Assert.That(played.Length / 2, Is.EqualTo(he.Count * 2048));
        Assert.That(source.Statistics.ConcealedFrames, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FailedLeadingBlocks_PublishNothing_AndCreateNoCoreRateConverter(bool transport)
    {
        List<byte[]> he = HeStreams.He("rate_24000_mono");
        int leading = HeStreams.FirstLongSce(he, 0) + 1;
        Assume.That(Enumerable.Range(0, leading - 1).All(i => !HeStreams.FirstSceIsLong(he[i])) && leading <= 3);
        // The first `leading` AUs: everything before the first long-window AU is dropped, and that AU is damaged.
        List<byte[]> frames = [HeStreams.DamageMaxSfb(he[leading - 1]), .. he.Skip(leading)];
        using AacPcmSource source = Open(frames, 48000, transport);

        float[] played = ReadAll(source);

        Assert.That(source.Statistics.PrecommitFailedBlocks, Is.EqualTo(1));
        Assert.That(source.ConverterRates, Is.EqualTo(new List<int> { 48000 }), "no resampler at the 24 kHz core rate");
        Assert.That(played.Length / 2, Is.EqualTo((frames.Count - 1) * 2048));
        Assert.That(source.Statistics.ConcealedFrames, Is.Zero);
    }

    [Test]
    public void EndOfStream_AtTheOutputRate_IsExactlyFramesTimesTheBlock()
    {
        List<byte[]> he = HeStreams.He("rate_24000_mono");
        using AacPcmSource source = Open(he, 48000);
        Assert.That(ReadAll(source).Length / 2, Is.EqualTo(he.Count * 2048));
    }

    [Test]
    public void EndOfStream_Resampled_ReleasesTheConvertersLastFrames()
    {
        // 44100 → 48000: ⌈N·1024·48000/44100⌉ frames, the converter's held-back kernel tail included.
        List<byte[]> lc = HeStreams.Lc("rate_44100_mono");
        using AacPcmSource source = Open(lc, 48000);
        long expected = (long)Math.Ceiling(lc.Count * 1024 * 48000.0 / 44100);
        Assert.That(ReadAll(source).Length / 2, Is.EqualTo(expected));
    }

    private static string WriteTemporary(IEnumerable<byte[]> frames)
    {
        string path = Path.Combine(Path.GetTempPath(), $"aibell-he-{Guid.NewGuid():N}.aac");
        File.WriteAllBytes(path, HeStreams.Join(frames));
        return path;
    }

    [Test]
    public void Seek_AcrossAnLcToHeSplice_LandsOnTheAuAtThatTime()
    {
        // A = 3 AUs LC 44.1 kHz (1024/44100 s each), B = HE with a 22.05 kHz core (1024/22050 s each). t = 3·1024/44100 + 2·1024/22050 is the
        // start of B's AU 2 (index 5); preroll is 2 AUs (SBR) from index 3, none from A; the first delivered frame is 44100/2048.
        List<byte[]> lc = HeStreams.Lc("rate_44100_mono");
        List<byte[]> he = HeStreams.He("rate_22050_mono");
        List<byte[]> frames = [.. lc.Take(3), .. he.Take(8)];
        string path = WriteTemporary(frames);
        try
        {
            using AacPcmSource source = AacPcmSource.TryOpen(File.OpenRead(path), 44100, null, AacContainer.Adts, SbrHandling.Decode)!;
            float[] full = ReadAll(source);
            long frame = 3 * 1024 + 2 * 2048; // device frames at 44100 = the same instant

            Assert.That(source.Seek(frame), Is.True);
            float[] rest = ReadAll(source);

            Assert.That(rest.Length / 2, Is.EqualTo((frames.Count - 5) * 2048));
            // Two AUs of SBR preroll rebuild the QMF state, so the samples continue as in uninterrupted playback.
            Assert.That(rest, Is.EqualTo(full.AsSpan(2 * (int)frame).ToArray()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase(2)]
    [TestCase(4)]
    public void Seek_IntoAMultiBlockFrame_LandsOnTheRequestedAu(int blocksPerFrame)
    {
        // 20 AUs of a 44.1 kHz mono core: 88200/2/2048, played at that rate so samples compare exactly.
        List<byte[]> he = [.. HeStreams.He("tns_long_44k_mono").Take(20)];
        string path = WriteTemporary(AacTestData.Regroup(he, blocksPerFrame, false));
        try
        {
            using AacPcmSource source = AacPcmSource.TryOpen(File.OpenRead(path), 88200, null, AacContainer.Adts, SbrHandling.Decode)!;
            float[] full = ReadAll(source);
            Assert.That(full.Length / 2, Is.EqualTo(20 * 2048));

            const int Target = 9; // a block in the middle of a frame for both groupings
            Assert.That(source.Seek(Target * 2048), Is.True);
            float[] rest = ReadAll(source);

            Assert.That(rest.Length / 2, Is.EqualTo((20 - Target) * 2048));
            Assert.That(rest, Is.EqualTo(full.AsSpan(2 * Target * 2048).ToArray()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // What the source should play: the frames decoded in order at the stream's output rate (no resampling), with the AUs in `concealed`
    // replaced by Conceal at the committed format.
    private static float[] Expected(List<byte[]> frames, HashSet<int> concealed)
    {
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        float[] mix = new float[2 * 2048];
        List<float> all = [];
        for (int i = 0; i < frames.Count; i++)
        {
            if (concealed.Contains(i)) decoder.Conceal(1);
            else
            {
                Assert.That(AdtsHeader.TryParse(frames[i], out AdtsHeader header), Is.True);
                decoder.Decode(header, frames[i].AsSpan(header.HeaderLength, header.FrameLength - header.HeaderLength));
            }
            int length = decoder.MixToStereo(mix);
            all.AddRange(mix.AsSpan(0, 2 * length).ToArray());
        }
        return [.. all];
    }

    [Test]
    public void HE_TrustedCrcMismatch_ConcealsAtCommittedFormat_AndCommitsNothingFromTheAu()
    {
        List<byte[]> he = HeStreams.He("rate_24000_mono");
        List<byte[]> protectedFrames = AacTestData.Regroup(he, 1, true, (frame, _, crc) => frame == 3 ? (ushort)(crc ^ 1) : crc);
        using AacPcmSource source = Open(protectedFrames, 48000);

        float[] played = ReadAll(source);

        AacStatistics s = source.Statistics;
        Assert.That((s.AdtsCrcMismatches, s.AdtsCrcSilencedBlocks, s.ConcealedFrames), Is.EqualTo((1L, 1L, 1L)));
        // Bit-exact with "decode 0-2, conceal, decode 4-": had AU 3 advanced any SBR state, the following AUs would differ.
        Assert.That(played, Is.EqualTo(Expected(he, new HashSet<int> { 3 })));
    }

    [Test]
    public void HE_CrcMismatchBeforeAnyBlockPassed_IsNotTrusted_AndPlays()
    {
        // Deviation from the plan's P6 variant: our CRC code has no reference stream, so a mismatch is only honoured once a block of the same
        // stream has passed (the LC rule). A bad first AU is counted and played.
        List<byte[]> he = HeStreams.He("rate_24000_mono");
        using AacPcmSource source = Open(AacTestData.Regroup(he, 1, true, (frame, _, crc) => frame == 0 ? (ushort)(crc ^ 1) : crc), 48000);

        float[] played = ReadAll(source);

        Assert.That((source.Statistics.AdtsCrcMismatches, source.Statistics.AdtsCrcSilencedBlocks), Is.EqualTo((1L, 0L)));
        Assert.That(played, Is.EqualTo(Expected(he, new HashSet<int>())));
    }

    [Test]
    public void AdtsCrc_UnverifiableInput_IsReported()
    {
        // More protected elements than the decoder tracks (64 CRC ranges): 70 empty data stream elements per block, so the CRC cannot be
        // checked. Such blocks are counted and played, never silenced.
        byte[] lc = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac", "rate_24000_mono.aac"));
        List<byte[]> crowded = SbrInjector.BeforeEnd(lc, _ => [.. Enumerable.Repeat(SbrInjector.EmptyDse(), 70), SbrInjector.Sbr()]);
        using AacPcmSource source = Open(AacTestData.Regroup(crowded, 1, true, (_, _, crc) => (ushort)(crc ^ 1)), 48000);

        float[] played = ReadAll(source);

        Assert.That((source.Statistics.AdtsCrcUnverifiable, source.Statistics.AdtsCrcMismatches), Is.EqualTo(((long)crowded.Count, 0L)));
        Assert.That(played, Is.EqualTo(Expected(crowded, new HashSet<int>())));
    }

    [TestCase(2)]
    [TestCase(4)]
    public void ProtectedMultiBlockFrames_WithSbrInEveryBlock_PlayLikeSingleBlocks(int blocksPerFrame)
    {
        List<byte[]> he = HeStreams.He("rate_24000_mono");
        using AacPcmSource source = Open(AacTestData.Regroup(he, blocksPerFrame, true), 48000);

        float[] played = ReadAll(source);

        Assert.That(source.Statistics.AdtsCrcMismatches, Is.Zero);
        Assert.That(played, Is.EqualTo(Expected(he, new HashSet<int>())));
    }

    [Test]
    public void ProtectedMultiBlockFrame_ABadMiddleBlock_ConcealsOnlyThatAu()
    {
        List<byte[]> he = HeStreams.He("rate_24000_mono");
        using AacPcmSource source = Open(AacTestData.Regroup(he, 4, true, (frame, block, crc) => frame == 0 && block == 1 ? (ushort)(crc ^ 1) : crc), 48000);

        float[] played = ReadAll(source);

        Assert.That((source.Statistics.AdtsCrcSilencedBlocks, source.Statistics.ConcealedFrames), Is.EqualTo((1L, 1L)));
        Assert.That(played, Is.EqualTo(Expected(he, new HashSet<int> { 1 })));
    }

    [Test]
    public void ProtectedMultiBlockFrame_ABadHeader_MakesTheWholeFrameUnavailable()
    {
        List<byte[]> he = HeStreams.He("rate_24000_mono");
        List<byte[]> frames = AacTestData.Regroup(he, 4, true);
        // Frame 1 holds AUs 4-6 (three blocks): header 7 bytes, two positions, then the header CRC.
        frames[1][7 + 2 * 2] ^= 1;
        using AacPcmSource source = Open(frames, 48000);

        float[] played = ReadAll(source);

        Assert.That(source.Statistics.ConcealedFrames, Is.EqualTo(3));
        Assert.That(played, Is.EqualTo(Expected(he, new HashSet<int> { 4, 5, 6 })));
    }
}
