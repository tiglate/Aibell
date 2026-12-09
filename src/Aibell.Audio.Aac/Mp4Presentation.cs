namespace Aibell.Audio.Aac;

/// <summary>The single non-empty media edit of a track: media_time in media ticks, segment_duration in movie ticks (0 = to the end).</summary>
internal readonly record struct Mp4Edit(long MediaTime, long SegmentDuration);

/// <summary>
/// One entry of an edit list that is more than a single media edit (P13): an empty edit (<see cref="MediaTime"/> = −1) presents
/// <see cref="SegmentDuration"/> movie ticks of silence; a media edit plays [MediaTime, MediaTime + SegmentDuration) of the media at rate 1
/// (a duration of 0 runs to the end of the media).
/// </summary>
internal readonly record struct Mp4EditEntry(long MediaTime, long SegmentDuration);

/// <summary>A run of the presentation: raw decoded PCM [RawStart, RawEnd), or <see cref="Silent"/> for RawEnd − RawStart samples of silence.</summary>
internal readonly record struct Mp4Segment(long RawStart, long RawEnd, bool Silent)
{
    public long Length => RawEnd - RawStart;
}

/// <summary>An iTunSMPB gapless record: priming, padding and audio length in media ticks.</summary>
internal readonly record struct Mp4Gapless(long Priming, long Padding, long Length);

/// <summary>
/// The timing a track declares, in its own ticks: media and movie time scales, the total of its time-to-sample table, the duration of every AU
/// but the last when they are all equal (−1 otherwise), the applicable single edit, the iTunSMPB record, a longer edit list (P13: empty edits and
/// several media edits, played in order) and whether the edit list was set aside as unsupported (a dwell or a rate other than 1).
/// </summary>
internal readonly record struct Mp4Timing(
    uint MediaTimescale, uint MovieTimescale, long TotalTicks, long UniformDelta, Mp4Edit? Edit, Mp4Gapless? Gapless, Mp4EditEntry[]? Edits = null,
    bool EditListUnsupported = false);

/// <summary>
/// The presented interval [Start, End) of the raw decoded PCM (output samples from the first AU, decoder delay included) and what the mapping
/// noticed on the way.
/// </summary>
internal readonly record struct Mp4Interval(long Start, long End, bool TrimConflict, bool GaplessUnrecognized, bool TimingInconsistent, long TailDeficit)
{
    /// <summary>The presentation in order; [Start, End) alone unless an edit list of several entries applies (P13).</summary>
    public Mp4Segment[] Segments { get; init; } = [];

    /// <summary>The presented length: the total of the segments (computed once; read on every decoder call).</summary>
    public long Length { get; init; } = End - Start;
}

