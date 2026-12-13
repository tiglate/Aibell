using System.Diagnostics;

namespace Aibell.Playback.Core;

/// <summary>
/// A silent output that pulls audio at the pace of a real device and throws it away, for tests and machines without sound.
/// A background thread asks for 10 ms of audio at a time and sleeps until that audio would have played.
/// </summary>
internal sealed class NullAudioOutput : IAudioOutput
{
    private const int PeriodFrames = 480;
    private const int FastPeriodFrames = 4096;
    private readonly AudioRenderCallback render;
    private readonly bool realTime;
    private readonly object gate = new();
    private Thread? thread;
    private bool running;
    private bool disposed;

    public NullAudioOutput(AudioRenderCallback render, uint sampleRate = 48000, bool realTime = true)
    {
        ArgumentNullException.ThrowIfNull(render);
        this.render = render;
        this.realTime = realTime;
        SampleRate = sampleRate;
    }

    public uint SampleRate { get; }

    public void Start()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (running) return;
            running = true;
            thread = new Thread(Run) { IsBackground = true, Name = "Aibell silent output" };
            thread.Start();
        }
    }

    public void Stop()
    {
        Thread? stopping;
        lock (gate)
        {
            if (!running) return;
            running = false;
            stopping = thread;
            thread = null;
            Monitor.PulseAll(gate);
        }
        if (stopping is not null && stopping != Thread.CurrentThread) stopping.Join();
    }

    public void Dispose()
    {
        Stop();
        lock (gate) disposed = true;
    }

    private void Run()
    {
        int periodFrames = realTime ? PeriodFrames : FastPeriodFrames;
        float[] buffer = new float[periodFrames * AudioChannels.Channels];
        Stopwatch clock = Stopwatch.StartNew();
        long framesPlayed = 0;
        while (true)
        {
            lock (gate)
            {
                if (!running) return;
            }
            try
            {
                render(buffer);
            }
            catch (Exception)
            {
                // A real device would play silence for a failed period; so does this one.
            }
            framesPlayed += periodFrames;
            TimeSpan due = realTime
                ? TimeSpan.FromSeconds((double)framesPlayed / SampleRate) - clock.Elapsed
                : TimeSpan.FromMilliseconds(1);
            lock (gate)
            {
                if (!running) return;
                if (due > TimeSpan.Zero) Monitor.Wait(gate, due);
            }
        }
    }
}
