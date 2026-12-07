namespace Aibell.Audio.Aac;

/// <summary>
/// ps_data() (Tables 8.9-8.14, p1110-1112) and the index reconstruction of 8.5.2 (p1122-1125), as a nested reader bounded by the id-2
/// extension budget of the enclosing sbr_data() (Errata C2, Review G17 F4a). Total: every malformed payload ends as a named
/// <see cref="PsInvalidReason"/>, never an exception, and only the frame it is given is written (the caller stages it, P48, P51).
/// </summary>
internal static class PsReader
{
    private static readonly HuffmanDecoder IidFineDf = new(SbrTables.PsIidFineDf);
    private static readonly HuffmanDecoder IidFineDt = new(SbrTables.PsIidFineDt);
    private static readonly HuffmanDecoder IidCoarseDf = new(SbrTables.PsIidCoarseDf);
    private static readonly HuffmanDecoder IidCoarseDt = new(SbrTables.PsIidCoarseDt);
    private static readonly HuffmanDecoder IccDf = new(SbrTables.PsIccDf);
    private static readonly HuffmanDecoder IccDt = new(SbrTables.PsIccDt);
    private static readonly HuffmanDecoder IpdDf = new(SbrTables.PsIpdDf);
    private static readonly HuffmanDecoder IpdDt = new(SbrTables.PsIpdDt);
    private static readonly HuffmanDecoder OpdDf = new(SbrTables.PsOpdDf);
    private static readonly HuffmanDecoder OpdDt = new(SbrTables.PsOpdDt);

    // The lowest symbol of each codebook (Tables 8.B.17-8.B.21): value = table index + low.
    private const int IidFineLow = -30;
    private const int IidCoarseLow = -14;
    private const int IccLow = -7;

    private const int LastSlot = PsFrame.Slots - 1;

    /// <summary>What one ps_data() read came to besides a rejection.</summary>
    public enum Outcome
    {
        /// <summary>A valid payload, parsed into the frame.</summary>
        Parsed,

        /// <summary>A headerless payload while PS is inactive: nothing to apply, and with its length unknown it takes the rest of the budget (Review G13).</summary>
        HeaderlessInactive,
    }