/// <summary>
/// Maps a track's declared timing onto the decoder's raw PCM (docs/he-aac-sbr-plan.md §4.4, P10-P12, P15; Review G1). Media ticks become output
/// samples through the output rate (ticks · Fo / T, to the nearest sample, ties to even), the SBR delay d is added once to the uncompensated
/// origin, and the result is clipped to the decoded PCM.
/// </summary>
internal static class Mp4Presentation
{
    /// <summary>
    /// <paramref name="outputRate"/> is Fo; <paramref name="coreRate"/> the AAC core rate (an AU is 1024 core samples, so its expected duration is
    /// 1024 · T / Fc ticks); <paramref name="delay"/> is d (962 dual-rate SBR, 0 for LC and core-only); <paramref name="rawSpan"/> the decoded
    /// PCM length (packets × output block).
    /// </summary>
    public static Mp4Interval Map(in Mp4Timing timing, int outputRate, int coreRate, int delay, long rawSpan)
    {
        long ToOutput(long ticks, uint timescale) => Scale(ticks, outputRate, timescale);

        // P12: the authored clock is kept; a per-AU duration that contradicts the core's 1024 samples is only reported.
        bool inconsistent = timing.UniformDelta > 0 && timing.UniformDelta * coreRate != AacDecoder.FrameLength * (long)timing.MediaTimescale;
        // P10: iTunSMPB counts only when its parts add up to the media duration (the fdkaac conventions); anything else is reported.
        bool gaplessValid = timing.Gapless is { } g && g.Priming >= 0 && g.Length >= 0 && g.Padding >= 0 && g.Priming + g.Length + g.Padding == timing.TotalTicks;
        bool unrecognized = timing.Gapless is not null && !gaplessValid;
        long mediaEnd = delay + ToOutput(timing.TotalTicks, timing.MediaTimescale);

        if (timing.Edits is { Length: > 0 } edits && timing.MovieTimescale != 0)
        {
            // P13: empty edits are silence on the timeline; media edits select their part of the media through the same mapping (d added once).
            List<Mp4Segment> segments = [];
            long shortfall = 0;
            foreach (Mp4EditEntry entry in edits)
            {
                if (entry.MediaTime < 0)
                {
                    long silence = ToOutput(entry.SegmentDuration, timing.MovieTimescale);
                    if (silence > 0) segments.Add(new Mp4Segment(0, silence, true));
                    continue;
                }
                long from = ToOutput(entry.MediaTime, timing.MediaTimescale) + delay;
                long to = entry.SegmentDuration == 0 ? mediaEnd : from + ToOutput(entry.SegmentDuration, timing.MovieTimescale);
                to = Math.Min(to, mediaEnd);
                // P15 per edit: what the edit authorises past the decoded PCM is cut there and reported.
                shortfall += Math.Max(0, to - Math.Max(from, rawSpan));
                to = Math.Min(to, rawSpan);
                if (to > from) segments.Add(new Mp4Segment(from, to, false));
            }
            Mp4Segment first = segments.FirstOrDefault(s => !s.Silent);
            return new Mp4Interval(first.RawStart, first.RawEnd, false, unrecognized, inconsistent, shortfall)
            {
                Segments = [.. segments],
                Length = segments.Sum(s => s.Length)
            };
        }

        long start, wanted;
        bool trimmed = true, conflict = false;
        if (timing.Edit is { } edit && timing.MovieTimescale != 0)
        {
            // An applicable edit is the presentation authority; a valid iTunSMPB that disagrees with it is recorded, not used.
            start = ToOutput(edit.MediaTime, timing.MediaTimescale) + delay;
            wanted = edit.SegmentDuration == 0 ? mediaEnd : start + ToOutput(edit.SegmentDuration, timing.MovieTimescale);
            if (gaplessValid)
            {
                Mp4Gapless gapless = timing.Gapless!.Value;
                conflict = gapless.Priming != edit.MediaTime
                    || edit.SegmentDuration != 0 && ToOutput(gapless.Length, timing.MediaTimescale) != ToOutput(edit.SegmentDuration, timing.MovieTimescale);
            }
        }
        else if (gaplessValid)
        {
            Mp4Gapless gapless = timing.Gapless!.Value;
            start = ToOutput(gapless.Priming, timing.MediaTimescale) + delay;
            wanted = start + ToOutput(gapless.Length, timing.MediaTimescale);
        }
        else
        {
            // P11: no trim information. Media time zero is raw index d, so HE and core-only stay aligned.
            start = delay;
            wanted = mediaEnd;
            trimmed = false;
        }
        wanted = Math.Min(wanted, mediaEnd);
        long end = Math.Min(wanted, rawSpan);
        start = Math.Min(start, end);
        // P15: an interval the container authorises past the decoded PCM is cut there and the shortfall reported.
        long deficit = trimmed ? Math.Max(0, wanted - rawSpan) : 0;
        return new Mp4Interval(start, end, conflict, unrecognized, inconsistent, deficit) { Segments = [new Mp4Segment(start, end, false)] };
    }

    // ticks · rate / timescale to the nearest integer, ties to even (what Math.Round did for LC, now in exact arithmetic).
    internal static long Scale(long ticks, int rate, uint timescale)
    {
        if (timescale == 0) return 0;
        Int128 numerator = (Int128)ticks * rate;
        Int128 quotient = Int128.DivRem(numerator, timescale).Quotient;
        Int128 remainder = numerator - quotient * timescale;
        Int128 twice = 2 * Int128.Abs(remainder);
        if (twice > timescale || twice == timescale && !Int128.IsEvenInteger(quotient)) quotient += Int128.Sign(numerator);
        return (long)quotient;
    }
}
