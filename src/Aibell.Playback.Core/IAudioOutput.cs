namespace Aibell.Playback.Core;

/// <summary>Fills an output buffer with interleaved stereo float. Runs on the device's audio thread: it must not block or allocate.</summary>
internal delegate void AudioRenderCallback(Span<float> buffer);

/// <summary>A sound device that pulls interleaved stereo float from an <see cref="AudioRenderCallback"/> while it runs.</summary>
internal interface IAudioOutput : IDisposable
{
    /// <summary>The rate the device plays at; the decoders are resampled to it.</summary>
    uint SampleRate { get; }

    /// <summary>Starts pulling audio. Starting a running output does nothing.</summary>
    void Start();

    /// <summary>Stops pulling audio; when it returns the callback is no longer running. Stopping a stopped output does nothing.</summary>
    void Stop();
}
