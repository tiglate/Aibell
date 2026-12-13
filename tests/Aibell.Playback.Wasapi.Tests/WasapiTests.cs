using Aibell.Playback.Core;
using NUnit.Framework;

namespace Aibell.Playback.Wasapi.Tests;

[TestFixture]
[NonParallelizable]
public sealed class WasapiTests
{
    [Test]
    public void OffWindows_EverythingRefusesWithAReason()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("This checks the other systems.");

        Assert.That(WasapiRuntime.IsAvailable(out string? problem), Is.False);
        Assert.That(problem, Does.Contain("Windows"));
        Assert.That(() => WasapiPlaybackEngine.Create(), Throws.TypeOf<PlatformNotSupportedException>());
        Assert.That(() => new WasapiOutput(_ => { }), Throws.TypeOf<PlatformNotSupportedException>());
    }

    [Test]
    [Category("Hardware")]
    public void Output_PullsStereoFloatWhileRunning_AndNotAfterStop()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("WASAPI exists only on Windows.");
        if (!WasapiRuntime.IsAvailable(out string? problem)) Assert.Ignore("No sound device here: " + problem);
        int calls = 0, odd = 0;
        using ManualResetEventSlim pulled = new(false);
        using WasapiOutput output = new(buffer =>
        {
            if (buffer.Length % AudioChannels.Channels != 0) Interlocked.Increment(ref odd);
            buffer.Clear();
            if (Interlocked.Increment(ref calls) >= 5) pulled.Set();
        });
        Assert.That(output.SampleRate, Is.InRange(8000u, 384000u));

        output.Start();
        Assert.That(pulled.Wait(TimeSpan.FromSeconds(5)), Is.True, "the device asks for audio while it runs");
        output.Stop();
        int stopped = Volatile.Read(ref calls);
        Thread.Sleep(200);

        Assert.That(Volatile.Read(ref calls), Is.EqualTo(stopped), "after Stop returns the callback no longer runs");
        Assert.That(odd, Is.Zero, "every buffer holds whole stereo frames");
        output.Start();
        output.Stop();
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
            using PcmPlaybackEngine engine = WasapiPlaybackEngine.Create();
            await engine.SetVolumeAsync(0);
            TaskCompletionSource<Aibell.Application.Playback.PlaybackSnapshot> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.StateChanged += (_, state) =>
            {
                if (state.Status is Aibell.Application.Playback.PlaybackStatus.Ended or Aibell.Application.Playback.PlaybackStatus.Faulted) ended.TrySetResult(state);
            };
            await engine.LoadAsync(new Aibell.Domain.Media.Track(Guid.NewGuid(), new Uri(path), "Tone", "Aibell", "Tests", TimeSpan.FromSeconds(0.5)));
            await engine.PlayAsync();

            Aibell.Application.Playback.PlaybackSnapshot final = await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(final.Status, Is.EqualTo(Aibell.Application.Playback.PlaybackStatus.Ended), final.Error);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Half a second of a 440 Hz tone, 16-bit stereo at 44.1 kHz.
    private static void WriteTone(string path)
    {
        const int rate = 44100, frames = rate / 2;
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
