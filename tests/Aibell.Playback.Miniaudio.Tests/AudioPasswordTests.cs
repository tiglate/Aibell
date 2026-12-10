using Aibell.Application.Playback;
using Aibell.Playback.Core;
using NUnit.Framework;
using static Aibell.Playback.Miniaudio.Tests.EngineTestSupport;

namespace Aibell.Playback.Miniaudio.Tests;

/// <summary>
/// The player asks for the password of a protected TTA file (tta/protected_utf8.tta, password "Café-π", made by the TTA tests' encoder and checked
/// against FFmpeg), asks again after a wrong one, and remembers one that worked.
/// </summary>
public class AudioPasswordTests
{
    private const string Password = "Café-π";
    private static readonly bool[] FirstAsk = [false];
    private static readonly bool[] AskedAgain = [false, true];

    private sealed class Prompt(params string?[] answers)
    {
        private int next;

        public List<bool> Asked { get; } = [];

        public Task<string?> AskAsync(Uri location, bool previousWasWrong, CancellationToken cancellationToken)
        {
            Asked.Add(previousWasWrong);
            return Task.FromResult(answers[Math.Min(next++, answers.Length - 1)]);
        }
    }

    private static float Peak(IPcmSource source)
    {
        float[] buffer = new float[2 * 4410];
        Assert.That(source.Read(buffer, 4410), Is.EqualTo(4410));
        return buffer.Max(Math.Abs);
    }

    [Test]
    public async Task ProtectedFile_PlaysWithThePasswordGiven_AndIsNotAskedForAgain()
    {
        Prompt prompt = new(Password);
        using HttpClient client = new();
        AudioSourceFactory factory = new(client, passwordPrompt: prompt.AskAsync);
        Uri location = new(Fixture("tta/protected_utf8.tta"));
        using (IPcmSource source = await factory.OpenAsync(location, 44100, CancellationToken.None))
            Assert.That(Peak(source), Is.GreaterThan(0.1f));
        using (IPcmSource again = await factory.OpenAsync(location, 44100, CancellationToken.None))
            Assert.That(Peak(again), Is.GreaterThan(0.1f));
        Assert.That(prompt.Asked, Is.EqualTo(FirstAsk));
    }

    [Test]
    public async Task WrongPassword_AsksAgain()
    {
        Prompt prompt = new("cafe", Password);
        using HttpClient client = new();
        using IPcmSource source = await new AudioSourceFactory(client, passwordPrompt: prompt.AskAsync)
            .OpenAsync(new Uri(Fixture("tta/protected_utf8.tta")), 44100, CancellationToken.None);
        Assert.That(Peak(source), Is.GreaterThan(0.1f));
        Assert.That(prompt.Asked, Is.EqualTo(AskedAgain));
    }

    [Test]
    public async Task DecliningToGiveAPassword_SaysSo()
    {
        Prompt prompt = new((string?)null);
        using HttpClient client = new();
        AudioSourceFactory factory = new(client, passwordPrompt: prompt.AskAsync);
        await Assert.ThatAsync(() => factory.OpenAsync(new Uri(Fixture("tta/protected_utf8.tta")), 44100, CancellationToken.None),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("no password was given"));
        AudioSourceFactory silent = new(client);
        await Assert.ThatAsync(() => silent.OpenAsync(new Uri(Fixture("tta/protected_utf8.tta")), 44100, CancellationToken.None),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("password-protected"));
    }

    [Test]
    public async Task UnprotectedFile_IsNotAskedAbout()
    {
        Prompt prompt = new(Password);
        using HttpClient client = new();
        using IPcmSource source = await new AudioSourceFactory(client, passwordPrompt: prompt.AskAsync)
            .OpenAsync(new Uri(Fixture("tta/stereo_44k_s16.tta")), 44100, CancellationToken.None);
        Assert.That(source, Is.InstanceOf<ManagedPcmSource>());
        Assert.That(prompt.Asked, Is.Empty);
    }
}
