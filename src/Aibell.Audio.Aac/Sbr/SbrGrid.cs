namespace Aibell.Audio.Aac;

/// <summary>The four bs_frame_class values (Table 4.177).</summary>
internal enum SbrFrameClass
{
    FixFix = 0,
    FixVar = 1,
    VarFix = 2,
    VarVar = 3
}

/// <summary>
/// One channel's sbr_grid() (Table 4.69) and the time borders derived from it (4.6.18.3.3, p708-709): t_E, t_Q, r(l), the pointer and l_A.
/// <see cref="Read"/> checks L_E right after the field that sets it, before any array entry is written (Errata C6).
/// </summary>
internal sealed class SbrGrid
{
    public const int MaxEnvelopes = 5;
    public const int MaxNoiseFloors = 2;

    public SbrFrameClass FrameClass;

    /// <summary>L_E = bs_num_env.</summary>
    public int NumEnvelopes;

    /// <summary>L_Q = bs_num_noise.</summary>
    public int NumNoiseFloors;

    public int Pointer;

    /// <summary>l_A of Table 4.176 (−1 for none).</summary>
    public int LA;

    /// <summary>t_E(0..L_E), in time slots.</summary>
    public readonly int[] Borders = new int[MaxEnvelopes + 1];

    /// <summary>t_Q(0..L_Q), in time slots.</summary>
    public readonly int[] NoiseBorders = new int[MaxNoiseFloors + 1];

    /// <summary>r(l): 1 = fTableHigh, 0 = fTableLow.</summary>
    public readonly int[] FreqRes = new int[MaxEnvelopes];

    private readonly int[] relLead = new int[MaxEnvelopes];
    private readonly int[] relTrail = new int[MaxEnvelopes];

    /// <summary>Reads sbr_grid() and derives the borders; <see cref="SbrInvalidReason.None"/> when every check of p708-709 and P39 passes.</summary>
    public SbrInvalidReason Read(ref BitReader reader, int numTimeSlots)
    {
        FrameClass = (SbrFrameClass)reader.ReadBits(2);
        int absLead = 0, absTrail = numTimeSlots, nRelLead = 0, nRelTrail = 0;
        Pointer = 0;
        switch (FrameClass)
        {
            case SbrFrameClass.FixFix:
                {
                    int tmp = (int)reader.ReadBits(2);
                    // Errata C6: tmp = 3 would give 8 envelopes; rejected before the freq_res bit is consumed.
                    if (tmp == 3) return SbrInvalidReason.InvalidGrid;
                    NumEnvelopes = 1 << tmp;
                    int res = reader.ReadBit();
                    for (int l = 0; l < NumEnvelopes; l++) FreqRes[l] = res;
                    nRelLead = NumEnvelopes - 1;
                    int step = (int)Math.Round(numTimeSlots / (double)NumEnvelopes, MidpointRounding.AwayFromZero);
                    for (int l = 0; l < nRelLead; l++) relLead[l] = step;
                    break;
                }
            case SbrFrameClass.FixVar:
                {
                    absTrail += (int)reader.ReadBits(2);
                    nRelTrail = (int)reader.ReadBits(2);
                    NumEnvelopes = nRelTrail + 1;
                    for (int r = 0; r < nRelTrail; r++) relTrail[r] = 2 * (int)reader.ReadBits(2) + 2;
                    Pointer = (int)reader.ReadBits(PointerBits(NumEnvelopes));
                    for (int l = 0; l < NumEnvelopes; l++) FreqRes[NumEnvelopes - 1 - l] = reader.ReadBit();
                    break;
                }
            case SbrFrameClass.VarFix:
                {
                    absLead = (int)reader.ReadBits(2);
                    nRelLead = (int)reader.ReadBits(2);
                    NumEnvelopes = nRelLead + 1;
                    for (int r = 0; r < nRelLead; r++) relLead[r] = 2 * (int)reader.ReadBits(2) + 2;
                    Pointer = (int)reader.ReadBits(PointerBits(NumEnvelopes));
                    for (int l = 0; l < NumEnvelopes; l++) FreqRes[l] = reader.ReadBit();
                    break;
                }
            default:
                {
                    absLead = (int)reader.ReadBits(2);
                    absTrail += (int)reader.ReadBits(2);
                    nRelLead = (int)reader.ReadBits(2);
                    nRelTrail = (int)reader.ReadBits(2);
                    NumEnvelopes = nRelLead + nRelTrail + 1;
                    // Errata C6: up to 7 envelopes are expressible; more than 5 is rejected before any border or r(l) is stored.
                    if (NumEnvelopes > MaxEnvelopes) return SbrInvalidReason.InvalidGrid;
                    for (int r = 0; r < nRelLead; r++) relLead[r] = 2 * (int)reader.ReadBits(2) + 2;
                    for (int r = 0; r < nRelTrail; r++) relTrail[r] = 2 * (int)reader.ReadBits(2) + 2;
                    Pointer = (int)reader.ReadBits(PointerBits(NumEnvelopes));
                    for (int l = 0; l < NumEnvelopes; l++) FreqRes[l] = reader.ReadBit();
                    break;
                }
        }
        NumNoiseFloors = NumEnvelopes > 1 ? 2 : 1;
        return Derive(absLead, absTrail, nRelLead, numTimeSlots);
    }

