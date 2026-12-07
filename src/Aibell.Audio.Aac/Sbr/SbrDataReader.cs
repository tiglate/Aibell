namespace Aibell.Audio.Aac;

/// <summary>What one sbr_data() read found besides the channel data.</summary>
internal struct SbrDataInfo
{
    public bool Coupling;

    /// <summary>bs_extension_id 2 payloads skipped: no eligible PS owner (P25, Errata C1).</summary>
    public int PsPayloads;

    /// <summary>Some accepted value lies outside the 2009 ranges (Errata D10 vs 4.6.18.3.6).</summary>
    public bool IsoDeparture;

    /// <summary>Unread bits left in the fill after the payload (bs_fill_bits; fewer than 8 when the syntax closes, Errata C2).</summary>
    public int BitsLeft;
}

/// <summary>
/// sbr_single_channel_element() and sbr_channel_pair_element() (Tables 4.65-4.74, p519-525), the delta decoding of p710-711 and the
/// dequantisation of p712-713. Total: every malformed payload ends as a named <see cref="SbrInvalidReason"/>, never an exception, and nothing
/// outside the working channels is written before the caller commits.
/// </summary>
/// <remarks>
/// Range checks follow Errata D10, which departs from 4.6.18.3.6 in both directions: an index reached by a delta must lie in [0, 30] (noise)
/// or [0, 127] (envelope; ISO would decode it), while absolute start values are not checked and a coupled noise balance outside ISO's
/// [0, 24] is accepted and only counted (<see cref="AacStatistics.SbrIsoRangeDepartures"/>).
/// </remarks>
internal static class SbrDataReader
{
    /// <summary>numTimeSlots for 1024-sample frames (960 framing is refused before SBR).</summary>
    public const int NumTimeSlots = 16;

    private const int MaxNoiseIndex = 30;
    private const int MaxEnvelopeIndex = 127;
    private const int MaxIsoBalanceNoise = 24;

    /// <summary>Reads one element's sbr_data() into <paramref name="work"/> (raw deltas; <see cref="Decode"/> reconstructs them).</summary>
    /// <remarks><paramref name="ps"/> is the PS state when this element is the eligible single SCE (P25); id-2 payloads are then parsed and staged.</remarks>
    public static SbrInvalidReason Read(ref BitReader reader, SbrFrequencyTables tables, int headerAmpRes, bool pair, SbrChannel[] work, ref SbrDataInfo info,
        PsState? ps = null)
    {
        SbrChannel ch0 = work[0];
        if (reader.ReadFlag()) reader.Skip(pair ? 8 : 4); // bs_data_extra, bs_reserved
        SbrInvalidReason reason;
        if (!pair)
        {
            info.Coupling = false;
            if ((reason = ReadGrid(ref reader, ch0, headerAmpRes)) != SbrInvalidReason.None) return reason;
            ReadDtdf(ref reader, ch0);
            ReadInvf(ref reader, ch0, tables.NQ);
            if ((reason = ReadEnvelope(ref reader, ch0, tables, false)) != SbrInvalidReason.None) return reason;
            if ((reason = ReadNoise(ref reader, ch0, tables.NQ, false)) != SbrInvalidReason.None) return reason;
            ReadHarmonics(ref reader, ch0, tables.NHigh);
        }
        else
        {
            SbrChannel ch1 = work[1];
            info.Coupling = reader.ReadFlag();
            if (info.Coupling)
            {
                // Table 4.66: the shared grid is copied into channel 1 at once, so dtdf(1) and envelope(1) read its counts (Errata C8).
                if ((reason = ReadGrid(ref reader, ch0, headerAmpRes)) != SbrInvalidReason.None) return reason;
                ch1.Grid.CopyFrom(ch0.Grid);
                ch1.AmpRes = ch0.AmpRes;
                ReadDtdf(ref reader, ch0);
                ReadDtdf(ref reader, ch1);
                ReadInvf(ref reader, ch0, tables.NQ);
                Array.Copy(ch0.InvfMode, ch1.InvfMode, tables.NQ);
                if ((reason = ReadEnvelope(ref reader, ch0, tables, false)) != SbrInvalidReason.None) return reason;
                if ((reason = ReadNoise(ref reader, ch0, tables.NQ, false)) != SbrInvalidReason.None) return reason;
                if ((reason = ReadEnvelope(ref reader, ch1, tables, true)) != SbrInvalidReason.None) return reason;
                if ((reason = ReadNoise(ref reader, ch1, tables.NQ, true)) != SbrInvalidReason.None) return reason;
            }
            else
            {
                if ((reason = ReadGrid(ref reader, ch0, headerAmpRes)) != SbrInvalidReason.None) return reason;
                if ((reason = ReadGrid(ref reader, ch1, headerAmpRes)) != SbrInvalidReason.None) return reason;
                ReadDtdf(ref reader, ch0);
                ReadDtdf(ref reader, ch1);
                ReadInvf(ref reader, ch0, tables.NQ);
                ReadInvf(ref reader, ch1, tables.NQ);
                if ((reason = ReadEnvelope(ref reader, ch0, tables, false)) != SbrInvalidReason.None) return reason;
                if ((reason = ReadEnvelope(ref reader, ch1, tables, false)) != SbrInvalidReason.None) return reason;
                if ((reason = ReadNoise(ref reader, ch0, tables.NQ, false)) != SbrInvalidReason.None) return reason;
                if ((reason = ReadNoise(ref reader, ch1, tables.NQ, false)) != SbrInvalidReason.None) return reason;
            }
            // Harmonics are per channel in both modes; coupling shares only the grid and invf (Errata C8).
            ReadHarmonics(ref reader, ch0, tables.NHigh);
            ReadHarmonics(ref reader, ch1, tables.NHigh);
        }
        if (reader.ReadFlag()) // bs_extended_data
        {
            int count = (int)reader.ReadBits(4);
            if (count == 15) count += (int)reader.ReadBits(8);
            int left = 8 * count;
            // Errata C2: a parsed ps_data (id 2) uses only the bits it read and the loop continues; a second id 2 is parsed like the first (the
            // last valid one controls, Review G17). Any other id, and id 2 without an eligible owner, consumes all of num_bits_left.
            while (left > 7)
            {
                int id = (int)reader.ReadBits(2);
                left -= 2;
                if (id == 2 && ps is not null)
                {
                    BitReader nested = reader.Slice(left);
                    int start = nested.BitPosition;
                    ps.Read(ref nested);
                    int used = nested.Overrun ? left : nested.BitPosition - start;
                    reader.Skip(used);
                    left -= used;
                    continue;
                }
                if (id == 2) info.PsPayloads++;
                reader.Skip(left);
                left = 0;
            }
            reader.Skip(left); // bs_fill_bits
        }
        if (reader.Overrun) return SbrInvalidReason.Truncated;
        info.BitsLeft = reader.BitsLeft;
        return SbrInvalidReason.None;
    }

