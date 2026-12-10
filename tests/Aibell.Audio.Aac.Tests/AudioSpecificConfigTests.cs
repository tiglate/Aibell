namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// AudioSpecificConfig parsing with SBR and PS signalling (ISO/IEC 14496-3 Table 1.15, p52-56) and the compatibility decisions of
/// docs/he-aac-sbr-plan.md (Errata D1/D3, policies P40-P47). Vectors are built bit by bit with <see cref="AacTestData.Pack"/>.
/// </summary>
[TestFixture]
public sealed class AudioSpecificConfigTests
{
    // AAC-LC, 24 kHz (index 6), mono, GASpecificConfig 000: 0x13 0x08.
    private static readonly (int Value, int Bits)[] Lc24Mono = [(2, 5), (6, 4), (1, 4), (0, 3)];

    private static readonly (int Value, int Bits)[] SbrSync = [(0x2B7, 11)];

    private static readonly (int Value, int Bits)[] PsSync = [(0x548, 11)];

    private static (byte[] Bytes, int Bits) Build(params (int Value, int Bits)[][] parts)
    {
        (int Value, int Bits)[] fields = [.. parts.SelectMany(part => part)];
        return (AacTestData.Pack(fields), fields.Sum(field => field.Bits));
    }

    private static AudioSpecificConfig ParseExact(params (int Value, int Bits)[][] parts)
    {
        (byte[] bytes, int bits) = Build(parts);
        return AudioSpecificConfig.Parse(bytes, bits);
    }

    private static void AssertFields(AudioSpecificConfig config, int objectType, int coreType, int rate, int channelConfiguration, bool? sbr, bool? ps,
        int extensionIndex, int extensionRate, int searchOffset, int outputRate)
    {
        Assert.Multiple(() =>
        {
            Assert.That(config.ObjectType, Is.EqualTo(objectType), "ObjectType");
            Assert.That(config.CoreObjectType, Is.EqualTo(coreType), "CoreObjectType");
            Assert.That(config.SampleRate, Is.EqualTo(rate), "SampleRate");
            Assert.That(config.ChannelConfiguration, Is.EqualTo(channelConfiguration), "ChannelConfiguration");
            Assert.That(config.Sbr, Is.EqualTo(sbr), "Sbr");
            Assert.That(config.Ps, Is.EqualTo(ps), "Ps");
            Assert.That(config.ExtensionSamplingIndex, Is.EqualTo(extensionIndex), "ExtensionSamplingIndex");
            Assert.That(config.ExtensionSamplingRate, Is.EqualTo(extensionRate), "ExtensionSamplingRate");
            Assert.That(config.ExtensionSearchOffsetBits, Is.EqualTo(searchOffset), "ExtensionSearchOffsetBits");
            Assert.That(config.OutputSampleRate, Is.EqualTo(outputRate), "OutputSampleRate");
            Assert.That(config.LeadingSbrAot, Is.EqualTo(objectType is 5 or 29), "LeadingSbrAot");
        });
    }

    [Test]
    public void PlainLc_HasNoExtension()
    {
        AssertFields(AudioSpecificConfig.Parse([0x12, 0x10], 16), 2, 2, 44100, 2, null, null, -1, 0, -1, 44100);
        AssertFields(ParseExact(Lc24Mono), 2, 2, 24000, 1, null, null, -1, 0, -1, 24000);
    }

    [Test]
    public void LeadingAot5_ReadsExtensionRateThenCore()
    {
        AssertFields(ParseExact([(5, 5), (6, 4), (1, 4), (3, 4), (2, 5), (0, 3)]), 5, 2, 24000, 1, true, null, 3, 48000, -1, 48000);
    }

    [Test]
    public void LeadingAot5_ExtensionRateEscape_ReadsTheLiteral()
    {
        AssertFields(ParseExact([(5, 5), (6, 4), (1, 4), (15, 4), (48000, 24), (2, 5), (0, 3)]), 5, 2, 24000, 1, true, null, 15, 48000, -1, 48000);
    }

    [Test]
    public void LeadingAot29_DeclaresPs()
    {
        AssertFields(ParseExact([(29, 5), (6, 4), (1, 4), (3, 4), (2, 5), (0, 3)]), 29, 2, 24000, 1, true, true, 3, 48000, -1, 48000);
    }

