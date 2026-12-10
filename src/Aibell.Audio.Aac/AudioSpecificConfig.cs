namespace Aibell.Audio.Aac;

/// <summary>
/// The AudioSpecificConfig of ISO/IEC 14496-3 subclause 1.6.2.1 (Table 1.15) for an AAC-LC or AAC Main core, with the SBR and PS signalling of
/// HE-AAC: the leading form (object type 5 or 29 first) and the backward-compatible tail (sync 0x2B7, then 0x548 for PS).
/// </summary>
/// <remarks>
/// <para>Compatibility departures, recorded in docs/modernization/aac-he.md and docs/he-aac-sbr-plan.md §1.2-§1.4:</para>
/// <list type="bullet">
/// <item>Errata D1: the tail is looked for bit by bit (first 0x2B7 wins) from the end of the complete GASpecificConfig, not only at the ISO
/// position; <see cref="ExtensionSearchOffsetBits"/> is the number of bits skipped. Only with a known ASC length (P44).</item>
/// <item>Errata D3, revised 2026-12-07 and 2026-12-08: a core rate given by the 24-bit escape that equals one of the thirteen indexed rates decodes
/// exactly like its index (<see cref="LiteralCoreRate"/>). Any other literal is the actual rate (ISO 4.5.1.1): <see cref="SampleRate"/> keeps it
/// for the clock and the output, while <see cref="SamplingIndex"/> names the tables that serve it (Table 4.82). A literal 0 is damaged.</item>
/// <item>P40: a present explicit extension rate must equal the core rate or twice it; P41: literal 0 and the reserved indices 13 and 14 are damaged.</item>
/// <item>P45: 0x548 is read only positionally, as the child of a positive SBR extension; an explicit SBR-off keeps PS off.</item>
/// <item>P46: a tail extension of object type 22 (ER BSAC) is refused; P47: a recognised tail that does not fit the ASC length is damaged.</item>
/// </list>
/// </remarks>
internal sealed record AudioSpecificConfig(int ObjectType, int SamplingIndex, int SampleRate, int ChannelConfiguration)
{
    private const int SbrObjectType = 5;
    private const int PsObjectType = 29;
    private const int BsacObjectType = 22;
    private const uint SbrSyncExtension = 0x2B7;
    private const uint PsSyncExtension = 0x548;

    /// <summary>
    /// True when the core rate came from the 24-bit escape. <see cref="SamplingIndex"/> is then the index of that same rate, or for a rate that has no
    /// index the index of the tables that serve it (Table 4.82), while <see cref="SampleRate"/> stays the literal.
    /// </summary>
    public bool LiteralCoreRate { get; init; }

    /// <summary>The object type of the AAC core: <see cref="ObjectType"/> unless the leading object type is 5 or 29.</summary>
    public int CoreObjectType { get; init; } = ObjectType;

    /// <summary>True when SBR is signalled present, false when it is signalled absent, null when only implicit signalling can tell.</summary>
    public bool? Sbr { get; init; }

    /// <summary>True when PS is signalled present, false when it is signalled absent (or SBR is off), null when undeclared.</summary>
    public bool? Ps { get; init; }

    /// <summary>The signalled extension sampling frequency index (15 for a 24-bit literal rate), or -1 without an SBR extension.</summary>
    public int ExtensionSamplingIndex { get; init; } = -1;

    /// <summary>The SBR output rate signalled by the extension, or 0 without an SBR extension.</summary>
    public int ExtensionSamplingRate { get; init; }

    /// <summary>The bits skipped before the tail's 0x2B7 (0 at the ISO position, Errata D1), or -1 when no tail marker was found.</summary>
    public int ExtensionSearchOffsetBits { get; init; } = -1;

    /// <summary>True for the leading form (object type 5 or 29 first), false for the tail form or no explicit SBR (Errata D2).</summary>
    public bool LeadingSbrAot => ObjectType is SbrObjectType or PsObjectType;

    /// <summary>The output rate the configuration commits to: the extension rate with explicit SBR, otherwise the core rate (implicit SBR may still double it).</summary>
    public int OutputSampleRate => Sbr == true ? ExtensionSamplingRate : SampleRate;

    /// <summary>The program_config_element() of the GASpecificConfig: the channel layout when <see cref="ChannelConfiguration"/> is 0, else null.</summary>
    public ProgramLayout? Program { get; init; }

    public int Channels => Program?.Channels ?? (ChannelConfiguration == 7 ? 8 : ChannelConfiguration);

    /// <summary>True when the core is exactly one SCE: channel configuration 1, or a program of one SCE (P25).</summary>
    public bool SingleSce => Program?.SingleSce ?? ChannelConfiguration == 1;

