namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Writes SBR fill elements for the header and data tests: EXT_SBR_DATA (13), or EXT_SBR_DATA_CRC (14) with the 10-bit CRC computed over
/// everything after it to the end of the fill; a real sbr_header() (Table 4.63) and sbr_data() (Tables 4.64-4.74) written from field values,
/// with the Huffman codewords of Table 4.A.78 looked up by value. It writes what it is told, so the tests can author invalid data too.
/// </summary>
internal static class SbrStreamWriter
{
    /// <summary>One channel's sbr_grid() fields. <see cref="FreqRes"/> is r(l) in envelope order (the writer reverses it for FIXVAR).</summary>
    internal sealed record Grid(SbrFrameClass Class, int[] FreqRes, int VarBord0 = 0, int VarBord1 = 0, int[]? RelLead = null, int[]? RelTrail = null,
        int Pointer = 0, int? FixFixTmp = null)
    {
        public int NumEnvelopes => FreqRes.Length;

        public int NumNoiseFloors => NumEnvelopes > 1 ? 2 : 1;

        internal static Grid FixFix(int envelopes = 1, int res = 0) => new(SbrFrameClass.FixFix, [.. Enumerable.Repeat(res, envelopes)]);
    }

    /// <summary>
    /// One channel of sbr_data(): per envelope and noise floor the written values: for df = 0 the start value then the frequency deltas,
    /// for df = 1 the time deltas (raw, before δ).
    /// </summary>
    internal sealed record Channel(Grid Grid, int[] DfEnv, int[] DfNoise, int[] Invf, int[][] Envelope, int[][] Noise, bool[]? Harmonics = null);

    private static readonly (byte Length, uint Code)[][] Books =
    [
        SbrTables.EnvelopeTime15, SbrTables.EnvelopeFrequency15, SbrTables.EnvelopeBalanceTime15, SbrTables.EnvelopeBalanceFrequency15,
        SbrTables.EnvelopeTime30, SbrTables.EnvelopeFrequency30, SbrTables.EnvelopeBalanceTime30, SbrTables.EnvelopeBalanceFrequency30,
        SbrTables.NoiseTime30, SbrTables.NoiseBalanceTime30
    ];

    /// <summary>The codeword of <paramref name="value"/> in codebook <paramref name="book"/> (an <see cref="SbrCodebooks"/> constant).</summary>
    internal static (int Value, int Bits) Code(int book, int value)
    {
        (byte length, uint code) = Books[book][value + SbrConstants.CodebookLav[book]];
        return ((int)code, length);
    }

    /// <summary>The bits of sbr_header() for <paramref name="header"/>; extra_1/extra_2 are written only when asked (else the defaults apply).</summary>
    internal static (int Value, int Bits)[] HeaderBits(SbrHeader header, bool extra1 = true, bool extra2 = true)
    {
        List<(int, int)> fields = [(header.AmpRes, 1), (header.StartFreq, 4), (header.StopFreq, 4), (header.XoverBand, 3), (0, 2), (extra1 ? 1 : 0, 1), (extra2 ? 1 : 0, 1)];
        if (extra1) fields.AddRange([(header.FreqScale, 2), (header.AlterScale, 1), (header.NoiseBands, 2)]);
        if (extra2) fields.AddRange([(header.LimiterBands, 2), (header.LimiterGains, 2), (header.InterpolFreq, 1), (header.SmoothingMode, 1)]);
        return [.. fields];
    }

    /// <summary>
    /// An SBR fill: bs_header_flag, the header when given, <paramref name="data"/> (sbr_data bits), then zero bits up to <paramref name="bytes"/>
    /// (the fill's count, type nibble included). With <paramref name="crc"/> the type is 14 and the CRC leads the payload; <paramref name="flipCrc"/>
    /// spoils it.
    /// </summary>
    internal static SbrInjector.Element Fill(SbrHeader? header, (int Value, int Bits)[]? data = null, bool crc = false, bool flipCrc = false, int bytes = 1,
        bool extra1 = true, bool extra2 = true)
    {
        List<(int Value, int Bits)> body = [(header is null ? 0 : 1, 1)];
        if (header is { } h) body.AddRange(HeaderBits(h, extra1, extra2));
        if (data is not null) body.AddRange(data);
        if (!crc) return SbrInjector.Fill(13, [.. body], bytes);
        // The CRC covers [type start + 4 + 10, type start + 8·count): the body and the zero padding SbrInjector.Fill appends.
        int bodyBits = body.Sum(f => f.Bits);
        int count = Math.Max(bytes, (4 + 10 + bodyBits + 7) / 8);
        int padding = 8 * count - 4 - 10 - bodyBits;
        List<(int, int)> covered = [.. body];
        for (int left = padding; left > 0; left -= Math.Min(left, 16)) covered.Add((0, Math.Min(left, 16)));
        byte[] packed = AacTestData.Pack([.. covered]);
        int value = SbrCrc10.Compute(packed, 0, bodyBits + padding) ^ (flipCrc ? 1 : 0);
        return SbrInjector.Fill(14, [(value, 10), .. body], count);
    }