    /// <summary>
    /// Reads one ps_data() into <paramref name="frame"/>, which holds a copy of the committed PS state on entry. On a rejection the frame is
    /// left half-written and must be discarded.
    /// </summary>
    public static PsInvalidReason Read(ref BitReader reader, PsFrame frame, out Outcome outcome)
    {
        outcome = Outcome.Parsed;
        bool wasActive = frame.Active;
        frame.GridChanged = frame.Activated = frame.StartupRuleBypass = false;
        frame.EqualBorders = frame.SyntheticTail = frame.PhaseHeld = false;
        Array.Clear(frame.IidDt);
        Array.Clear(frame.IccDt);
        Array.Clear(frame.IpdDt);
        Array.Clear(frame.OpdDt);
        bool header = reader.ReadFlag();
        if (header)
        {
            frame.EnableIid = reader.ReadFlag();
            if (frame.EnableIid)
            {
                frame.IidMode = (int)reader.ReadBits(3);
                if (frame.IidMode > 5) return Reject(ref reader, PsInvalidReason.ReservedMode);
            }
            frame.EnableIcc = reader.ReadFlag();
            if (frame.EnableIcc)
            {
                frame.IccMode = (int)reader.ReadBits(3);
                if (frame.IccMode > 5) return Reject(ref reader, PsInvalidReason.ReservedMode);
            }
            frame.EnableExt = reader.ReadFlag();
        }
        else if (!wasActive)
        {
            // Without an installed header the payload's syntax is unknown, so it cannot be measured or applied (Review G13; P48: a rejected
            // header is not a basis for activation).
            outcome = Outcome.HeaderlessInactive;
            reader.Skip(reader.BitsLeft);
            return PsInvalidReason.None;
        }

        // A failure found after its syntax was read (a border order, a range or a prediction rule) is kept while the payload is read to its
        // end, so a later id-2 payload in the same budget stays aligned (Review G17); only failures that leave the length unknown stop early.
        PsInvalidReason deferred = PsInvalidReason.None;
        frame.FrameClass = reader.ReadBit();
        int numEnv = PsFrame.EnvelopeCount[4 * frame.FrameClass + (int)reader.ReadBits(2)];
        frame.NumEnv = numEnv;
        int[] borders = frame.Borders;
        if (frame.FrameClass == 1)
        {
            for (int e = 0; e < numEnv; e++)
            {
                borders[e] = (int)reader.ReadBits(5);
                if (e == 0) continue;
                // Errata §12.1: equal endpoints are an empty mixing region and are accepted; decreasing ones cannot be rendered.
                if (borders[e] < borders[e - 1]) Defer(ref deferred, PsInvalidReason.DecreasingBorder);
                if (borders[e] == borders[e - 1]) frame.EqualBorders = true;
            }
        }
        else
        {
            // FIX_BORDERS (p1156): n_e = floor(numQMFSlots·(e+1)/num_env) − 1.
            for (int e = 0; e < numEnv; e++) borders[e] = PsFrame.Slots * (e + 1) / numEnv - 1;
        }

        bool[] iidDt = frame.IidDt, iccDt = frame.IccDt, ipdDt = frame.IpdDt, opdDt = frame.OpdDt;
        int iidCount = frame.IidCount, iccCount = frame.IccCount;
        if (frame.EnableIid)
        {
            bool fine = frame.IidMode >= 3;
            int limit = fine ? 15 : 7;
            (HuffmanDecoder df, HuffmanDecoder dt, int low) = fine ? (IidFineDf, IidFineDt, IidFineLow) : (IidCoarseDf, IidCoarseDt, IidCoarseLow);
            for (int e = 0; e < numEnv; e++)
            {
                iidDt[e] = reader.ReadFlag();
                PsInvalidReason reason = ReadRow(ref reader, iidDt[e] ? dt : df, low, frame.Iid[e], iidCount);
                if (reason != PsInvalidReason.None) return Reject(ref reader, reason);
            }
            Defer(ref deferred, Reconstruct(frame.Iid, iidDt, numEnv, iidCount, frame.IidBase, frame.IidBaseMode, frame.IidMode, -limit, limit, false));
        }
        if (frame.EnableIcc)
        {
            for (int e = 0; e < numEnv; e++)
            {
                iccDt[e] = reader.ReadFlag();
                PsInvalidReason reason = ReadRow(ref reader, iccDt[e] ? IccDt : IccDf, IccLow, frame.Icc[e], iccCount);
                if (reason != PsInvalidReason.None) return Reject(ref reader, reason);
            }
            Defer(ref deferred, Reconstruct(frame.Icc, iccDt, numEnv, iccCount, frame.IccBase, frame.IccBaseMode, frame.IccMode, 0, 7, false));
        }

        // P55: a ps_data without a phase extension (enable_ext = 0, or no id-0 extension) holds the last phase cues: the enable flag and the
        // rows by envelope index, as the examined float decoder does (measured: identical output; reading it as enable_ipdopd = 0 differs by
        // 36-40 dB). Envelopes past the last list take its last row (that decoder keeps older rows there; not adopted).
        bool heldPhase = frame.EnableIpdOpd && frame.EnableIid && frame.Envelopes > 0;
        int heldEnvelopes = frame.Envelopes;
        frame.EnableIpdOpd = false;
        bool phaseRead = false;
        if (frame.EnableExt)
        {
            PsInvalidReason reason = ReadExtension(ref reader, frame, numEnv, ipdDt, opdDt, out phaseRead);
            if (reason != PsInvalidReason.None) return Reject(ref reader, reason);
        }
        if (reader.Overrun) return PsInvalidReason.Truncated;
        if (deferred != PsInvalidReason.None) return deferred;
        frame.PhaseHeld = !phaseRead && heldPhase;
        if (frame.PhaseHeld)
        {
            frame.EnableIpdOpd = true;
            for (int e = Math.Max(heldEnvelopes, 1); e < numEnv; e++)
            {
                Array.Copy(frame.Ipd[heldEnvelopes - 1], frame.Ipd[e], PsFrame.MaxPhase);
                Array.Copy(frame.Opd[heldEnvelopes - 1], frame.Opd[e], PsFrame.MaxPhase);
            }
        }
        else if (frame.EnableIpdOpd)
        {
            int count = frame.PhaseParameters;
            PsInvalidReason decoded = Reconstruct(frame.Ipd, ipdDt, numEnv, count, frame.IpdBase, frame.PhaseBaseMode, frame.IidMode, 0, 7, true);
            if (decoded == PsInvalidReason.None)
            {
                decoded = Reconstruct(frame.Opd, opdDt, numEnv, count, frame.OpdBase, frame.PhaseBaseMode, frame.IidMode, 0, 7, true);
            }
            if (decoded != PsInvalidReason.None) return decoded;
        }

        PsInvalidReason held = Install(frame, numEnv);
        if (held != PsInvalidReason.None) return held;

        if (!wasActive)
        {
            // Activation by the first valid header (Errata D15, Review G13); the ISO start-up rule (8.6.5.1 p1164) is not required, only counted.
            frame.Active = frame.Activated = true;
            frame.StartupRuleBypass = numEnv == 0 || frame.EnableIid && iidDt[0] || frame.EnableIcc && iccDt[0] ||
                                      frame.EnableIpdOpd && (ipdDt[0] || opdDt[0]);
        }
        return PsInvalidReason.None;
    }

