namespace Aibell.Domain.Playback;

/// <summary>Which ReplayGain value the player applies. Saved as a number.</summary>
public enum ReplayGainMode
{
    /// <summary>Tracks play at the level they were mastered at.</summary>
    Off = 0,

    /// <summary>Each track is brought to the same loudness (the album gain when a file has only that).</summary>
    Track = 1,

    /// <summary>Albums keep their own dynamics: every track of an album gets the album's gain (the track gain when a file has only that).</summary>
    Album = 2,
}