    /// <summary>A header with the given table inputs and the default tuning fields.</summary>
    internal static SbrHeader Header(int start, int stop, int xover = 0, int freqScale = 2, int alterScale = 1, int noiseBands = 2, int limiterBands = 2,
        int ampRes = 0) =>
        new(ampRes, start, stop, xover, freqScale, alterScale, noiseBands, limiterBands, 2, 1, 1);

    /// <summary>The tables a header gives at <paramref name="gridRate"/> (2 × the core rate).</summary>
    internal static SbrFrequencyTables Tables(int gridRate, SbrHeader header)
    {
        SbrFrequencyTables tables = new();
        Assert.That(tables.TryBuild(gridRate, header), Is.EqualTo(SbrInvalidReason.None), "test header must be usable");
        return tables;
    }

    /// <summary>
    /// A plain, valid channel: FIXFIX with one envelope (so 1.5 dB steps), frequency-coded envelope and noise with the given starts and zero
    /// deltas, invf 0, no sinusoids.
    /// </summary>
    internal static Channel Flat(SbrFrequencyTables tables, int envelopeStart = 40, int noiseStart = 10, int res = 0) =>
        new(Grid.FixFix(1, res), [0], [0], new int[tables.NQ],
            [[envelopeStart, .. new int[(res != 0 ? tables.NHigh : tables.NLow) - 1]]], [[noiseStart, .. new int[tables.NQ - 1]]]);

    /// <summary>sbr_data() for an SCE (<paramref name="ch1"/> null) or a CPE.</summary>
    internal static (int Value, int Bits)[] Data(SbrFrequencyTables tables, int headerAmpRes, Channel ch0, Channel? ch1 = null, bool coupling = false,
        (int Id, int Bits)[]? extensions = null, int extensionBytes = 0, (int Id, (int Value, int Bits)[] Payload)[]? rawExtensions = null)
    {
        if (rawExtensions is not null) extensions = [];
        List<(int, int)> bits = [(0, 1)]; // bs_data_extra
        int amp0 = EffectiveAmpRes(ch0.Grid, headerAmpRes);
        if (ch1 is null)
        {
            WriteGrid(bits, ch0.Grid);
            WriteDtdf(bits, ch0);
            WriteInvf(bits, ch0);
            WriteEnvelope(bits, ch0, amp0, false, tables);
            WriteNoise(bits, ch0, false);
            WriteHarmonics(bits, ch0, tables);
        }
        else if (coupling)
        {
            bits.Add((1, 1));
            WriteGrid(bits, ch0.Grid);
            WriteDtdf(bits, ch0);
            WriteDtdf(bits, ch1 with { Grid = ch0.Grid });
            WriteInvf(bits, ch0);
            WriteEnvelope(bits, ch0, amp0, false, tables);
            WriteNoise(bits, ch0, false);
            WriteEnvelope(bits, ch1 with { Grid = ch0.Grid }, amp0, true, tables);
            WriteNoise(bits, ch1 with { Grid = ch0.Grid }, true);
            WriteHarmonics(bits, ch0, tables);
            WriteHarmonics(bits, ch1, tables);
        }
        else
        {
            bits.Add((0, 1));
            int amp1 = EffectiveAmpRes(ch1.Grid, headerAmpRes);
            WriteGrid(bits, ch0.Grid);
            WriteGrid(bits, ch1.Grid);
            WriteDtdf(bits, ch0);
            WriteDtdf(bits, ch1);
            WriteInvf(bits, ch0);
            WriteInvf(bits, ch1);
            WriteEnvelope(bits, ch0, amp0, false, tables);
            WriteEnvelope(bits, ch1, amp1, false, tables);
            WriteNoise(bits, ch0, false);
            WriteNoise(bits, ch1, false);
            WriteHarmonics(bits, ch0, tables);
            WriteHarmonics(bits, ch1, tables);
        }
        if (extensions is null)
        {
            bits.Add((0, 1));
        }
        else
        {
            bits.Add((1, 1));
            if (extensionBytes < 15) bits.Add((extensionBytes, 4));
            else
            {
                bits.Add((15, 4));
                bits.Add((extensionBytes - 15, 8));
            }
            int written = 0;
            foreach ((int id, int payload) in extensions)
            {
                bits.Add((id, 2));
                for (int left = payload; left > 0; left -= Math.Min(left, 16)) bits.Add((0, Math.Min(left, 16)));
                written += 2 + payload;
            }
            foreach ((int id, (int Value, int Bits)[] payload) in rawExtensions ?? [])
            {
                bits.Add((id, 2));
                bits.AddRange(payload);
                written += 2 + payload.Sum(f => f.Bits);
            }
            for (int left = 8 * extensionBytes - written; left > 0; left -= Math.Min(left, 16)) bits.Add((0, Math.Min(left, 16)));
        }
        return [.. bits];
    }

    internal static int EffectiveAmpRes(Grid grid, int headerAmpRes) => grid.Class == SbrFrameClass.FixFix && grid.NumEnvelopes == 1 ? 0 : headerAmpRes;

