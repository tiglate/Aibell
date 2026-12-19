using Aibell.Audio;
using Aibell.Audio.Aac;
using Aibell.Audio.Midi;
using Aibell.Audio.Mp3;
using Aibell.Audio.Tta;

namespace Aibell.Playback.Core;

/// <summary>
/// Plays a stream with the managed decoders (the "C# Playback" engine): any <see cref="IAudioDecoder"/>, folded to stereo and converted to the
/// device rate. When the stream already is stereo at the device rate the decoder writes straight into the caller's buffer.
/// </summary>
internal sealed class ManagedPcmSource : IPcmSource
{
    private const int BlockFrames = 2048;

    private readonly IAudioDecoder decoder;
    private readonly int outputRate;
    private ChannelMixer mixer;
    private StereoResampler resampler;
    private float[] native;
    // Following format changes (live streams): the decoder announces each new format with one empty read, and the converters are rebuilt for it.
    private readonly bool following;
    private int formatVersion;
    private bool switchPending;
    private readonly float[] stereo = new float[BlockFrames * 2];
    private bool inputEnded;
    private bool disposed;

    private ManagedPcmSource(IAudioDecoder decoder, uint outputRate, bool followFormatChanges = false)
    {
        this.decoder = decoder;
        following = followFormatChanges && decoder.FollowFormatChanges();
        this.outputRate = (int)outputRate;
        mixer = new ChannelMixer(decoder.Channels, decoder.ChannelMask);
        resampler = new StereoResampler(decoder.SampleRate, this.outputRate, BlockFrames);
        native = new float[BlockFrames * decoder.Channels];
    }

    /// <summary>The ReplayGain values the decoder read from the file's tags (LAME header, iTunes Sound Check and Opus R128 gains included).</summary>
    public ReplayGain ReplayGain => decoder is IAudioTagSource tagged ? tagged.Tags.ReplayGain : ReplayGain.None;

    /// <summary>Plays an already open decoder, which the source then owns.</summary>
    public static ManagedPcmSource FromDecoder(IAudioDecoder decoder, uint outputRate) => new(decoder, outputRate);

    /// <summary>
    /// Opens the managed decoder for the container at the start of <paramref name="stream"/>, which it then owns. Returns null, leaving the
    /// stream open, when the decoder refuses the file (the stream rewound to where it was) or no decoder here recognizes the format (the stream
    /// past any ID3v2 tag); the caller then tries another decoder. A password-protected file opens with its <paramref name="password"/>;
    /// without it (or with a wrong one) this throws <see cref="AudioPasswordException"/>, leaving the stream open but moved. An encrypted MP4 or
    /// WebM file plays with <paramref name="keys"/>; without its key this throws <see cref="AudioKeyException"/>, the stream rewound.
    /// </summary>
    /// <param name="followFormatChanges">
    /// Play a stream whose format changes part way (chained Ogg Vorbis, a LOAS broadcast) in each part's own format instead of converting it to the
    /// first one. Meant for live streams: in a file it would make positions count each part in its own frames.
    /// </param>
    public static ManagedPcmSource? TryOpen(Stream stream, uint outputRate, SoundFont? soundFont = null, string? password = null,
        bool followFormatChanges = false, AudioDecryptionKeys? keys = null)
    {
        if (!stream.CanSeek) return null;
        long start = stream.Position;
        Span<byte> head = stackalloc byte[AudioSniffer.HeadLength];
        int filled = 0;
        while (filled < head.Length)
        {
            int read = stream.Read(head[filled..]);
            if (read <= 0) break;
            filled += read;
        }
        long audioStart = start + AudioSniffer.Id3v2Length(head[..filled]);
        if (audioStart != start)
        {
            stream.Seek(audioStart, SeekOrigin.Begin);
            filled = 0;
            while (filled < head.Length)
            {
                int read = stream.Read(head[filled..]);
                if (read <= 0) break;
                filled += read;
            }
        }
        AudioContainer container = AudioSniffer.Detect(head[..filled]);
        stream.Seek(audioStart, SeekOrigin.Begin);
        IAudioDecoder? decoder;
        try
        {
            decoder = container switch
            {
                // MIDI needs the device rate and the user's SoundFont, and TTA the password: AudioDecoders.Open cannot pass them on.
                AudioContainer.Midi => ReleaseAfterOpen(stream, MidiDecoder.Open(stream, (int)outputRate, soundFont)),
                AudioContainer.Tta => TtaDecoder.Open(stream, password),
                AudioContainer.OggOther => null,
                AudioContainer.Unknown => OpenUnsigned(stream, audioStart, head[..filled]),
                // Every other container has a signature, and the library's dispatcher knows which decoder reads it (an MP4 file is offered to
                // its AAC, ALAC, Opus, GSM, MACE and QCELP decoders in turn).
                _ => AudioDecoders.Open(stream, keys)
            };
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            stream.Seek(start, SeekOrigin.Begin);
            return null;
        }
        catch (AudioKeyException)
        {
            stream.Seek(start, SeekOrigin.Begin);
            throw;
        }
        // Nothing here recognized it: the stream stays past any ID3v2 tag, where the AAC reader looks next.
        return decoder is null ? null : new ManagedPcmSource(decoder, outputRate, followFormatChanges);
    }

    // The MIDI decoder and the Mac sound resource reader take the whole file in and leave the stream to the caller; the source owns it, so it is
    // closed at once. (AudioDecoders.Open does the same for SPC.)
    private static IAudioDecoder ReleaseAfterOpen(Stream stream, IAudioDecoder decoder)
    {
        stream.Dispose();
        return decoder;
    }

