namespace Aibell.Application.Playback;

/// <summary>
/// Asks the user for the key of an encrypted file at <paramref name="location"/> (MP4 Common Encryption or WebM encryption).
/// <paramref name="keyId"/> is the key ID the file names, in lower-case hexadecimal, or empty when it names none. Returns the 128-bit key as
/// hexadecimal text, or null when the user declines.
/// </summary>
public delegate Task<string?> AudioKeyPrompt(Uri location, string keyId, CancellationToken cancellationToken);
