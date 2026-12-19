using Aibell.Domain.Playback;

namespace Aibell.Application.Playback;

/// <summary>Optional engine capability: evens out loudness between tracks with the ReplayGain values in their tags.</summary>
public interface IReplayGainControl
{
    ReplayGainMode ReplayGain { get; }

    /// <summary>Applies at once, to the playing track too.</summary>
    Task SetReplayGainAsync(ReplayGainMode mode, CancellationToken cancellationToken = default);
}