    private static SbrInvalidReason ReadGrid(ref BitReader reader, SbrChannel channel, int headerAmpRes)
    {
        SbrInvalidReason reason = channel.Grid.Read(ref reader, NumTimeSlots);
        if (reader.Overrun) return SbrInvalidReason.Truncated;
        // Review G30: a FIXFIX grid with one envelope uses 1.5 dB steps for this channel and this frame only.
        channel.AmpRes = channel.Grid.FrameClass == SbrFrameClass.FixFix && channel.Grid.NumEnvelopes == 1 ? 0 : headerAmpRes;
        return reason;
    }

    private static void ReadDtdf(ref BitReader reader, SbrChannel channel)
    {
        for (int l = 0; l < channel.Grid.NumEnvelopes; l++) channel.DfEnv[l] = reader.ReadBit();
        for (int l = 0; l < channel.Grid.NumNoiseFloors; l++) channel.DfNoise[l] = reader.ReadBit();
    }

    private static void ReadInvf(ref BitReader reader, SbrChannel channel, int nq)
    {
        for (int n = 0; n < nq; n++) channel.InvfMode[n] = (int)reader.ReadBits(2);
    }

    private static SbrInvalidReason ReadEnvelope(ref BitReader reader, SbrChannel channel, SbrFrequencyTables tables, bool balance)
    {
        bool coarse = channel.AmpRes != 0;
        int timeBook = balance
            ? coarse ? SbrCodebooks.EnvelopeBalanceTime30 : SbrCodebooks.EnvelopeBalanceTime15
            : coarse ? SbrCodebooks.EnvelopeTime30 : SbrCodebooks.EnvelopeTime15;
        int frequencyBook = balance
            ? coarse ? SbrCodebooks.EnvelopeBalanceFrequency30 : SbrCodebooks.EnvelopeBalanceFrequency15
            : coarse ? SbrCodebooks.EnvelopeFrequency30 : SbrCodebooks.EnvelopeFrequency15;
        int startBits = (balance ? 6 : 7) - (coarse ? 1 : 0);
        int[] values = channel.Envelope;
        for (int l = 0; l < channel.Grid.NumEnvelopes; l++)
        {
            int row = l * SbrChannel.Stride;
            int bands = channel.Bands(tables, l);
            int k = 0;
            int book = timeBook;
            if (channel.DfEnv[l] == 0)
            {
                values[row] = (int)reader.ReadBits(startBits);
                k = 1;
                book = frequencyBook;
            }
            for (; k < bands; k++)
            {
                if (!SbrCodebooks.TryDecode(book, ref reader, out values[row + k])) return SbrInvalidReason.InvalidCodeword;
            }
            if (reader.Overrun) return SbrInvalidReason.Truncated;
        }
        return SbrInvalidReason.None;
    }