    private static void Defer(ref PsInvalidReason deferred, PsInvalidReason reason)
    {
        if (deferred == PsInvalidReason.None) deferred = reason;
    }

    // A reserved mode, a bad codeword, an overrun or phase data with a stale count leave the payload's length unknown: the rejection consumes
    // the rest of the id-2 budget.
    private static PsInvalidReason Reject(ref BitReader reader, PsInvalidReason reason)
    {
        if (reader.Overrun) reason = PsInvalidReason.Truncated;
        reader.Skip(reader.BitsLeft);
        return reason;
    }

    private static PsInvalidReason ReadRow(ref BitReader reader, HuffmanDecoder book, int low, int[] row, int count)
    {
        for (int b = 0; b < count; b++)
        {
            if (!book.TryDecode(ref reader, out int symbol)) return reader.Overrun ? PsInvalidReason.Truncated : PsInvalidReason.InvalidCodeword;
            row[b] = symbol + low;
        }
        return reader.Overrun ? PsInvalidReason.Truncated : PsInvalidReason.None;
    }

    /// <summary>
    /// ps_extension() (Table 8.10): id 0 carries enable_ipdopd and the IPD/OPD rows; other ids consume the rest of the extension. The
    /// extension is bounded by its own num_bits_left inside the id-2 budget; reading past it is a nested overrun (Truncated).
    /// </summary>
    private static PsInvalidReason ReadExtension(ref BitReader reader, PsFrame frame, int numEnv, bool[] ipdDt, bool[] opdDt, out bool phaseRead)
    {
        phaseRead = false;
        int count = (int)reader.ReadBits(4);
        if (count == 15) count += (int)reader.ReadBits(8);
        int left = 8 * count;
        while (left > 7)
        {
            int id = (int)reader.ReadBits(2);
            left -= 2;
            if (id != 0)
            {
                reader.Skip(left);
                left = 0;
                break;
            }
            int start = reader.BitPosition;
            phaseRead = true;
            frame.EnableIpdOpd = reader.ReadFlag();
            if (frame.EnableIpdOpd)
            {
                // P54: Subpart 8 forbids phase data without IID; the phase count would be stale, so the payload is rejected.
                if (!frame.EnableIid) return PsInvalidReason.IpdWithoutIid;
                int phases = frame.PhaseParameters;
                for (int e = 0; e < numEnv; e++)
                {
                    ipdDt[e] = reader.ReadFlag();
                    PsInvalidReason reason = ReadRow(ref reader, ipdDt[e] ? IpdDt : IpdDf, 0, frame.Ipd[e], phases);
                    if (reason != PsInvalidReason.None) return reason;
                    opdDt[e] = reader.ReadFlag();
                    reason = ReadRow(ref reader, opdDt[e] ? OpdDt : OpdDf, 0, frame.Opd[e], phases);
                    if (reason != PsInvalidReason.None) return reason;
                }
            }
            reader.Skip(1); // reserved_ps
            left -= reader.BitPosition - start;
            if (left < 0 || reader.Overrun) return PsInvalidReason.Truncated;
        }
        reader.Skip(left); // fill_bits
        return reader.Overrun ? PsInvalidReason.Truncated : PsInvalidReason.None;
    }

