namespace Aibell.Application.Playback;

/// <summary>
/// Asks the user for the password of a protected file at <paramref name="location"/>; <paramref name="previousWasWrong"/> says the last one given
/// did not decode it. Returns null when the user declines.
/// </summary>
public delegate Task<string?> AudioPasswordPrompt(Uri location, bool previousWasWrong, CancellationToken cancellationToken);
