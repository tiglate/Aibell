using System.Runtime.CompilerServices;
using Aibell.Application.Discs;
using Aibell.Application.Playback;
using Aibell.Domain.Media;
using Aibell.Domain.Playback;
using Aibell.Playback.Core;
using Managed = ManagedWasapi;

namespace Aibell.Playback.Wasapi;

/// <summary>Connects Aibell's decoded audio and playback contracts to ManagedWasapi.</summary>
public sealed class WasapiPlaybackEngine : IPlaybackEngine, IPlaybackRateControl, IEqualizerControl, IBalanceControl, IReplayGainControl, ISpectrumSource, IDisposable
{
    private readonly Managed.WasapiPlaybackEngine engine = new();
    private readonly AudioSourceFactory sources;
    private readonly ReplayGainSetting replayGain = new();
    private readonly ConditionalWeakTable<Managed.PlaybackTrack, Track> tracks = new();

    public WasapiPlaybackEngine(HttpClient? http = null, string? soundFontPath = null, IOpticalDriveService? drives = null,
        AudioPasswordPrompt? passwordPrompt = null, AudioKeyPrompt? keyPrompt = null)
    {
        sources = new AudioSourceFactory(http, soundFontPath: soundFontPath, drives: drives, passwordPrompt: passwordPrompt, replayGain: replayGain, keyPrompt: keyPrompt);
        engine.StateChanged += OnStateChanged;
    }

    public PlaybackSnapshot Snapshot => Convert(engine.Snapshot);
    public event EventHandler<PlaybackSnapshot>? StateChanged;
    public double Rate => engine.Rate;
    public double Balance => engine.Balance;
    public bool IsSpectrumAvailable => engine.IsSpectrumAvailable;
    public EqualizerSettings Equalizer
    {
        get
        {
            Managed.EqualizerSettings settings = engine.Equalizer;
            return new EqualizerSettings
            {
                IsEnabled = settings.IsEnabled, Preamp = settings.Preamp, Bands = settings.Bands
            };
        }
    }

    public Task LoadAsync(Track track, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        cancellationToken.ThrowIfCancellationRequested();
        Managed.PlaybackTrack playable = new(async (rate, token) =>
            new PcmSource(await sources.OpenAsync(track.Location, rate, token).ConfigureAwait(false)),
            track.Duration > TimeSpan.Zero ? track.Duration : null);
        tracks.Add(playable, track);
        return engine.LoadAsync(playable, cancellationToken);
    }

    public Task PlayAsync(CancellationToken cancellationToken = default) => engine.PlayAsync(cancellationToken);
    public Task PauseAsync(CancellationToken cancellationToken = default) => engine.PauseAsync(cancellationToken);
    public Task StopAsync(CancellationToken cancellationToken = default) => engine.StopAsync(cancellationToken);
    public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) => engine.SeekAsync(position, cancellationToken);
    public Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default) => engine.SetVolumeAsync(volume, cancellationToken);
    public Task SetMutedAsync(bool isMuted, CancellationToken cancellationToken = default) => engine.SetMutedAsync(isMuted, cancellationToken);
    public Task SetRateAsync(double rate, CancellationToken cancellationToken = default) => engine.SetRateAsync(rate, cancellationToken);
    public Task SetBalanceAsync(double balance, CancellationToken cancellationToken = default) => engine.SetBalanceAsync(balance, cancellationToken);

    public ReplayGainMode ReplayGain => replayGain.Mode;

    public Task SetReplayGainAsync(ReplayGainMode mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        replayGain.Mode = mode;
        return Task.CompletedTask;
    }
    public void SetSpectrumEnabled(bool enabled) => engine.SetSpectrumEnabled(enabled);
    public bool TryReadSpectrum(Span<float> bands) => engine.TryReadSpectrum(bands);

    public Task SetEqualizerAsync(EqualizerSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return engine.SetEqualizerAsync(new Managed.EqualizerSettings
        {
            IsEnabled = settings.IsEnabled, Preamp = settings.Preamp, Bands = settings.Bands
        }, cancellationToken);
    }

    public void Dispose()
    {
        engine.StateChanged -= OnStateChanged;
        engine.Dispose();
    }

    private void OnStateChanged(object? sender, Managed.PlaybackSnapshot snapshot) => StateChanged?.Invoke(this, Convert(snapshot));

    private PlaybackSnapshot Convert(Managed.PlaybackSnapshot snapshot) => new(
        snapshot.Status switch
        {
            Managed.PlaybackStatus.Stopped => PlaybackStatus.Stopped,
            Managed.PlaybackStatus.Playing => PlaybackStatus.Playing,
            Managed.PlaybackStatus.Paused => PlaybackStatus.Paused,
            Managed.PlaybackStatus.Ended => PlaybackStatus.Ended,
            Managed.PlaybackStatus.Faulted => PlaybackStatus.Faulted,
            _ => throw new InvalidOperationException("Unknown WASAPI playback status.")
        },
        snapshot.Track is { } track && tracks.TryGetValue(track, out Track? original) ? original : null,
        snapshot.Position, snapshot.Volume, snapshot.IsMuted, snapshot.Error, snapshot.ErrorDetails);

    private sealed class PcmSource(IPcmSource source) : Managed.IPcmSource
    {
        public int Read(Span<float> destination, int frames) => source.Read(destination, frames);
        public bool Seek(long frame) => source.Seek(frame);
        public void Dispose() => source.Dispose();
    }
}
