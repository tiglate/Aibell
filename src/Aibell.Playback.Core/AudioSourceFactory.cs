using Aibell.Application.Discs;
using Aibell.Audio.Cdda;
using Aibell.Domain.Radio;

namespace Aibell.Playback.Core;

/// <summary>
/// Chooses a decoder for a track location. Every format is decoded in C#: the container is sniffed, and ADTS or MPEG-TS
/// AAC (files, radio and HLS) goes to the managed AAC reader. Audio CD tracks (<c>cdda:</c>) are read from the drive in C# when <c>drives</c> is given.
/// </summary>
internal sealed class AudioSourceFactory(HttpClient? http, HlsOptions? hlsOptions = null, string? soundFontPath = null,
    IOpticalDriveService? drives = null, Func<string, ICdAudioReader>? openDisc = null)
{
    private readonly Func<string, ICdAudioReader> openDisc = openDisc ?? CdAudioReader.Open;

    // The user's SoundFont, read on the first MIDI file (it can be large). A missing or damaged bank leaves the built-in instruments in charge.
    private readonly Lazy<Aibell.Audio.Midi.SoundFont?> soundFont = new(() => LoadSoundFont(soundFontPath));

    private static readonly HashSet<string> MidiExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mid", ".midi", ".rmi" };

    public async Task<IPcmSource> OpenAsync(Uri location, uint sampleRate, CancellationToken cancellationToken)
    {
        if (DiscLocation.TryParse(location, out string driveId, out int trackNumber))
        {
            if (drives is null) throw new NotSupportedException("The built-in player cannot play audio CDs.");
            return await OpenDiscTrackAsync(drives, driveId, trackNumber, sampleRate, cancellationToken).ConfigureAwait(false);
        }
        bool network = location.Scheme is "http" or "https";
        if (!network && !location.IsFile) throw new NotSupportedException($"The built-in player cannot open {location.Scheme} locations.");
        string extension = Path.GetExtension(network ? location.AbsolutePath : location.LocalPath);

        // HLS: fetch the segments ourselves and hand the decoders their bytes.
        bool hls = network && RadioStation.IsHlsStream(location);
        Stream stream = await OpenStreamAsync(location, network, hls, cancellationToken).ConfigureAwait(false);
        IPcmSource? opened;
        try
        {
            opened = await Task.Run(() => OpenDecoder(stream, extension, sampleRate), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        if (opened is not null) return opened;
        stream.Dispose();
        throw new NotSupportedException(hls
            ? "The built-in player does not recognize the audio inside this HLS stream."
            : "The built-in player does not recognize this audio format.");
    }

    // The sniffing managed decoders first, then the managed AAC reader for ADTS and MPEG-TS, which have no header to sniff reliably.
    // The stream stays open when nothing recognizes it.
    private IPcmSource? OpenDecoder(Stream stream, string extension, uint sampleRate)
    {
        bool midi = MidiExtensions.Contains(extension);
        return (IPcmSource?)ManagedPcmSource.TryOpen(stream, sampleRate, midi ? soundFont.Value : null) ?? TryOpenAac(stream, sampleRate);
    }

    private async Task<IPcmSource> OpenDiscTrackAsync(IOpticalDriveService drives, string driveId, int trackNumber, uint sampleRate, CancellationToken cancellationToken)
    {
        DiscToc toc = await drives.ReadTocAsync(new OpticalDrive(driveId, driveId), cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("There is no audio disc in the drive.");
        int index = trackNumber - toc.FirstTrackNumber;
        if ((uint)index >= (uint)toc.TrackCount) throw new IOException($"The disc has no track {trackNumber}.");
        (int start, int end) = toc.SectorRangeOf(index);
        // Opening the drive can block while it spins up, so it never runs on the caller's (UI) thread.
        return await Task.Run(() =>
        {
            ICdAudioReader reader = openDisc(driveId);
            try
            {
                return (IPcmSource)ManagedPcmSource.FromDecoder(new CddaDecoder(reader, start, end), sampleRate);
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static Aibell.Audio.Midi.SoundFont? LoadSoundFont(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Aibell.Audio.Midi.SoundFont.Load(path);
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The managed AAC decoder, when the stream is ADTS or MPEG-TS; null for anything else.</summary>
    private static AacPcmSource? TryOpenAac(Stream stream, uint sampleRate)
    {
        if (stream is HlsAudioStream hls)
        {
            return hls.FirstSegmentKind switch
            {
                HlsSegmentKind.MpegTransportStream => AacPcmSource.TryOpen(stream, sampleRate, () => hls.SegmentsStarted, Aibell.Audio.Aac.AacContainer.MpegTs),
                HlsSegmentKind.Aac => AacPcmSource.TryOpen(stream, sampleRate, () => hls.SegmentsStarted, Aibell.Audio.Aac.AacContainer.Adts),
                _ => null
            };
        }
        return AacPcmSource.TryOpen(stream, sampleRate);
    }

    private async Task<Stream> OpenStreamAsync(Uri location, bool network, bool hls, CancellationToken cancellationToken)
    {
        if (network)
        {
            if (http is null) throw new NotSupportedException("No network client is available to the built-in player.");
            if (hls) return await HlsAudioStream.OpenAsync(http, location, cancellationToken, hlsOptions).ConfigureAwait(false);
            return await HttpAudioStream.OpenAsync(http, location, cancellationToken).ConfigureAwait(false);
        }
        if (Aibell.Audio.Spc.RsnArchive.TryParseLocation(location, out string archive, out string entry))
        {
            // One SPC out of an RSN archive: unpack it (RAR decoding can take a moment, so not on the caller's thread).
            return await Task.Run(() =>
            {
                try
                {
                    using FileStream stream = File.OpenRead(archive);
                    return (Stream)new MemoryStream(Aibell.Audio.Spc.RsnArchive.ReadTrack(stream, entry), writable: false);
                }
                catch (InvalidDataException exception)
                {
                    throw new NotSupportedException("The RSN archive cannot be read: " + exception.Message, exception);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        return new FileStream(location.LocalPath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.SequentialScan
        });
    }
}