    /// <summary>ceil(log2(L_E + 1)) as an integer: the bit length of L_E (Table 4.69 Note 2).</summary>
    public static int PointerBits(int numEnvelopes) => 32 - int.LeadingZeroCount(numEnvelopes);

    private SbrInvalidReason Derive(int absLead, int absTrail, int nRelLead, int numTimeSlots)
    {
        int le = NumEnvelopes;
        Borders[0] = absLead;
        Borders[le] = absTrail;
        int sum = absLead;
        for (int l = 1; l <= nRelLead && l < le; l++)
        {
            sum += relLead[l - 1];
            Borders[l] = sum;
        }
        for (int l = nRelLead + 1; l < le; l++)
        {
            int trail = absTrail;
            for (int i = 0; i < le - l; i++) trail -= relTrail[i];
            Borders[l] = trail;
        }
        for (int l = 1; l <= le; l++)
        {
            if (Borders[l] <= Borders[l - 1]) return SbrInvalidReason.InvalidGrid;
        }
        if (Borders[le] > numTimeSlots + 3 || Pointer > le + 1) return SbrInvalidReason.InvalidGrid;

        LA = FrameClass switch
        {
            SbrFrameClass.FixFix => -1,
            SbrFrameClass.VarFix => Pointer > 1 ? Pointer - 1 : -1,
            _ => Pointer > 0 ? le + 1 - Pointer : -1
        };
        NoiseBorders[0] = Borders[0];
        if (le == 1)
        {
            NoiseBorders[1] = Borders[1];
            return SbrInvalidReason.None;
        }
        int middle = FrameClass switch
        {
            SbrFrameClass.FixFix => le / 2,
            SbrFrameClass.VarFix => Pointer == 0 ? 1 : Pointer == 1 ? le - 1 : Pointer - 1,
            _ => Pointer <= 1 ? le - 1 : le + 1 - Pointer
        };
        if (middle < 0 || middle > le) return SbrInvalidReason.InvalidGrid;
        // P39: a middle border on t_E(0) or t_E(L_E) makes a zero-length noise floor.
        if (middle == 0 || middle == le) return SbrInvalidReason.DegenerateNoiseFloor;
        NoiseBorders[1] = Borders[middle];
        NoiseBorders[2] = Borders[le];
        return SbrInvalidReason.None;
    }

    public void CopyFrom(SbrGrid other)
    {
        (FrameClass, NumEnvelopes, NumNoiseFloors, Pointer, LA) = (other.FrameClass, other.NumEnvelopes, other.NumNoiseFloors, other.Pointer, other.LA);
        other.Borders.CopyTo(Borders, 0);
        other.NoiseBorders.CopyTo(NoiseBorders, 0);
        other.FreqRes.CopyTo(FreqRes, 0);
    }
}