    /// <summary>
    /// Parses <paramref name="data"/>. <paramref name="bitLength"/> is the ASC length in bits (MP4: 8 × the DecoderSpecificInfo size); without it the
    /// tail is not looked for. Throws <see cref="NotSupportedException"/> for what the decoder cannot play and <see cref="InvalidDataException"/>
    /// for a damaged configuration.
    /// </summary>
    public static AudioSpecificConfig Parse(ReadOnlySpan<byte> data, int? bitLength = null)
    {
        int limit = bitLength ?? data.Length * 8;
        ArgumentOutOfRangeException.ThrowIfNegative(limit, nameof(bitLength));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, data.Length * 8, nameof(bitLength));
        try
        {
            Reader reader = new(data, limit);
            int objectType = reader.ReadObjectType();
            int samplingIndex = (int)reader.Read(4);
            bool literalCore = samplingIndex == 15;
            int coreRate = literalCore ? reader.ReadLiteralCoreRate() : 0;
            if (literalCore) samplingIndex = SamplingRates.ToIndex(coreRate) is int exact and >= 0 ? exact : SamplingRates.TableIndex(coreRate);
            int channels = (int)reader.Read(4);
            int coreType = objectType;
            bool? sbr = null, ps = null;
            int extensionIndex = -1, extensionRate = 0;
            if (objectType is SbrObjectType or PsObjectType)
            {
                sbr = true;
                if (objectType == PsObjectType) ps = true;
                (extensionIndex, extensionRate) = reader.ReadExtensionRate();
                coreType = reader.ReadObjectType();
                if (coreType is not (1 or 2)) throw new NotSupportedException($"AAC object type {coreType} is not supported as the HE-AAC core.");
            }
            else if (objectType is not (1 or 2 or 4))
            {
                throw new NotSupportedException($"AAC object type {objectType} is not supported.");
            }
            if (samplingIndex > 12) throw new NotSupportedException("This AAC sampling rate is not supported.");
            if (channels > 7) throw new NotSupportedException("This AAC channel configuration is not supported.");
            // GASpecificConfig (subclause 4.4.1, Table 4.1) for object types 1 and 2.
            if (reader.ReadFlag()) throw new NotSupportedException("AAC frames of 960 samples are not supported.");
            if (reader.ReadFlag()) throw new NotSupportedException("Scalable AAC is not supported.");
            bool extension = reader.ReadFlag();
            // Channel configuration 0: the layout is the program_config_element() that follows (Table 4.1).
            ProgramLayout? program = channels == 0 ? reader.ReadProgram() : null;
            if (program?.Problem is { } problem) throw new NotSupportedException("This AAC channel layout is not supported: " + problem);
            if (extension) reader.Read(1); // extensionFlag3

            int searchOffset = -1;
            if (sbr is null && bitLength is not null)
            {
                int start = reader.Position;
                while (reader.BitsLeft >= 16)
                {
                    if (reader.Peek(11) != SbrSyncExtension)
                    {
                        reader.Read(1);
                        continue;
                    }
                    searchOffset = reader.Position - start;
                    reader.Read(11);
                    int extensionType = reader.ReadObjectType();
                    if (extensionType == BsacObjectType) throw new NotSupportedException("The AAC configuration declares an unsupported extension (object type 22).");
                    if (extensionType != SbrObjectType) break;
                    if (!reader.ReadFlag())
                    {
                        sbr = ps = false;
                        break;
                    }
                    sbr = true;
                    (extensionIndex, extensionRate) = reader.ReadExtensionRate();
                    if (reader.BitsLeft >= 12 && reader.Read(11) == PsSyncExtension) ps = reader.ReadFlag();
                    break;
                }
            }

            if (!literalCore) coreRate = SamplingRates.FromIndex(samplingIndex);
            if (sbr == true && extensionRate != coreRate && extensionRate != 2 * coreRate)
                throw new NotSupportedException($"The HE-AAC extension sampling rate {extensionRate} Hz is not supported with a {coreRate} Hz core.");
            return new AudioSpecificConfig(objectType, samplingIndex, coreRate, channels)
            {
                LiteralCoreRate = literalCore,
                CoreObjectType = coreType,
                Sbr = sbr,
                Ps = ps,
                ExtensionSamplingIndex = extensionIndex,
                ExtensionSamplingRate = extensionRate,
                ExtensionSearchOffsetBits = searchOffset,
                Program = program
            };
        }
        catch (AacException exception)
        {
            throw new InvalidDataException("The AAC configuration is damaged.", exception);
        }
    }

    /// <summary>A bit reader bounded by the logical ASC length: a field that does not fit is damaged configuration (P47).</summary>
    private ref struct Reader(ReadOnlySpan<byte> data, int limit)
    {
        private BitReader bits = new(data);

        public readonly int Position => bits.BitPosition;

        public readonly int BitsLeft => limit - bits.BitPosition;

        public readonly uint Peek(int count) => bits.Peek(count);

        public uint Read(int count)
        {
            if (count > BitsLeft) throw new AacException("The AAC configuration ended inside a field.");
            return bits.ReadBits(count);
        }

        public bool ReadFlag() => Read(1) != 0;

        /// <summary>Reads a program_config_element(); its byte alignment is relative to the start of the ASC, where this reader starts.</summary>
        public ProgramLayout ReadProgram()
        {
            ProgramLayout program = ProgramLayout.Read(ref bits);
            if (bits.BitPosition > limit) throw new AacException("The AAC configuration ended inside its program config element.");
            return program;
        }

        public int ReadObjectType()
        {
            int type = (int)Read(5);
            return type == 31 ? 32 + (int)Read(6) : type;
        }

        /// <summary>Reads the 24-bit core rate after index 15 (revised Errata D3).</summary>
        public int ReadLiteralCoreRate()
        {
            int rate = (int)Read(24);
            if (rate == 0) throw new AacException("The AAC core sampling rate is zero.");
            return rate;
        }

        public (int Index, int Rate) ReadExtensionRate()
        {
            int index = (int)Read(4);
            int rate = index == 15 ? (int)Read(24) : index is 13 or 14 ? 0 : SamplingRates.FromIndex(index);
            if (rate == 0) throw new AacException("The SBR extension sampling rate is reserved or zero.");
            return (index, rate);
        }
    }
}
