using Aibell.Application.Settings;

namespace Aibell.Desktop.Services;

/// <summary>Which player this run started with: the saved choice, unless its output could not be opened and another one took over.</summary>
internal sealed record ActivePlaybackEngine(PlaybackEngineKind Kind);
