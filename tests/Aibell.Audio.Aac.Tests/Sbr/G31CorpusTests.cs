using System.Collections.Concurrent;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// The G31 corpus measurement (docs/he-aac-sbr-plan.md §5 S8, Review G31), run by <c>scripts/g31-corpus.sh</c> over a throwaway corpus in
/// <c>AIBELL_G31_CORPUS</c> (ADTS HE-AAC streams); ignored when that is unset. It measures, never gates: (a) the share of header frames whose
/// first envelope and noise floor are frequency-coded on every channel; (b) under P28, how many AUs HF takes to return after a cut at every AU
/// (seek semantics: Reset, two AUs of pre-roll); (c)/(d) frames a native stream sends with time-coded rows the decoder cannot apply (after a
/// coupling switch or a count-changing reset, both counted through <see cref="SbrInvalidReason.NoDeltaHistory"/>); (e) restoring frames whose
/// first border is past slot 0 (var_bord_0 &gt; 0).
/// </summary>
[TestFixture]
public sealed class G31CorpusTests
{
    private sealed record StreamReport(string Name, int Frames, int HeaderFrames, int HeaderFramesDf0, int CouplingSwitches, int CountResets,
        long NoDeltaHistory, string Invalid, int Cuts, int[] ReturnAus, int Never, int LateBorder);

    private static List<(AdtsHeader Header, byte[] Payload)> Split(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        AdtsFrameReader reader = new();
        List<(AdtsHeader, byte[])> frames = [];
        int fed = 0;
        while (true)
        {
            while (reader.TryRead(out AdtsHeader header, out ReadOnlySpan<byte> payload)) frames.Add((header, payload.ToArray()));
            if (fed == data.Length) break;
            Span<byte> buffer = reader.GetWriteBuffer();
            int take = Math.Min(buffer.Length, data.Length - fed);
            data.AsSpan(fed, take).CopyTo(buffer);
            reader.Advance(take);
            fed += take;
            if (fed == data.Length) reader.Complete();
        }
        return frames;
    }

    private static bool Df0(SbrElement element)
    {
        for (int c = 0; c < element.ChannelCount; c++)
        {
            if (element.Channels[c].DfEnv[0] != 0 || element.Channels[c].DfNoise[0] != 0) return false;
        }
        return true;
    }

    private static StreamReport Measure(string path)
    {
        List<(AdtsHeader Header, byte[] Payload)> frames = Split(path);
        AacDecoder decoder = new() { SbrHandling = SbrHandling.Decode };
        int headerFrames = 0, headerDf0 = 0, couplingSwitches = 0, countResets = 0;
        bool? coupling = null;
        (int, int, int) counts = default;
        foreach ((AdtsHeader header, byte[] payload) in frames)
        {
            long headers = decoder.Statistics.SbrHeaders, resets = decoder.Statistics.SbrResets;
            decoder.Decode(header, payload);
            SbrElement element = decoder.SbrState!.Element(0);
            if (!element.Accepted) continue;
            if (decoder.Statistics.SbrHeaders > headers)
            {
                headerFrames++;
                if (Df0(element)) headerDf0++;
            }
            (int, int, int) now = (element.Tables.NHigh, element.Tables.NLow, element.Tables.NQ);
            if (decoder.Statistics.SbrResets > resets && counts != default && now != counts) countResets++;
            counts = now;
            if (element.ChannelCount == 2)
            {
                if (coupling is { } before && before != element.Coupling) couplingSwitches++;
                coupling = element.Coupling;
            }
        }
        long noDelta = decoder.Statistics.SbrInvalidFrames(SbrInvalidReason.NoDeltaHistory);
        string invalid = string.Join(" ", Enum.GetValues<SbrInvalidReason>().Where(r => decoder.Statistics.SbrInvalidFrames(r) > 0)
            .Select(r => $"{r}={decoder.Statistics.SbrInvalidFrames(r)}"));

        // (b) and (e): a cut at every AU from the third on; HF "returns" at the first AU at or after the cut that renders HF.
        List<int> returns = [];
        int never = 0, lateBorder = 0;
        for (int cut = 2; cut < frames.Count - 1; cut++)
        {
            AacDecoder seeked = new() { SbrHandling = SbrHandling.Decode };
            for (int i = cut - 2; i < cut; i++) seeked.Decode(frames[i].Header, frames[i].Payload);
            int found = -1;
            for (int i = cut; i < frames.Count && found < 0; i++)
            {
                long hf = seeked.Statistics.SbrHfChannelFrames;
                seeked.Decode(frames[i].Header, frames[i].Payload);
                if (seeked.Statistics.SbrHfChannelFrames == hf) continue;
                found = i - cut;
                if (seeked.SbrState!.Element(0).Channels[0].Grid.Borders[0] > 0) lateBorder++;
            }
            if (found < 0) never++;
            else returns.Add(found);
        }
        return new StreamReport(Path.GetFileName(path), frames.Count, headerFrames, headerDf0, couplingSwitches, countResets, noDelta, invalid,
            frames.Count - 3, [.. returns], never, lateBorder);
    }