    [Test]
    public void LeadingAot5_EqualRateExtension_IsAccepted()
    {
        // P42: the canonical equal-rate (downsampled) case is explicit from the first block.
        AssertFields(ParseExact([(5, 5), (6, 4), (1, 4), (6, 4), (2, 5), (0, 3)]), 5, 2, 24000, 1, true, null, 6, 24000, -1, 24000);
    }

    [Test]
    public void ObjectTypeEscape_IsReadAndRefused()
    {
        // 31 escapes to 32 + 6 bits: object type 32 (Layer-1) is not AAC.
        Assert.That(() => ParseExact([(31, 5), (0, 6), (4, 4), (2, 4), (0, 3)]),
            Throws.TypeOf<NotSupportedException>().With.Message.Contain("object type 32"));
        Assert.That(() => ParseExact([(5, 5), (6, 4), (1, 4), (3, 4), (31, 5), (0, 6), (0, 3)]),
            Throws.TypeOf<NotSupportedException>().With.Message.Contain("object type 32"));
    }

    [Test]
    public void LeadingAot5_WithNonLcCore_IsRefused()
    {
        Assert.That(() => ParseExact([(5, 5), (6, 4), (1, 4), (3, 4), (4, 5), (0, 3)]),
            Throws.TypeOf<NotSupportedException>().With.Message.Contain("object type 4"));
    }

    [Test]
    public void Tail_SbrFlag0_IsExplicitlyOffAndKeepsPsOff()
    {
        AssertFields(ParseExact(Lc24Mono, SbrSync, [(5, 5), (0, 1)]), 2, 2, 24000, 1, false, false, -1, 0, 0, 24000);
        // P45: a 0x548 after SBR-off does not turn PS on.
        AssertFields(ParseExact(Lc24Mono, SbrSync, [(5, 5), (0, 1)], PsSync, [(1, 1)]), 2, 2, 24000, 1, false, false, -1, 0, 0, 24000);
    }

    [Test]
    public void Tail_SbrFlag1_ReadsExtensionRate()
    {
        AssertFields(ParseExact(Lc24Mono, SbrSync, [(5, 5), (1, 1), (3, 4)]), 2, 2, 24000, 1, true, null, 3, 48000, 0, 48000);
    }

    [TestCase(0, false)]
    [TestCase(1, true)]
    public void Tail_PsMarker_ReadsPsPresentFlag(int flag, bool ps)
    {
        AssertFields(ParseExact(Lc24Mono, SbrSync, [(5, 5), (1, 1), (3, 4)], PsSync, [(flag, 1)]), 2, 2, 24000, 1, true, ps, 3, 48000, 0, 48000);
    }

    [Test]
    public void Tail_FewerThan16BitsLeft_IsNotRead()
    {
        // 0x2B7 plus four bits: 15 bits after the GASpecificConfig.
        AssertFields(ParseExact(Lc24Mono, SbrSync, [(2, 4)]), 2, 2, 24000, 1, null, null, -1, 0, -1, 24000);
    }

    [Test]
    public void Tail_ElevenBitsAfterExtensionRate_DoNotReadPs()
    {
        // The 0x548 marker fits but its flag does not (the 12-bit guard).
        AssertFields(ParseExact(Lc24Mono, SbrSync, [(5, 5), (1, 1), (3, 4)], PsSync), 2, 2, 24000, 1, true, null, 3, 48000, 0, 48000);
    }

    [Test]
    public void Tail_WithoutBitLength_IsNotSearched()
    {
        (byte[] bytes, _) = Build(Lc24Mono, SbrSync, [(5, 5), (1, 1), (3, 4)]);

        AssertFields(AudioSpecificConfig.Parse(bytes), 2, 2, 24000, 1, null, null, -1, 0, -1, 24000);
    }

    [Test]
    public void ErrataD1_TailAfterThreeZeroBits_IsFound()
    {
        // Errata D1 / Annex A: "24 kHz mono. Tail SBR marker begins after three additional zero bits. Tail explicitly disables PS."
        byte[] vector = [0x13, 0x08, 0x0A, 0xDC, 0xB3, 0xA9, 0x00];
        Assert.That(Build(Lc24Mono, [(0, 3)], SbrSync, [(5, 5), (1, 1), (3, 4)], PsSync, [(0, 1)]).Bytes, Is.EqualTo(vector));

        AssertFields(AudioSpecificConfig.Parse(vector, vector.Length * 8), 2, 2, 24000, 1, true, false, 3, 48000, 3, 48000);
    }

