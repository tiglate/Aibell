namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Random but valid SBR payloads on an LC core, for the black-box oracle (plan §6.2 route 1): every frame class with continuous borders
/// (t_E(0) = previous trailing border − 16), random r(l), pointers that keep the noise floors non-degenerate (P39), invf modes, frequency-coded
/// envelopes and noise floors, and occasional sinusoids. The header decides smoothing, interpolation, amp_res and the limiter.
/// </summary>
internal static class SyntheticSbr
{
    /// <summary>
    /// SBR fills for every frame of the LC fixture <paramref name="core"/>; a stereo core gets channel-pair data, coupled when
    /// <paramref name="coupling"/> (one grid, balance rows for the second channel), else with an independent grid per channel.
    /// </summary>
    internal static List<byte[]> Build(string core, SbrHeader header, int seed, double sinusoidChance = 0.15, bool coupling = false)
    {
        byte[] stream = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "aac", core + ".aac"));
        Assert.That(AdtsHeader.TryParse(stream, out AdtsHeader first), Is.True);
        int gridRate = 2 * first.SampleRate;
        bool pair = first.ChannelConfiguration == 2;
        SbrFrequencyTables tables = SbrStreamWriter.Tables(gridRate, header);
        Random random = new(seed);
        int trailing0 = 16, trailing1 = 16;
        return SbrInjector.BeforeEnd(stream, i =>
        {
            SbrStreamWriter.Grid grid0 = RandomGrid(random, trailing0 - 16, out trailing0);
            SbrStreamWriter.Channel ch0 = RandomChannel(random, tables, header.AmpRes, grid0, sinusoidChance);
            SbrStreamWriter.Channel? ch1 = null;
            if (pair && coupling)
            {
                trailing1 = trailing0;
                ch1 = Balance(random, tables, header.AmpRes, grid0, sinusoidChance);
            }
            else if (pair)
            {
                SbrStreamWriter.Grid grid1 = RandomGrid(random, trailing1 - 16, out trailing1);
                ch1 = RandomChannel(random, tables, header.AmpRes, grid1, sinusoidChance);
            }
            return [SbrStreamWriter.Fill(header, SbrStreamWriter.Data(tables, header.AmpRes, ch0, ch1, coupling && pair))];
        });
    }

    // The balance channel of a coupled pair: raw values around the pan offset (δ = 2 doubles them), within the D10 ranges.
    private static SbrStreamWriter.Channel Balance(Random random, SbrFrequencyTables tables, int headerAmpRes, SbrStreamWriter.Grid grid,
        double sinusoidChance)
    {
        bool coarse = SbrStreamWriter.EffectiveAmpRes(grid, headerAmpRes) != 0;
        int le = grid.NumEnvelopes;
        int[][] envelope = new int[le][];
        for (int l = 0; l < le; l++)
        {
            int bands = grid.FreqRes[l] != 0 ? tables.NHigh : tables.NLow;
            envelope[l] = coarse ? Walk(random, bands, random.Next(3, 9), 1, 12) : Walk(random, bands, random.Next(6, 18), 1, 24);
        }
        int[][] noise = new int[grid.NumNoiseFloors][];
        for (int q = 0; q < noise.Length; q++) noise[q] = Walk(random, tables.NQ, random.Next(3, 9), 1, 12);
        bool[]? harmonics = random.NextDouble() < sinusoidChance ? [.. Enumerable.Range(0, tables.NHigh).Select(_ => random.NextDouble() < 0.3)] : null;
        return new SbrStreamWriter.Channel(grid, new int[le], new int[noise.Length], new int[tables.NQ], envelope, noise, harmonics);
    }

    private static int[] Res(Random random, int envelopes) => [.. Enumerable.Range(0, envelopes).Select(_ => random.Next(2))];

    // A grid whose t_E(0) is lead and whose borders strictly increase; trailing is its t_E(L_E).
    private static SbrStreamWriter.Grid RandomGrid(Random random, int lead, out int trailing)
    {
        SbrFrameClass kind = lead == 0 ? (SbrFrameClass)random.Next(4) : random.Next(2) == 0 ? SbrFrameClass.VarFix : SbrFrameClass.VarVar;
        switch (kind)
        {
            case SbrFrameClass.FixFix:
                {
                    trailing = 16;
                    int envelopes = 1 << random.Next(3);
                    return SbrStreamWriter.Grid.FixFix(envelopes, random.Next(2));
                }
            case SbrFrameClass.FixVar:
                {
                    int bord1 = random.Next(4);
                    trailing = 16 + bord1;
                    int[] rel = Relative(random, trailing - lead, random.Next(4));
                    int le = rel.Length + 1;
                    return new SbrStreamWriter.Grid(kind, Res(random, le), VarBord1: bord1, RelTrail: rel, Pointer: Pointer(random, le, kind));
                }
            case SbrFrameClass.VarFix:
                {
                    trailing = 16;
                    int[] rel = Relative(random, trailing - lead, random.Next(4));
                    int le = rel.Length + 1;
                    return new SbrStreamWriter.Grid(kind, Res(random, le), VarBord0: lead, RelLead: rel, Pointer: Pointer(random, le, kind));
                }
            default:
                {
                    int bord1 = random.Next(4);
                    trailing = 16 + bord1;
                    int[] all = Relative(random, trailing - lead, random.Next(5));
                    int split = random.Next(Math.Max(0, all.Length - 3), Math.Min(3, all.Length) + 1);
                    int le = all.Length + 1;
                    return new SbrStreamWriter.Grid(kind, Res(random, le), VarBord0: lead, VarBord1: bord1, RelLead: all[..split], RelTrail: all[split..],
                        Pointer: Pointer(random, le, kind));
                }
        }
    }

    // Up to count raw 2-bit relative borders (2u + 2 slots each) whose sum leaves the frame's first and last envelopes non-empty.
    private static int[] Relative(Random random, int span, int count)
    {
        List<int> raw = [];
        int used = 0;
        for (int i = 0; i < count; i++)
        {
            int u = random.Next(4);
            while (u > 0 && used + 2 * u + 2 >= span) u--;
            if (used + 2 * u + 2 >= span) break;
            raw.Add(u);
            used += 2 * u + 2;
        }
        return [.. raw];
    }

    // A pointer ≤ L_E + 1 whose middle noise border falls strictly inside (P39), for every class (Table 4.174 and 4.176).
    private static int Pointer(Random random, int le, SbrFrameClass kind)
    {
        int max = (1 << SbrGrid.PointerBits(le)) - 1;
        if (le == 1) return random.Next(Math.Min(max, 2) + 1);
        while (true)
        {
            int p = random.Next(Math.Min(max, le + 1) + 1);
            int middle = kind == SbrFrameClass.VarFix ? p == 0 ? 1 : p == 1 ? le - 1 : p - 1 : p <= 1 ? le - 1 : le + 1 - p;
            if (middle > 0 && middle < le) return p;
        }
    }

    private static SbrStreamWriter.Channel RandomChannel(Random random, SbrFrequencyTables tables, int headerAmpRes, SbrStreamWriter.Grid grid,
        double sinusoidChance)
    {
        bool coarse = SbrStreamWriter.EffectiveAmpRes(grid, headerAmpRes) != 0;
        int le = grid.NumEnvelopes;
        int[][] envelope = new int[le][];
        for (int l = 0; l < le; l++)
        {
            int bands = grid.FreqRes[l] != 0 ? tables.NHigh : tables.NLow;
            envelope[l] = Walk(random, bands, coarse ? random.Next(12, 24) : random.Next(24, 48), coarse ? 1 : 2, coarse ? 63 : 127);
        }
        int[][] noise = new int[grid.NumNoiseFloors][];
        for (int q = 0; q < noise.Length; q++) noise[q] = Walk(random, tables.NQ, random.Next(0, 16), 2, 30);
        int[] invf = [.. Enumerable.Range(0, tables.NQ).Select(_ => random.Next(4))];
        bool[]? harmonics = random.NextDouble() < sinusoidChance ? [.. Enumerable.Range(0, tables.NHigh).Select(_ => random.NextDouble() < 0.3)] : null;
        return new SbrStreamWriter.Channel(grid, new int[le], new int[noise.Length], invf, envelope, noise, harmonics);
    }

    // A frequency-coded row: the start value, then deltas in [−step, step] keeping the running value within [0, max].
    private static int[] Walk(Random random, int count, int start, int step, int max)
    {
        int[] row = new int[count];
        row[0] = start;
        int value = start;
        for (int k = 1; k < count; k++)
        {
            int delta = random.Next(-step, step + 1);
            if (value + delta < 0 || value + delta > max) delta = -delta;
            value += delta;
            row[k] = delta;
        }
        return row;
    }
}
