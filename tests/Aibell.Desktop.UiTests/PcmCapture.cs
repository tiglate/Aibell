using Aibell.Playback.Core;

namespace Aibell.Desktop.UiTests;

/// <summary>
/// Builds a player whose sound goes to a silent output paced like a real 48 kHz device, and remembers the first sample it is handed, as
/// 16-bit PCM. The probe files write their own position into every sample, so that sample says where playback really started.
/// </summary>
internal sealed class PcmCapture
{
    private TaskCompletionSource<short> firstSample = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<short> FirstSample => Volatile.Read(ref firstSample);

    /// <summary>Waits for the next playback's first sample.</summary>
    public void Reset() => Volatile.Write(ref firstSample, new(TaskCreationOptions.RunContinuationsAsynchronously));

    public PcmPlaybackEngine NewEngine() => new(render => new NullAudioOutput(buffer =>
    {
        render(buffer);
        // The probes never hold silence, so a silent buffer is the player waiting, not audio.
        short sample = (short)Math.Round(buffer[0] * 32768f);
        if (sample != 0) FirstSample.TrySetResult(sample);
    }));
}
