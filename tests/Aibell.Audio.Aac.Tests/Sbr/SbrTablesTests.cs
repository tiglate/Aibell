namespace Aibell.Audio.Aac.Tests;

/// <summary>The generated SBR tables (Tables 4.A.79-4.A.89, 4.A.91), the codebooks (Table 4.A.78) and the hand-entered constants.</summary>
[TestFixture]
public sealed class SbrTablesTests
{
    private static readonly (byte Length, uint Code)[][] Books =
    [
        SbrTables.EnvelopeTime15, SbrTables.EnvelopeFrequency15, SbrTables.EnvelopeBalanceTime15, SbrTables.EnvelopeBalanceFrequency15,
        SbrTables.EnvelopeTime30, SbrTables.EnvelopeFrequency30, SbrTables.EnvelopeBalanceTime30, SbrTables.EnvelopeBalanceFrequency30,
        SbrTables.NoiseTime30, SbrTables.NoiseBalanceTime30
    ];

    [Test]
    public void Codebooks_AreCompletePrefixCodesOfTheExpectedSize()
    {
        int[] expected = [121, 121, 49, 49, 63, 63, 25, 25, 63, 25];
        int longest = 0;
        for (int book = 0; book < Books.Length; book++)
        {
            (byte Length, uint Code)[] codes = Books[book];
            Assert.That(codes, Has.Length.EqualTo(expected[book]));
            Assert.That(codes, Has.Length.EqualTo(2 * SbrConstants.CodebookLav[book] + 1), "index range is ±LAV");
            long kraft = 0;
            List<string> words = [];
            foreach ((byte length, uint code) in codes)
            {
                Assert.That(code >> length, Is.Zero);
                kraft += 1L << (24 - length);
                words.Add(Convert.ToString(code, 2).PadLeft(length, '0'));
                longest = Math.Max(longest, length);
            }
            Assert.That(kraft, Is.EqualTo(1L << 24), $"Kraft sum of book {book}");
            words.Sort(StringComparer.Ordinal);
            for (int i = 1; i < words.Count; i++) Assert.That(words[i].StartsWith(words[i - 1], StringComparison.Ordinal), Is.False);
        }
        Assert.That(longest, Is.EqualTo(20));
        Assert.That(SbrTables.EnvelopeTime15[0], Is.EqualTo(((byte)0x12, 0x3FFD6u)));
    }

    [Test]
    public void Codebooks_DecodeEverySymbolRelativeToLav()
    {
        for (int book = 0; book < Books.Length; book++)
        {
            (byte Length, uint Code)[] codes = Books[book];
            byte[] stream = AacTestData.Pack([.. codes.Select(c => ((int)c.Code, (int)c.Length)), (0, 24)]);
            BitReader reader = new(stream);
            int lav = SbrConstants.CodebookLav[book];
            for (int index = 0; index < codes.Length; index++) Assert.That(SbrCodebooks.Decode(book, ref reader), Is.EqualTo(index - lav));
        }
        Assert.That(SbrCodebooks.NoiseFrequency30, Is.EqualTo(SbrCodebooks.EnvelopeFrequency30));
        Assert.That(SbrCodebooks.NoiseBalanceFrequency30, Is.EqualTo(SbrCodebooks.EnvelopeBalanceFrequency30));
    }

    [Test]
    public void QmfWindow_MatchesThePrintedTable()
    {
        double[] c = SbrTables.QmfWindow;
        Assert.That(c, Has.Length.EqualTo(640));
        Assert.That((c[0], c[1], c[128], c[256], c[384], c[512], c[639]),
            Is.EqualTo((0.0, -0.0005525286, 0.0132718220, 0.3611589903, -0.3611589903, -0.0132718220, -0.000552528)));
        Assert.That(c.Sum(value => value * value), Is.EqualTo(64).Within(1e-3));
        // Sign rule of the printed window: c[640 − i] = c[i], except at multiples of 128 where c[640 − i] = −c[i]. c[639] is printed with one
        // fewer digit than c[1], hence the tolerance.
        for (int i = 1; i < 640; i++)
        {
            double expected = i % 128 == 0 ? -c[i] : c[i];
            Assert.That(c[640 - i], Is.EqualTo(expected).Within(1e-9), $"c[{640 - i}] vs c[{i}]");
        }
    }