    [Test]
    public void ErrataD1_ControlAtTheIsoPosition()
    {
        byte[] vector = [0x13, 0x08, 0x56, 0xE5, 0x9D, 0x48, 0x00];

        AssertFields(AudioSpecificConfig.Parse(vector, vector.Length * 8), 2, 2, 24000, 1, true, false, 3, 48000, 0, 48000);
    }

    [Test]
    public void Tail_GarbageWithoutMarker_IsPlainLc()
    {
        AssertFields(ParseExact(Lc24Mono, [(0x1234, 16), (0x00FF, 16)]), 2, 2, 24000, 1, null, null, -1, 0, -1, 24000);
    }

    [Test]
    public void ReviewG25_A1_TailExtensionAot29_IsNoExtension()
    {
        AssertFields(AudioSpecificConfig.Parse([0x13, 0x08, 0x56, 0xFD], 32), 2, 2, 24000, 1, null, null, -1, 0, 0, 24000);
    }

    [Test]
    public void ReviewG25_A2_TailExtensionAot22_IsRefused()
    {
        // P46: ER BSAC as the extension object type is an unsupported extension configuration.
        Assert.That(() => AudioSpecificConfig.Parse([0x13, 0x08, 0x56, 0xF6, 0x98, 0x80], 41),
            Throws.TypeOf<NotSupportedException>().With.Message.Contain("object type 22"));
    }

    [Test]
    public void ReviewG25_A3_OtherTailExtensionAot_IsNoExtension()
    {
        AssertFields(ParseExact(Lc24Mono, SbrSync, [(3, 5), (0xFF, 8)]), 2, 2, 24000, 1, null, null, -1, 0, 0, 24000);
        AssertFields(ParseExact(Lc24Mono, SbrSync, [(31, 5), (63, 6), (0xFF, 8)]), 2, 2, 24000, 1, null, null, -1, 0, 0, 24000);
        // Negative control: an unsupported core (AAC SSR, object type 3) stays refused whatever the tail says.
        Assert.That(() => ParseExact([(3, 5), (6, 4), (1, 4), (0, 3)], SbrSync, [(5, 5), (1, 1), (3, 4)]),
            Throws.TypeOf<NotSupportedException>().With.Message.Contain("object type 3"));
    }

    [Test]
    public void ReviewG25_B_FirstMatchWins()
    {
        // A foreign 0x2B7 match ends the search even though a genuine SBR tail follows.
        AssertFields(AudioSpecificConfig.Parse([0x13, 0x08, 0x56, 0xE3, 0x0A, 0xDC, 0xB3], 56), 2, 2, 24000, 1, null, null, -1, 0, 0, 24000);
    }

