namespace Aibell.Audio;

public enum AudioContainer { Unknown, Wav, Aiff, Flac, OggVorbis, OggOpus, OggFlac, OggOther, Mp4, Midi, Spc, Asf, Dsf, Dff, Matroska, Tta }

/// <summary>Recognizes the managed decoders' formats from their first bytes.</summary>
public static class AudioSniffer
{
    /// <summary>Bytes needed to tell the formats apart.</summary>
    public const int HeadLength = 64;

    /// <summary>The size of an ID3v2 tag at the start of <paramref name="head"/> (header and footer included), or 0 when there is none.</summary>
    public static int Id3v2Length(ReadOnlySpan<byte> head)
    {
        if (head.Length < 10 || !head[..3].SequenceEqual("ID3"u8) || head[3] == 0xFF || head[4] == 0xFF) return 0;
        for (int i = 6; i < 10; i++)
        {
            if ((head[i] & 0x80) != 0) return 0;
        }
        int size = head[6] << 21 | head[7] << 14 | head[8] << 7 | head[9];
        return 10 + size + ((head[5] & 0x10) != 0 ? 10 : 0);
    }

    // The ASF Header Object GUID 75B22630-668E-11CF-A6D9-00AA0062CE6C as it is serialized.
    private static ReadOnlySpan<byte> AsfHeaderGuid => [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];

    public static AudioContainer Detect(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 4 && head[..4].SequenceEqual("MThd"u8)) return AudioContainer.Midi;
        if (head.Length >= 27 && head[..27].SequenceEqual("SNES-SPC700 Sound File Data"u8)) return AudioContainer.Spc;
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head.Slice(8, 4).SequenceEqual("RMID"u8)) return AudioContainer.Midi;
        if (head.Length >= 12 && (head[..4].SequenceEqual("RIFF"u8) || head[..4].SequenceEqual("RF64"u8)) && head.Slice(8, 4).SequenceEqual("WAVE"u8)) return AudioContainer.Wav;
        if (head.Length >= 12 && head[..4].SequenceEqual("FORM"u8) && (head.Slice(8, 4).SequenceEqual("AIFF"u8) || head.Slice(8, 4).SequenceEqual("AIFC"u8))) return AudioContainer.Aiff;
        if (head.Length >= 4 && head[..4].SequenceEqual("fLaC"u8)) return AudioContainer.Flac;
        if (head.Length >= 4 && head[..4].SequenceEqual("TTA1"u8)) return AudioContainer.Tta;
        if (head.Length >= 4 && head[..4].SequenceEqual("OggS"u8)) return DetectOgg(head);
        if (head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8)) return AudioContainer.Mp4;
        if (head.Length >= 16 && head[..16].SequenceEqual(AsfHeaderGuid)) return AudioContainer.Asf;
        if (head.Length >= 32 && head[..4].SequenceEqual("DSD "u8) && head.Slice(28, 4).SequenceEqual("fmt "u8)) return AudioContainer.Dsf;
        if (head.Length >= 16 && head[..4].SequenceEqual("FRM8"u8) && head.Slice(12, 4).SequenceEqual("DSD "u8)) return AudioContainer.Dff;
        // The EBML header element ID, which starts every Matroska and WebM file.
        if (head.Length >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3) return AudioContainer.Matroska;
        return AudioContainer.Unknown;
    }

    // The first page of an Ogg stream holds the codec's identification packet alone: 27 header bytes, the lacing table, then the packet.
    private static AudioContainer DetectOgg(ReadOnlySpan<byte> head)
    {
        if (head.Length < 28) return AudioContainer.OggOther;
        int start = 27 + head[26];
        if (start >= head.Length) return AudioContainer.OggOther;
        ReadOnlySpan<byte> packet = head[start..];
        if (packet.Length >= 7 && packet[0] == 1 && packet.Slice(1, 6).SequenceEqual("vorbis"u8)) return AudioContainer.OggVorbis;
        if (packet.Length >= 8 && packet[..8].SequenceEqual("OpusHead"u8)) return AudioContainer.OggOpus;
        if (packet.Length >= 13 && packet[0] == 0x7F && packet.Slice(1, 4).SequenceEqual("FLAC"u8) && packet.Slice(9, 4).SequenceEqual("fLaC"u8)) return AudioContainer.OggFlac;
        return AudioContainer.OggOther;
    }
}