    [Test]
    public void Measure_Corpus()
    {
        string? corpus = Environment.GetEnvironmentVariable("AIBELL_G31_CORPUS");
        if (string.IsNullOrEmpty(corpus) || !Directory.Exists(corpus)) Assert.Ignore("AIBELL_G31_CORPUS is not set (run scripts/g31-corpus.sh).");
        string[] files = [.. Directory.EnumerateFiles(corpus, "*.aac").Order(StringComparer.Ordinal)];
        ConcurrentBag<StreamReport> reports = [];
        Parallel.ForEach(files, file => reports.Add(Measure(file)));
        List<StreamReport> all = [.. reports.OrderBy(r => r.Name, StringComparer.Ordinal)];

        foreach (StreamReport r in all)
        {
            TestContext.Out.WriteLine($"G31 {r.Name}: {r.Frames} AUs, header AUs {r.HeaderFrames} ({r.HeaderFramesDf0} df=0), " +
                $"HF return mean {(r.ReturnAus.Length > 0 ? r.ReturnAus.Average() : double.NaN):F2} max {(r.ReturnAus.Length > 0 ? r.ReturnAus.Max() : -1)} AUs " +
                $"over {r.Cuts} cuts, never {r.Never}, coupling switches {r.CouplingSwitches}, count-changing resets {r.CountResets}, " +
                $"NoDeltaHistory {r.NoDeltaHistory}, var_bord_0 > 0 at restore {r.LateBorder}, invalid frames [{r.Invalid}]");
        }
        int[] returns = [.. all.SelectMany(r => r.ReturnAus)];
        int headers = all.Sum(r => r.HeaderFrames), df0 = all.Sum(r => r.HeaderFramesDf0);
        TestContext.Out.WriteLine($"G31 TOTAL: {all.Count} streams, {all.Sum(r => r.Frames)} AUs; (a) {df0}/{headers} header AUs df=0 " +
            $"({(headers > 0 ? 100.0 * df0 / headers : 0):F1} %); (b) HF returns after {returns.Average():F2} AUs on average, max {returns.Max()}, " +
            $"over {returns.Length} cuts, never {all.Sum(r => r.Never)}; (c) coupling switches {all.Sum(r => r.CouplingSwitches)}; " +
            $"(d) count-changing resets {all.Sum(r => r.CountResets)}; (c+d) NoDeltaHistory frames {all.Sum(r => r.NoDeltaHistory)}; " +
            $"(e) restores with var_bord_0 > 0: {all.Sum(r => r.LateBorder)}");
        for (int n = 0; n <= returns.Max(); n++)
        {
            int count = returns.Count(v => v == n);
            if (count > 0) TestContext.Out.WriteLine($"G31 HISTOGRAM {n} AUs: {count}");
        }
    }
}
