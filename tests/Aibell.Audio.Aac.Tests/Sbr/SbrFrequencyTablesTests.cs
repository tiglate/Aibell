using System.Collections.Concurrent;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// S3 frequency tables, patches and limiter (docs/he-aac-sbr-plan.md S3): internal-rate rows, worked examples from the errata (§5.3, Table 7),
/// forced failures per requirement, the Fig 4.41 branches and an exhaustive sweep of every header at every internal rate.
/// </summary>
[TestFixture]
public sealed class SbrFrequencyTablesTests
{
    private static SbrHeader H(int start, int stop, int freqScale, int alterScale, int xover, int noiseBands, int limiterBands = 2) =>
        new(0, start, stop, xover, freqScale, alterScale, noiseBands, limiterBands, 2, 1, 1);

    private static SbrFrequencyTables Build(int fs, SbrHeader header, out SbrInvalidReason failure)
    {
        SbrFrequencyTables tables = new();
        failure = tables.TryBuild(fs, header);
        return tables;
    }

    private static int[] Slice(int[] table, int count) => table[..(count + 1)];

    [TestCase(16000, 24, 48)]
    [TestCase(22050, 17, 35)]
    [TestCase(24000, 16, 32)]
    [TestCase(32000, 16, 32)]
    [TestCase(44100, 12, 23)]
    [TestCase(48000, 11, 21)]
    [TestCase(64000, 10, 20)] // the 5000/10000 rows at 64000 (ISO-literal), with the 44.1-64k offset row
    [TestCase(88200, 7, 15)]
    [TestCase(96000, 7, 13)]
    [TestCase(128000, 5, 10)]
    [TestCase(176400, 4, 7)]
    [TestCase(192000, 3, 7)]
    public void StartAndStopMinimums_ForEveryInternalRate(int fs, int startMin, int stopMin)
    {
        Assert.That(SbrFrequencyTables.Minimums(fs), Is.EqualTo((startMin, stopMin)));
    }

    [TestCase(16000, -8)]
    [TestCase(22050, -5)]
    [TestCase(24000, -5)]
    [TestCase(32000, -6)]
    [TestCase(44100, -4)]
    [TestCase(48000, -4)]
    [TestCase(64000, -4)]
    [TestCase(88200, -2)]
    [TestCase(192000, -2)]
    public void K0_UsesTheOffsetRowOfTheRate(int fs, int firstOffset)
    {
        SbrFrequencyTables tables = Build(fs, H(0, 15, 2, 1, 0, 2), out _);
        Assert.That(tables.K0, Is.EqualTo(SbrFrequencyTables.Minimums(fs).StartMin + firstOffset));
    }

    [Test]
    public void K2_ForStop14And15_IsTwiceAndThriceK0CappedAt64()
    {
        Assert.That(Build(48000, H(4, 14, 0, 0, 0, 2), out _).K2, Is.EqualTo(24)); // k0 12
        Assert.That(Build(48000, H(4, 15, 0, 0, 0, 2), out _).K2, Is.EqualTo(36));
        Assert.That(Build(16000, H(15, 15, 0, 0, 0, 2), out _).K2, Is.EqualTo(64)); // k0 31
    }

    [Test]
    public void ARateOutsideTheGrid_FailsWithoutThrowing()
    {
        Build(50000, H(5, 9, 2, 1, 0, 2), out SbrInvalidReason failure);
        Assert.That(failure, Is.EqualTo(SbrInvalidReason.UnsupportedInternalRate));
    }

    [Test]
    public void WorkedExample_44100_5_9()
    {
        SbrFrequencyTables t = Build(44100, H(5, 9, 2, 1, 0, 2), out SbrInvalidReason failure);

        Assert.That(failure, Is.EqualTo(SbrInvalidReason.None));
        Assert.That(Slice(t.Master, t.NMaster), Is.EqualTo(new[] { 14, 15, 16, 17, 18, 19, 20, 22, 24, 26, 28, 30, 33, 36, 39, 43, 47 }));
        Assert.That(Slice(t.Low, t.NLow), Is.EqualTo(new[] { 14, 16, 18, 20, 24, 28, 33, 39, 47 }));
        Assert.That(Slice(t.Noise, t.NQ), Is.EqualTo(new[] { 14, 18, 28, 47 }));
        Assert.That((t.Kx, t.M, t.SixPatches), Is.EqualTo((14, 33, false)));
    }