    [Test]
    public void NoiseTable_MatchesThePrintedTable()
    {
        Assert.That(SbrTables.NoiseRe, Has.Length.EqualTo(512));
        Assert.That(SbrTables.NoiseIm, Has.Length.EqualTo(512));
        Assert.That((SbrTables.NoiseRe[0], SbrTables.NoiseIm[0]), Is.EqualTo((-0.99948153278296, -0.59483417516607)));
        Assert.That((SbrTables.NoiseRe[256], SbrTables.NoiseIm[256]), Is.EqualTo((0.99570534804836, 0.45844586038111)));
        double power = 0;
        for (int i = 0; i < 512; i++) power += SbrTables.NoiseRe[i] * SbrTables.NoiseRe[i] + SbrTables.NoiseIm[i] * SbrTables.NoiseIm[i];
        Assert.That(power / 512, Is.InRange(0.99, 1.01));
    }

    [Test]
    public void Constants_HaveThePrintedValues()
    {
        Assert.That(SbrConstants.SmoothingFilter.Sum(), Is.EqualTo(1).Within(1e-12));
        Assert.That(SbrConstants.SmoothingFilter, Is.EqualTo(new[] { 0.33333333333333, 0.30150283239582, 0.21816949906249, 0.11516383427084, 0.03183050093751 }));
        Assert.That(SbrConstants.NewBandwidth, Is.EqualTo(new[] { 0.0, 0.6, 0.9, 0.98, 0.6, 0.75, 0.9, 0.98, 0.0, 0.75, 0.9, 0.98, 0.0, 0.75, 0.9, 0.98 }));
        Assert.That(SbrConstants.LimiterGain, Is.EqualTo(new[] { 0.70795, 1.0, 1.41254, 1e10 }));
        Assert.That(SbrConstants.LimiterBandsPerOctave, Is.EqualTo(new[] { 1.2, 2, 3 }));
        Assert.That(SbrConstants.PanOffset, Is.EqualTo(new[] { 24, 12 }));
        Assert.That(SbrConstants.SinePhaseRe, Is.EqualTo(new float[] { 1, 0, -1, 0 }));
        Assert.That(SbrConstants.SinePhaseIm, Is.EqualTo(new float[] { 0, 1, 0, -1 }));
        Assert.That(SbrConstants.CodebookLav, Is.EqualTo(new[] { 60, 60, 24, 24, 31, 31, 12, 12, 31, 12 }));
        Assert.That(SbrConstants.InternalRates, Is.EqualTo(new[] { 16000, 22050, 24000, 32000, 44100, 48000, 64000, 88200, 96000, 128000, 176400, 192000 }));
        Assert.That(SbrConstants.StartOffsets, Has.Length.EqualTo(6).And.All.Length.EqualTo(16));
        Assert.That(SbrConstants.StartOffsets[0], Is.EqualTo(new sbyte[] { -8, -7, -6, -5, -4, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7 }));
        Assert.That(SbrConstants.StartOffsets[5], Is.EqualTo(new sbyte[] { -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 16, 20, 24 }));
        Assert.That((SbrConstants.Epsilon, SbrConstants.NoiseFloorOffset, SbrConstants.Rate, SbrConstants.HfGenerationOffset, SbrConstants.HfAdjustmentOffset),
            Is.EqualTo((1.0, 6, 2, 8, 2)));
        Assert.That((SbrConstants.EpsilonInverse, SbrConstants.Epsilon0Iso, SbrConstants.BoostMax, SbrConstants.GainMax), Is.EqualTo((1e-6, 1e-12, 1.584893192, 1e5)));
        // Errata D11: ε0 is the single-precision machine epsilon, not float.Epsilon.
        Assert.That(MathF.BitIncrement(1f) - 1f, Is.EqualTo(SbrConstants.Epsilon0).Within(1e-15));
        Assert.That((SbrConstants.DefaultFreqScale, SbrConstants.DefaultAlterScale, SbrConstants.DefaultNoiseBands, SbrConstants.DefaultLimiterBands,
            SbrConstants.DefaultLimiterGains, SbrConstants.DefaultInterpolFreq, SbrConstants.DefaultSmoothingMode), Is.EqualTo((2, 1, 2, 2, 2, 1, 1)));
    }
}
