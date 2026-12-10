namespace Aibell.Audio.Aac;

/// <summary>A loudspeaker position of an AAC output channel; the first eleven follow the WAVE channel-mask order.</summary>
internal enum Speaker : byte
{
    FrontLeft,
    FrontRight,
    FrontCentre,
    Lfe,
    BackLeft,
    BackRight,
    FrontLeftOfCentre,
    FrontRightOfCentre,
    BackCentre,
    SideLeft,
    SideRight,
    WideLeft,
    WideRight,
    SurroundLeft,
    SurroundRight
}

/// <summary>
/// The channel layout of a program_config_element() (ISO/IEC 14496-3 Table 4.2, semantics in ISO/IEC 13818-7 subclause 8.5): the decoder's output
/// slots in the order of the PCE's lists (front, side, back, then LFE), the element (type and instance tag) behind each, and the speaker of each slot.
/// </summary>
/// <remarks>
/// <para>Speakers follow 13818-7 §8.5.2.2: an odd number of front channels has a centre SCE, and the other front channels are left/right pairs listed
/// from the centre outwards (one pair is left/right; with more, the first is the pair beside the centre, as for channel configuration 7). Side pairs
/// run front to back. Back pairs run from the outside in, and an odd number of back channels ends with the back-centre SCE.</para>
/// <para>Compatibility, measured on streams written by FFmpeg's encoder with <c>-aac_pce</c>: the centre SCE may follow the front pair rather than
/// lead the list, and an unpaired side SCE (which that encoder writes for the LFE of 4.1, 5.1, 6.1 and 7.1) is taken as an LFE.</para>
/// </remarks>
internal sealed class ProgramLayout
{
    public const int MaxChannels = 8;

    // Speakers of the canonical WAVE layout for each channel count, as the player's ChannelMixer assumes them without a channel mask.
    private static readonly Speaker[][] CanonicalWave =
    [
        [],
        [Speaker.FrontCentre],
        [Speaker.FrontLeft, Speaker.FrontRight],
        [Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre],
        [Speaker.FrontLeft, Speaker.FrontRight, Speaker.BackLeft, Speaker.BackRight],
        [Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre, Speaker.BackLeft, Speaker.BackRight],
        [Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre, Speaker.Lfe, Speaker.BackLeft, Speaker.BackRight],
        [Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre, Speaker.Lfe, Speaker.BackCentre, Speaker.SideLeft, Speaker.SideRight],
        [Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre, Speaker.Lfe, Speaker.BackLeft, Speaker.BackRight, Speaker.SideLeft, Speaker.SideRight]
    ];

    // Built after CanonicalWave, which it uses.
    private static readonly ProgramLayout?[] StandardLayouts = BuildStandard();

    // slot + 1 of each (element kind, tag): SCE, CPE and LFE at 0, 16 and 32.
    private readonly sbyte[] slotOf = new sbyte[48];

    // The PCE's lists as read: the four counts, then (is_cpe << 4 | tag) per front, side and back element, then the LFE tags.
    private byte[] signature = [];

    private ProgramLayout(Speaker[] speakers, string? problem)
    {
        Speakers = speakers;
        Problem = problem;
        Roles = Array.ConvertAll(speakers, Role);
        (WaveOrder, ChannelMask) = BuildWaveOrder(speakers);
    }

    /// <summary>The speaker of each output slot.</summary>
    public Speaker[] Speakers { get; }

    public int Channels => Speakers.Length;

    /// <summary>Why the layout cannot be set up (too many channels, an element listed twice), or null when it can.</summary>
    public string? Problem { get; }

    /// <summary>True when the program is exactly one SCE and nothing else (P25: a mono core that parametric stereo may widen).</summary>
    public bool SingleSce { get; private set; }

    /// <summary>The fold-down role of each slot, in the names <see cref="AacDecoder.MixToStereo"/> uses.</summary>
    public string[] Roles { get; }

    /// <summary>For each channel of the WAVE-order output, the slot that feeds it (see <see cref="BuildWaveOrder"/>).</summary>
    public int[] WaveOrder { get; }

    /// <summary>
    /// The WAVE speaker mask (dwChannelMask) of the <see cref="WaveOrder"/> output, or 0 when the speakers cannot all have a bit and the output takes
    /// the canonical layout of its count instead.
    /// </summary>
    public int ChannelMask { get; }

    /// <summary>The first output slot of an SCE (0), CPE (1) or LFE (3) with this instance tag, or -1 when the program does not list it.</summary>
    public int Slot(int elementId, int tag)
    {
        int kind = elementId switch { 0 => 0, 1 => 1, 3 => 2, _ => -1 };
        return kind < 0 ? -1 : slotOf[kind * 16 + tag] - 1;
    }

