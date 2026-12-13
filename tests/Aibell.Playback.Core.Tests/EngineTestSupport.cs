using Aibell.Application.Playback;
using Aibell.Domain.Media;
using Aibell.Playback.Core;
using NUnit.Framework;

namespace Aibell.Playback.Core.Tests;

internal static class EngineTestSupport
{
    public static string Fixture(string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", name);

    public static Track TrackFor(Uri location, double seconds = 1) =>
        new(Guid.NewGuid(), location, "Fixture", "Aibell", "Fixtures", TimeSpan.FromSeconds(seconds));

    public static Track TrackFor(string fixture, double seconds = 1) => TrackFor(new Uri(Fixture(fixture)), seconds);

    // Fast silent drain by default for functional tests; pass realTime: true when asserting wall-clock pacing or pausing mid-track.
    public static PcmPlaybackEngine NewEngine(HttpClient? http = null, bool realTime = false) =>
        new(render => new NullAudioOutput(render, realTime: realTime), http);

    /// <summary>
    /// The managed decoders the way the engine opens a stream: the sniffing decoders, then the AAC reader. Tests that decode a file directly use this.
    /// </summary>
    public static IPcmSource? Decode(Stream stream, uint sampleRate) =>
        (IPcmSource?)ManagedPcmSource.TryOpen(stream, sampleRate, null) ?? AacPcmSource.TryOpen(stream, sampleRate);

    public static async Task<PlaybackSnapshot> WaitForAsync(PcmPlaybackEngine engine, Func<PlaybackSnapshot, bool> condition, int seconds = 10)
    {
        TaskCompletionSource<PlaybackSnapshot> reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? sender, PlaybackSnapshot state)
        {
            if (condition(state)) reached.TrySetResult(state);
        }
        engine.StateChanged += Handler;
        try
        {
            if (condition(engine.Snapshot)) return engine.Snapshot;
            return await reached.Task.WaitAsync(TimeSpan.FromSeconds(seconds));
        }
        finally
        {
            engine.StateChanged -= Handler;
        }
    }
}
