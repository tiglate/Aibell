namespace Aibell.Audio.Aac;

/// <summary>Why a ps_data() payload was rejected (plan §7 PS1, the PS rejection rule).</summary>
public enum PsInvalidReason
{
    None,

    /// <summary>iid_mode or icc_mode 6 or 7 (reserved, Tables 8.24/8.27).</summary>
    ReservedMode,

    /// <summary>A VAR_BORDERS border_position below the one before it (Errata §12.1; equal endpoints are accepted).</summary>
    DecreasingBorder,

    /// <summary>The payload or its phase extension ended before its syntax closed (a nested overrun, Review G17 F4a).</summary>
    Truncated,

    /// <summary>A bit pattern that is no codeword of Tables 8.B.17-8.B.21.</summary>
    InvalidCodeword,

    /// <summary>A decoded IID index outside its grid (±7 coarse, ±15 fine) or an ICC index outside 0..7 (Errata §11.1).</summary>
    RangeCheck,

    /// <summary>A time-coded first envelope after a mode change, which Subpart 8 forbids (P53, strict).</summary>
    ModeChangeTimeCoded,

    /// <summary>enable_ipdopd set while IID is disabled, which Subpart 8 forbids (P54).</summary>
    IpdWithoutIid,
}

/// <summary>
/// One parsed ps_data() (Tables 8.9-8.14, p1110-1112) on top of the installed PS header and prediction bases: the envelope endpoints with the
/// Errata C13 synthetic tail, the decoded IID/ICC/IPD/OPD indices per envelope, and the per-family raw rows the next frame predicts from.
/// Three instances (committed, work, staged) make every commit atomic (P48, P51); nothing here allocates after construction.
/// </summary>
internal sealed class PsFrame
{
    /// <summary>Four transmitted envelopes plus the synthetic tail envelope at slot 31 (Errata C13).</summary>
    public const int MaxEnvelopes = 5;

    public const int MaxIidIcc = 34;
    public const int MaxPhase = 17;

    /// <summary>numQMFSlots of the PS grid, never derived from SBR's slot count (§7 PS readiness 4).</summary>
    public const int Slots = 32;

    /// <summary>nr_iid_par_tab and nr_icc_par_tab for modes 0-5 (Tables 8.24/8.27).</summary>
    public static ReadOnlySpan<int> ParameterCount => [10, 20, 34, 10, 20, 34];

    /// <summary>nr_ipdopd_par_tab for iid_mode 0-5 (Table 8.24).</summary>
    public static ReadOnlySpan<int> PhaseCount => [5, 11, 17, 5, 11, 17];

    /// <summary>num_env_tab[frame_class][num_env_idx] (Table 8.29).</summary>
    public static ReadOnlySpan<int> EnvelopeCount => [0, 1, 2, 4, 1, 2, 3, 4];

    /// <summary>True once a valid PS header has activated PS (Errata D15); cleared by the rejection rule and by Reset (P49, P7).</summary>
    public bool Active;

    public bool EnableIid;
    public int IidMode;
    public bool EnableIcc;
    public int IccMode;
    public bool EnableExt;

    /// <summary>The phase extension was present with enable_ipdopd = 1 this frame (a missing extension counts as off, P55).</summary>
    public bool EnableIpdOpd;

    public int FrameClass;

    /// <summary>num_env as transmitted (0 holds the previous indices).</summary>
    public int NumEnv;

    /// <summary>Envelopes to render: NumEnv plus a synthetic one at slot 31 when the transmitted ones end earlier or there are none.</summary>
    public int Envelopes;

    /// <summary>The endpoint slot n_e of each envelope; the last is always 31.</summary>
    public readonly int[] Borders = new int[MaxEnvelopes];

    public bool SyntheticTail;
    public bool EqualBorders;

    // Per-parse outcomes, read once at commit (not state).
    public bool Activated;
    public bool StartupRuleBypass;

    /// <summary>The stereo band count differs from the previously committed frame's (Table 8.44); the PS2 one-shot marker (P52).</summary>
    public bool GridChanged;

    /// <summary>This ps_data carried no phase extension and held the last phase cues (P55).</summary>
    public bool PhaseHeld;

    /// <summary>The coded direction of each transmitted envelope per family (true = over time), for diagnosis.</summary>
    public readonly bool[] IidDt = new bool[MaxEnvelopes];

