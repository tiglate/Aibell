namespace Aibell.Audio.Aac;

/// <summary>
/// The parametric-stereo state of the one eligible SCE (P25, D15): the committed frame plus a work and a staged copy, so a payload is installed
/// only when it parses validly and its enclosing SBR payload is accepted (P48, P51). Several id-2 payloads in one SBR payload are parsed in
/// order, each on top of the last valid one, and the last valid one controls (Review G17); a rejection applies only when none was valid.
/// </summary>
internal sealed class PsState
{
    private PsFrame committed = new();
    private PsFrame work = new();
    private PsFrame staged = new();
    private bool hasStaged;
    private PsInvalidReason pendingRejection;
    private int payloads;
    private int headerlessInactive;

    /// <summary>The installed state: header, envelopes and prediction bases of the last accepted ps_data().</summary>
    public PsFrame Committed => committed;

    public bool Active => committed.Active;

    /// <summary>The committed frame was installed by this block's ps_data (false on a frame that replays it, Errata D15); cleared when rendered.</summary>
    public bool Fresh { get; private set; }

    /// <summary>The stereo path rendered the committed frame.</summary>
    public void Rendered() => Fresh = false;

    /// <summary>Starts one SBR payload: nothing staged.</summary>
    public void Begin()
    {
        hasStaged = false;
        pendingRejection = PsInvalidReason.None;
        payloads = 0;
        headerlessInactive = 0;
    }

    /// <summary>Parses one id-2 payload from <paramref name="reader"/> (bounded by the extension's num_bits_left) into the stage.</summary>
    public void Read(ref BitReader reader)
    {
        payloads++;
        // In order: a later payload reads with the header and rows the earlier valid one installed (Review G17 "last valid controls").
        work.CopyFrom(hasStaged ? staged : committed);
        PsInvalidReason reason = PsReader.Read(ref reader, work, out PsReader.Outcome outcome);
        if (reason != PsInvalidReason.None)
        {
            if (!hasStaged) pendingRejection = reason;
            return;
        }
        if (outcome == PsReader.Outcome.HeaderlessInactive)
        {
            headerlessInactive++;
            return;
        }
        if (hasStaged)
        {
            // An activation by an earlier payload of this budget is still this frame's activation.
            work.Activated |= staged.Activated;
            work.StartupRuleBypass |= staged.StartupRuleBypass;
        }
        (staged, work) = (work, staged);
        hasStaged = true;
        pendingRejection = PsInvalidReason.None;
    }

    /// <summary>The enclosing SBR payload was accepted: install the stage, or apply a rejection (P48, P49).</summary>
    public void Commit(AacStatistics statistics)
    {
        Count(statistics);
        if (hasStaged)
        {
            // A grid change is measured against the installed frame, not against an earlier duplicate.
            staged.GridChanged = staged.StereoBands != committed.StereoBands;
            (committed, staged) = (staged, committed);
            Fresh = true;
            statistics.PsDataFrames++;
            if (committed.Activated) statistics.PsActivations++;
            if (committed.StartupRuleBypass) statistics.PsStartupRuleBypass++;
            if (committed.GridChanged) statistics.PsGridChanges++;
            if (committed.EqualBorders) statistics.PsEqualBorders++;
            if (committed.SyntheticTail) statistics.PsSyntheticTailEnvelopes++;
            if (committed.PhaseHeld) statistics.PsHeldPhaseFrames++;
        }
        else if (pendingRejection != PsInvalidReason.None)
        {
            // The PS rejection rule: inactive, rows and header gone; the two-channel layout stays, a new valid header reactivates.
            statistics.PsInvalid(pendingRejection);
            committed.Clear();
        }
        Begin();
    }

    /// <summary>The enclosing SBR payload failed after the ps_data was read: nothing staged is installed (P51).</summary>
    public void Discard(AacStatistics statistics)
    {
        if (hasStaged || pendingRejection != PsInvalidReason.None) statistics.PsDiscardedByOuterFailure++;
        Count(statistics);
        Begin();
    }

    private void Count(AacStatistics statistics)
    {
        if (payloads > 1) statistics.PsDuplicatePayloads += payloads - 1;
        statistics.PsHeaderlessBeforeActivation += headerlessInactive;
    }

    /// <summary>Seek clearing (P7): every PS row, header and activation goes; true when PS had been active.</summary>
    public bool Reset()
    {
        bool wasActive = committed.Active;
        committed.Clear();
        committed.StereoBands = 20;
        Fresh = false;
        Begin();
        return wasActive;
    }
}
