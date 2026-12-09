namespace Aibell.Audio.Dsd;

/// <summary>
/// Turns 1-bit DSD into PCM at 1/32 of the DSD rate (DSD64 → 88.2 kHz, DSD128 → 176.4 kHz, DSD256 → 352.8 kHz; 96 kHz and up for the 48 kHz
/// family). A linear-phase low-pass of <see cref="Taps"/> taps (a Kaiser-windowed sinc cut off at 0.3 × the output rate) runs once per output
/// sample, eight input bits at a time through per-byte tables. Output m is centred on DSD sample 32m, so the PCM keeps the timing of the DSD (no
/// filter delay) and seeking lands exactly where a plain decode would. A DSD level of 50 % modulation (the SACD 0 dB reference) gives 0.5: no
/// gain is applied. Checked during development against ffmpeg's DSD decoder (resampled to the same rate): 73.5 dB below 20 kHz, unity gain, with
/// ffmpeg 1.25 output samples later.
/// </summary>
public abstract class DsdDecoder : IAudioDecoder
{
    /// <summary>DSD samples per PCM sample.</summary>
    public const int Ratio = 32;

    public const int Taps = 2048;

    private const int BytesPerFrame = Ratio / 8;
    private const int Groups = Taps / 8;
    // Output m reads the bytes from 4m - Before to 4m + After: the window's centre falls half a DSD sample before sample 32m.
    private const int After = Groups / 2 - 1;
    private const int Before = Groups / 2;
    private const int ChunkFrames = 1024;
    /// <summary>The SACD idle pattern: an average of zero.</summary>
    internal const byte Silence = 0x69;

    private static readonly float[] Table = BuildTable();

    private readonly int channels;
    private readonly long channelBytes;
    private readonly byte[][] window;
    // The byte index (per channel) of window[c][0], and how many bytes of the window are filled.
    private long windowStart;
    private int windowFill;
    private long position;
    private bool disposed;

    protected DsdDecoder(int dsdRate, int channels, long sampleCount)
    {
        if (dsdRate <= 0 || dsdRate % Ratio != 0) throw new NotSupportedException($"A DSD rate of {dsdRate} Hz is not supported.");
        if (channels is < 1 or > 8) throw new NotSupportedException($"DSD with {channels} channels is not supported.");
        if (sampleCount < 0) throw new InvalidDataException("The DSD sample count is negative.");
        DsdRate = dsdRate;
        SampleRate = dsdRate / Ratio;
        this.channels = channels;
        channelBytes = sampleCount / 8;
        TotalFrames = sampleCount / Ratio;
        window = new byte[channels][];
        for (int c = 0; c < channels; c++) window[c] = new byte[Before + After + 1 + ChunkFrames * BytesPerFrame];
        windowStart = long.MinValue;
    }

    /// <summary>The DSD sample rate (2,822,400 Hz for DSD64).</summary>
    public int DsdRate { get; }

    public int SampleRate { get; }

    public int Channels => channels;

    public long TotalFrames { get; }

    /// <summary>
    /// Copies <paramref name="count"/> bytes of every channel starting at byte <paramref name="index"/> (within the data, before the end) into
    /// <paramref name="destination"/>[c] at <paramref name="offset"/>, most significant bit first (the earliest sample in bit 7).
    /// </summary>
    protected abstract void ReadBytes(long index, int count, byte[][] destination, int offset);

    protected abstract void DisposeStream();

    public int Read(Span<float> destination, int frames)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int produced = 0;
        while (produced < frames && position < TotalFrames)
        {
            int count = (int)Math.Min(Math.Min(frames - produced, ChunkFrames), TotalFrames - position);
            Prepare(position, count);
            for (int i = 0; i < count; i++)
            {
                int newest = (int)(BytesPerFrame * (position + i) + After - windowStart);
                int at = (produced + i) * channels;
                for (int c = 0; c < channels; c++) destination[at + c] = Filter(window[c], newest);
            }
            produced += count;
            position += count;
        }
        return produced;
    }

    public bool Seek(long frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        position = Math.Clamp(frame, 0, TotalFrames);
        return true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        DisposeStream();
        GC.SuppressFinalize(this);
    }

    private static float Filter(byte[] bytes, int newest)
    {
        float sum = 0;
        int index = newest;
        for (int g = 0; g < Groups; g++) sum += Table[(g << 8) | bytes[index--]];
        return sum;
    }

    // Makes the window hold the bytes that outputs first .. first + count - 1 need, keeping the overlap with what it already holds.
    private void Prepare(long first, int count)
    {
        long start = BytesPerFrame * first - Before;
        int length = Before + After + 1 + BytesPerFrame * (count - 1);
        long held = windowStart + windowFill;
        int keep = 0;
        if (start >= windowStart && start < held)
        {
            keep = (int)Math.Min(held - start, length);
            int from = (int)(start - windowStart);
            if (from > 0)
            {
                for (int c = 0; c < channels; c++) Array.Copy(window[c], from, window[c], 0, keep);
            }
        }
        Fill(start + keep, length - keep, keep);
        windowStart = start;
        windowFill = length;
    }

    // Bytes before the start or past the end of the data are silence.
    private void Fill(long index, int count, int offset)
    {
        while (count > 0)
        {
            int run;
            if (index < 0 || index >= channelBytes)
            {
                run = index < 0 ? (int)Math.Min(count, -index) : count;
                for (int c = 0; c < channels; c++) Array.Fill(window[c], Silence, offset, run);
            }
            else
            {
                run = (int)Math.Min(count, channelBytes - index);
                ReadBytes(index, run, window, offset);
            }
            index += run;
            offset += run;
            count -= run;
        }
    }

    // Table[g * 256 + b]: the filter's contribution of byte b at group g, g = 0 being the newest byte (whose last bit, bit 0, is the newest sample).
    private static float[] BuildTable()
    {
        double[] h = new double[Taps];
        const double cutoff = 0.3 / Ratio; // in cycles per DSD sample: 0.3 × the output rate (26.46 kHz for DSD64)
        const double beta = 9.0;
        double denominator = BesselI0(beta);
        double sum = 0;
        for (int n = 0; n < Taps; n++)
        {
            double t = n - (Taps - 1) / 2.0;
            double sinc = 2 * cutoff * (t == 0 ? 1 : Math.Sin(2 * Math.PI * cutoff * t) / (2 * Math.PI * cutoff * t));
            double r = 2.0 * n / (Taps - 1) - 1;
            h[n] = sinc * BesselI0(beta * Math.Sqrt(1 - r * r)) / denominator;
            sum += h[n];
        }
        for (int n = 0; n < Taps; n++) h[n] /= sum;
        float[] table = new float[Groups * 256];
        for (int g = 0; g < Groups; g++)
        {
            for (int b = 0; b < 256; b++)
            {
                double value = 0;
                for (int j = 0; j < 8; j++)
                {
                    // Bit 7 - j holds sample j of the byte; sample 7 (bit 0) is the newest, at delay 8g.
                    int bit = b >> (7 - j) & 1;
                    value += h[8 * g + 7 - j] * (2 * bit - 1);
                }
                table[g << 8 | b] = (float)value;
            }
        }
        return table;
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1;
        for (int k = 1; k < 50; k++)
        {
            term *= x / (2 * k) * (x / (2 * k));
            sum += term;
            if (term < 1e-12 * sum) break;
        }
        return sum;
    }
}
