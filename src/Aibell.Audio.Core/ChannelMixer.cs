namespace Aibell.Audio;

/// <summary>
/// Folds interleaved multi-channel audio (WAVE channel order) down to interleaved stereo. Create one per layout: a channel count, with the WAVE speaker
/// mask of its channels when the decoder gives one (see <see cref="IAudioDecoder.ChannelMask"/>); mixing allocates nothing.
/// </summary>
public sealed class ChannelMixer
{
    private const float Centre = 0.70710678f;

    private readonly int channels;
    private readonly float[] left;
    private readonly float[] right;

    public ChannelMixer(int channels) : this(channels, 0)
    {
    }

    /// <summary>A mixer for <paramref name="channels"/> channels with these WAVE speakers; a mask of another channel count is ignored.</summary>
    public ChannelMixer(int channels, int mask)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        this.channels = channels;
        Mask = mask;
        left = new float[channels];
        right = new float[channels];
        // Roles in WAVE order: L R C (centre) s (side/back left) t (right counterpart) B (back centre) . (dropped, LFE).
        string roles = channels > 2 && mask != 0 && int.PopCount(mask) == channels ? RolesOf(mask) : channels switch
        {
            1 => "M",
            2 => "LR",
            3 => "LRC",
            4 => "LRst",
            5 => "LRCst",
            6 => "LRC.st",
            7 => "LRC.Bst",
            8 => "LRC.stst",
            _ => "LRC.stst" + new string('.', channels - 8)
        };
        for (int c = 0; c < channels; c++)
        {
            switch (roles[c])
            {
                case 'M': left[c] = right[c] = 1f; break;
                case 'L': left[c] = 1f; break;
                case 'R': right[c] = 1f; break;
                case 'C': left[c] = right[c] = Centre; break;
                case 'B': left[c] = right[c] = Centre * Centre; break;
                case 's': left[c] += Centre; break;
                case 't': right[c] += Centre; break;
            }
        }
        if (channels > 2)
        {
            float sumLeft = 0, sumRight = 0;
            foreach (float w in left) sumLeft += w;
            foreach (float w in right) sumRight += w;
            float norm = 1f / Math.Max(1f, Math.Max(sumLeft, sumRight));
            for (int c = 0; c < channels; c++) { left[c] *= norm; right[c] *= norm; }
        }
    }

    public int Channels => channels;

    /// <summary>The WAVE speaker mask the mixer was made for (0: the canonical layout of the channel count).</summary>
    public int Mask { get; }

    // dwChannelMask bits from 0: FL FR FC LFE BL BR FLC FRC BC SL SR, then the top speakers TC TFL TFC TFR TBL TBC TBR.
    private const string BitRoles = "LRC.stLRBstBLCRsBt";

    private static string RolesOf(int mask)
    {
        System.Text.StringBuilder roles = new();
        for (int bit = 0; bit < 32; bit++)
        {
            if ((mask & 1 << bit) != 0) roles.Append(bit < BitRoles.Length ? BitRoles[bit] : '.');
        }
        return roles.ToString();
    }

    public void ToStereo(ReadOnlySpan<float> source, Span<float> stereo, int frames)
    {
        if (channels == 1)
        {
            for (int i = 0; i < frames; i++) stereo[2 * i] = stereo[2 * i + 1] = source[i];
            return;
        }
        if (channels == 2)
        {
            source[..(frames * 2)].CopyTo(stereo);
            return;
        }
        for (int i = 0; i < frames; i++)
        {
            float l = 0, r = 0;
            ReadOnlySpan<float> frame = source.Slice(i * channels, channels);
            for (int c = 0; c < frame.Length; c++)
            {
                l += frame[c] * left[c];
                r += frame[c] * right[c];
            }
            stereo[2 * i] = l;
            stereo[2 * i + 1] = r;
        }
    }
}
