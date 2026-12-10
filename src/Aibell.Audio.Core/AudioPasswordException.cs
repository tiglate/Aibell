namespace Aibell.Audio;

/// <summary>
/// Thrown when a password-protected file is opened without its password (<see cref="WrongPassword"/> false) or with one that does not decode it
/// (true). It is not a <see cref="NotSupportedException"/>, so callers that try one decoder after another let it through to whoever can ask the
/// user.
/// </summary>
public sealed class AudioPasswordException : Exception
{
    public AudioPasswordException()
        : this(false)
    {
    }

    public AudioPasswordException(string message)
        : base(message)
    {
    }

    public AudioPasswordException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public AudioPasswordException(bool wrongPassword)
        : base(wrongPassword ? "The password does not decode this file." : "This file is password-protected.")
    {
        WrongPassword = wrongPassword;
    }

    /// <summary>True when a password was given but does not decode the file.</summary>
    public bool WrongPassword { get; }
}