    /// <summary>True when both layouts put the same speakers in the same slots.</summary>
    public bool SameSpeakers(ProgramLayout? other) => other is not null && Speakers.AsSpan().SequenceEqual(other.Speakers);

    /// <summary>True when both layouts also take every element to the same slots.</summary>
    public bool SameMapping(ProgramLayout? other) => SameSpeakers(other) && slotOf.AsSpan().SequenceEqual(other!.slotOf);

    /// <summary>The speakers of channel configuration 1-7 (Table 1.19) in the decoder's element order, or null for 0 and other values.</summary>
    public static ProgramLayout? Standard(int channelConfiguration) =>
        channelConfiguration is > 0 and < 8 ? StandardLayouts[channelConfiguration] : null;

    /// <summary>The standard layout with <paramref name="channels"/> channels, which a stream without any configuration is taken to use.</summary>
    public static ProgramLayout? StandardForCount(int channels) => channels switch
    {
        >= 1 and <= 6 => StandardLayouts[channels],
        8 => StandardLayouts[7],
        _ => null
    };

    /// <summary>
    /// Reads a program_config_element() after its element id (in a raw_data_block) or in a GASpecificConfig. The reader is positioned so that its
    /// byte alignment is the one the PCE needs: the block's start, or the AudioSpecificConfig's (Table 4.2, note 1).
    /// </summary>
    public static ProgramLayout Read(ref BitReader reader) => Read(ref reader, null);

    /// <summary>
    /// <see cref="Read(ref BitReader)"/>, returning <paramref name="reuse"/> itself when the PCE lists the same elements, so a PCE repeated in
    /// every block allocates nothing.
    /// </summary>
    public static ProgramLayout Read(ref BitReader reader, ProgramLayout? reuse)
    {
        reader.Skip(4 + 2 + 4); // element_instance_tag, object_type, sampling_frequency_index
        int front = (int)reader.ReadBits(4), side = (int)reader.ReadBits(4), back = (int)reader.ReadBits(4);
        int lfe = (int)reader.ReadBits(2), assoc = (int)reader.ReadBits(3), coupling = (int)reader.ReadBits(4);
        if (reader.ReadFlag()) reader.Skip(4); // mono mixdown
        if (reader.ReadFlag()) reader.Skip(4); // stereo mixdown
        if (reader.ReadFlag()) reader.Skip(3); // matrix mixdown (advised against, 4.5.1.2.2.3)
        Span<byte> read = stackalloc byte[4 + front + side + back + lfe];
        read[0] = (byte)front;
        read[1] = (byte)side;
        read[2] = (byte)back;
        read[3] = (byte)lfe;
        for (int i = 4; i < read.Length - lfe; i++) read[i] = (byte)(reader.ReadBits(1) << 4 | reader.ReadBits(4));
        for (int i = read.Length - lfe; i < read.Length; i++) read[i] = (byte)reader.ReadBits(4);
        reader.Skip(assoc * 4 + coupling * 5);
        reader.ByteAlign();
        reader.Skip((int)reader.ReadBits(8) * 8);
        if (reuse is not null && read.SequenceEqual(reuse.signature)) return reuse;

        (bool Pair, int Tag)[] elements = new (bool, int)[front + side + back];
        for (int i = 0; i < elements.Length; i++) elements[i] = ((read[4 + i] & 0x10) != 0, read[4 + i] & 15);
        int[] lfeTags = new int[lfe];
        for (int i = 0; i < lfe; i++) lfeTags[i] = read[read.Length - lfe + i];
        ProgramLayout layout = Build(elements.AsSpan(0, front), elements.AsSpan(front, side), elements.AsSpan(front + side, back), lfeTags);
        layout.signature = read.ToArray();
        return layout;
    }

    private static ProgramLayout Build(ReadOnlySpan<(bool Pair, int Tag)> front, ReadOnlySpan<(bool Pair, int Tag)> side,
        ReadOnlySpan<(bool Pair, int Tag)> back, ReadOnlySpan<int> lfe)
    {
        int channels = lfe.Length;
        foreach ((bool pair, _) in front) channels += pair ? 2 : 1;
        foreach ((bool pair, _) in side) channels += pair ? 2 : 1;
        foreach ((bool pair, _) in back) channels += pair ? 2 : 1;
        if (channels is 0 or > MaxChannels)
            return new ProgramLayout([], channels == 0 ? "The program has no channels." : $"The program has {channels} channels; at most {MaxChannels} are supported.");

        Speaker[] speakers = new Speaker[channels];
        List<(int Kind, int Tag, int Slot)> slots = new(channels);
        int next = 0;
        Place(front, 0, speakers, slots, ref next);
        Place(side, 1, speakers, slots, ref next);
        Place(back, 2, speakers, slots, ref next);
        foreach (int tag in lfe)
        {
            speakers[next] = Speaker.Lfe;
            slots.Add((2, tag, next++));
        }

        ProgramLayout layout = new(speakers, null);
        foreach ((int kind, int tag, int slot) in slots)
        {
            if (layout.slotOf[kind * 16 + tag] != 0) return new ProgramLayout([], "The program lists an element twice.");
            layout.slotOf[kind * 16 + tag] = (sbyte)(slot + 1);
        }
        layout.SingleSce = front.Length + side.Length + back.Length == 1 && lfe.Length == 0 && !front.IsEmpty && !front[0].Pair;
        return layout;
    }

