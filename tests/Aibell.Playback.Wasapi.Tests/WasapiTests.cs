using Aibell.Application.Playback;
using Aibell.Domain.Media;
using NUnit.Framework;
using WasapiRuntime = ManagedWasapi.WasapiRuntime;

namespace Aibell.Playback.Wasapi.Tests;

[TestFixture]
[NonParallelizable]
public sealed class WasapiTests
{
    [Test]
    public async Task Engine_PreservesTrackAndControlsThroughThePlaybackContracts()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("WASAPI exists only on Windows.");
        using WasapiPlaybackEngine engine = new();
        Track track = new(Guid.NewGuid(), new Uri("file:///tone.wav"), "Tone", "Aibell", "Tests", TimeSpan.FromSeconds(4));
        await engine.LoadAsync(track);
        await engine.SeekAsync(TimeSpan.FromSeconds(1));
        await engine.SetVolumeAsync(0.25);
        await engine.SetMutedAsync(true);
        await engine.SetRateAsync(1.25);
        await engine.SetBalanceAsync(-0.25);
        await engine.SetEqualizerAsync(new() { IsEnabled = true, Preamp = 2 });
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await engine.SetMutedAsync(false, cancelled.Token));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(engine.Snapshot.Track, Is.SameAs(track));
            Assert.That(engine.Snapshot.Position, Is.EqualTo(TimeSpan.FromSeconds(1)));
            Assert.That(engine.Snapshot.Volume, Is.EqualTo(0.25));
            Assert.That(engine.Snapshot.IsMuted, Is.True);
            Assert.That(engine.Rate, Is.EqualTo(1.25));
            Assert.That(engine.Balance, Is.EqualTo(-0.25));
            Assert.That(engine.Equalizer.IsEnabled, Is.True);
            Assert.That(engine.Equalizer.Preamp, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Engine_ReportsDecoderOpenFailureWithTheOriginalTrack()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("WASAPI exists only on Windows.");
        using WasapiPlaybackEngine engine = new();
        string path = Path.Combine(Path.GetTempPath(), $"aibell-missing-{Guid.NewGuid():N}.wav");
        Track track = new(Guid.NewGuid(), new Uri(path), "Missing", "Aibell", "Tests", TimeSpan.Zero);
        TaskCompletionSource<PlaybackSnapshot> faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += (_, state) =>
        {
            if (state.Status == PlaybackStatus.Faulted) faulted.TrySetResult(state);
        };

        await engine.LoadAsync(track);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await engine.PlayAsync());
        PlaybackSnapshot failure = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure.Track, Is.SameAs(track));
            Assert.That(failure.Error, Is.Not.Null.And.Not.Empty);
            Assert.That(failure.ErrorDetails, Does.Contain(nameof(FileNotFoundException)));
        }
    }

    [Test]
    [Category("Hardware")]
    public async Task Engine_PlaysAFixtureToTheEnd()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("WASAPI exists only on Windows.");
        if (!WasapiRuntime.IsAvailable(out string? problem)) Assert.Ignore("No sound device here: " + problem);
        string path = Path.Combine(Path.GetTempPath(), $"aibell-wasapi-{Guid.NewGuid():N}.wav");
        WriteTone(path);
        try
        {
            using WasapiPlaybackEngine engine = new();
            await engine.SetVolumeAsync(0);
            TaskCompletionSource<PlaybackSnapshot> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.StateChanged += (_, state) =>
            {
                if (state.Status is PlaybackStatus.Ended or PlaybackStatus.Faulted) ended.TrySetResult(state);
            };
            Track track = new(Guid.NewGuid(), new Uri(path), "Tone", "Aibell", "Tests", TimeSpan.FromSeconds(2));
            await engine.LoadAsync(track);
            await engine.PlayAsync();
            Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Playing), engine.Snapshot.Error);
            await engine.PauseAsync();
            Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Paused), engine.Snapshot.Error);
            await engine.SeekAsync(TimeSpan.FromSeconds(1));
            await engine.PlayAsync();

            PlaybackSnapshot final = await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(final.Status, Is.EqualTo(PlaybackStatus.Ended), final.Error);
            Assert.That(final.Track, Is.SameAs(track));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Two seconds of a 440 Hz tone, 16-bit stereo at 44.1 kHz.
    private static void WriteTone(string path)
    {
        const int rate = 44100, frames = rate * 2;
        using BinaryWriter writer = new(File.Create(path));
        writer.Write("RIFF"u8); writer.Write(36 + frames * 4); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)2); writer.Write(rate); writer.Write(rate * 4);
        writer.Write((short)4); writer.Write((short)16); writer.Write("data"u8); writer.Write(frames * 4);
        for (int i = 0; i < frames; i++)
        {
            short sample = (short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 8000);
            writer.Write(sample); writer.Write(sample);
        }
    }
}
