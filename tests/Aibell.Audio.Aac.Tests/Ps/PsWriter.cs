namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Writes ps_data() bits (Tables 8.9-8.14) from coded values (the deltas as transmitted), with the Huffman codes of Tables 8.B.17-8.B.21, for
/// the PS1 directed tests. It shares the generated tables with the reader but not the reader's reading of the syntax.
/// </summary>
internal static class PsWriter
{
    internal sealed record Phase(bool[] IpdDt, int[][] Ipd, bool[] OpdDt, int[][] Opd, bool Enable = true);

    internal sealed record Data(int NumEnvIdx, int FrameClass = 0, int[]? Borders = null, bool Header = true, bool EnableIid = false,
        int IidMode = 0, bool EnableIcc = false, int IccMode = 0, bool EnableExt = false, bool[]? IidDt = null, int[][]? Iid = null,
        bool[]? IccDt = null, int[][]? Icc = null, Phase? Phase = null, (int Id, (int Value, int Bits)[] Bits)[]? ExtraExtensions = null,
        int? ExtensionBytes = null);

    private static readonly int[] ParameterCount = [10, 20, 34, 10, 20, 34];
    private static readonly int[] PhaseCount = [5, 11, 17, 5, 11, 17];

    internal static int NumEnv(int frameClass, int index) => frameClass == 0 ? new[] { 0, 1, 2, 4 }[index] : index + 1;

    /// <summary>A row of <paramref name="count"/> coded values: <paramref name="first"/> then zeros.</summary>
    internal static int[] Row(int count, int first = 0) => [first, .. new int[count - 1]];

    private static (int, int) Code((byte Length, uint Code)[] table, int low, int value)
    {
        (byte length, uint code) = table[value - low];
        return ((int)code, length);
    }

    private static void Rows(List<(int, int)> bits, bool[] dt, int[][] rows, int count, (byte, uint)[] df, (byte, uint)[] tdt, int low, int numEnv)
    {
        for (int e = 0; e < numEnv; e++)
        {
            bits.Add((dt[e] ? 1 : 0, 1));
            Assert.That(rows[e], Has.Length.EqualTo(count), "test row width");
            foreach (int value in rows[e]) bits.Add(Code(dt[e] ? tdt : df, low, value));
        }
    }

    internal static (int Value, int Bits)[] Bits(Data d)
    {
        List<(int, int)> bits = [(d.Header ? 1 : 0, 1)];
        if (d.Header)
        {
            bits.Add((d.EnableIid ? 1 : 0, 1));
            if (d.EnableIid) bits.Add((d.IidMode, 3));
            bits.Add((d.EnableIcc ? 1 : 0, 1));
            if (d.EnableIcc) bits.Add((d.IccMode, 3));
            bits.Add((d.EnableExt ? 1 : 0, 1));
        }
        bits.Add((d.FrameClass, 1));
        bits.Add((d.NumEnvIdx, 2));
        int numEnv = NumEnv(d.FrameClass, d.NumEnvIdx);
        if (d.FrameClass == 1)
        {
            for (int e = 0; e < numEnv; e++) bits.Add((d.Borders![e], 5));
        }
        int iidMode = d.IidMode, iccMode = d.IccMode;
        if (d.EnableIid && iidMode <= 5)
        {
            bool fine = iidMode >= 3;
            Rows(bits, d.IidDt ?? new bool[numEnv], d.Iid!, ParameterCount[iidMode], fine ? SbrTables.PsIidFineDf : SbrTables.PsIidCoarseDf,
                fine ? SbrTables.PsIidFineDt : SbrTables.PsIidCoarseDt, fine ? -30 : -14, numEnv);
        }
        if (d.EnableIcc) Rows(bits, d.IccDt ?? new bool[numEnv], d.Icc!, ParameterCount[iccMode], SbrTables.PsIccDf, SbrTables.PsIccDt, -7, numEnv);
        if (d.EnableExt)
        {
            List<(int, int)> ext = [];
            if (d.Phase is { } phase)
            {
                ext.Add((0, 2));
                ext.Add((phase.Enable ? 1 : 0, 1));
                if (phase.Enable)
                {
                    int count = PhaseCount[iidMode];
                    for (int e = 0; e < numEnv; e++)
                    {
                        Rows(ext, [phase.IpdDt[e]], [phase.Ipd[e]], count, SbrTables.PsIpdDf, SbrTables.PsIpdDt, 0, 1);
                        Rows(ext, [phase.OpdDt[e]], [phase.Opd[e]], count, SbrTables.PsOpdDf, SbrTables.PsOpdDt, 0, 1);
                    }
                }
                ext.Add((0, 1)); // reserved_ps
            }
            foreach ((int id, (int Value, int Bits)[] extra) in d.ExtraExtensions ?? [])
            {
                ext.Add((id, 2));
                ext.AddRange(extra);
            }
            int used = ext.Sum(f => f.Item2);
            int bytes = d.ExtensionBytes ?? (used + 7) / 8;
            if (bytes < 15) bits.Add((bytes, 4));
            else
            {
                bits.Add((15, 4));
                bits.Add((bytes - 15, 8));
            }
            bits.AddRange(ext);
            for (int left = 8 * bytes - used; left > 0; left -= Math.Min(left, 16)) bits.Add((0, Math.Min(left, 16)));
        }
        return [.. bits];
    }
}
