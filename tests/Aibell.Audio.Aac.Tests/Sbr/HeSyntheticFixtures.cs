using System.Text;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// HE-AAC test streams built from the LC fixtures with <see cref="SbrInjector"/>, kept in tests/fixtures/aac-he-synthetic with a
/// <c>&lt;name&gt;.fields.txt</c> sidecar each. Regenerate with AIBELL_WRITE_SYNTHETIC=1 (then tests/fixtures/generate-aac-he-synthetic.sh
/// remuxes the MP4 variants with ffmpeg); <see cref="Fixtures_MatchTheGenerator"/> keeps the committed bytes honest.
/// </summary>
[TestFixture]
public sealed class HeSyntheticFixtures
{
    internal static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-he-synthetic", name);

    private sealed record Spec(string Name, string Source, Func<int, SbrInjector.Element[]> Fills, string Description);

    private static readonly Spec[] Specs =
    [
        new("implicit_24k_mono", "rate_24000_mono", _ => [SbrInjector.Sbr()],
            "24 kHz mono LC core; every block: SCE, FIL(EXT_SBR_DATA, bs_header_flag 0, 1 byte), END. Intended: implicit SBR from block 0, 48000/2/2048."),
        new("implicit_late_24k_mono", "rate_24000_mono", i => i == 0 ? [] : [SbrInjector.Sbr()],
            "24 kHz mono LC core; block 0: SCE, END; blocks 1+: SCE, FIL(EXT_SBR_DATA, bs_header_flag 0, 1 byte), END. Intended: ADTS activates at block 1; raw/MP4 stays LC (Errata D4)."),
        new("implicit_22k_stereo", "ms_22k_stereo", _ => [SbrInjector.Sbr()],
            "22.05 kHz stereo LC core; every block: CPE, FIL(EXT_SBR_DATA, bs_header_flag 0, 1 byte), END. Intended: 44100/2/2048."),
    ];

    internal static string[] Names => [.. Specs.Select(s => s.Name)];

    private static (byte[] Adts, string Fields) Build(Spec spec)
    {
        byte[] source = File.ReadAllBytes(ConformanceTests.FixturePath(spec.Source + ".aac"));
        StringBuilder fields = new();
        fields.Append("# ").Append(spec.Description).Append('\n');
        fields.Append("# source tests/fixtures/aac/").Append(spec.Source).Append(".aac; per AU: elements (id@startBit-endBit), inserted fills\n");
        List<byte[]> frames = SbrInjector.Inject(source, (index, spans) =>
        {
            SbrInjector.Element[] fills = spec.Fills(index);
            fields.Append("AU ").Append(index).Append(':');
            foreach (ElementSpan span in spans) fields.Append(' ').Append(span.Id).Append('@').Append(span.StartBit).Append('-').Append(span.EndBit);
            fields.Append(" | before END: ").Append(fills.Length == 0 ? "none" : string.Join(", ", fills.Select(f => $"{f.BitCount} bits"))).Append('\n');
            return new Dictionary<int, SbrInjector.Element[]> { [spans.Count - 1] = fills };
        });
        return (SbrInjector.Join(frames), fields.ToString());
    }

    internal static byte[] Adts(string name) => File.ReadAllBytes(FixturePath(name + ".aac"));

    [Test]
    public void Fixtures_MatchTheGenerator([ValueSource(nameof(Names))] string name)
    {
        (byte[] adts, string fields) = Build(Specs.Single(s => s.Name == name));

        Assert.That(File.ReadAllBytes(FixturePath(name + ".aac")), Is.EqualTo(adts));
        Assert.That(File.ReadAllText(FixturePath(name + ".fields.txt")), Is.EqualTo(fields));
    }

    [Test]
    public void Writer_ExplicitGenerate()
    {
        if (Environment.GetEnvironmentVariable("AIBELL_WRITE_SYNTHETIC") != "1") Assert.Ignore("Set AIBELL_WRITE_SYNTHETIC=1 to rewrite tests/fixtures/aac-he-synthetic.");
        string target = Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "fixtures", "aac-he-synthetic");
        Directory.CreateDirectory(target);
        foreach (Spec spec in Specs)
        {
            (byte[] adts, string fields) = Build(spec);
            File.WriteAllBytes(Path.Combine(target, spec.Name + ".aac"), adts);
            File.WriteAllText(Path.Combine(target, spec.Name + ".fields.txt"), fields);
        }
    }
}
