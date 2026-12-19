using Aibell.Application.Playback;
using Aibell.Playback.Core;
using NUnit.Framework;
using static Aibell.Playback.Core.Tests.EngineTestSupport;

namespace Aibell.Playback.Core.Tests;

/// <summary>Encrypted MP4 files, played with a key the user types in (the fixture's published test key).</summary>
[TestFixture]
public sealed class AudioKeyTests
{
    private const string KeyId = "0123456789abcdef0123456789abcdef";

    // The fixtures' published test key: the bytes 0x00, 0x11, 0x22 ... 0xff.
    private static readonly string Key = Convert.ToHexStringLower([.. Enumerable.Range(0, 16).Select(index => (byte)(index * 0x11))]);

    private static async Task<float[]> FirstFramesAsync(AudioSourceFactory factory, string fixture)
    {
        using IPcmSource source = await factory.OpenAsync(new Uri(Fixture(fixture)), 48000, CancellationToken.None);
        float[] buffer = new float[4096 * 2];
        int read = source.Read(buffer, 4096);
        return buffer.AsSpan(0, read * 2).ToArray();
    }

    [Test]
    public async Task TheRightKey_PlaysTheSameAudioAsTheClearFile_AndIsNotAskedForAgain()
    {
        List<string> asked = [];
        AudioKeyPrompt prompt = (_, keyId, _) =>
        {
            asked.Add(keyId);
            // Spaces, dashes and capitals, as people paste keys.
            return Task.FromResult<string?>($"{Key[..8].ToUpperInvariant()} {Key[8..16]}-{Key[16..]}");
        };
        using HttpClient client = new();
        AudioSourceFactory factory = new(client, keyPrompt: prompt);
        float[] clear = await FirstFramesAsync(new AudioSourceFactory(client), "mp4-encrypted/aac.m4a");

        float[] decrypted = await FirstFramesAsync(factory, "mp4-encrypted/aac-cenc-ffmpeg.m4a");
        await FirstFramesAsync(factory, "mp4-encrypted/aac-cenc-ffmpeg.m4a");

        Assert.That(decrypted, Is.EqualTo(clear));
        Assert.That(asked, Is.EqualTo(new[] { KeyId }), "asked once, for the file's key ID");
    }

    [Test]
    public async Task SomethingThatIsNotAKey_IsAskedForAgain()
    {
        Queue<string?> answers = new(["not a key", Key]);
        int asked = 0;
        AudioKeyPrompt prompt = (_, _, _) =>
        {
            asked++;
            return Task.FromResult(answers.Dequeue());
        };
        using HttpClient client = new();
        float[] frames = await FirstFramesAsync(new AudioSourceFactory(client, keyPrompt: prompt), "mp4-encrypted/aac-cenc-ffmpeg.m4a");
        Assert.That(asked, Is.EqualTo(2));
        Assert.That(frames.Max(Math.Abs), Is.GreaterThan(0.01f));
    }

    [Test]
    public async Task DecliningToGiveAKey_RefusesTheFile()
    {
        AudioKeyPrompt prompt = (_, _, _) => Task.FromResult<string?>(null);
        using HttpClient client = new();
        await Assert.ThatAsync(() => new AudioSourceFactory(client, keyPrompt: prompt).OpenAsync(new Uri(Fixture("mp4-encrypted/aac-cenc-ffmpeg.m4a")), 48000, CancellationToken.None),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("no key was given"));
    }
}