    // Lays out one list (0 front, 1 side, 2 back) in the PCE's order: every element keeps its listed place, and the speakers come from the
    // pairing rules of 13818-7 §8.5.2.2.
    private static void Place(ReadOnlySpan<(bool Pair, int Tag)> list, int group, Speaker[] speakers, List<(int Kind, int Tag, int Slot)> slots, ref int next)
    {
        int channels = 0, singles = 0;
        foreach ((bool pair, _) in list)
        {
            channels += pair ? 2 : 1;
            if (!pair) singles++;
        }
        // The SCE without a partner: the first front SCE (the centre) or the last back SCE (back centre) when the list has an odd number of
        // channels; in the side list the unpaired last SCE, taken as an LFE (see the remarks).
        int loneSingle = channels % 2 == 0 ? -1 : group == 0 ? 0 : singles - 1;
        int pairCount = channels / 2;
        int pairIndex = 0, single = 0;
        int pendingSlot = -1;
        foreach ((bool pair, int tag) in list)
        {
            int slot = next;
            if (pair)
            {
                slots.Add((1, tag, slot));
                (speakers[slot], speakers[slot + 1]) = PairSpeakers(group, pairIndex++, pairCount);
                next += 2;
                continue;
            }
            slots.Add((0, tag, slot));
            next++;
            if (single++ == loneSingle)
            {
                speakers[slot] = group switch { 0 => Speaker.FrontCentre, 1 => Speaker.Lfe, _ => Speaker.BackCentre };
                continue;
            }
            if (pendingSlot < 0)
            {
                pendingSlot = slot;
                continue;
            }
            // Two SCEs form a left/right pair, in the place of the first.
            (speakers[pendingSlot], speakers[slot]) = PairSpeakers(group, pairIndex++, pairCount);
            pendingSlot = -1;
        }
    }

    private static (Speaker Left, Speaker Right) PairSpeakers(int group, int index, int pairs) => group switch
    {
        0 when pairs == 1 || index == 1 => (Speaker.FrontLeft, Speaker.FrontRight),
        0 when index == 0 => (Speaker.FrontLeftOfCentre, Speaker.FrontRightOfCentre),
        0 => (Speaker.WideLeft, Speaker.WideRight),
        1 when index == 0 => (Speaker.SideLeft, Speaker.SideRight),
        2 when index == 0 => (Speaker.BackLeft, Speaker.BackRight),
        _ => (Speaker.SurroundLeft, Speaker.SurroundRight)
    };

    private static string Role(Speaker speaker) => speaker switch
    {
        Speaker.FrontCentre => "C",
        Speaker.FrontLeft or Speaker.FrontLeftOfCentre or Speaker.WideLeft => "L",
        Speaker.FrontRight or Speaker.FrontRightOfCentre or Speaker.WideRight => "R",
        Speaker.SideLeft or Speaker.BackLeft or Speaker.SurroundLeft => "Ls",
        Speaker.SideRight or Speaker.BackRight or Speaker.SurroundRight => "Rs",
        Speaker.BackCentre => "S",
        _ => "LFE"
    };

    // The WAVE speaker bits (dwChannelMask) each AAC speaker may take, best first. The outermost front pair (of three) and the extra surround pair
    // have no bits of their own: they take the nearest free ones (the sides for a front pair beyond FL/FR and FLC/FRC).
    private static ReadOnlySpan<int> BitsFor(Speaker speaker) => speaker switch
    {
        Speaker.FrontLeft => [0, 6],
        Speaker.FrontRight => [1, 7],
        Speaker.FrontCentre => [2],
        Speaker.Lfe => [3],
        Speaker.BackLeft => [4, 9],
        Speaker.BackRight => [5, 10],
        Speaker.FrontLeftOfCentre => [6, 0],
        Speaker.FrontRightOfCentre => [7, 1],
        Speaker.BackCentre => [8],
        Speaker.SideLeft => [9, 4],
        Speaker.SideRight => [10, 5],
        Speaker.WideLeft => [0, 6, 9],
        Speaker.WideRight => [1, 7, 10],
        Speaker.SurroundLeft => [4, 9],
        _ => [5, 10]
    };