    private static SbrInvalidReason ReadNoise(ref BitReader reader, SbrChannel channel, int nq, bool balance)
    {
        int timeBook = balance ? SbrCodebooks.NoiseBalanceTime30 : SbrCodebooks.NoiseTime30;
        int frequencyBook = balance ? SbrCodebooks.NoiseBalanceFrequency30 : SbrCodebooks.NoiseFrequency30;
        int[] values = channel.Noise;
        for (int l = 0; l < channel.Grid.NumNoiseFloors; l++)
        {
            int row = l * SbrChannel.NoiseStride;
            int k = 0;
            int book = timeBook;
            if (channel.DfNoise[l] == 0)
            {
                values[row] = (int)reader.ReadBits(5);
                k = 1;
                book = frequencyBook;
            }
            for (; k < nq; k++)
            {
                if (!SbrCodebooks.TryDecode(book, ref reader, out values[row + k])) return SbrInvalidReason.InvalidCodeword;
            }
            if (reader.Overrun) return SbrInvalidReason.Truncated;
        }
        return SbrInvalidReason.None;
    }

    private static void ReadHarmonics(ref BitReader reader, SbrChannel channel, int nHigh)
    {
        channel.AddHarmonicFlag = reader.ReadFlag();
        if (channel.AddHarmonicFlag)
        {
            for (int n = 0; n < nHigh; n++) channel.AddHarmonic[n] = reader.ReadFlag();
        }
        else
        {
            Array.Clear(channel.AddHarmonic, 0, nHigh);
        }
    }

    /// <summary>
    /// Turns the deltas in <paramref name="work"/> into indices (p710-711) against the committed rows of <paramref name="committed"/>, applies
    /// the Errata D10 range checks and dequantises (p712-713). Writes only <paramref name="work"/>.
    /// </summary>
    public static SbrInvalidReason Decode(SbrChannel[] work, SbrChannel[] committed, int channels, SbrFrequencyTables tables, ref SbrDataInfo info)
    {
        for (int c = 0; c < channels; c++)
        {
            bool balance = info.Coupling && c == 1;
            int delta = balance ? 2 : 1;
            SbrInvalidReason reason = DecodeEnvelope(work[c], committed[c], tables, delta);
            if (reason == SbrInvalidReason.None) reason = DecodeNoise(work[c], committed[c], tables.NQ, delta, balance, ref info);
            if (reason != SbrInvalidReason.None) return reason;
        }
        if (info.Coupling) DequantiseCoupled(work[0], work[1], tables);
        else
        {
            for (int c = 0; c < channels; c++) Dequantise(work[c], tables);
        }
        return SbrInvalidReason.None;
    }

    private static SbrInvalidReason DecodeEnvelope(SbrChannel work, SbrChannel committed, SbrFrequencyTables tables, int delta)
    {
        int[] e = work.Envelope;
        SbrGrid grid = work.Grid;
        for (int l = 0; l < grid.NumEnvelopes; l++)
        {
            int row = l * SbrChannel.Stride;
            int bands = work.Bands(tables, l);
            if (work.DfEnv[l] == 0)
            {
                // Frequency direction: cumulative from the row's own start value (Errata C7); δ scales the start too.
                int sum = delta * e[row];
                e[row] = sum;
                for (int k = 1; k < bands; k++)
                {
                    sum += delta * e[row + k];
                    if ((uint)sum > MaxEnvelopeIndex) return SbrInvalidReason.EnvelopeRange;
                    e[row + k] = sum;
                }
                continue;
            }
            int[] reference;
            int referenceRow, referenceRes;
            if (l == 0)
            {
                if (!committed.EnvelopeRowValid) return SbrInvalidReason.NoDeltaHistory;
                int last = committed.Grid.NumEnvelopes - 1;
                (reference, referenceRow, referenceRes) = (committed.Envelope, last * SbrChannel.Stride, committed.Grid.FreqRes[last]);
            }
            else
            {
                (reference, referenceRow, referenceRes) = (e, row - SbrChannel.Stride, grid.FreqRes[l - 1]);
            }
            int res = grid.FreqRes[l];
            int[]? map = res == referenceRes ? null : res == 0 ? tables.HighIndexOfLow : tables.LowIndexOfHigh;
            for (int k = 0; k < bands; k++)
            {
                int value = reference[referenceRow + (map is null ? k : map[k])] + delta * e[row + k];
                if ((uint)value > MaxEnvelopeIndex) return SbrInvalidReason.EnvelopeRange;
                e[row + k] = value;
            }
        }
        return SbrInvalidReason.None;
    }

