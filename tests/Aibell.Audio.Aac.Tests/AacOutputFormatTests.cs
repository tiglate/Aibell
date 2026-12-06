namespace Aibell.Audio.Aac.Tests;

/// <summary><see cref="AacOutputFormat.Resolve"/>: one case per row of docs/he-aac-sbr-plan.md §4.2, Errata Table 4 and the canonical rate table.</summary>
[TestFixture]
public sealed class AacOutputFormatTests
{
    // 24 kHz mono AAC-LC lead (AOT 2, sf 6, ch 1, GA 000).
    private static readonly (int Value, int Bits)[] Lc24Mono = [(2, 5), (6, 4), (1, 4), (0, 3)];

    private static AudioSpecificConfig Asc(params (int Value, int Bits)[][] parts)
    {
        (int Value, int Bits)[] fields = [.. parts.SelectMany(part => part)];
        return AudioSpecificConfig.Parse(AacTestData.Pack(fields), fields.Sum(field => field.Bits));
    }

    private static AudioSpecificConfig Tail((int Value, int Bits)[] rate, params (int Value, int Bits)[][] ps) =>
        Asc([Lc24Mono, [(0x2B7, 11), (5, 5), (1, 1)], rate, .. ps]);

    private static AudioSpecificConfig Leading(int objectType, (int Value, int Bits)[] rate) => Asc([(objectType, 5), (6, 4), (1, 4)], rate, [(2, 5), (0, 3)]);

    private static void AssertFormat(AacOutputFormat format, int rate, int channels, int length, int preroll, SbrOutputMode mode)
    {
        Assert.That((format.OutputRate, format.OutputChannels, format.OutputFrameLength, format.PrerollSamples, format.Mode), Is.EqualTo((rate, channels, length, preroll, mode)));
        AssertInvariant(format);
    }

    private static void AssertInvariant(AacOutputFormat format)
    {
        Assert.That(format.OutputFrameLength, Is.EqualTo(1024 * format.OutputRate / format.CoreRate));
        Assert.That(format.Mode == SbrOutputMode.DualRate, Is.EqualTo(format.OutputRate == 2 * format.CoreRate), "64-band bank iff dual rate");
        Assert.That(format.PrerollSamples, Is.EqualTo(format.SbrActive ? 2 * format.OutputFrameLength : 1024));
        Assert.That(format.AboveLevelCap, Is.EqualTo(format.OutputRate > 48000));
    }

    [Test]
    public void ErrataTable4_Rows()
    {
        // AAC-LC alone: Fc 24 kHz, Fo 24 kHz, 1024. Dual-rate SBR: Fc 24, Fo 48, 2048. Downsampled SBR: Fc 48, Fo 48, 1024.
        AssertFormat(AacOutputFormat.Resolve(24000, null, false, 1, true), 24000, 1, 1024, 1024, SbrOutputMode.None);
        AssertFormat(AacOutputFormat.Resolve(24000, null, true, 1, true), 48000, 2, 2048, 4096, SbrOutputMode.DualRate);
        AudioSpecificConfig equalRate = Asc([(2, 5), (3, 4), (1, 4), (0, 3)], [(0x2B7, 11), (5, 5), (1, 1), (3, 4)]);
        AssertFormat(AacOutputFormat.Resolve(48000, equalRate, false, 1, true), 48000, 2, 1024, 2048, SbrOutputMode.Downsampled);
    }

    [Test]
    public void ExplicitLeadingForms()
    {
        AssertFormat(AacOutputFormat.Resolve(24000, Leading(5, [(3, 4)]), false, 1, true), 48000, 2, 2048, 4096, SbrOutputMode.DualRate);
        AssertFormat(AacOutputFormat.Resolve(24000, Leading(29, [(3, 4)]), false, 1, true), 48000, 2, 2048, 4096, SbrOutputMode.DualRate);
        // Errata D2: a leading AOT 5 at the core rate stays SBR-active (downsampled) even with an AAC-only first block.
        AssertFormat(AacOutputFormat.Resolve(24000, Leading(5, [(6, 4)]), false, 1, true), 24000, 2, 1024, 2048, SbrOutputMode.Downsampled);
    }

