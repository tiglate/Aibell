namespace Aibell.Application.Playback;

public static class PlaybackSnapshotRules
{
    public static PlaybackSnapshot WithEnginePosition(PlaybackSnapshot snapshot, TimeSpan position)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Status is not (PlaybackStatus.Playing or PlaybackStatus.Paused) || snapshot.Track is null)
        {
            return snapshot;
        }
        bool unboundedStream = snapshot.Track.Duration == TimeSpan.Zero && !snapshot.Track.Location.IsFile;
        TimeSpan clamped = position < TimeSpan.Zero ? TimeSpan.Zero
            : !unboundedStream && position > snapshot.Track.Duration ? snapshot.Track.Duration : position;
        return snapshot with { Position = clamped };
    }
}