    private static SbrInvalidReason DecodeNoise(SbrChannel work, SbrChannel committed, int nq, int delta, bool balance, ref SbrDataInfo info)
    {
        int[] q = work.Noise;
        for (int l = 0; l < work.Grid.NumNoiseFloors; l++)
        {
            int row = l * SbrChannel.NoiseStride;
            int k = 0;
            if (work.DfNoise[l] == 0)
            {
                // The absolute start comes straight from 5 bits and is not range-checked (Errata D10); 31 is an ISO departure.
                q[row] *= delta;
                if (q[row] > MaxNoiseIndex) info.IsoDeparture = true;
                for (k = 1; k < nq; k++)
                {
                    int value = q[row + k - 1] + delta * q[row + k];
                    if ((uint)value > MaxNoiseIndex) return SbrInvalidReason.RangeCheck;
                    q[row + k] = value;
                }
            }
            else
            {
                int[] reference;
                int referenceRow;
                if (l == 0)
                {
                    if (!committed.NoiseRowValid) return SbrInvalidReason.NoDeltaHistory;
                    (reference, referenceRow) = (committed.Noise, (committed.Grid.NumNoiseFloors - 1) * SbrChannel.NoiseStride);
                }
                else
                {
                    (reference, referenceRow) = (q, row - SbrChannel.NoiseStride);
                }
                for (; k < nq; k++)
                {
                    int value = reference[referenceRow + k] + delta * q[row + k];
                    if ((uint)value > MaxNoiseIndex) return SbrInvalidReason.RangeCheck;
                    q[row + k] = value;
                }
            }
            if (balance)
            {
                for (k = 0; k < nq; k++)
                {
                    if (q[row + k] > MaxIsoBalanceNoise) info.IsoDeparture = true;
                }
            }
        }
        return SbrInvalidReason.None;
    }

    // p712: E_Orig = 64·2^(E/a), Q_Orig = 2^(NOISE_FLOOR_OFFSET − Q), a = 2 at 1.5 dB and 1 at 3.0 dB.
    private static void Dequantise(SbrChannel channel, SbrFrequencyTables tables)
    {
        double a = channel.AmpRes != 0 ? 1 : 2;
        for (int l = 0; l < channel.Grid.NumEnvelopes; l++)
        {
            int row = l * SbrChannel.Stride;
            int bands = channel.Bands(tables, l);
            for (int k = 0; k < bands; k++) channel.EnvelopeOrig[row + k] = 64 * double.Exp2(channel.Envelope[row + k] / a);
        }
        for (int l = 0; l < channel.Grid.NumNoiseFloors; l++)
        {
            int row = l * SbrChannel.NoiseStride;
            for (int k = 0; k < tables.NQ; k++) channel.NoiseOrig[row + k] = double.Exp2(SbrConstants.NoiseFloorOffset - channel.Noise[row + k]);
        }
    }

    // p712-713 (Errata §8.2): T = 128·2^(E0/a), R = 2^((P − E1)/a), left = T/(1+R), right = T·R/(1+R); noise T = 2^(7 − Q0), R = 2^(12 − Q1).
    private static void DequantiseCoupled(SbrChannel level, SbrChannel balance, SbrFrequencyTables tables)
    {
        double a = level.AmpRes != 0 ? 1 : 2;
        int pan = SbrConstants.PanOffset[level.AmpRes];
        for (int l = 0; l < level.Grid.NumEnvelopes; l++)
        {
            int row = l * SbrChannel.Stride;
            int bands = level.Bands(tables, l);
            for (int k = 0; k < bands; k++)
            {
                double total = 64 * double.Exp2(level.Envelope[row + k] / a + 1);
                double ratio = double.Exp2((pan - balance.Envelope[row + k]) / a);
                level.EnvelopeOrig[row + k] = total / (1 + ratio);
                balance.EnvelopeOrig[row + k] = total * ratio / (1 + ratio);
            }
        }
        for (int l = 0; l < level.Grid.NumNoiseFloors; l++)
        {
            int row = l * SbrChannel.NoiseStride;
            for (int k = 0; k < tables.NQ; k++)
            {
                double total = double.Exp2(SbrConstants.NoiseFloorOffset + 1 - level.Noise[row + k]);
                double ratio = double.Exp2(12 - balance.Noise[row + k]);
                level.NoiseOrig[row + k] = total / (1 + ratio);
                balance.NoiseOrig[row + k] = total * ratio / (1 + ratio);
            }
        }
    }
}