    /// <summary>
    /// Turns the coded deltas of one family into indices (p1123-1125): frequency-coded rows accumulate from 0, time-coded rows add to the
    /// previous envelope (for e = 0, the stored base row). A time-coded first envelope after a mode change is rejected (P53, strict); with no
    /// stored base it predicts from 0. Phase indices wrap mod 8; the others are range-checked against the current grid.
    /// </summary>
    private static PsInvalidReason Reconstruct(int[][] rows, ReadOnlySpan<bool> dt, int numEnv, int count, int[] baseRow, int baseMode, int mode,
        int min, int max, bool wrap)
    {
        if (numEnv > 0 && dt[0] && baseMode >= 0 && baseMode != mode) return PsInvalidReason.ModeChangeTimeCoded;
        for (int e = 0; e < numEnv; e++)
        {
            int[] row = rows[e];
            if (dt[e])
            {
                int[] previous = e == 0 ? baseRow : rows[e - 1];
                for (int b = 0; b < count; b++) row[b] += previous[b];
            }
            else
            {
                for (int b = 1; b < count; b++) row[b] += row[b - 1];
            }
            if (wrap)
            {
                for (int b = 0; b < count; b++) row[b] &= 7;
            }
            else
            {
                for (int b = 0; b < count; b++)
                {
                    if (row[b] < min || row[b] > max) return PsInvalidReason.RangeCheck;
                }
            }
        }
        return PsInvalidReason.None;
    }

