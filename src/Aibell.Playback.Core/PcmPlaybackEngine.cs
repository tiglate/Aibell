using Aibell.Application.Discs;
using Aibell.Application.Playback;
using Aibell.Domain.Media;
using Aibell.Domain.Playback;
namespace Aibell.Playback.Core;

/// <summary>
/// The built-in player for outputs that pull audio from a callback (including the silent output for tests and machines
/// without sound): the managed decoders, the equalizer, balance, spectrum and the pitch-preserving playback speed, done on the decoded audio.
/// </summary>
public sealed class PcmPlaybackEngine : IPlaybackEngine, IPlaybackRateControl, IEqualizerControl, IBalanceControl, IReplayGainControl, ISpectrumSource, IDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);
    // Connecting and recognizing the format; a station that answers but sends no audio fails after this instead of waiting forever.
    internal static TimeSpan OpenTimeout { get; set; } = TimeSpan.FromSeconds(30);
    private readonly object gate = new();
    private readonly object stateLock = new();
    private readonly AudioSourceFactory sources;
    private readonly ReplayGainSetting replayGain = new();
    private readonly Func<AudioRenderCallback, IAudioOutput> openOutput;
    private readonly Timer positionTimer;
    private PlaybackSnapshot snapshot = new(PlaybackStatus.Stopped, null, TimeSpan.Zero, 0.8, false);
    private double playbackRate = 1.0;
    private EqualizerSettings equalizer = EqualizerSettings.Flat;
    private volatile EqualizerProcessor? equalizerProcessor;
    private readonly BalanceProcessor balanceProcessor = new();
    private readonly SpectrumAnalyzer spectrum = new();
    private IAudioOutput? output;
    private DecodePipeline? pipeline;
    private volatile DecodePipeline? rendering;
    private TimeSpan pendingStart;
    // Cancels the start in progress (connecting, probing the format, filling the first buffer) when Stop, Load or Dispose replaces it.
    private CancellationTokenSource? starting;
    private long generation;
    private int endHandled;
    private float targetGain = 0.8f;
    private float currentGain = 0.8f;
    private bool disposed;

    /// <param name="openOutput">Opens the device; called on the first play, with the callback that fills its buffers.</param>
    /// <param name="http">Client for network streams.</param>
    /// <param name="soundFontPath">A SoundFont 2 file the user chose for MIDI playback, or null for the built-in instruments.</param>
    /// <param name="drives">Where audio CD tables of contents come from; without it the built-in player does not play discs.</param>
    /// <param name="passwordPrompt">Asks for the password of a protected file; without it such files are refused.</param>
    /// <param name="keyPrompt">Asks for the key of an encrypted file; without it such files are refused.</param>
    internal PcmPlaybackEngine(Func<AudioRenderCallback, IAudioOutput> openOutput, HttpClient? http = null, string? soundFontPath = null, IOpticalDriveService? drives = null,
        AudioPasswordPrompt? passwordPrompt = null, AudioKeyPrompt? keyPrompt = null)
    {
        ArgumentNullException.ThrowIfNull(openOutput);
        this.openOutput = openOutput;
        sources = new AudioSourceFactory(http, soundFontPath: soundFontPath, drives: drives, passwordPrompt: passwordPrompt, replayGain: replayGain, keyPrompt: keyPrompt);
        positionTimer = new Timer(_ => Guarded(PublishPosition, "updating the playback position"), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// A player whose output is silent but paced like a real 48 kHz device, so playback takes real time without sound hardware
    /// (tests, and <c>AIBELL_AUDIO_NULL=1</c>).
    /// </summary>
    public static PcmPlaybackEngine CreateSilent(HttpClient? http = null, string? soundFontPath = null, IOpticalDriveService? drives = null,
        AudioPasswordPrompt? passwordPrompt = null, AudioKeyPrompt? keyPrompt = null) =>
        new(render => new NullAudioOutput(render), http, soundFontPath, drives, passwordPrompt, keyPrompt);

    public PlaybackSnapshot Snapshot
    {
        get
        {
            lock (stateLock) return snapshot;
        }
    }

    public event EventHandler<PlaybackSnapshot>? StateChanged;

    public Task LoadAsync(Track track, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ReleasePipeline();
            pendingStart = TimeSpan.Zero;
            Publish(current => current with { Status = PlaybackStatus.Stopped, Track = track, Position = TimeSpan.Zero, Error = null, ErrorDetails = null });
        }
        return Task.CompletedTask;
    }

    public async Task PlayAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Track track;
        TimeSpan start;
        long mine;
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = stop.Token;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            track = Snapshot.Track ?? throw new InvalidOperationException("Load a track before starting playback.");
            if (pipeline is not null)
            {
                StartOutput();
                positionTimer.Change(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
                Publish(current => current with { Status = PlaybackStatus.Playing, Error = null, ErrorDetails = null });
                return;
            }
            // A second Play while one is still starting replaces it.
            starting?.Cancel();
            starting = stop;
            mine = ++generation;
            start = pendingStart;
            pendingStart = TimeSpan.Zero;
        }

        DecodePipeline? opened = null;
        try
        {
            uint deviceRate;
            double speed;
            lock (gate)
            {
                deviceRate = EnsureOutput().SampleRate;
                speed = playbackRate;
            }
            IPcmSource source;
            using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(OpenTimeout);
                source = await sources.OpenAsync(track.Location, deviceRate, deadline.Token).ConfigureAwait(false);
            }
            opened = new DecodePipeline(source, deviceRate, DecodePipeline.FrameAt(start, deviceRate), speed);
            await Task.Run(() => opened.WaitUntilReady(StartTimeout, token), token).ConfigureAwait(false);
        }
        catch (Exception exception) when (token.IsCancellationRequested)
        {
            // A read aborted by the cancellation fails with whatever the stream throws; it is still a cancellation.
            opened?.Dispose();
            EndStart(stop);
            throw exception as OperationCanceledException ?? new OperationCanceledException("Playback was stopped before it started.", exception, token);
        }
        catch (Exception failure)
        {
            opened?.Dispose();
            EndStart(stop);
            // Not stopped by anyone, so a cancellation here is the open deadline passing.
            Exception exception = failure is OperationCanceledException
                ? new TimeoutException($"No playable audio arrived within {OpenTimeout.TotalSeconds:0} seconds.", failure) : failure;
            string message = exception is NotSupportedException or InvalidOperationException or TimeoutException ? exception.Message
                : $"The built-in player could not play this track: {exception.Message}";
            lock (gate)
            {
                if (mine == generation) Publish(current => current with { Status = PlaybackStatus.Faulted, Error = message, ErrorDetails = exception.ToString() });
            }
            throw new InvalidOperationException(message, exception);
        }

        lock (gate)
        {
            if (ReferenceEquals(starting, stop)) starting = null;
            if (disposed || mine != generation)
            {
                opened.Dispose();
                return;
            }
            pipeline = opened;
            endHandled = 0;
            rendering = opened;
            StartOutput();
            Publish(current => current with { Status = PlaybackStatus.Playing, Position = start, Error = null, ErrorDetails = null });
            positionTimer.Change(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
        }
    }

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (pipeline is null || Snapshot.Status != PlaybackStatus.Playing) return Task.CompletedTask;
            output?.Stop();
            positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
            TimeSpan position = pipeline.Position;
            Publish(current => PlaybackSnapshotRules.WithEnginePosition(current with { Status = PlaybackStatus.Paused }, position));
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ReleasePipeline();
            pendingStart = TimeSpan.Zero;
            Publish(current => current with { Status = PlaybackStatus.Stopped, Position = TimeSpan.Zero, Error = null, ErrorDetails = null });
        }
        return Task.CompletedTask;
    }

    public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Snapshot.Track is not { } track) return Task.CompletedTask;
            TimeSpan clamped = position < TimeSpan.Zero ? TimeSpan.Zero
                : track.Duration > TimeSpan.Zero && position > track.Duration ? track.Duration : position;
            if (pipeline is { } active)
            {
                endHandled = 0;
                active.Seek(clamped);
            }
            else
            {
                pendingStart = clamped;
            }
            Publish(current => current with { Position = clamped });
        }
        return Task.CompletedTask;
    }

    public Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(volume)) throw new ArgumentOutOfRangeException(nameof(volume), "Volume must be finite.");
        double clamped = Math.Clamp(volume, 0, 1);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Publish(current => current with { Volume = clamped });
            targetGain = Snapshot.IsMuted ? 0f : (float)clamped;
        }
        return Task.CompletedTask;
    }

    public Task SetMutedAsync(bool isMuted, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Publish(current => current with { IsMuted = isMuted });
            targetGain = isMuted ? 0f : (float)Snapshot.Volume;
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            positionTimer.Dispose();
            ReleasePipeline();
            output?.Dispose();
            output = null;
        }
    }

    public double Rate
    {
        get
        {
            lock (gate) return playbackRate;
        }
    }

    public Task SetRateAsync(double rate, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(rate) || rate is < 0.5 or > 4)
            throw new ArgumentOutOfRangeException(nameof(rate), "Playback speed must be between 0.5x and 4x.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (playbackRate == rate) return Task.CompletedTask;
            playbackRate = rate;
            pipeline?.SetRate(rate);
        }
        return Task.CompletedTask;
    }

    public EqualizerSettings Equalizer
    {
        get
        {
            lock (gate) return equalizer;
        }
    }

    public bool IsSpectrumAvailable => true;

    public void SetSpectrumEnabled(bool enabled) => spectrum.Enabled = enabled;

    public bool TryReadSpectrum(Span<float> bands) => spectrum.Read(bands);

    public double Balance => balanceProcessor.Balance;

    public ReplayGainMode ReplayGain => replayGain.Mode;

    public Task SetReplayGainAsync(ReplayGainMode mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        replayGain.Mode = mode;
        return Task.CompletedTask;
    }

    public Task SetBalanceAsync(double balance, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        balanceProcessor.Set(balance);
        return Task.CompletedTask;
    }

    public Task SetEqualizerAsync(EqualizerSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            equalizer = settings.Normalized();
            // Before the first play there is no device, so the values wait here and are applied when it opens.
            equalizerProcessor?.Set(equalizer);
        }
        return Task.CompletedTask;
    }

    private IAudioOutput EnsureOutput()
    {
        if (output is not null) return output;
        IAudioOutput opened = openOutput(Render);
        EqualizerProcessor processor = new(opened.SampleRate);
        processor.Set(equalizer);
        spectrum.SampleRate = opened.SampleRate;
        equalizerProcessor = processor;
        return output = opened;
    }

    // A stopped output plays nothing, so there is no earlier level to ramp from: start at the current volume, not at a stale one.
    private void StartOutput()
    {
        IAudioOutput started = EnsureOutput();
        currentGain = targetGain;
        started.Start();
    }

    // The start is over: it no longer needs cancelling (its source is disposed with the method's using).
    private void EndStart(CancellationTokenSource stop)
    {
        lock (gate)
        {
            if (ReferenceEquals(starting, stop)) starting = null;
        }
    }

    private void ReleasePipeline()
    {
        starting?.Cancel();
        starting = null;
        generation++;
        positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        output?.Stop();
        rendering = null;
        pipeline?.Dispose();
        pipeline = null;
    }

    // Runs on the audio thread: copy decoded frames, apply the volume with a short ramp (no clicks), and report the end.
    private void Render(Span<float> buffer)
    {
        DecodePipeline? active = rendering;
        if (active is null)
        {
            buffer.Clear();
            return;
        }
        active.Render(buffer);
        equalizerProcessor?.Process(buffer);
        spectrum.Write(buffer);
        balanceProcessor.Process(buffer);
        float from = currentGain, to = targetGain;
        if (from == 1f && to == 1f)
        {
        }
        else if (from == to)
        {
            for (int i = 0; i < buffer.Length; i++) buffer[i] *= to;
        }
        else
        {
            int frames = buffer.Length / AudioChannels.Channels;
            for (int frame = 0; frame < frames; frame++)
            {
                float gain = from + (to - from) * (frame + 1) / frames;
                buffer[frame * 2] *= gain;
                buffer[(frame * 2) + 1] *= gain;
            }
            currentGain = to;
        }
        if (active.Finished && Interlocked.Exchange(ref endHandled, 1) == 0) _ = Task.Run(() => Guarded(() => HandleEnd(active), "finishing the track"));
    }

    // Background work must never let an exception escape: on a thread-pool or timer thread that would end the process, with nothing
    // shown to the user. The failure is published as a Faulted snapshot instead, carrying the full exception for the log.
    private void Guarded(Action work, string what)
    {
        try
        {
            work();
        }
        catch (Exception exception)
        {
            try
            {
                lock (gate) { if (!disposed) ReleasePipeline(); }
                Publish(current => current with { Status = PlaybackStatus.Faulted, Error = $"The built-in player failed while {what}: {exception.Message}", ErrorDetails = exception.ToString() });
            }
            catch (Exception)
            {
                // Nothing more can be done from here; the original failure was the one that mattered.
            }
        }
    }

    private void HandleEnd(DecodePipeline finished)
    {
        lock (gate)
        {
            if (disposed || !ReferenceEquals(pipeline, finished)) return;
            Exception? failure = finished.Failure;
            ReleasePipeline();
            if (failure is not null)
            {
                string message = $"The built-in player could not continue this track: {failure.Message}";
                Publish(current => current with { Status = PlaybackStatus.Faulted, Error = message, ErrorDetails = failure.ToString() });
            }
            else
            {
                Publish(current => current with { Status = PlaybackStatus.Ended, Position = current.Track?.Duration ?? TimeSpan.Zero });
            }
        }
    }

    private void PublishPosition()
    {
        TimeSpan position;
        lock (gate)
        {
            if (pipeline is not { } active || Snapshot.Status != PlaybackStatus.Playing) return;
            position = active.Position;
        }
        Publish(current => PlaybackSnapshotRules.WithEnginePosition(current, position));
    }

    private void Publish(Func<PlaybackSnapshot, PlaybackSnapshot> update)
    {
        PlaybackSnapshot next;
        lock (stateLock)
        {
            PlaybackSnapshot updated = update(snapshot);
            if (updated == snapshot) return;
            snapshot = next = updated;
        }
        StateChanged?.Invoke(this, next);
    }
}