    // Formats without a signature. MPEG audio first (radio streams are mostly MP3); MPEG-TS and ADTS are left to AacPcmSource, which follows
    // HLS segments and live format changes; then a LOAS/LATM AAC file, then the first sound resource of a MacBinary file. Null for anything
    // else, with the stream at audioStart.
    private static IAudioDecoder? OpenUnsigned(Stream stream, long audioStart, ReadOnlySpan<byte> head)
    {
        if (LooksLikeMp3(stream, audioStart, head)) return Mp3Decoder.Open(stream);
        if (head.Length > 0 && head[0] == 0x47) return null;
        byte[] probe = new byte[Mp3ProbeLimit];
        int filled = stream.ReadAtLeast(probe, probe.Length, throwOnEndOfStream: false);
        stream.Seek(audioStart, SeekOrigin.Begin);
        ReadOnlySpan<byte> bytes = probe.AsSpan(0, filled);
        if (AdtsAacDecoder.Sniff(bytes)) return null;
        if (LoasAacDecoder.Sniff(bytes)) return LoasAacDecoder.Open(stream);
        if (MacSoundResources.Sniff(bytes)) return ReleaseAfterOpen(stream, MacSoundResources.Open(stream));
        return null;
    }

    // MPEG audio has no container header. A file starts with a frame (or zero padding before one); a live stream starts wherever it was
    // joined, often mid-frame, so more is read for a run of frames. The bytes are read a little at a time and checked as they come, because
    // a slow station may take seconds to send a few kilobytes. The stream is left at audioStart.
    internal const int Mp3ProbeLimit = 16 * 1024;

    private static bool LooksLikeMp3(Stream stream, long audioStart, ReadOnlySpan<byte> head)
    {
        if (Mp3Decoder.StartsWithFrameAfterPadding(head)) return true;
        // MPEG transport streams (0x47 every 188 bytes) are AAC's to open.
        if (head.Length > 0 && head[0] == 0x47) return false;
        byte[] probe = new byte[Mp3ProbeLimit];
        int filled = 0;
        try
        {
            while (filled < probe.Length)
            {
                int read = stream.Read(probe, filled, Math.Min(2048, probe.Length - filled));
                if (read <= 0) break;
                filled += read;
                if (Mp3Decoder.ContainsFrameRun(probe.AsSpan(0, filled))) return true;
            }
            return false;
        }
        finally
        {
            stream.Seek(audioStart, SeekOrigin.Begin);
        }
    }

    /// <summary>
    /// Plays a raw GSM 06.10 file (.gsm, which has no header to sniff), owning the stream; null (the stream rewound) when it does not start with GSM
    /// frames.
    /// </summary>
    public static ManagedPcmSource? TryOpenRawGsm(Stream stream, uint outputRate)
    {
        if (!stream.CanSeek) return null;
        long start = stream.Position;
        Span<byte> head = stackalloc byte[Gsm610Frames.StandardBytes + 1];
        int filled = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        stream.Seek(start, SeekOrigin.Begin);
        if (!GsmDecoders.StartsWithRawFrames(head[..filled])) return null;
        return new ManagedPcmSource(GsmDecoders.OpenRaw(stream), outputRate);
    }

    public int Read(Span<float> destination, int frames)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!following && resampler.Passthrough && decoder.Channels == 2) return decoder.Read(destination, frames);
        int produced = 0;
        while (produced < frames)
        {
            int got = resampler.Pull(destination[(produced * 2)..], frames - produced);
            produced += got;
            if (got > 0) continue;
            // The old format's converter has given its last frames: the next part plays through new ones.
            if (switchPending)
            {
                SwitchFormat();
                continue;
            }
            if (inputEnded) break;
            int decoded = decoder.Read(native, BlockFrames);
            if (decoded <= 0)
            {
                if (following && decoder.FormatVersion != formatVersion)
                {
                    resampler.Finish();
                    switchPending = true;
                    continue;
                }
                inputEnded = true;
                break;
            }
            // The speakers may change while decoding (an AAC program config element); the channel count never does.
            if (decoder.ChannelMask != mixer.Mask) mixer = new ChannelMixer(decoder.Channels, decoder.ChannelMask);
            mixer.ToStereo(native, stereo, decoded);
            resampler.Push(stereo, decoded);
        }
        return produced;
    }

    public bool Seek(long frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        long target = decoder.SampleRate == outputRate ? frame : (long)(frame * (double)decoder.SampleRate / outputRate);
        if (!decoder.Seek(Math.Max(0, target))) return false;
        // A seek may land in a part of another format.
        if (following && decoder.FormatVersion != formatVersion) SwitchFormat();
        else resampler.Reset();
        switchPending = false;
        inputEnded = false;
        return true;
    }

    private void SwitchFormat()
    {
        formatVersion = decoder.FormatVersion;
        mixer = new ChannelMixer(decoder.Channels, decoder.ChannelMask);
        resampler = new StereoResampler(decoder.SampleRate, outputRate, BlockFrames);
        if (native.Length != BlockFrames * decoder.Channels) native = new float[BlockFrames * decoder.Channels];
        switchPending = false;
    }

    /// <summary>The format changes followed so far (tests).</summary>
    internal int FormatChanges => formatVersion;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        decoder.Dispose();
    }
}