    [Test]
    public void WorkedExample_48000_7_10_Xover1_KeepsItsGeometryWhenTooWide()
    {
        // k2 − k0 = 49 − 16 = 33 exceeds the 32 bins Errata Table 6 allows from 48 kHz: refused, but the geometry layer is still built.
        SbrFrequencyTables t = Build(48000, H(7, 10, 2, 1, 1, 2), out SbrInvalidReason failure);

        Assert.That((failure, t.NHigh), Is.EqualTo((SbrInvalidReason.MasterTooWide, 15)));
        Assert.That(Slice(t.Low, t.NLow), Is.EqualTo(new[] { 16, 17, 19, 22, 26, 30, 35, 41, 49 }));
        Assert.That(Slice(t.Noise, t.NQ), Is.EqualTo(new[] { 16, 19, 30, 49 }));
    }

    [Test]
    public void ErrataSection53_WorkedExample()
    {
        // startMin = NINT(4000·128/48000) = 11, offset[4] = 1 → k0 = 12; k2 = min(64, 2·12) = 24; numBands = 2·INT(12/2) = 12;
        // NQ = NINT(2·log2(24/12)) = 2; noise indices 0, 3, 6.
        SbrFrequencyTables t = Build(48000, H(4, 14, 0, 0, 0, 2, limiterBands: 0), out SbrInvalidReason failure);

        Assert.That((failure, t.K0, t.K2, t.NHigh), Is.EqualTo((SbrInvalidReason.None, 12, 24, 12)));
        Assert.That(Slice(t.High, t.NHigh), Is.EqualTo(Enumerable.Range(12, 13).ToArray()));
        Assert.That(Slice(t.Low, t.NLow), Is.EqualTo(new[] { 12, 14, 16, 18, 20, 22, 24 }));
        Assert.That(Slice(t.Noise, t.NQ), Is.EqualTo(new[] { 12, 18, 24 }));
        Assert.That(Slice(t.Limiter, t.NL), Is.EqualTo(new[] { 12, 24 }));
        Assert.That(t.Kx * 48000 / 128, Is.EqualTo(4500), "crossover in Hz");
    }