    /// <summary>
    /// Completes the envelope list and the prediction bases (Errata C13, Review G20, P53): positions past each family's count are zeroed, a
    /// disabled family resets to defaults with no base, a synthetic envelope at slot 31 carries the last indices (for num_env = 0, the held base
    /// under the current quantizer), and the stereo band count follows Table 8.44.
    /// </summary>
    private static PsInvalidReason Install(PsFrame frame, int numEnv)
    {
        int iidCount = frame.IidCount, iccCount = frame.IccCount;
        int phaseCount = frame.EnableIpdOpd ? frame.PhaseParameters : 0;
        if (numEnv == 0)
        {
            // No new parameters: the last ones are held; a mode change applies the new quantizer and count to the raw row (Review G20).
            if (frame.EnableIid)
            {
                int limit = frame.IidMode >= 3 ? 15 : 7;
                for (int b = 0; b < iidCount; b++)
                {
                    if (Math.Abs(frame.IidBase[b]) > limit) return PsInvalidReason.RangeCheck;
                }
            }
            frame.IidBaseMode = frame.EnableIid ? frame.IidMode : -1;
            frame.IccBaseMode = frame.EnableIcc ? frame.IccMode : -1;
            frame.PhaseBaseMode = frame.EnableIpdOpd ? frame.IidMode : -1;
            HoldBase(frame.IidBase, frame.EnableIid, iidCount);
            HoldBase(frame.IccBase, frame.EnableIcc, iccCount);
            HoldBase(frame.IpdBase, frame.EnableIpdOpd, phaseCount);
            HoldBase(frame.OpdBase, frame.EnableIpdOpd, phaseCount);
            Array.Copy(frame.IidBase, frame.Iid[0], PsFrame.MaxIidIcc);
            Array.Copy(frame.IccBase, frame.Icc[0], PsFrame.MaxIidIcc);
            Array.Copy(frame.IpdBase, frame.Ipd[0], PsFrame.MaxPhase);
            Array.Copy(frame.OpdBase, frame.Opd[0], PsFrame.MaxPhase);
            frame.Borders[0] = LastSlot;
            frame.Envelopes = 1;
            frame.SyntheticTail = true;
        }
        else
        {
            for (int e = 0; e < numEnv; e++)
            {
                Array.Clear(frame.Iid[e], iidCount, PsFrame.MaxIidIcc - iidCount);
                Array.Clear(frame.Icc[e], iccCount, PsFrame.MaxIidIcc - iccCount);
                Array.Clear(frame.Ipd[e], phaseCount, PsFrame.MaxPhase - phaseCount);
                Array.Clear(frame.Opd[e], phaseCount, PsFrame.MaxPhase - phaseCount);
            }
            int last = numEnv - 1;
            Array.Copy(frame.Iid[last], frame.IidBase, PsFrame.MaxIidIcc);
            Array.Copy(frame.Icc[last], frame.IccBase, PsFrame.MaxIidIcc);
            Array.Copy(frame.Ipd[last], frame.IpdBase, PsFrame.MaxPhase);
            Array.Copy(frame.Opd[last], frame.OpdBase, PsFrame.MaxPhase);
            frame.IidBaseMode = frame.EnableIid ? frame.IidMode : -1;
            frame.IccBaseMode = frame.EnableIcc ? frame.IccMode : -1;
            frame.PhaseBaseMode = frame.EnableIpdOpd ? frame.IidMode : -1;
            frame.Envelopes = numEnv;
            if (frame.Borders[last] < LastSlot)
            {
                // Errata C13: the envelope list always ends at numQMFSlots − 1 with the last envelope's indices.
                frame.Borders[numEnv] = LastSlot;
                Array.Copy(frame.Iid[last], frame.Iid[numEnv], PsFrame.MaxIidIcc);
                Array.Copy(frame.Icc[last], frame.Icc[numEnv], PsFrame.MaxIidIcc);
                Array.Copy(frame.Ipd[last], frame.Ipd[numEnv], PsFrame.MaxPhase);
                Array.Copy(frame.Opd[last], frame.Opd[numEnv], PsFrame.MaxPhase);
                frame.Envelopes = numEnv + 1;
                frame.SyntheticTail = true;
            }
        }
        // Envelope slots past the rendered list carry nothing.
        for (int e = frame.Envelopes; e < PsFrame.MaxEnvelopes; e++)
        {
            Array.Clear(frame.Iid[e]);
            Array.Clear(frame.Icc[e]);
            Array.Clear(frame.Ipd[e]);
            Array.Clear(frame.Opd[e]);
            frame.Borders[e] = 0;
        }

        // Table 8.44 (p1154): 34 stereo bands when an enabled family has 34 parameters; a disabled family counts as 20; with both disabled the
        // previous count stays.
        int bands = frame.StereoBands;
        if (frame.EnableIid || frame.EnableIcc)
        {
            bands = frame.EnableIid && frame.IidMode % 3 == 2 || frame.EnableIcc && frame.IccMode % 3 == 2 ? 34 : 20;
        }
        frame.GridChanged = bands != frame.StereoBands;
        frame.StereoBands = bands;
        return PsInvalidReason.None;
    }

    private static void HoldBase(int[] row, bool enabled, int count)
    {
        if (enabled) Array.Clear(row, count, row.Length - count);
        else Array.Clear(row);
    }
}
