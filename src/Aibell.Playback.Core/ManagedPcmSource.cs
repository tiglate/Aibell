using Aibell.Audio;
using Aibell.Audio.Aac;
using Aibell.Audio.Aiff;
using Aibell.Audio.Dsd;
using Aibell.Audio.Alac;
using Aibell.Audio.Flac;
using Aibell.Audio.Matroska;
using Aibell.Audio.Midi;
using Aibell.Audio.Mp3;
using Aibell.Audio.Opus;
using Aibell.Audio.Spc;
using Aibell.Audio.Vorbis;
using Aibell.Audio.Wav;
using Aibell.Audio.Tta;
using Aibell.Audio.Wma;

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
    private readonly StereoResampler resampler;
    private readonly float[] native;
    private readonly float[] stereo = new float[BlockFrames * 2];
    private bool inputEnded;
    private bool disposed;

    private ManagedPcmSource(IAudioDecoder decoder, uint outputRate)
    {
        this.decoder = decoder;
        this.outputRate = (int)outputRate;
        mixer = new ChannelMixer(decoder.Channels, decoder.ChannelMask);
        resampler = new StereoResampler(decoder.SampleRate, this.outputRate, BlockFrames);
        native = new float[BlockFrames * decoder.Channels];
    }

    /// <summary>Plays an already open decoder, which the source then owns.</summary>
    public static ManagedPcmSource FromDecoder(IAudioDecoder decoder, uint outputRate) => new(decoder, outputRate);

    /// <summary>
    /// Opens the managed decoder for the container at the start of <paramref name="stream"/>, which it then owns. Returns null (leaving the
    /// stream open, rewound to where it was) when the format is not one the managed decoders handle or the decoder refuses the file; the caller then
    /// tries another decoder. A password-protected file opens with its <paramref name="password"/>; without it (or with a wrong one) this throws
    /// <see cref="AudioPasswordException"/>, leaving the stream open but moved.
    /// </summary>
    public static ManagedPcmSource? TryOpen(Stream stream, uint outputRate, SoundFont? soundFont = null, string? password = null)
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
        try
        {
            IAudioDecoder? decoder = container switch
            {
                AudioContainer.Wav => WavDecoder.Open(stream),
                AudioContainer.Aiff => AiffDecoder.Open(stream),
                AudioContainer.Flac => FlacDecoder.Open(stream),
                AudioContainer.OggVorbis => VorbisDecoder.Open(stream),
                AudioContainer.OggOpus => OggOpusDecoder.Open(stream),
                AudioContainer.OggFlac => OggFlacDecoder.Open(stream),
                AudioContainer.Mp4 => OpenMp4(stream, audioStart),
                AudioContainer.Midi => MidiDecoder.Open(stream, (int)outputRate, soundFont),
                AudioContainer.Spc => SpcDecoder.Open(stream),
                AudioContainer.Asf => WmaDecoder.Open(stream),
                AudioContainer.Dsf => DsfDecoder.Open(stream),
                AudioContainer.Dff => DffDecoder.Open(stream),
                AudioContainer.Matroska => MatroskaDecoder.Open(stream),
                AudioContainer.Tta => TtaDecoder.Open(stream, password),
                AudioContainer.Unknown when LooksLikeMp3(stream, audioStart, head[..filled]) => Mp3Decoder.Open(stream),
                _ => null
            };
            if (decoder is null) return null;
            return new ManagedPcmSource(decoder, outputRate);
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            stream.Seek(start, SeekOrigin.Begin);
            return null;
        }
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

    // Apple Lossless first; a file without an ALAC track may hold AAC, one without either may hold Opus, and one without any of them GSM (QuickTime agsm). A failed attempt moves the stream,
    // so it is rewound for the next.
    private static IAudioDecoder OpenMp4(Stream stream, long audioStart)
    {
        try
        {
            return AlacDecoder.Open(stream);
        }
        catch (NotSupportedException)
        {
            stream.Seek(audioStart, SeekOrigin.Begin);
        }
        try
        {
            return Mp4AacDecoder.Open(stream);
        }
        catch (NotSupportedException)
        {
            stream.Seek(audioStart, SeekOrigin.Begin);
        }
        try
        {
            return Mp4OpusDecoder.Open(stream);
        }
        catch (NotSupportedException)
        {
            stream.Seek(audioStart, SeekOrigin.Begin);
            return GsmDecoders.OpenMp4(stream);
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
        if (resampler.Passthrough && decoder.Channels == 2) return decoder.Read(destination, frames);
        int produced = 0;
        while (produced < frames)
        {
            int got = resampler.Pull(destination[(produced * 2)..], frames - produced);
            produced += got;
            if (got > 0) continue;
            if (inputEnded) break;
            int decoded = decoder.Read(native, BlockFrames);
            if (decoded <= 0)
            {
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
        resampler.Reset();
        inputEnded = false;
        return true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        decoder.Dispose();
    }
}