    [Test]
    public void TailForms()
    {
        AssertFormat(AacOutputFormat.Resolve(24000, Tail([(3, 4)]), false, 1, true), 48000, 2, 2048, 4096, SbrOutputMode.DualRate);
        AssertFormat(AacOutputFormat.Resolve(24000, Tail([(3, 4)], [(0x548, 11), (1, 1)]), false, 1, true), 48000, 2, 2048, 4096, SbrOutputMode.DualRate);
        // Explicit PS-off keeps a mono core mono (Errata C1).
        AssertFormat(AacOutputFormat.Resolve(24000, Tail([(3, 4)], [(0x548, 11), (0, 1)]), true, 1, true), 48000, 1, 2048, 4096, SbrOutputMode.DualRate);
        // P42: the canonical equal-rate tail is explicit from the first block, with or without a fill.
        AssertFormat(AacOutputFormat.Resolve(24000, Tail([(6, 4)]), false, 1, true), 24000, 2, 1024, 2048, SbrOutputMode.Downsampled);
        // sbrPresentFlag 0: no SBR whatever the blocks carry.
        AudioSpecificConfig off = Asc(Lc24Mono, [(0x2B7, 11), (5, 5), (0, 1)]);
        AssertFormat(AacOutputFormat.Resolve(24000, off, true, 1, true), 24000, 1, 1024, 1024, SbrOutputMode.None);
    }

    [Test]
    public void ImplicitForms()
    {
        AudioSpecificConfig lc = Asc(Lc24Mono);
        AssertFormat(AacOutputFormat.Resolve(24000, lc, true, 1, true), 48000, 2, 2048, 4096, SbrOutputMode.DualRate);
        AssertFormat(AacOutputFormat.Resolve(24000, lc, false, 1, true), 24000, 1, 1024, 1024, SbrOutputMode.None);
        // Errata D5: 48 kHz core → 96 kHz output, no level cap applied, only reported.
        AacOutputFormat high = AacOutputFormat.Resolve(48000, null, true, 1, true);
        AssertFormat(high, 96000, 2, 2048, 4096, SbrOutputMode.DualRate);
        Assert.That(high.AboveLevelCap, Is.True);
    }

    [Test]
    public void StereoAndMultichannelCores_KeepTheirChannelCount()
    {
        AssertFormat(AacOutputFormat.Resolve(22050, null, true, 2, false), 44100, 2, 2048, 4096, SbrOutputMode.DualRate);
        AssertFormat(AacOutputFormat.Resolve(22050, null, true, 6, false), 44100, 6, 2048, 4096, SbrOutputMode.DualRate);
        // A mono count that is not a single SCE (for example ADTS chCfg 0 with an LFE only) is not widened.
        AssertFormat(AacOutputFormat.Resolve(22050, null, true, 1, false), 44100, 1, 2048, 4096, SbrOutputMode.DualRate);
    }

    // Canonical rate table, 24 kHz mono core: index 3 ≡ literal 48000; index 6 ≡ literal 24000.
    [TestCase(3, 0, 48000, 2048, 4096)]
    [TestCase(15, 48000, 48000, 2048, 4096)]
    [TestCase(6, 0, 24000, 1024, 2048)]
    [TestCase(15, 24000, 24000, 1024, 2048)]
    public void CanonicalRates_TailAndLeadingAgree(int index, int literal, int rate, int length, int preroll)
    {
        (int Value, int Bits)[] field = index == 15 ? [(15, 4), (literal, 24)] : [(index, 4)];
        SbrOutputMode mode = rate == 48000 ? SbrOutputMode.DualRate : SbrOutputMode.Downsampled;
        foreach (bool seen in new[] { false, true })
        {
            AssertFormat(AacOutputFormat.Resolve(24000, Tail(field), seen, 1, true), rate, 2, length, preroll, mode);
            AssertFormat(AacOutputFormat.Resolve(24000, Leading(5, field), seen, 1, true), rate, 2, length, preroll, mode);
        }
    }

    [TestCase(47999)]
    [TestCase(96000)]
    [TestCase(16777215)]
    public void NonCanonicalExtensionRates_AreRefused(int literal)
    {
        Assert.That(() => Tail([(15, 4), (literal, 24)]), Throws.TypeOf<NotSupportedException>());
        Assert.That(() => Leading(5, [(15, 4), (literal, 24)]), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void ExtensionRatesFromOtherCores_AreRefused()
    {
        // P40: core 24000 with ext 32000 (index 5), and core 22050 (index 7) with ext 48000 (index 3).
        Assert.That(() => Tail([(5, 4)]), Throws.TypeOf<NotSupportedException>());
        Assert.That(() => Asc([(5, 5), (7, 4), (1, 4), (3, 4), (2, 5), (0, 3)]), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void ResolveRefusesAHandBuiltNonCanonicalRate()
    {
        AudioSpecificConfig bad = Tail([(3, 4)]) with { ExtensionSamplingRate = 32000 };
        Assert.That(() => AacOutputFormat.Resolve(24000, bad, true, 1, true), Throws.TypeOf<AacUnsupportedException>());
    }
}