    private static void WriteGrid(List<(int, int)> bits, Grid grid)
    {
        bits.Add(((int)grid.Class, 2));
        int le = grid.NumEnvelopes;
        int[] relLead = grid.RelLead ?? [];
        int[] relTrail = grid.RelTrail ?? [];
        switch (grid.Class)
        {
            case SbrFrameClass.FixFix:
                bits.Add((grid.FixFixTmp ?? int.Log2(le), 2));
                bits.Add((grid.FreqRes[0], 1));
                break;
            case SbrFrameClass.FixVar:
                bits.Add((grid.VarBord1, 2));
                bits.Add((relTrail.Length, 2));
                foreach (int u in relTrail) bits.Add((u, 2));
                bits.Add((grid.Pointer, SbrGrid.PointerBits(le)));
                for (int l = le - 1; l >= 0; l--) bits.Add((grid.FreqRes[l], 1));
                break;
            case SbrFrameClass.VarFix:
                bits.Add((grid.VarBord0, 2));
                bits.Add((relLead.Length, 2));
                foreach (int u in relLead) bits.Add((u, 2));
                bits.Add((grid.Pointer, SbrGrid.PointerBits(le)));
                foreach (int r in grid.FreqRes) bits.Add((r, 1));
                break;
            default:
                bits.Add((grid.VarBord0, 2));
                bits.Add((grid.VarBord1, 2));
                bits.Add((relLead.Length, 2));
                bits.Add((relTrail.Length, 2));
                foreach (int u in relLead) bits.Add((u, 2));
                foreach (int u in relTrail) bits.Add((u, 2));
                bits.Add((grid.Pointer, SbrGrid.PointerBits(le)));
                foreach (int r in grid.FreqRes) bits.Add((r, 1));
                break;
        }
    }

    private static void WriteDtdf(List<(int, int)> bits, Channel channel)
    {
        for (int l = 0; l < channel.Grid.NumEnvelopes; l++) bits.Add((channel.DfEnv[l], 1));
        for (int l = 0; l < channel.Grid.NumNoiseFloors; l++) bits.Add((channel.DfNoise[l], 1));
    }

    private static void WriteInvf(List<(int, int)> bits, Channel channel)
    {
        foreach (int mode in channel.Invf) bits.Add((mode, 2));
    }

    private static void WriteEnvelope(List<(int, int)> bits, Channel channel, int ampRes, bool balance, SbrFrequencyTables tables)
    {
        bool coarse = ampRes != 0;
        int timeBook = balance
            ? coarse ? SbrCodebooks.EnvelopeBalanceTime30 : SbrCodebooks.EnvelopeBalanceTime15
            : coarse ? SbrCodebooks.EnvelopeTime30 : SbrCodebooks.EnvelopeTime15;
        int frequencyBook = balance
            ? coarse ? SbrCodebooks.EnvelopeBalanceFrequency30 : SbrCodebooks.EnvelopeBalanceFrequency15
            : coarse ? SbrCodebooks.EnvelopeFrequency30 : SbrCodebooks.EnvelopeFrequency15;
        int startBits = (balance ? 6 : 7) - (coarse ? 1 : 0);
        for (int l = 0; l < channel.Grid.NumEnvelopes; l++)
        {
            int[] values = channel.Envelope[l];
            int bands = channel.Grid.FreqRes[l] != 0 ? tables.NHigh : tables.NLow;
            Assert.That(values, Has.Length.EqualTo(bands), $"envelope {l} band count");
            int k = 0;
            if (channel.DfEnv[l] == 0)
            {
                bits.Add((values[0], startBits));
                k = 1;
            }
            for (; k < bands; k++) bits.Add(Code(channel.DfEnv[l] == 0 ? frequencyBook : timeBook, values[k]));
        }
    }

    private static void WriteNoise(List<(int, int)> bits, Channel channel, bool balance)
    {
        int timeBook = balance ? SbrCodebooks.NoiseBalanceTime30 : SbrCodebooks.NoiseTime30;
        int frequencyBook = balance ? SbrCodebooks.NoiseBalanceFrequency30 : SbrCodebooks.NoiseFrequency30;
        for (int l = 0; l < channel.Grid.NumNoiseFloors; l++)
        {
            int[] values = channel.Noise[l];
            int k = 0;
            if (channel.DfNoise[l] == 0)
            {
                bits.Add((values[0], 5));
                k = 1;
            }
            for (; k < values.Length; k++) bits.Add(Code(channel.DfNoise[l] == 0 ? frequencyBook : timeBook, values[k]));
        }
    }

    private static void WriteHarmonics(List<(int, int)> bits, Channel channel, SbrFrequencyTables tables)
    {
        if (channel.Harmonics is null)
        {
            bits.Add((0, 1));
            return;
        }
        bits.Add((1, 1));
        Assert.That(channel.Harmonics, Has.Length.EqualTo(tables.NHigh));
        foreach (bool flag in channel.Harmonics) bits.Add((flag ? 1 : 0, 1));
    }
}
