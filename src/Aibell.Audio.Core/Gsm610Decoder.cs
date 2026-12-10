namespace Aibell.Audio;

/// <summary>
/// The GSM 06.10 full-rate speech decoder (RPE-LTP, ETSI EN 300 961 V8.1.1 clause 5.3, bit-exact fixed point): 8 kHz mono, 160 samples from
/// each 260-bit frame. The frame parameters are those of table 1.1. Decoder homing (clause 4) is not done: it only matters to network test
/// equipment, and no file holds homing frames.
/// </summary>
public sealed class Gsm610Decoder
{
    // Table 5.1 (B and MIC), table 5.2 (INVA), table 5.3b (QLB) and table 5.6 (FAC).
    private static readonly short[] B = [0, 0, 2048, -2560, 94, -1792, -341, -1144];
    private static readonly short[] Mic = [-32, -32, -16, -16, -8, -8, -4, -4];
    private static readonly short[] Inva = [13107, 13107, 13107, 13107, 19223, 17476, 31454, 29708];
    private static readonly short[] Qlb = [3277, 11469, 21299, 32767];
    private static readonly short[] Fac = [18431, 20479, 22527, 24575, 26623, 28671, 30719, 32767];

    /// <summary>The bits of each parameter of a frame, in the order of table 1.1.</summary>
    public static ReadOnlySpan<byte> ParameterBits =>
    [
        6, 6, 5, 5, 4, 4, 3, 3,
        7, 2, 2, 6, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        7, 2, 2, 6, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        7, 2, 2, 6, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        7, 2, 2, 6, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
    ];

    public const int Parameters = 76;
    public const int FrameSamples = 160;

    private readonly short[] previousLarpp = new short[8];
    private readonly short[] larpp = new short[8];
    private readonly short[] drp = new short[160]; // drp[-120..39], offset by 120.
    private readonly short[] v = new short[9];
    private readonly short[] wt = new short[160];
    private readonly short[] rrp = new short[8];
    private readonly short[] larp = new short[8];
    private readonly short[] erp = new short[40];
    private short nrp = 40;
    private short msr;

    /// <summary>The shorts <see cref="SaveState"/> writes: the previous LARs, the 120 past long-term samples, the lattice state, Nrp and msr.</summary>
    public const int StateLength = 8 + 120 + 9 + 2;

    /// <summary>Writes the state carried from one frame to the next into <paramref name="state"/> (<see cref="StateLength"/> shorts).</summary>
    public void SaveState(Span<short> state)
    {
        previousLarpp.CopyTo(state);
        drp.AsSpan(0, 120).CopyTo(state[8..]);
        v.CopyTo(state[128..]);
        state[137] = nrp;
        state[138] = msr;
    }

    /// <summary>Takes back a state written by <see cref="SaveState"/>: decoding then goes on exactly as from where it was saved.</summary>
    public void RestoreState(ReadOnlySpan<short> state)
    {
        state[..8].CopyTo(previousLarpp);
        state.Slice(8, 120).CopyTo(drp);
        state.Slice(128, 9).CopyTo(v);
        nrp = state[137];
        msr = state[138];
    }

    /// <summary>Back to the initial state (the decoder home state of clause 4.6).</summary>
    public void Reset()
    {
        Array.Clear(previousLarpp);
        Array.Clear(drp);
        Array.Clear(v);
        nrp = 40;
        msr = 0;
    }

