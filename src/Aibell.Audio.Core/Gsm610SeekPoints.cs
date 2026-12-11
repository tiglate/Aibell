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
/// <para>
/// A file whose units the scan can read apart from playback (<see cref="ScanLater"/> for units back to back, <see cref="ScanPacketsLater"/> for a
/// packet table: a local file, which the scan reads through a handle of its own, an <see cref="IReopenable"/>, or a stream in memory) is
/// also decoded from the start on a background task once playing or seeking begins, which saves the states ahead of playback. A seek past every
/// saved state waits up to <see cref="ScanWait"/> for the scan to reach it before it falls back to the cold pre-roll.
/// </para>
/// </summary>
public sealed class Gsm610SeekPoints : IDisposable
{
    /// <summary>
    /// Decodes one unit of the container on <paramref name="decoder"/> as playback does (parameters and pcm are scratch); false for a damaged
    /// unit, which ends the scan (seeks past it fall back to the states saved while playing and the pre-roll).
    /// </summary>
    public delegate bool UnitDecoder(Gsm610Decoder decoder, ReadOnlySpan<byte> unit, Span<short> parameters, Span<short> pcm);

    /// <summary>
    /// How long a seek waits for the background scan: about 18,000 frames (6 minutes of audio) at some 16 µs a frame. Tests raise it, so that
    /// a busy machine cannot make a seek miss the scan.
    /// </summary>
    public static TimeSpan ScanWait { get; set; } = TimeSpan.FromMilliseconds(300);

    // A stream in memory is copied for the scan up to this size (5.6 hours of GSM); a file is read through its own handle at any size.
    private const long MaxCopiedBytes = 32 << 20;

    private readonly object gate = new();
    private Func<Stream>? scanSource;
    // Where the scan source's first byte is in the stream (a copy of part of a stream in memory starts later).
    private long scanOrigin;
    private long scanUnits;
    // Units back to back from scanStart, scanUnitBytes each, or else the packet table.
    private long scanStart;
    private int scanUnitBytes;
    private long[]? scanOffsets;
    private int[]? scanSizes;
    private UnitDecoder? scanDecode;
    private Task? scan;
    private CancellationTokenSource? scanCancel;
    private long scanReached = -1;
    private bool scanRunning;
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
    public int Saved
    {
        get
        {
            lock (gate) return saved.Count(taken => taken);
        }
    }

    /// <summary>The background scan, once started (tests); null before.</summary>
    public Task? Scan => scan;