    // P47: once a tail is recognised, every signalled field must fit the logical bit budget. The examined decoder zero-pads instead
    // (c3: SBR absent; c1: indexed 96000; c2: literal 524,288).
    [TestCase(new byte[] { 0x13, 0x08, 0x56, 0xE5 }, 32)]
    [TestCase(new byte[] { 0x13, 0x08, 0x56, 0xE5, 0x80 }, 35)]
    [TestCase(new byte[] { 0x13, 0x08, 0x56, 0xE5, 0xF8, 0x00 }, 47)]
    public void ReviewG25_C_IncompleteMatchedTail_IsDamaged(byte[] vector, int bits)
    {
        Assert.That(() => AudioSpecificConfig.Parse(vector, bits), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void ReviewG25_C1_PaddedToTheByteCount_IsAnUnsupportedRate()
    {
        // With the MP4 byte count the pad zeros complete extension index 0 (96000 Hz), neither Fc nor 2Fc (P40).
        Assert.That(() => AudioSpecificConfig.Parse([0x13, 0x08, 0x56, 0xE5, 0x80], 40),
            Throws.TypeOf<NotSupportedException>().With.Message.Contain("extension sampling rate"));
    }

    // Gaps of 1, 3 and 8 zero bits before 0x548: PS is read only at its position (never searched), so it stays undeclared.
    [TestCase(new byte[] { 0x13, 0x08, 0x56, 0xE5, 0x9A, 0xA4, 0x00 }, 50)]
    [TestCase(new byte[] { 0x13, 0x08, 0x56, 0xE5, 0x98, 0xA9, 0x00 }, 52)]
    [TestCase(new byte[] { 0x13, 0x08, 0x56, 0xE5, 0x98, 0xA9, 0x10 }, 52)]
    [TestCase(new byte[] { 0x13, 0x08, 0x56, 0xE5, 0x98, 0x05, 0x48, 0x00 }, 57)]
    [TestCase(new byte[] { 0x13, 0x08, 0x56, 0xE5, 0x9D, 0x48 }, 48)]
    public void ReviewG25_D_MisplacedPsMarker_LeavesPsUndeclared(byte[] vector, int bits)
    {
        AssertFields(AudioSpecificConfig.Parse(vector, bits), 2, 2, 24000, 1, true, null, 3, 48000, 0, 48000);
    }

    [Test]
    public void P45_PsMarkerWithoutPositiveSbr_IsIgnored()
    {
        AssertFields(ParseExact(Lc24Mono, SbrSync, [(3, 5)], PsSync, [(1, 1)]), 2, 2, 24000, 1, null, null, -1, 0, 0, 24000);
    }

    [Test]
    public void ReviewG25_E_MarkerInsideTheGaBits_IsNotMatched()
    {
        // A scan from the end of the ASC prefix would match at bit 15 (inside GASpecificConfig); P44 starts after it.
        AssertFields(AudioSpecificConfig.Parse([0x13, 0x08, 0xAD, 0xCB, 0x30], 36), 2, 2, 24000, 1, null, null, -1, 0, -1, 24000);
    }

    [Test]
    public void ExtensionFlag_ReadsExtensionFlag3BeforeTheTail()
    {
        AssertFields(ParseExact([(2, 5), (6, 4), (1, 4), (0, 2), (1, 1), (0, 1)], SbrSync, [(5, 5), (1, 1), (3, 4)]),
            2, 2, 24000, 1, true, null, 3, 48000, 0, 48000);
    }

    [Test]
    public void ErrataD3Revised_LiteralCoreRate_ResolvesToItsIndex()
    {
        // The Annex A vector of the plan (AOT 2, escape 15, literal 24000, mono) now parses exactly like index 6 (revised D3, 2026-12-07).
        byte[] vector = [0x17, 0x80, 0x2E, 0xE0, 0x08];
        Assert.That(Build([(2, 5), (15, 4), (24000, 24), (1, 4), (0, 3)]).Bytes, Is.EqualTo(vector));

        AudioSpecificConfig literal = AudioSpecificConfig.Parse(vector, 40);
        AssertFields(literal, 2, 2, 24000, 1, null, null, -1, 0, -1, 24000);
        Assert.That((literal.SamplingIndex, literal.LiteralCoreRate), Is.EqualTo((6, true)));
        AudioSpecificConfig leading = ParseExact([(5, 5), (15, 4), (24000, 24), (1, 4), (3, 4), (2, 5), (0, 3)]);
        AssertFields(leading, 5, 2, 24000, 1, true, null, 3, 48000, -1, 48000);
        Assert.That((leading.SamplingIndex, leading.LiteralCoreRate), Is.EqualTo((6, true)));
    }

    [Test]
    public void P40_ExtensionRateOtherThanCoreOrTwice_IsRefused()
    {
        // 24 kHz core with a 96 kHz (index 0) and a 32 kHz (index 5) extension.
        Assert.That(() => ParseExact([(5, 5), (6, 4), (1, 4), (0, 4), (2, 5), (0, 3)]),
            Throws.TypeOf<NotSupportedException>().With.Message.Contain("extension sampling rate"));
        Assert.That(() => ParseExact(Lc24Mono, SbrSync, [(5, 5), (1, 1), (5, 4)]),
            Throws.TypeOf<NotSupportedException>().With.Message.Contain("extension sampling rate"));
    }

    // P41: a present explicit extension must carry a valid frequency.
    [TestCase(13, 0)]
    [TestCase(14, 0)]
    [TestCase(15, 0)]
    public void P41_ReservedOrZeroExtensionRate_IsDamaged(int index, int literal)
    {
        (int Value, int Bits)[] rate = index == 15 ? [(15, 4), (literal, 24)] : [(index, 4)];

        Assert.That(() => ParseExact([(5, 5), (6, 4), (1, 4)], rate, [(2, 5), (0, 3)]), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => ParseExact(Lc24Mono, SbrSync, [(5, 5), (1, 1)], rate), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void LeadingAot5_TruncatedBeforeTheExtensionRate_IsDamaged()
    {
        Assert.That(() => AudioSpecificConfig.Parse([0x2a, 0x10]), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void BitLength_LongerThanTheData_IsRejected()
    {
        Assert.That(() => AudioSpecificConfig.Parse([0x12, 0x10], 17), Throws.TypeOf<ArgumentOutOfRangeException>());
    }
}
