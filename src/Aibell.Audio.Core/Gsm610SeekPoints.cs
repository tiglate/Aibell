namespace Aibell.Audio;

/// <summary>
/// Exact seeks in GSM 06.10 streams. The decoder's state carries from frame to frame, and a seek that starts cold catches up only on signals
/// whose long-term prediction is weak: a steady periodic tone stays off at any pre-roll (a pure 440 Hz tone about 30 dB). So while frames decode in order from the
/// start of the stream, or from a saved state, the state is saved before every <see cref="IntervalFrames"/> GSM frames. A seek then restores
/// the last saved state at or before its target and decodes on from there. The output is the same samples as decoding from the start. Only a
/// target more than <see cref="CatchUpFrames"/> past every saved state falls back to the cold pre-roll. The states decoded from there are not
/// saved, as they are not the stream's.
/// <para>
/// The containers count in units of their own (the blocks of a WAVE or AIFF-C file, the packets of a raw or QuickTime file), each of
/// <c>framesPerUnit</c> GSM frames. The table grows by doubling. It starts with room for more than five minutes, so short files never grow it
/// while playing.
/// </para>
/// </summary>
public sealed class Gsm610SeekPoints
{
    /// <summary>GSM frames between saved states: 5 s, about 280 bytes each.</summary>
    public const int IntervalFrames = 250;

    /// <summary>
    /// The most GSM frames a seek decodes to reach its target from a saved state: 3 minutes, about 0.15 s of work (some 16 µs a frame).
    /// </summary>
    public const int CatchUpFrames = 9000;

    private const int InitialSlots = 64;

    private readonly Gsm610Decoder decoder;
    private readonly int framesPerUnit;
    private readonly int interval;
    private short[] states = new short[InitialSlots * Gsm610Decoder.StateLength];
    private bool[] saved = new bool[InitialSlots];
    private long expected;
    private bool exact = true;

    public Gsm610SeekPoints(Gsm610Decoder decoder, int framesPerUnit)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentOutOfRangeException.ThrowIfLessThan(framesPerUnit, 1);
        this.decoder = decoder;
        this.framesPerUnit = framesPerUnit;
        interval = Math.Max(1, IntervalFrames / framesPerUnit);
    }

    /// <summary>States saved so far (tests).</summary>
    public int Saved => saved.Count(taken => taken);

    /// <summary>Call before decoding unit <paramref name="unit"/>: saves the decoder's state there when it is due and the decoding is exact.</summary>
    public void Before(long unit)
    {
        if (unit != expected) exact = false;
        expected = unit + 1;
        if (!exact || unit % interval != 0) return;
        long slot = unit / interval;
        if (slot > int.MaxValue / Gsm610Decoder.StateLength / 2) return;
        if (slot >= saved.Length) Grow((int)slot + 1);
        if (saved[slot]) return;
        decoder.SaveState(states.AsSpan((int)slot * Gsm610Decoder.StateLength, Gsm610Decoder.StateLength));
        saved[slot] = true;
    }

    /// <summary>
    /// For a seek whose target is in unit <paramref name="target"/>: puts the decoder in the state of the last saved unit at or before it (the
    /// initial state at unit 0) and returns that unit, or returns -1 when that is more than <see cref="CatchUpFrames"/> back and leaves the
    /// decoder as it is, for the caller's pre-roll.
    /// </summary>
    public long Resume(long target)
    {
        long slot = Math.Min(Math.Max(0, target) / interval, saved.Length - 1);
        while (slot > 0 && !saved[slot]) slot--;
        long from = slot * interval;
        if ((target - from) * framesPerUnit > CatchUpFrames)
        {
            exact = false;
            expected = -1;
            return -1;
        }
        if (slot > 0) decoder.RestoreState(states.AsSpan((int)slot * Gsm610Decoder.StateLength, Gsm610Decoder.StateLength));
        else decoder.Reset();
        exact = true;
        expected = from;
        return from;
    }

    private void Grow(int slots)
    {
        int size = Math.Max(slots, saved.Length * 2);
        Array.Resize(ref saved, size);
        Array.Resize(ref states, size * Gsm610Decoder.StateLength);
    }
}
