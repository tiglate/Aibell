using System.Globalization;
using Aibell.Application.Library;
using Aibell.Domain.Media;

namespace Aibell.Infrastructure.Metadata;

public sealed class AtlMediaMetadataReader : IMediaMetadataReader
{
    // Formats ATL 7.17 does not read (it finds no audio in Sun audio and LOAS files, and fails on QCP): the decoders measure them instead.
    private static readonly HashSet<string> DecoderOnlyExtensions = new(StringComparer.OrdinalIgnoreCase) { ".au", ".snd", ".qcp", ".latm", ".loas" };

    static AtlMediaMetadataReader()
    {
        ATL.Settings.OutputStacktracesToConsole = false;
    }

    /// <summary>True for the extensions of formats ATL cannot open, which only the decoders read.</summary>
    internal static bool IsUnreadableByAtl(string extension) => DecoderOnlyExtensions.Contains(extension);

    public Task<MediaMetadata> ReadAsync(
        Uri location,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(location);

        if (!location.IsFile)
        {
            throw new ArgumentException("ATL metadata reading requires a local file URI.", nameof(location));
        }

        string path = location.LocalPath;
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The media file does not exist.", path);
        }

        return Task.Run(() => Read(location, path, cancellationToken), cancellationToken);
    }

    private static MediaMetadata Read(Uri location, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Path.GetExtension(path).Equals(".spc", StringComparison.OrdinalIgnoreCase)) return ReadSpc(path, cancellationToken);
        if (Aibell.Audio.Spc.RsnArchive.IsRsnPath(path)) return ReadRsn(location, path, cancellationToken);
        if (Path.GetExtension(path) is { } extension && (extension.Equals(".mka", StringComparison.OrdinalIgnoreCase) || extension.Equals(".webm", StringComparison.OrdinalIgnoreCase)))
            return ReadMatroska(path, cancellationToken);
        if (IsUnreadableByAtl(Path.GetExtension(path))) return ReadWithDecoder(path, cancellationToken);
        ATL.Track track = new(path);
        MpegAudioData? mpeg = null;
        if (Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            using FileStream audio = File.OpenRead(path);
            mpeg = MpegAudioData.TryRead(audio, cancellationToken);
        }
        FileInfo file = new(path);
        cancellationToken.ThrowIfCancellationRequested();

        // A file ATL cannot measure may still be one the decoders play.
        if (track.DurationMs <= 0) return ReadWithDecoder(path, cancellationToken);

        return new MediaMetadata(
            EmptyToNull(track.Title),
            EmptyToNull(track.Artist),
            EmptyToNull(track.Album),
            mpeg?.Duration ?? TimeSpan.FromMilliseconds(track.DurationMs),
            EmptyToNull(track.Genre),
            EmptyToNull(track.AlbumArtist),
            (int)(track.TrackNumber ?? 0),
            track.Year ?? 0,
            (int)Math.Round(Math.Clamp(track.Popularity ?? 0, 0, 1) * 5),
            mpeg?.BitRate ?? Math.Max(0, (int)Math.Round(Convert.ToDouble(track.Bitrate, CultureInfo.InvariantCulture))),
            Math.Max(0, Convert.ToDouble(track.BPM, CultureInfo.InvariantCulture)),
            Math.Max(0, track.ChannelsArrangement?.NbChannels ?? 0),
            EmptyToNull(track.Comment),
            EmptyToNull(track.Composer),
            file.LastWriteTimeUtc,
            EmptyToNull(track.Description) ?? EmptyToNull(track.LongDescription),
            (int)(track.DiscNumber ?? 0),
            AtlTagFields.ReadInteger(track.AdditionalFields, AtlTagFields.EpisodeNames) ?? 0,
            AtlTagFields.ReadText(track.AdditionalFields, AtlTagFields.KeywordNames),
            Math.Max(0, (int)Math.Round(track.SampleRate)),
            AtlTagFields.ReadInteger(track.AdditionalFields, AtlTagFields.SeasonNames) ?? 0,
            AtlTagFields.ReadText(track.AdditionalFields, AtlTagFields.ShowNames),
            file.Length);
    }

    // ATL opens Matroska files but reads none of their tags (7.17): the Matroska reader does, and takes the exact duration from the decoder.
    private static MediaMetadata ReadMatroska(string path, CancellationToken cancellationToken)
    {
        FileInfo file = new(path);
        Aibell.Audio.Matroska.MatroskaTags tags;
        using (FileStream stream = file.OpenRead()) tags = Aibell.Audio.Matroska.MatroskaTags.Read(stream);
        cancellationToken.ThrowIfCancellationRequested();
        if (tags.Duration <= TimeSpan.Zero) throw new InvalidDataException($"The Matroska file '{path}' has no audio this player can measure.");
        int bitRate = (int)Math.Round(file.Length * 8 / tags.Duration.TotalSeconds / 1000);
        return new MediaMetadata(
            tags.Title,
            tags.Artist,
            tags.Album,
            tags.Duration,
            Genre: tags.Genre,
            AlbumArtist: tags.AlbumArtist,
            TrackNumber: tags.TrackNumber,
            Year: tags.Year,
            BitRate: bitRate,
            Channels: tags.Channels,
            Comment: tags.Comment,
            Composer: tags.Composer,
            DateModified: file.LastWriteTimeUtc,
            DiscNumber: tags.DiscNumber,
            SampleRate: tags.SampleRate,
            FileSize: file.Length);
    }

    // The decoder libaibell picks for the file gives the exact length, and its tags when it reads any (Sun audio and QCELP files have none).
    private static MediaMetadata ReadWithDecoder(string path, CancellationToken cancellationToken)
    {
        FileInfo file = new(path);
        Aibell.Audio.IAudioDecoder decoder;
        try
        {
            decoder = Aibell.Audio.AudioDecoders.Open(path);
        }
        catch (Exception exception) when (exception is NotSupportedException or Aibell.Audio.AudioPasswordException or Aibell.Audio.AudioKeyException)
        {
            throw new InvalidDataException($"No decoder could read audio data from '{path}'.", exception);
        }
        using (decoder)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (decoder.TotalFrames <= 0 || decoder.SampleRate <= 0) throw new InvalidDataException($"The file '{path}' has no audio this player can measure.");
            TimeSpan duration = TimeSpan.FromSeconds((double)decoder.TotalFrames / decoder.SampleRate);
            Aibell.Audio.AudioTags tags = decoder is Aibell.Audio.IAudioTagSource source ? source.Tags : Aibell.Audio.AudioTags.Empty;
            return new MediaMetadata(
                EmptyToNull(tags.Title) ?? Path.GetFileNameWithoutExtension(path),
                EmptyToNull(tags.Artist),
                EmptyToNull(tags.Album),
                duration,
                Genre: EmptyToNull(tags.Genre),
                AlbumArtist: EmptyToNull(tags.AlbumArtist),
                TrackNumber: tags.TrackNumber,
                Year: tags.Year,
                BitRate: (int)Math.Round(file.Length * 8 / duration.TotalSeconds / 1000),
                Channels: decoder.Channels,
                Comment: EmptyToNull(tags.Comment),
                Composer: EmptyToNull(tags.Composer),
                DateModified: file.LastWriteTimeUtc,
                DiscNumber: tags.DiscNumber,
                SampleRate: decoder.SampleRate,
                FileSize: file.Length);
        }
    }

    // ATL does not know SPC files; the emulator's own parser reads the ID666 and xid6 tags.
    private static MediaMetadata ReadSpc(string path, CancellationToken cancellationToken)
    {
        FileInfo file = new(path);
        Aibell.Audio.Spc.SpcFile spc;
        using (FileStream stream = file.OpenRead()) spc = Aibell.Audio.Spc.SpcFile.Open(stream);
        cancellationToken.ThrowIfCancellationRequested();
        return SpcMetadata.From(spc, file.LastWriteTimeUtc, file.Length, Path.GetFileNameWithoutExtension(path));
    }

    // One SPC inside an RSN archive (a RAR file); the location's query names it.
    private static MediaMetadata ReadRsn(Uri location, string path, CancellationToken cancellationToken)
    {
        // A location that is not an RSN track location leaves the entry name empty, which selects the archive's first track.
        if (!Aibell.Audio.Spc.RsnArchive.TryParseLocation(location, out _, out string entryName)) entryName = "";
        FileInfo file = new(path);
        byte[] bytes;
        string name;
        int number;
        using (FileStream stream = file.OpenRead()) bytes = Aibell.Audio.Spc.RsnArchive.ReadTrack(stream, entryName, out name, out number);
        cancellationToken.ThrowIfCancellationRequested();
        var spc = Aibell.Audio.Spc.SpcFile.Parse(bytes);
        return SpcMetadata.From(spc, file.LastWriteTimeUtc, file.Length, Path.GetFileNameWithoutExtension(name), Path.GetFileNameWithoutExtension(path), number);
    }

    private static string? EmptyToNull(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
