using Aibell.Audio.Vorbis;
using static Aibell.Audio.Midi.Tests.SoundFontBuilder;

namespace Aibell.Audio.Midi.Tests;

[TestFixture]
public class SoundFont3Tests
{
    private const int Rate = 44100;

    private static string Fixture(string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", "sf3", name);

    private static byte[] Stream(string name) => File.ReadAllBytes(Fixture(name));

    /// <summary>What the managed Vorbis decoder makes of the stream, as the 16-bit points a SoundFont holds.</summary>
    private static short[] Decoded(string name, out int rate)
    {
        using VorbisDecoder decoder = VorbisDecoder.Open(File.OpenRead(Fixture(name)));
        rate = decoder.SampleRate;
        List<short> points = [];
        float[] block = new float[4096 * decoder.Channels];
        int got;
        while ((got = decoder.Read(block, 4096)) > 0)
        {
            for (int i = 0; i < got * decoder.Channels; i++) points.Add((short)Math.Clamp((int)MathF.Round(block[i] * 32768f), short.MinValue, short.MaxValue));
        }
        return [.. points];
    }

    private static SoundFont Load(byte[] data) => SoundFont.Open(new MemoryStream(data));

    /// <summary>A version 3 bank whose preset (program 0) plays <paramref name="sample"/> with looping on, through one instrument.</summary>
    private static SoundFontBuilder Bank(Func<SoundFontBuilder, int> sample, int program = 0)
    {
        var b = new SoundFontBuilder { Major = 3, Minor = 1 };
        Add(b, sample(b), program);
        return b;
    }

    private static void Add(SoundFontBuilder b, int sample, int program)
    {
        int inst = b.AddInstrument($"i{program}", new ZoneSpec([(54, 1), (38, -7973)], sample));
        b.AddPreset($"p{program}", program, 0, ZoneSpec.Of(inst));
    }

    private static SoundFont.SampleHeader SampleOf(SoundFont font, int program = 0) => font.FindPreset(0, program, false)!.Zones.Single().Sample;

    private static float[] Play(SoundFont font, int program = 0, double seconds = 1.5)
    {
        // 480 ticks a quarter note at the default 120 beats a minute: 960 ticks a second. Reverb off, so the output is the sample alone.
        byte[] song = new MidiBuilder().Track(t => t.Program(0, 0, program).Controller(0, 0, 91, 0).NoteOn(0, 0, 60, 110).NoteOff((long)(seconds * 960), 0, 60)).ToArray();
        using MidiDecoder decoder = MidiDecoder.Open(new MemoryStream(song), Rate, font);
        var all = new List<float>();
        var buffer = new float[1024 * 2];
        int got;
        while ((got = decoder.Read(buffer, 1024)) > 0) all.AddRange(buffer.AsSpan(0, got * 2).ToArray());
        return [.. all];
    }

    private static double Hertz(float[] pcm, double from, double to)
    {
        int a = (int)(from * Rate), b = (int)(to * Rate), crossings = 0;
        for (int i = a + 1; i < b; i++) if (pcm[(i - 1) * 2] < 0 && pcm[i * 2] >= 0) crossings++;
        return crossings / (to - from);
    }

    private static float Peak(float[] pcm, double from, double to)
    {
        float peak = 0;
        for (int i = (int)(from * Rate); i < (int)(to * Rate) && i * 2 < pcm.Length; i++) peak = Math.Max(peak, Math.Abs(pcm[i * 2]));
        return peak;
    }

    [Test]
    public void CompressedSample_IsDecodedIntoThePool_WithItsLoopPointsMadeAbsolute()
    {
        short[] expected = Decoded("sine441_mono.ogg", out _);
        SoundFont font = Load(Bank(b => b.AddCompressed(Stream("sine441_mono.ogg"), 100, 2000)).ToArray());
        SoundFont.SampleHeader sample = SampleOf(font);
        Assert.Multiple(() =>
        {
            Assert.That(sample.End - sample.Start, Is.EqualTo(expected.Length));
            Assert.That(sample.StartLoop, Is.EqualTo(sample.Start + 100));
            Assert.That(sample.EndLoop, Is.EqualTo(sample.Start + 2000));
            Assert.That(sample.SampleRate, Is.EqualTo(44100));
        });
        for (int i = 0; i < expected.Length; i++)
        {
            if (font.At(sample.Start + i) != expected[i] / 32768f) Assert.Fail($"Point {i}: {font.At(sample.Start + i)} instead of {expected[i] / 32768f}");
        }
        // The guard points after the sample are silent.
        Assert.That(Enumerable.Range(sample.End, 46).Select(font.At), Is.All.Zero);
    }

    [Test]
    public void CompressedSample_PlaysAtItsPitch_AndItsLoopSustainsTheNote()
    {
        // 441 Hz recorded at key 60 and played at key 60; the stream lasts 0.5 s, so sound at 1.2 s comes from the loop (whole cycles, 100 points each).
        SoundFont font = Load(Bank(b => b.AddCompressed(Stream("sine441_mono.ogg"), 1000, 20000)).ToArray());
        float[] pcm = Play(font);
        Assert.Multiple(() =>
        {
            Assert.That(Hertz(pcm, 0.2, 0.4), Is.EqualTo(441).Within(6));
            Assert.That(Peak(pcm, 1.1, 1.3), Is.GreaterThan(0.05f));
            Assert.That(Hertz(pcm, 1.0, 1.4), Is.EqualTo(441).Within(6));
        });
    }

    [Test]
    public void MissingSampleRate_IsTakenFromTheStream()
    {
        SoundFont font = Load(Bank(b => b.AddCompressed(Stream("sine882_mono_22k.ogg"), 25, 2500, rate: 0)).ToArray());
        Assert.That(SampleOf(font).SampleRate, Is.EqualTo(22050));
        Assert.That(Hertz(Play(font, seconds: 0.6), 0.1, 0.4), Is.EqualTo(882).Within(8));
    }

    [Test]
    public void SixteenBitAndCompressedSamples_ShareTheBank()
    {
        var b = new SoundFontBuilder { Major = 3, Minor = 1 };
        int pcm = b.AddSine(100);
        int ogg = b.AddCompressed(Stream("sine882_mono_22k.ogg"), 25, 2500, rate: 22050);
        Add(b, pcm, 0);
        Add(b, ogg, 1);
        SoundFont font = Load(b.ToArray());
        SoundFont.SampleHeader first = SampleOf(font, 0), second = SampleOf(font, 1);
        Assert.Multiple(() =>
        {
            // The 16-bit sample keeps its place at the start of the pool; the decoded one follows it and its guard points.
            Assert.That(first.Start, Is.Zero);
            Assert.That(first.End, Is.EqualTo(6000));
            Assert.That(second.Start, Is.EqualTo(6000 + 46));
            Assert.That(font.At(25), Is.EqualTo((short)(Math.Sin(2 * Math.PI * 25 / 100) * 32767 * .8) / 32768f));
            Assert.That(Hertz(Play(font, 0, 0.6), 0.1, 0.4), Is.EqualTo(441).Within(6));
            Assert.That(Hertz(Play(font, 1, 0.6), 0.1, 0.4), Is.EqualTo(882).Within(8));
        });
    }

    [Test]
    public void TwentyFourBitPoints_KeepTheirLowBytes_AndDecodedSamplesHaveNone()
    {
        var b = new SoundFontBuilder { Major = 3, Minor = 1, With24Bit = true };
        int pcm = b.AddSine(100);
        int ogg = b.AddCompressed(Stream("sine441_mono.ogg"), 100, 2000);
        Add(b, pcm, 0);
        Add(b, ogg, 1);
        SoundFont font = Load(b.ToArray());
        short[] expected = Decoded("sine441_mono.ogg", out _);
        SoundFont.SampleHeader decoded = SampleOf(font, 1);
        short point = (short)(Math.Sin(2 * Math.PI * 25 / 100) * 32767 * .8);
        Assert.Multiple(() =>
        {
            // The builder gives every 16-bit point a low byte of 0x40.
            Assert.That(font.At(25), Is.EqualTo((point * 256 + 0x40) / 8388608f));
            Assert.That(font.At(decoded.Start + 500), Is.EqualTo(expected[500] * 256 / 8388608f));
        });
    }

    [Test]
    public void EndOnePastTheLastByte_IsReadLikeTheLastByte()
    {
        SoundFont exact = Load(Bank(b => b.AddCompressed(Stream("sine441_mono.ogg"), 100, 2000)).ToArray());
        SoundFont past = Load(Bank(b => b.AddCompressed(Stream("sine441_mono.ogg"), 100, 2000, endPastLastByte: true)).ToArray());
        SoundFont.SampleHeader a = SampleOf(exact), b = SampleOf(past);
        Assert.That(b.End - b.Start, Is.EqualTo(a.End - a.Start));
        Assert.That(Enumerable.Range(b.Start, b.End - b.Start).Select(past.At), Is.EqualTo(Enumerable.Range(a.Start, a.End - a.Start).Select(exact.At)));
    }

    [Test]
    public void LinkedSamplesSharingAStream_AreDecodedOnce()
    {
        var b = new SoundFontBuilder { Major = 3, Minor = 1 };
        int left = b.AddCompressed(Stream("sine441_mono.ogg"), 100, 2000, type: 4 | 0x10);
        int right = b.AddCompressed([], 200, 3000, type: 2 | 0x10, shareStreamOf: left);
        Add(b, left, 0);
        Add(b, right, 1);
        SoundFont font = Load(b.ToArray());
        SoundFont.SampleHeader l = SampleOf(font, 0), r = SampleOf(font, 1);
        Assert.Multiple(() =>
        {
            Assert.That(r.Start, Is.EqualTo(l.Start));
            Assert.That(r.StartLoop, Is.EqualTo(r.Start + 200));
            Assert.That(font.SampleCount, Is.EqualTo(l.End - l.Start + 46));
        });
    }

    [Test]
    public void UnusableCompressedSamples_AreSkipped_WithTheirZones()
    {
        // A stereo stream, bytes that are no Ogg Vorbis at all, and a stream cut in half: the bank loads, those presets have nothing to play.
        byte[] ogg = Stream("sine441_mono.ogg");
        var b = new SoundFontBuilder { Major = 3, Minor = 1 };
        Add(b, b.AddCompressed(Stream("sine441_stereo.ogg"), 0, 100), 0);
        Add(b, b.AddCompressed([.. Enumerable.Repeat((byte)0x5A, 500)], 0, 100), 1);
        Add(b, b.AddCompressed(ogg[..60], 0, 100), 2);
        Add(b, b.AddCompressed(ogg, 100, 2000), 3);
        SoundFont font = Load(b.ToArray());
        Assert.Multiple(() =>
        {
            Assert.That(font.PresetCount, Is.EqualTo(4));
            Assert.That(font.FindPreset(0, 0, false)!.Zones, Is.Empty);
            Assert.That(font.FindPreset(0, 1, false)!.Zones, Is.Empty);
            Assert.That(font.FindPreset(0, 2, false)!.Zones, Is.Empty);
            Assert.That(font.FindPreset(0, 3, false)!.Zones, Has.Length.EqualTo(1));
        });
    }

    [Test]
    public void LoopPointsPastTheDecodedSample_AreHeldToItsEnd()
    {
        SoundFont font = Load(Bank(b => b.AddCompressed(Stream("sine441_mono.ogg"), 100, 10_000_000)).ToArray());
        SoundFont.SampleHeader sample = SampleOf(font);
        Assert.That(sample.EndLoop, Is.EqualTo(sample.End));
    }

    [Test]
    public void OtherVersions_AreStillRefused()
    {
        byte[] bank = new SoundFontBuilder { Major = 4, Minor = 0 }.ToArray();
        Assert.Throws<NotSupportedException>(() => Load(bank));
    }
}