    /// <summary>
    /// Arranges the background scan of a file whose <paramref name="dataLength"/> bytes from <paramref name="dataStart"/> are the container's
    /// units back to back, <paramref name="unitBytes"/> each (a trailing partial unit is left out). Only a stream the scan can read apart from
    /// playback qualifies: a local file (a <see cref="FileStream"/>), an <see cref="IReopenable"/> or a <see cref="MemoryStream"/>. The scan
    /// starts with the first decode or seek, so opening a file for its tags costs nothing.
    /// </summary>
    public void ScanLater(Stream stream, long dataStart, long dataLength, int unitBytes, UnitDecoder decode)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(decode);
        ArgumentOutOfRangeException.ThrowIfLessThan(unitBytes, 1);
        if (!stream.CanSeek) return;
        long length = Math.Min(dataLength < 0 ? long.MaxValue : dataLength, stream.Length - dataStart);
        long units = length / unitBytes;
        if (units <= interval || Reader(stream, dataStart, units * unitBytes, out scanOrigin) is not { } source) return;
        scanSource = source;
        scanUnits = units;
        scanStart = dataStart;
        scanUnitBytes = unitBytes;
        scanDecode = decode;
    }

    /// <summary>
    /// As <see cref="ScanLater"/>, for units at the file offsets and of the sizes of a packet table (an MP4 track's samples), unit i being
    /// packet i.
    /// </summary>
    public void ScanPacketsLater(Stream stream, long[] offsets, int[] sizes, UnitDecoder decode)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(offsets);
        ArgumentNullException.ThrowIfNull(sizes);
        ArgumentNullException.ThrowIfNull(decode);
        if (!stream.CanSeek || offsets.Length != sizes.Length || offsets.Length <= interval) return;
        long first = offsets.Min(), end = offsets.Zip(sizes, (offset, size) => offset + size).Max();
        if (first < 0 || sizes.Any(size => size < 1) || Reader(stream, first, end - first, out scanOrigin) is not { } source) return;
        scanSource = source;
        scanUnits = offsets.Length;
        scanOffsets = offsets;
        scanSizes = sizes;
        scanDecode = decode;
    }

    // Opens the stream's bytes apart from playback for the scan, and says where the reader's first byte is in the stream; null when it cannot.
    private static Func<Stream>? Reader(Stream stream, long start, long length, out long origin)
    {
        origin = 0;
        if (stream is FileStream { Name: { } name } && File.Exists(name))
            return () => new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        if (stream is IReopenable reopenable) return () => reopenable.Reopen() ?? throw new IOException("The stream cannot be read again.");
        if (stream is not MemoryStream || length > MaxCopiedBytes) return null;
        byte[] copy = new byte[length];
        long position = stream.Position;
        stream.Seek(start, SeekOrigin.Begin);
        stream.ReadExactly(copy);
        stream.Seek(position, SeekOrigin.Begin);
        origin = start;
        return () => new MemoryStream(copy, writable: false);
    }

    /// <summary>Call before decoding unit <paramref name="unit"/>: saves the decoder's state there when it is due and the decoding is exact.</summary>
    public void Before(long unit)
    {
        if (scan is null && scanSource is not null) StartScan();
        if (unit != expected) exact = false;
        expected = unit + 1;
        if (!exact || unit % interval != 0) return;
        long slot = unit / interval;
        if (slot > int.MaxValue / Gsm610Decoder.StateLength / 2) return;
        lock (gate)
        {
            if (slot >= saved.Length) Grow((int)slot + 1);
            if (saved[slot]) return;
            decoder.SaveState(states.AsSpan((int)slot * Gsm610Decoder.StateLength, Gsm610Decoder.StateLength));
            saved[slot] = true;
        }
    }

    /// <summary>Stops the background scan.</summary>
    public void Dispose()
    {
        scanCancel?.Cancel();
        scanSource = null;
    }

    private void StartScan()
    {
        scanCancel = new CancellationTokenSource();
        CancellationToken token = scanCancel.Token;
        Func<Stream> source = scanSource!;
        scanRunning = true;
        scan = Task.Run(() =>
        {
            try
            {
                RunScan(source, token);
            }
            finally
            {
                lock (gate)
                {
                    scanRunning = false;
                    Monitor.PulseAll(gate);
                }
            }
        });
    }

    // Decodes the units from the start on a decoder of its own and saves its state where playback would (a damaged file simply ends the scan).
    private void RunScan(Func<Stream> source, CancellationToken token)
    {
        try
        {
            using Stream input = source();
            Gsm610Decoder own = new();
            short[] state = new short[Gsm610Decoder.StateLength];
            short[] parameters = new short[Gsm610Decoder.Parameters];
            short[] pcm = new short[Gsm610Decoder.FrameSamples * 2];
            byte[] buffer = new byte[scanSizes?.Max() ?? scanUnitBytes];
            for (long unit = 0; unit < scanUnits && !token.IsCancellationRequested; unit++)
            {
                long at = (scanOffsets is null ? scanStart + unit * scanUnitBytes : scanOffsets[unit]) - scanOrigin;
                int size = scanSizes is null ? scanUnitBytes : scanSizes[unit];
                if (input.Position != at) input.Seek(at, SeekOrigin.Begin);
                input.ReadExactly(buffer, 0, size);
                if (unit % interval == 0) Store(unit / interval, own, state);
                if (!scanDecode!(own, buffer.AsSpan(0, size), parameters, pcm)) return;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
    }

    private void Store(long slot, Gsm610Decoder own, short[] state)
    {
        if (slot > int.MaxValue / Gsm610Decoder.StateLength / 2) return;
        own.SaveState(state);
        lock (gate)
        {
            if (slot >= saved.Length) Grow((int)slot + 1);
            if (!saved[slot])
            {
                state.CopyTo(states.AsSpan((int)slot * Gsm610Decoder.StateLength, Gsm610Decoder.StateLength));
                saved[slot] = true;
            }
            scanReached = slot;
            Monitor.PulseAll(gate);
        }
    }

    /// <summary>
    /// For a seek whose target is in unit <paramref name="target"/>: puts the decoder in the state of the last saved unit at or before it (the
    /// initial state at unit 0) and returns that unit, or returns -1 when that is more than <see cref="CatchUpFrames"/> back and leaves the
    /// decoder as it is, for the caller's pre-roll.
    /// </summary>
    public long Resume(long target)
    {
        if (scan is null && scanSource is not null) StartScan();
        target = Math.Max(0, target);
        lock (gate)
        {
            // The earliest slot a seek can decode on from within CatchUpFrames; a running scan is given ScanWait to get there.
            long needed = Math.Max(0, (target * framesPerUnit - CatchUpFrames + interval * framesPerUnit - 1) / (interval * framesPerUnit));
            long deadline = Environment.TickCount64 + (long)ScanWait.TotalMilliseconds;
            while (needed > 0 && scanRunning && scanReached < needed && !HasSlot(needed, target / interval))
            {
                long left = deadline - Environment.TickCount64;
                if (left <= 0) break;
                Monitor.Wait(gate, (int)left);
            }
            long slot = Math.Min(target / interval, saved.Length - 1);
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
    }

    // Whether some state between slots from and to (inclusive) is saved already.
    private bool HasSlot(long from, long to)
    {
        for (long slot = Math.Min(to, saved.Length - 1); slot >= from; slot--)
        {
            if (saved[slot]) return true;
        }
        return false;
    }

    private void Grow(int slots)
    {
        int size = Math.Max(slots, saved.Length * 2);
        Array.Resize(ref saved, size);
        Array.Resize(ref states, size * Gsm610Decoder.StateLength);
    }
}