    public readonly bool[] IccDt = new bool[MaxEnvelopes];
    public readonly bool[] IpdDt = new bool[MaxEnvelopes];
    public readonly bool[] OpdDt = new bool[MaxEnvelopes];

    /// <summary>34 or 20 stereo bands (Table 8.44, p1154); a frame with both families disabled keeps the previous count.</summary>
    public int StereoBands = 20;

    public readonly int[][] Iid = Rows(MaxIidIcc);
    public readonly int[][] Icc = Rows(MaxIidIcc);
    public readonly int[][] Ipd = Rows(MaxPhase);
    public readonly int[][] Opd = Rows(MaxPhase);

    // The prediction base of each family: the last accepted transmitted envelope at full width, with the mode it was coded in (P53); a
    // disabled family has a zero row and no mode (−1), so a later time-coded first envelope predicts from 0 (Subpart 8 "no previous parameter").
    public readonly int[] IidBase = new int[MaxIidIcc];
    public readonly int[] IccBase = new int[MaxIidIcc];
    public readonly int[] IpdBase = new int[MaxPhase];
    public readonly int[] OpdBase = new int[MaxPhase];
    public int IidBaseMode = -1;
    public int IccBaseMode = -1;
    public int PhaseBaseMode = -1;

    public int IidCount => EnableIid ? ParameterCount[IidMode] : 0;
    public int IccCount => EnableIcc ? ParameterCount[IccMode] : 0;

    /// <summary>nr_ipdopd_par from the current iid_mode (only read when IID is enabled, P54).</summary>
    public int PhaseParameters => PhaseCount[IidMode];

    private static int[][] Rows(int width)
    {
        int[][] rows = new int[MaxEnvelopes][];
        for (int e = 0; e < MaxEnvelopes; e++) rows[e] = new int[width];
        return rows;
    }

    public void CopyFrom(PsFrame other)
    {
        Active = other.Active;
        EnableIid = other.EnableIid;
        IidMode = other.IidMode;
        EnableIcc = other.EnableIcc;
        IccMode = other.IccMode;
        EnableExt = other.EnableExt;
        EnableIpdOpd = other.EnableIpdOpd;
        FrameClass = other.FrameClass;
        NumEnv = other.NumEnv;
        Envelopes = other.Envelopes;
        Array.Copy(other.Borders, Borders, MaxEnvelopes);
        SyntheticTail = other.SyntheticTail;
        EqualBorders = other.EqualBorders;
        StereoBands = other.StereoBands;
        for (int e = 0; e < MaxEnvelopes; e++)
        {
            Array.Copy(other.Iid[e], Iid[e], MaxIidIcc);
            Array.Copy(other.Icc[e], Icc[e], MaxIidIcc);
            Array.Copy(other.Ipd[e], Ipd[e], MaxPhase);
            Array.Copy(other.Opd[e], Opd[e], MaxPhase);
        }
        Array.Copy(other.IidBase, IidBase, MaxIidIcc);
        Array.Copy(other.IccBase, IccBase, MaxIidIcc);
        Array.Copy(other.IpdBase, IpdBase, MaxPhase);
        Array.Copy(other.OpdBase, OpdBase, MaxPhase);
        IidBaseMode = other.IidBaseMode;
        IccBaseMode = other.IccBaseMode;
        PhaseBaseMode = other.PhaseBaseMode;
    }

    /// <summary>
    /// The PS rejection rule and seek clearing (P48, P49, P7): inactive, header and rows gone, so only a new valid header reactivates; the
    /// stereo band count is kept (a grid change needs an explicit count change, §7 PS2).
    /// </summary>
    public void Clear()
    {
        Active = false;
        EnableIid = EnableIcc = EnableExt = EnableIpdOpd = false;
        IidMode = IccMode = 0;
        FrameClass = NumEnv = Envelopes = 0;
        Array.Clear(Borders);
        SyntheticTail = EqualBorders = false;
        for (int e = 0; e < MaxEnvelopes; e++)
        {
            Array.Clear(Iid[e]);
            Array.Clear(Icc[e]);
            Array.Clear(Ipd[e]);
            Array.Clear(Opd[e]);
        }
        Array.Clear(IidBase);
        Array.Clear(IccBase);
        Array.Clear(IpdBase);
        Array.Clear(OpdBase);
        IidBaseMode = IccBaseMode = PhaseBaseMode = -1;
    }
}
