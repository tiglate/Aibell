using Aibell.Domain.Playback;

namespace Aibell.Playback.Core;

/// <summary>The ReplayGain mode an engine's sources follow; changing it takes effect on the next block the playing source decodes.</summary>
internal sealed class ReplayGainSetting
{
    private volatile int mode;

    public ReplayGainMode Mode
    {
        get => (ReplayGainMode)mode;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            mode = (int)value;
        }
    }

    /// <summary>
    /// The level factor for a file's ReplayGain: 10^(gain/20), the other value when the chosen one is missing, lowered so the file's peak cannot
    /// clip. 1 when ReplayGain is off or the file has no values.
    /// </summary>
    public static float Factor(Aibell.Audio.ReplayGain gain, ReplayGainMode mode)
    {
        (double? decibels, double? peak) = mode switch
        {
            ReplayGainMode.Track when gain.TrackGain is not null => (gain.TrackGain, gain.TrackPeak),
            ReplayGainMode.Track => (gain.AlbumGain, gain.AlbumPeak),
            ReplayGainMode.Album when gain.AlbumGain is not null => (gain.AlbumGain, gain.AlbumPeak),
            ReplayGainMode.Album => (gain.TrackGain, gain.TrackPeak),
            _ => ((double?)null, (double?)null)
        };
        if (decibels is not double db || !double.IsFinite(db)) return 1f;
        double factor = Math.Pow(10, db / 20);
        if (peak is double top && double.IsFinite(top) && top > 0) factor = Math.Min(factor, 1 / top);
        return (float)factor;
    }
}

/// <summary>
/// Scales a source by its file's ReplayGain for the engine's current mode. A change of mode ramps over one block, so it does not click.
/// Sources without ReplayGain values pass through untouched.
/// </summary>
internal sealed class ReplayGainSource(IPcmSource inner, ReplayGainSetting setting) : IPcmSource
{
    private readonly Aibell.Audio.ReplayGain gain = inner.ReplayGain;
    private ReplayGainMode appliedMode = setting.Mode;
    private float factor = ReplayGainSetting.Factor(inner.ReplayGain, setting.Mode);

    internal IPcmSource Inner => inner;

    public Aibell.Audio.ReplayGain ReplayGain => gain;

    public int Read(Span<float> destination, int frames)
    {
        int read = inner.Read(destination, frames);
        if (read <= 0) return read;
        Span<float> samples = destination[..(read * AudioChannels.Channels)];
        ReplayGainMode mode = setting.Mode;
        float from = factor;
        if (mode != appliedMode)
        {
            appliedMode = mode;
            factor = ReplayGainSetting.Factor(gain, mode);
        }
        float to = factor;
        if (from == to)
        {
            if (to != 1f)
                for (int i = 0; i < samples.Length; i++) samples[i] *= to;
            return read;
        }
        for (int frame = 0; frame < read; frame++)
        {
            float level = from + (to - from) * (frame + 1) / read;
            for (int channel = 0; channel < AudioChannels.Channels; channel++) samples[frame * AudioChannels.Channels + channel] *= level;
        }
        return read;
    }

    public bool Seek(long frame) => inner.Seek(frame);

    public void Dispose() => inner.Dispose();
}
