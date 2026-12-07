using P = Aibell.Audio.Aac.Tests.PsWriter;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Builds HE-AAC v2 streams with random but valid ps_data() on an LC mono core (with a fixed SBR envelope), for the black-box comparisons the
/// fdkaac fixtures cannot reach: IPD/OPD, the 34-band grid, Rb, variable borders, held (num_env = 0) frames, explicit phase off and grid changes.
/// Rows are frequency-coded (absolute values sent as deltas), so no frame depends on the time-prediction policies (P53).
/// </summary>
internal static class PsSynthetic
{
    internal sealed record Scenario(int[] IidModes, int[] IccModes, bool Phase, bool Variable, bool Held, bool PhaseOff, bool QuietLowPhase = false, bool Omit = false, int ModePeriod = 8);

    internal static List<byte[]> Build(string core, Scenario scenario, int seed)
    {
        Random random = new(seed);
        P.Data? previous = null;
        // Omission (Errata D15): every third frame after the first carries its SBR data without the id-2 extension.
        return PsDecoderTests.Inject(core, i =>
        {
            P.Data data = previous = Frame(random, scenario, i, previous);
            return [PsDecoderTests.Payload(i == 0, scenario.Omit && i % 3 == 2 ? [] : [data])];
        });
    }

    // Whether coded phase cue b of a count-cue row feeds processing position p (Review G21 maps).
    private static bool Covers(int b, int position, int count, bool wide)
    {
        int[] coded = new int[count];
        coded[b] = 1;
        int[] mapped = new int[17];
        PsMixing.MapPhases(coded, count, wide ? 34 : 20, mapped);
        // Integer averaging can halve a 1 to 0; test with a large value instead.
        coded[b] = 4;
        PsMixing.MapPhases(coded, count, wide ? 34 : 20, mapped);
        return mapped[position] != 0;
    }

    internal static List<byte[]> Build(string core, Func<int, P.Data> frame) =>
        PsDecoderTests.Inject(core, i => [PsDecoderTests.Payload(i == 0, [frame(i)])]);

    /// <summary>One envelope (FIX, num_env 1) with constant IID/ICC/IPD/OPD indices over all bands.</summary>
    internal static P.Data Constant(int iidMode, int iid, int iccMode, int icc, int ipd, int opd, bool phase = true)
    {
        int[] parameters = [10, 20, 34, 10, 20, 34];
        int[] phases = [5, 11, 17, 5, 11, 17];
        return new P.Data(1, Header: true, EnableIid: true, IidMode: iidMode, EnableIcc: true, IccMode: iccMode, EnableExt: true,
            Iid: [P.Row(parameters[iidMode], iid)], Icc: [P.Row(parameters[iccMode], icc)],
            Phase: new P.Phase([false], [P.Row(phases[iidMode], ipd)], [false], [P.Row(phases[iidMode], opd)], phase));
    }

    internal static int[] Deltas(int[] values, int modulo = 0)
    {
        int[] coded = new int[values.Length];
        for (int b = 0; b < values.Length; b++)
        {
            int delta = values[b] - (b == 0 ? 0 : values[b - 1]);
            coded[b] = modulo == 0 ? delta : ((delta % modulo) + modulo) % modulo;
        }
        return coded;
    }

    private static int[] Row(Random random, int count, int low, int high)
    {
        int[] row = new int[count];
        int value = random.Next(low, high + 1);
        for (int b = 0; b < count; b++)
        {
            // A smooth walk across bands, as cues of real signals, with occasional jumps.
            value = random.Next(8) == 0 ? random.Next(low, high + 1) : Math.Clamp(value + random.Next(-2, 3), low, high);
            row[b] = value;
        }
        return row;
    }

    private static P.Data Frame(Random random, Scenario s, int index, P.Data? previous)
    {
        // Modes change every ModePeriod frames; a header is sent with every frame (headers carry the modes, and repeating one changes nothing).
        int iidMode = s.IidModes[index / s.ModePeriod % s.IidModes.Length];
        int iccMode = s.IccModes[index / s.ModePeriod % s.IccModes.Length];
        int[] parameters = [10, 20, 34, 10, 20, 34];
        int[] phases = [5, 11, 17, 5, 11, 17];
        bool fine = iidMode >= 3;
        int frameClass = s.Variable && !s.PhaseOff && random.Next(2) == 1 ? 1 : 0;
        // With phase toggled off, one envelope count throughout: ffmpeg keeps imaginary endpoints per envelope index (measured; the text and faad
        // continue from the last phase endpoint), which only shows when the count changes around an off frame.
        int numEnvIdx = s.PhaseOff ? 2 : frameClass == 0 ? (s.Held && random.Next(6) == 0 ? 0 : random.Next(1, 4)) : random.Next(0, 4);
        int numEnv = P.NumEnv(frameClass, numEnvIdx);
        int[]? borders = null;
        if (frameClass == 1)
        {
            SortedSet<int> set = [];
            while (set.Count < numEnv) set.Add(random.Next(0, 32));
            borders = [.. set];
        }
        if (s.Omit && index % 3 == 1 && previous is not null)
        {
            // The frame an omission replays repeats the envelope list of the frame before it: the float reference starts a replayed frame from
            // the endpoint indexed by the envelope count two frames back (measured; the errata replay the last frame), which only shows when
            // the two counts differ.
            (frameClass, numEnvIdx, borders) = (previous.FrameClass, previous.NumEnvIdx, previous.Borders);
            numEnv = P.NumEnv(frameClass, numEnvIdx);
        }
        int[][] iid = [.. Enumerable.Range(0, numEnv).Select(_ => Deltas(Row(random, parameters[iidMode], fine ? -15 : -7, fine ? 15 : 7)))];
        int[][] icc = [.. Enumerable.Range(0, numEnv).Select(_ => Deltas(Row(random, parameters[iccMode], 0, 7)))];
        P.Phase? phase = null;
        if (s.Phase)
        {
            bool enabled = !(s.PhaseOff && random.Next(5) == 0);
            bool wide = iidMode % 3 == 2 || iccMode % 3 == 2;
            int[] PhaseRow()
            {
                int[] row = Row(random, phases[iidMode], 0, 7);
                // The positions whose hybrid bands sit lowest in QMF bands 0-2 (20 grid: 0-1; 34 grid: 0-2 and 10), where the float reference
                // departs from 8.6.4.6.3.2 (measured; another decoder agrees with the spec there): phase 0 keeps the comparison meaningful.
                if (s.QuietLowPhase)
                {
                    foreach (int position in wide ? new[] { 0, 1, 2, 10 } : new[] { 0, 1 })
                    {
                        // The coded row covers 5, 11 or 17 positions; on the 34 grid a 5- or 11-cue row reaches these positions through Table 8.45.
                        for (int b = 0; b < row.Length; b++)
                        {
                            if (Covers(b, position, phases[iidMode], wide)) row[b] = 0;
                        }
                    }
                }
                return Deltas(row, 8);
            }
            phase = new P.Phase(new bool[numEnv], [.. Enumerable.Range(0, numEnv).Select(_ => PhaseRow())],
                new bool[numEnv], [.. Enumerable.Range(0, numEnv).Select(_ => PhaseRow())], enabled);
        }
        return new P.Data(numEnvIdx, FrameClass: frameClass, Borders: borders, Header: true, EnableIid: true, IidMode: iidMode, EnableIcc: true,
            IccMode: iccMode, EnableExt: s.Phase, Iid: iid, Icc: icc, Phase: phase);
    }
}