    [Test]
    public void ErrataTable7_SixPatchExample_IsAccepted()
    {
        // startMin = NINT(4000·128/32000) = 16, offset −6 → k0 = 10; stop 10 → k2 = 55; numBands = 2·INT(45/2) = 44, k2Diff = 1 → last vDk 2.
        // goalSb = NINT(2.048e6/32000) = 64 ≥ kx + M, so the search starts at NMaster.
        SbrFrequencyTables t = Build(32000, H(0, 10, 0, 0, 0, 2), out SbrInvalidReason failure);

        Assert.That((failure, t.K0, t.K2, t.NMaster, t.Kx, t.M), Is.EqualTo((SbrInvalidReason.None, 10, 55, 44, 10, 45)));
        Assert.That(Slice(t.Master, t.NMaster), Is.EqualTo(Enumerable.Range(10, 44).Append(55).ToArray()));
        Assert.That(t.NumPatches, Is.EqualTo(6));
        Assert.That(t.PatchStartSubband, Is.EqualTo(new[] { 2, 2, 2, 2, 2, 4 }));
        Assert.That(t.PatchNumSubbands, Is.EqualTo(new[] { 8, 8, 8, 8, 8, 5 }));
        Assert.That(t.SixPatches, Is.True, "conformance flag only");
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void ErrataTable7_LimiterHoldsEachSharedPatchBorderOnce(int limiterBands)
    {
        SbrFrequencyTables t = Build(32000, H(0, 10, 0, 0, 0, 2, limiterBands), out _);
        int[] lim = Slice(t.Limiter, t.NL);

        Assert.That(t.NLow, Is.EqualTo(22));
        Assert.That(Slice(t.PatchBorders, t.NumPatches), Is.EqualTo(new[] { 10, 18, 26, 34, 42, 50, 55 }));
        Assert.That(lim, Is.Ordered.Ascending.And.Unique);
        Assert.That((lim[0], lim[^1]), Is.EqualTo((10, 55)));
        foreach (int border in new[] { 18, 26, 34, 42, 50 }) Assert.That(lim.Count(v => v == border), Is.LessThanOrEqualTo(1));
    }

    [Test]
    public void ADiscardedFinalPatch_KeepsTheTopLimiterBorder()
    {
        // 16 kHz grid, start 6, stop 15, xover 6: kx = 32, M = 32; Fig 4.48 builds patches of 10, 20 and 2 bins and drops the last (< 3),
        // so the patches end at 62. The literal Fig 4.41 would then drop 64 as an ordinary border (leaving 32, 42, 56); Errata C5 still adjusts
        // 56-63, so 64 stays and the close 56 goes instead.
        SbrFrequencyTables t = Build(16000, H(6, 15, 0, 1, 6, 2), out SbrInvalidReason failure);
        t.BuildLimiter(1);

        Assert.That((failure, t.Kx, t.M, t.NumPatches), Is.EqualTo((SbrInvalidReason.None, 32, 32, 2)));
        Assert.That(Slice(t.PatchBorders, t.NumPatches), Is.EqualTo(new[] { 32, 42, 62 }));
        Assert.That(Slice(t.Limiter, t.NL), Is.EqualTo(new[] { 32, 42, 64 }));
    }

    [Test]
    public void TooManyPatches_FailsWithoutWritingASeventh()
    {
        // (a) FsSBR 64000, start 0, stop 5, freq_scale 0, alter 0, xover 0: k0 6, k2 31, kx 6, M 25, goalSb 32 ≥ kx + M; six patches
        // [4,4,4,4,4,3] do not reach 31. Every other requirement passes (width 25 ≤ 32, NQ = NINT(2·log2(31/6)) = 5).
        SbrFrequencyTables a = Build(64000, H(0, 5, 0, 0, 0, 2), out SbrInvalidReason failureA);
        Assert.That((failureA, a.K0, a.K2, a.Kx, a.M, a.NQ), Is.EqualTo((SbrInvalidReason.TooManyPatches, 6, 31, 6, 25, 5)));
        Assert.That(a.PatchNumSubbands, Is.EqualTo(new[] { 4, 4, 4, 4, 4, 3 }));

        Build(48000, H(0, 7, 0, 1, 1, 2), out SbrInvalidReason failureB);
        Assert.That(failureB, Is.EqualTo(SbrInvalidReason.TooManyPatches));
    }

    private static IEnumerable<(int Fs, SbrHeader Header, SbrFrequencyTables Tables, SbrInvalidReason Failure)> All(int limiterBands = 2)
    {
        foreach (int fs in SbrConstants.InternalRates)
        {
            for (int start = 0; start < 16; start++)
            {
                for (int stop = 0; stop < 16; stop++)
                {
                    for (int freq = 0; freq < 4; freq++)
                    {
                        for (int alter = 0; alter < 2; alter++)
                        {
                            SbrHeader header = H(start, stop, freq, alter, 0, 2, limiterBands);
                            SbrFrequencyTables tables = Build(fs, header, out SbrInvalidReason failure);
                            yield return (fs, header, tables, failure);
                        }
                    }
                }
            }
        }
    }

    [Test]
    public void MasterBandsNotPositive_IsANamedFailure()
    {
        // k2 − k0 = 1 with alter_scale 0: numBands = 2·INT(1/2) = 0.
        var forced = All().First(c => c.Header.FreqScale == 0 && c.Header.AlterScale == 0 && c.Tables.K2 - c.Tables.K0 == 1);
        Assert.That(forced.Failure, Is.EqualTo(SbrInvalidReason.MasterBandsNotPositive));
    }

    [TestCase(32000, 48)]
    [TestCase(44100, 35)]
    [TestCase(48000, 32)]
    [TestCase(192000, 32)]
    public void MasterWidthBoundaries(int fs, int limit)
    {
        var cases = All().Where(c => c.Fs == fs && c.Header.FreqScale == 0 && c.Header.AlterScale == 0).ToList();
        var atLimit = cases.FirstOrDefault(c => c.Tables.K2 - c.Tables.K0 == limit);
        var above = cases.FirstOrDefault(c => c.Tables.K2 - c.Tables.K0 == limit + 1);
        Assume.That(atLimit.Tables, Is.Not.Null, "some header reaches the limit");
        Assert.That(atLimit.Failure, Is.Not.EqualTo(SbrInvalidReason.MasterTooWide));
        if (above.Tables is not null) Assert.That(above.Failure, Is.EqualTo(SbrInvalidReason.MasterTooWide));
    }

    [Test]
    public void HeaderDefaults_ApplyWhenTheExtraFlagsAreZero()
    {
        // amp_res 0, start 5, stop 9, xover 0, reserved 0, extra_1 0, extra_2 0.
        byte[] bits = AacTestData.Pack([(0, 1), (5, 4), (9, 4), (0, 3), (0, 2), (0, 1), (0, 1)]);
        BitReader reader = new(bits, 0, bits.Length * 8, soft: true);
        SbrHeader header = SbrHeader.Read(ref reader);
        Assert.That((header.FreqScale, header.AlterScale, header.NoiseBands, header.LimiterBands, header.LimiterGains, header.InterpolFreq, header.SmoothingMode),
            Is.EqualTo((2, 1, 2, 2, 2, 1, 1)));

        // extra_1 = 1 with freq_scale 0, alter 0, noise 3, then a header with extra_1 = 0: the defaults again, not the previous values.
        byte[] extra = AacTestData.Pack([(0, 1), (5, 4), (9, 4), (0, 3), (0, 2), (1, 1), (0, 1), (0, 2), (0, 1), (3, 2)]);
        reader = new(extra, 0, extra.Length * 8, soft: true);
        SbrHeader first = SbrHeader.Read(ref reader);
        Assert.That((first.FreqScale, first.AlterScale, first.NoiseBands), Is.EqualTo((0, 0, 3)));
        Assert.That(first.ResetFieldsDiffer(header), Is.True);
    }

    [Test]
    public void ResetFields_AreExactlyTheSixOfTheSpec()
    {
        SbrHeader baseline = H(5, 9, 2, 1, 0, 2);
        Assert.That(baseline.ResetFieldsDiffer(baseline with { StartFreq = 6 }), Is.True);
        Assert.That(baseline.ResetFieldsDiffer(baseline with { StopFreq = 8 }), Is.True);
        Assert.That(baseline.ResetFieldsDiffer(baseline with { FreqScale = 1 }), Is.True);
        Assert.That(baseline.ResetFieldsDiffer(baseline with { AlterScale = 0 }), Is.True);
        Assert.That(baseline.ResetFieldsDiffer(baseline with { XoverBand = 1 }), Is.True);
        Assert.That(baseline.ResetFieldsDiffer(baseline with { NoiseBands = 3 }), Is.True);
        Assert.That(baseline.ResetFieldsDiffer(baseline with { AmpRes = 1, LimiterBands = 0, LimiterGains = 0, InterpolFreq = 0, SmoothingMode = 0 }), Is.False);
    }

    // Bit-serial polynomial long division, written independently of SbrCrc10: the message followed by 10 zero bits, divided by G10.
    private static int ReferenceCrc(ReadOnlySpan<byte> data, int from, int to)
    {
        List<int> bits = [];
        for (int i = from; i < to; i++) bits.Add(data[i >> 3] >> (7 - (i & 7)) & 1);
        bits.AddRange(Enumerable.Repeat(0, 10));
        int[] generator = [1, 1, 0, 0, 0, 1, 1, 0, 0, 1, 1]; // x^10 + x^9 + x^5 + x^4 + x + 1
        for (int i = 0; i + 10 < bits.Count; i++)
        {
            if (bits[i] == 0) continue;
            for (int g = 0; g < 11; g++) bits[i + g] ^= generator[g];
        }
        return bits.Skip(bits.Count - 10).Aggregate(0, (crc, bit) => crc << 1 | bit);
    }

    [Test]
    public void Crc10_MatchesALongDivisionReference()
    {
        Random random = new(10);
        for (int round = 0; round < 200; round++)
        {
            byte[] data = new byte[random.Next(1, 40)];
            random.NextBytes(data);
            int from = random.Next(0, 8), to = data.Length * 8 - random.Next(0, 8);
            if (to <= from) continue;
            Assert.That(SbrCrc10.Compute(data, from, to), Is.EqualTo(ReferenceCrc(data, from, to)), $"round {round}");
        }
    }

    [Test]
    public void ExhaustiveSweep_EveryHeaderFailsANamedRequirementOrSatisfiesTheInvariants()
    {
        // 12 rates × 16 × 16 × 4 × 2 × 8 × 4 = 786,432 headers (limiter_bands 0-3 checked on each usable one), partitioned over rate × start.
        ConcurrentBag<string> violations = [];
        ConcurrentDictionary<SbrInvalidReason, int> outcomes = new();
        double minimumTie = double.MaxValue;
        object gate = new();
        int[] rates = SbrConstants.InternalRates;
        Parallel.For(0, rates.Length * 16, () => (Tables: new SbrFrequencyTables(), Tie: double.MaxValue), (job, _, local) =>
        {
            int fs = rates[job / 16], start = job % 16;
            SbrFrequencyTables.MinimumTieDistance = double.MaxValue;
            for (int stop = 0; stop < 16; stop++)
            {
                for (int freq = 0; freq < 4; freq++)
                {
                    for (int alter = 0; alter < 2; alter++)
                    {
                        for (int xover = 0; xover < 8; xover++)
                        {
                            for (int noise = 0; noise < 4; noise++)
                            {
                                SbrHeader header = H(start, stop, freq, alter, xover, noise);
                                SbrInvalidReason failure;
                                try
                                {
                                    failure = local.Tables.TryBuild(fs, header);
                                }
                                catch (Exception exception)
                                {
                                    violations.Add($"{fs} {header}: threw {exception.GetType().Name}");
                                    continue;
                                }
                                outcomes.AddOrUpdate(failure, 1, (_, n) => n + 1);
                                if (failure == SbrInvalidReason.None) Check(local.Tables, fs, header, violations);
                            }
                        }
                    }
                }
            }
            return (local.Tables, Math.Min(local.Tie, SbrFrequencyTables.MinimumTieDistance));
        }, local =>
        {
            lock (gate) minimumTie = Math.Min(minimumTie, local.Tie);
        });

        TestContext.Out.WriteLine(string.Join(", ", outcomes.OrderBy(o => o.Key).Select(o => $"{o.Key} {o.Value}")));
        TestContext.Out.WriteLine($"smallest NINT distance to a tie: {minimumTie:E3}");
        Assert.That(violations.Take(20), Is.Empty);
        Assert.That(outcomes.Values.Sum(), Is.EqualTo(786432));
        Assert.That(minimumTie, Is.GreaterThan(1e-9), "no tracked NINT argument is (nearly) a tie");
    }

    private static void Check(SbrFrequencyTables t, int fs, SbrHeader header, ConcurrentBag<string> violations)
    {
        void Fail(string what) => violations.Add($"{fs} {header}: {what}");
        for (int k = 1; k <= t.NMaster; k++)
        {
            if (t.Master[k] <= t.Master[k - 1]) Fail("fMaster not increasing");
        }
        if (t.Master[0] != t.K0 || t.Master[t.NMaster] != t.K2) Fail("fMaster ends");
        if (t.Kx != t.High[0] || t.M != t.K2 - t.Kx || t.High[t.NHigh] != t.K2) Fail("kx/M");
        if (t.NumPatches is < 1 or > 6) Fail("numPatches");
        int border = t.Kx;
        for (int p = 0; p < t.NumPatches; p++)
        {
            int width = t.PatchNumSubbands[p], source = t.PatchStartSubband[p];
            if (width <= 0 || source < 1 || source + width > t.K0) Fail($"patch {p} source [{source},{source + width}) outside [1,{t.K0})");
            border += width;
        }
        if (border != t.PatchBorders[t.NumPatches] || border > t.Kx + t.M) Fail("patch tiling");
        if (t.NQ is < 1 or > 5) Fail("NQ");
        if (t.Noise[0] != t.Low[0] || t.Noise[t.NQ] != t.Low[t.NLow] || t.Noise[t.NQ] != t.K2) Fail("noise ends");
        for (int k = 1; k <= t.NQ; k++)
        {
            if (t.Noise[k] <= t.Noise[k - 1]) Fail("noise not increasing");
        }
        for (int limiter = 0; limiter < 4; limiter++)
        {
            t.BuildLimiter(limiter);
            if (t.Limiter[0] != t.Kx || t.Limiter[t.NL] != t.Low[t.NLow]) Fail($"limiter {limiter} ends");
            for (int k = 1; k <= t.NL; k++)
            {
                if (t.Limiter[k] <= t.Limiter[k - 1]) Fail($"limiter {limiter} not increasing");
            }
        }
    }
}