    /// <summary>Decodes the 76 parameters of one frame (table 1.1 order) into 160 samples (13 valid bits, the 3 low bits 0).</summary>
    public void Decode(ReadOnlySpan<short> parameters, Span<short> output)
    {
        // 5.2.8: the decoded log-area ratios.
        for (int i = 0; i < 8; i++)
        {
            int temp1 = Add(parameters[i], Mic[i]) << 10;
            temp1 = Sub(temp1, B[i] << 1);
            temp1 = MultR(Inva[i], temp1);
            larpp[i] = (short)Add(temp1, temp1);
        }
        for (int s = 0; s < 4; s++)
        {
            ReadOnlySpan<short> sub = parameters.Slice(8 + 17 * s, 17);
            int ncr = sub[0], bcr = sub[1], mcr = sub[2], xmaxcr = sub[3];
            // 5.2.15 (the exponent and mantissa of xmaxc), 5.2.16 and 5.2.17: the RPE sequence.
            int exp = 0;
            if (xmaxcr > 15) exp = Sub(xmaxcr >> 3, 1);
            int mant = Sub(xmaxcr, exp << 3);
            if (mant == 0)
            {
                exp = -4;
                mant = 15;
            }
            else
            {
                bool itest = false;
                for (int i = 0; i <= 2; i++)
                {
                    if (mant > 7) itest = true;
                    if (!itest)
                    {
                        mant = Add(mant << 1, 1);
                        exp = Sub(exp, 1);
                    }
                }
            }
            mant = Sub(mant, 8);
            int fac = Fac[mant];
            int shift = Sub(6, exp);
            int round = Shift(1, Sub(shift, 1));
            Array.Clear(erp);
            for (int i = 0; i < 13; i++)
            {
                int temp = Sub(sub[4 + i] << 1, 7);
                temp <<= 12;
                temp = MultR(fac, temp);
                temp = Add(temp, round);
                erp[mcr + 3 * i] = (short)Shift(temp, -shift);
            }
            // 5.3.2: long term synthesis filtering.
            int nr = ncr is < 40 or > 120 ? nrp : ncr;
            nrp = (short)nr;
            int brp = Qlb[bcr];
            for (int k = 0; k < 40; k++)
            {
                int drpp = MultR(brp, drp[120 + k - nr]);
                drp[120 + k] = (short)Add(erp[k], drpp);
            }
            for (int k = 0; k < 40; k++) wt[40 * s + k] = drp[120 + k];
            Array.Copy(drp, 40, drp, 0, 120);
        }
        // 5.3.3 and 5.3.4: short term synthesis with the interpolated reflection coefficients.
        Synthesize(0, 12, 1);
        Synthesize(13, 26, 2);
        Synthesize(27, 39, 3);
        Synthesize(40, 159, 4);
        Array.Copy(larpp, previousLarpp, 8);
        // 5.3.5 to 5.3.7: de-emphasis, upscaling and truncation.
        for (int k = 0; k < 160; k++)
        {
            int temp = Add(wt[k], MultR(msr, 28180));
            msr = (short)temp;
            int up = Add(msr, msr);
            output[k] = (short)(up >> 3 << 3);
        }
    }

    // Interpolates the LARs for samples [start, end] (5.2.9.1), turns them into reflection coefficients (5.2.9.2), and filters wt in place.
    private void Synthesize(int start, int end, int part)
    {
        for (int i = 0; i < 8; i++)
        {
            int before = previousLarpp[i], now = larpp[i];
            larp[i] = (short)(part switch
            {
                1 => Add(Add(before >> 2, now >> 2), before >> 1),
                2 => Add(before >> 1, now >> 1),
                3 => Add(Add(before >> 2, now >> 2), now >> 1),
                _ => now
            });
            int temp = Abs(larp[i]);
            if (temp < 11059) temp <<= 1;
            else if (temp < 20070) temp = Add(temp, 11059);
            else temp = Add(temp >> 2, 26112);
            rrp[i] = (short)(larp[i] < 0 ? Sub(0, temp) : temp);
        }
        for (int k = start; k <= end; k++)
        {
            int sri = wt[k];
            for (int i = 1; i <= 8; i++)
            {
                sri = Sub(sri, MultR(rrp[8 - i], v[8 - i]));
                v[9 - i] = (short)Add(v[8 - i], MultR(rrp[8 - i], sri));
            }
            wt[k] = (short)sri;
            v[0] = (short)sri;
        }
    }

    // The arithmetic operations of clause 5.1 on 16-bit values.
    private static int Saturate(int value) => Math.Clamp(value, short.MinValue, short.MaxValue);

    private static int Add(int a, int b) => Saturate(a + b);

    private static int Sub(int a, int b) => Saturate(a - b);

    private static int MultR(int a, int b) => a == short.MinValue && b == short.MinValue ? short.MaxValue : (short)((a * b + 16384) >> 15);

    private static int Abs(int a) => a == short.MinValue ? short.MaxValue : Math.Abs(a);

    // n > 0 shifts left, n < 0 shifts right (arithmetic).
    private static int Shift(int value, int n) => n >= 0 ? value << n : value >> -n;
}