    /// <summary>
    /// The WAVE-order output of the program's speakers: each speaker takes its WAVE speaker bit (or the nearest free one for the speakers WAVE has no
    /// bit for), and the channels follow in the order of their bits, as dwChannelMask lays them out. Speakers that cannot all get a bit of their own
    /// (two LFEs, say) fall back to the canonical layout of the count, which the player assumes without a mask (see <see cref="BuildCanonicalOrder"/>).
    /// </summary>
    private static (int[] Order, int Mask) BuildWaveOrder(Speaker[] speakers)
    {
        int count = speakers.Length;
        if (count == 0) return ([], 0);
        Span<int> bitOf = stackalloc int[count];
        int mask = 0;
        // Speakers with a bit of their own first, so the stand-ins only take what is left.
        for (int pass = 0; pass < 2; pass++)
        {
            for (int s = 0; s < count; s++)
            {
                bool standIn = speakers[s] is Speaker.WideLeft or Speaker.WideRight or Speaker.SurroundLeft or Speaker.SurroundRight;
                if (standIn != (pass == 1)) continue;
                bitOf[s] = -1;
                foreach (int bit in BitsFor(speakers[s]))
                {
                    if ((mask & 1 << bit) != 0) continue;
                    bitOf[s] = bit;
                    mask |= 1 << bit;
                    break;
                }
                if (bitOf[s] < 0) return (BuildCanonicalOrder(speakers), 0);
            }
        }
        int[] order = new int[count];
        int next = 0;
        for (int bit = 0; bit < 11; bit++)
        {
            for (int s = 0; s < count; s++)
            {
                if (bitOf[s] == bit) order[next++] = s;
            }
        }
        return (order, mask);
    }

    /// <summary>
    /// Fills the canonical WAVE layout of the channel count (the one the player's mixer assumes for it) from the program's speakers: first every exact
    /// speaker match, then the nearest kind (another left front speaker for front left, a side or extra surround for a back speaker and the reverse), then
    /// what is left, in slot order.
    /// </summary>
    private static int[] BuildCanonicalOrder(Speaker[] speakers)
    {
        int count = speakers.Length;
        int[] order = new int[count];
        Speaker[] canonical = CanonicalWave[count];
        Array.Fill(order, -1);
        Span<bool> used = stackalloc bool[count];
        for (int pass = 0; pass < 2; pass++)
        {
            for (int w = 0; w < count; w++)
            {
                if (order[w] >= 0) continue;
                for (int s = 0; s < count && order[w] < 0; s++)
                {
                    if (used[s] || !(pass == 0 ? speakers[s] == canonical[w] : Near(canonical[w], speakers[s]))) continue;
                    order[w] = s;
                    used[s] = true;
                }
            }
        }
        int nextFree = 0;
        for (int w = 0; w < count; w++)
        {
            if (order[w] >= 0) continue;
            while (used[nextFree]) nextFree++;
            order[w] = nextFree;
            used[nextFree] = true;
        }
        return order;
    }

    private static bool Near(Speaker wanted, Speaker have) => wanted switch
    {
        Speaker.FrontLeft => have is Speaker.FrontLeftOfCentre or Speaker.WideLeft,
        Speaker.FrontRight => have is Speaker.FrontRightOfCentre or Speaker.WideRight,
        Speaker.BackLeft => have is Speaker.SideLeft or Speaker.SurroundLeft,
        Speaker.BackRight => have is Speaker.SideRight or Speaker.SurroundRight,
        Speaker.SideLeft => have is Speaker.BackLeft or Speaker.SurroundLeft,
        Speaker.SideRight => have is Speaker.BackRight or Speaker.SurroundRight,
        _ => false
    };

    private static ProgramLayout?[] BuildStandard()
    {
        // Table 1.19 as element lists; configuration 4's back SCE is the back centre and configuration 7's second front pair the outer one.
        (bool, int)[] sce = [(false, 0)], cpe = [(true, 0)];
        ProgramLayout?[] layouts = new ProgramLayout?[8];
        layouts[1] = Build(sce, [], [], []);
        layouts[2] = Build(cpe, [], [], []);
        layouts[3] = Build([(false, 0), (true, 0)], [], [], []);
        layouts[4] = Build([(false, 0), (true, 0)], [], [(false, 1)], []);
        layouts[5] = Build([(false, 0), (true, 0)], [], [(true, 1)], []);
        layouts[6] = Build([(false, 0), (true, 0)], [], [(true, 1)], [0]);
        layouts[7] = Build([(false, 0), (true, 0), (true, 1)], [], [(true, 2)], [0]);
        return layouts;
    }
}
