using System.Collections.Concurrent;
using Aibell.Application.Discs;
using Aibell.Application.Playback;
using Aibell.Audio;
using Aibell.Audio.Cdda;
using Aibell.Domain.Radio;

namespace Aibell.Playback.Core;

/// <summary>
/// Chooses a decoder for a track location. Every format is decoded in C#: the container is sniffed, and ADTS or MPEG-TS
/// AAC (files, radio and HLS) goes to the managed AAC reader. Audio CD tracks (<c>cdda:</c>) are read from the drive in C# when <c>drives</c> is given.
/// </summary>
/// <param name="passwordPrompt">
/// Asks for the password of a protected file (TTA format 2). Passwords that worked are kept in memory, never saved, for as long as the factory
/// lives, so playing the file again does not ask again. Null refuses protected files.
/// </param>
/// <param name="replayGain">The engine's ReplayGain mode, which every opened source follows; null leaves the level untouched.</param>
/// <param name="keyPrompt">
/// Asks for the key of an encrypted MP4 or WebM file. Keys are kept in memory, never saved, for as long as the factory lives, by key ID, so every
/// file sharing a key plays without asking again. Null refuses encrypted files.
/// </param>
internal sealed class AudioSourceFactory(HttpClient? http, HlsOptions? hlsOptions = null, string? soundFontPath = null,
    IOpticalDriveService? drives = null, Func<string, ICdAudioReader>? openDisc = null, AudioPasswordPrompt? passwordPrompt = null,
    ReplayGainSetting? replayGain = null, AudioKeyPrompt? keyPrompt = null)
{
    // Key ID (lower-case hexadecimal, empty for a file that names none) to key.
    private readonly ConcurrentDictionary<string, string> keys = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, string> passwords = new(StringComparer.Ordinal);

    private readonly Func<string, ICdAudioReader> openDisc = openDisc ?? CdAudioReader.Open;

    // The user's SoundFont, read on the first MIDI file (it can be large). A missing or damaged bank leaves the built-in instruments in charge.
    private readonly Lazy<Aibell.Audio.Midi.SoundFont?> soundFont = new(() => LoadSoundFont(soundFontPath));

    private static readonly HashSet<string> MidiExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mid", ".midi", ".rmi" };

    // Raw GSM 06.10 has no header to recognize, only its extension.
    private static readonly HashSet<string> GsmExtensions = new(StringComparer.OrdinalIgnoreCase) { ".gsm" };

    public async Task<IPcmSource> OpenAsync(Uri location, uint sampleRate, CancellationToken cancellationToken)
    {
        IPcmSource source = await OpenSourceAsync(location, sampleRate, cancellationToken).ConfigureAwait(false);
        return replayGain is null ? source : new ReplayGainSource(source, replayGain);
    }

    private async Task<IPcmSource> OpenSourceAsync(Uri location, uint sampleRate, CancellationToken cancellationToken)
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
            // The decoders read synchronously on a worker thread, where a token cannot reach; closing the stream ends a read that is waiting
            // on a slow server, so a cancelled start returns at once instead of when the probe has its bytes.
            using (cancellationToken.Register(static state => ((Stream)state!).Dispose(), stream))
            {
                opened = await OpenProtectedAsync(stream, location, extension, sampleRate, cancellationToken).ConfigureAwait(false);
            }
            if (cancellationToken.IsCancellationRequested)
            {
                opened?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            stream.Dispose();
            throw new OperationCanceledException("Opening the audio was cancelled.", exception, cancellationToken);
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

    // Opens the decoder, asking for a password while a protected file refuses the one it has (the one that worked last time, if any).
    private async Task<IPcmSource?> OpenProtectedAsync(Stream stream, Uri location, string extension, uint sampleRate, CancellationToken cancellationToken)
    {
        string key = location.AbsoluteUri;
        string? password = passwords.GetValueOrDefault(key);
        long start = stream.CanSeek ? stream.Position : 0;
        while (true)
        {
            try
            {
                // WaitAsync: even a read the closed stream does not interrupt stops holding up the caller. A decoder that still opens after
                // that is closed when it does.
                bool live = location.Scheme is "http" or "https";
                AudioDecryptionKeys? known = KnownKeys();
                Task<IPcmSource?> work = Task.Run(() => OpenDecoder(stream, extension, sampleRate, password, live, known), cancellationToken);
                IPcmSource? opened;
                try
                {
                    opened = await work.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // A read failing because the stream was closed is expected; observing it keeps it from being an unobserved task failure.
                    _ = work.ContinueWith(static late =>
                    {
                        if (late.IsCompletedSuccessfully) late.Result?.Dispose();
                        else _ = late.Exception;
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    throw;
                }
                if (opened is not null && password is not null) passwords[key] = password;
                return opened;
            }
            catch (AudioPasswordException refused)
            {
                passwords.TryRemove(key, out _);
                if (passwordPrompt is null) throw new NotSupportedException("This file is password-protected, and the player cannot ask for its password.", refused);
                password = await passwordPrompt(location, refused.WrongPassword, cancellationToken).ConfigureAwait(false);
                if (password is null) throw new NotSupportedException("This file is password-protected, and no password was given.", refused);
                stream.Seek(start, SeekOrigin.Begin);
            }
            catch (AudioKeyException missing)
            {
                if (keyPrompt is null) throw new NotSupportedException("This file is encrypted, and the player has no key for it.", missing);
                string? given = await keyPrompt(location, missing.KeyId, cancellationToken).ConfigureAwait(false);
                if (given is null) throw new NotSupportedException("This file is encrypted, and no key was given.", missing);
                string cleaned = string.Concat(given.Where(character => !char.IsWhiteSpace(character) && character != '-'));
                // A key that is not 16 bytes of hexadecimal is asked for again.
                if (IsKey(cleaned)) keys[missing.KeyId] = cleaned;
                stream.Seek(start, SeekOrigin.Begin);
            }
        }
    }

    private static bool IsKey(string hex) =>
        hex.Length == AudioDecryptionKeys.Length * 2 && hex.All(char.IsAsciiHexDigit);

    // The keys given so far, or null when there are none.
    private AudioDecryptionKeys? KnownKeys()
    {
        if (keys.IsEmpty) return null;
        AudioDecryptionKeys known = new();
        foreach ((string keyId, string key) in keys)
        {
            if (keyId.Length == 0) known.SetDefault(key);
            else known.Add(keyId, key);
        }
        return known;
    }

    // Raw GSM (.gsm) by its extension; otherwise the sniffing managed decoders first, then the managed AAC reader for ADTS and MPEG-TS, which
    // have no header to sniff reliably. The stream stays open when nothing recognizes it.
    // A live stream (http or https) follows format changes: a chained Ogg station or a LOAS broadcast keeps each part's own format.
    private IPcmSource? OpenDecoder(Stream stream, string extension, uint sampleRate, string? password, bool live, AudioDecryptionKeys? known)
    {
        if (GsmExtensions.Contains(extension)) return ManagedPcmSource.TryOpenRawGsm(stream, sampleRate);
        bool midi = MidiExtensions.Contains(extension);
        return (IPcmSource?)ManagedPcmSource.TryOpen(stream, sampleRate, midi ? soundFont.Value : null, password, followFormatChanges: live, keys: known)
            ?? TryOpenAac(stream, sampleRate);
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
