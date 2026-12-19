using Aibell.Audio;
using Aibell.Domain.Playback;
using Aibell.Playback.Core;
using NUnit.Framework;
using static Aibell.Playback.Core.Tests.EngineTestSupport;

namespace Aibell.Playback.Core.Tests;

/// <summary>ReplayGain from the files' tags, applied by <see cref="ReplayGainSource"/> for the engine's mode.</summary>
[TestFixture]
public sealed class ReplayGainTests
{
    [Test]
    public void Factor_UsesTheChosenValue_AndTheOtherWhenItIsMissing()
    {
        ReplayGain both = new(-6, null, -3, null);
        ReplayGain trackOnly = new(-6, null, null, null);
        ReplayGain albumOnly = new(null, null, -3, null);
        Assert.Multiple(() =>
        {
            Assert.That(ReplayGainSetting.Factor(both, ReplayGainMode.Off), Is.EqualTo(1f));
            Assert.That(ReplayGainSetting.Factor(both, ReplayGainMode.Track), Is.EqualTo(Math.Pow(10, -6 / 20.0)).Within(1e-6));
            Assert.That(ReplayGainSetting.Factor(both, ReplayGainMode.Album), Is.EqualTo(Math.Pow(10, -3 / 20.0)).Within(1e-6));
            Assert.That(ReplayGainSetting.Factor(trackOnly, ReplayGainMode.Album), Is.EqualTo(Math.Pow(10, -6 / 20.0)).Within(1e-6));
            Assert.That(ReplayGainSetting.Factor(albumOnly, ReplayGainMode.Track), Is.EqualTo(Math.Pow(10, -3 / 20.0)).Within(1e-6));
            Assert.That(ReplayGainSetting.Factor(ReplayGain.None, ReplayGainMode.Track), Is.EqualTo(1f));
        });
    }

    [Test]
    public void Factor_NeverRaisesThePeakAboveFullScale()
    {
        // +10 dB would be ×3.16, but a peak of 0.5 only leaves room for ×2.
        Assert.That(ReplayGainSetting.Factor(new ReplayGain(10, 0.5, null, null), ReplayGainMode.Track), Is.EqualTo(2f).Within(1e-6));
    }

    [Test]
    public async Task Factory_LowersATaggedFileByItsTrackGain()
    {
        // tags.wma: REPLAYGAIN_TRACK_GAIN -6.50 dB, peak 0.5.
        float off = await PeakAsync(ReplayGainMode.Off);
        float track = await PeakAsync(ReplayGainMode.Track);
        Assert.That(off, Is.GreaterThan(0.01f));
        Assert.That(track / off, Is.EqualTo(Math.Pow(10, -6.5 / 20)).Within(1e-3));
    }

    [Test]
    public void ChangingTheMode_ReachesThePlayingSource_AfterOneRamp()
    {
        ReplayGainSetting setting = new() { Mode = ReplayGainMode.Track };
        using ReplayGainSource source = new(new ConstantSource(0.5f, new ReplayGain(-6, null, null, null)), setting);
        float[] buffer = new float[256 * 2];
        source.Read(buffer, 256);
        Assert.That(buffer[^1], Is.EqualTo(0.5f * Math.Pow(10, -6 / 20.0)).Within(1e-5));

        setting.Mode = ReplayGainMode.Off;
        source.Read(buffer, 256);
        Assert.That(buffer[0], Is.LessThan(0.5f), "the change ramps instead of jumping");
        Assert.That(buffer[^1], Is.EqualTo(0.5f).Within(1e-5));
        source.Read(buffer, 256);
        Assert.That(buffer.All(sample => Math.Abs(sample - 0.5f) < 1e-5), Is.True);
    }

    [Test]
    public void ASourceWithoutValues_PassesThroughUntouched()
    {
        ReplayGainSetting setting = new() { Mode = ReplayGainMode.Album };
        using ReplayGainSource source = new(new ConstantSource(0.25f, ReplayGain.None), setting);
        float[] buffer = new float[64 * 2];
        source.Read(buffer, 64);
        Assert.That(buffer.All(sample => sample == 0.25f), Is.True);
    }

    private static async Task<float> PeakAsync(ReplayGainMode mode)
    {
        using HttpClient client = new();
        ReplayGainSetting setting = new() { Mode = mode };
        using IPcmSource source = await new AudioSourceFactory(client, replayGain: setting)
            .OpenAsync(new Uri(Fixture("wma/tags.wma")), 44100, CancellationToken.None);
        float[] buffer = new float[4096 * 2];
        float peak = 0;
        int read;
        while ((read = source.Read(buffer, 4096)) > 0)
            for (int i = 0; i < read * 2; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
        return peak;
    }

    private sealed class ConstantSource(float value, ReplayGain gain) : IPcmSource
    {
        public ReplayGain ReplayGain => gain;

        public int Read(Span<float> destination, int frames)
        {
            destination[..(frames * 2)].Fill(value);
            return frames;
        }

        public bool Seek(long frame) => true;

        public void Dispose()
        {
        }
    }
}
