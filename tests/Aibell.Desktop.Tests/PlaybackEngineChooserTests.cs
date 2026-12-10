using Aibell.Application.Settings;
using Aibell.Desktop.Services;
using Aibell.Infrastructure.Settings;
using NUnit.Framework;

namespace Aibell.Desktop.Tests;

[TestFixture]
public sealed class PlaybackEngineChooserTests
{
    private string directory = null!;
    private string SettingsPath => Path.Combine(directory, "settings.json");
    private string LogPath => Path.Combine(directory, "logs", "playback.log");

    [SetUp] public void SetUp() { directory = Path.Combine(Path.GetTempPath(), "aibell-engine-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory); }

    [TearDown] public void TearDown() { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }

    private async Task Save(PlaybackEngineKind kind)
    {
        using JsonApplicationSettingsStore store = new(SettingsPath);
        await store.SaveAsync(ApplicationPreferences.Default with { PlaybackEngine = kind });
    }

    // The preferred player is PipeWire on Linux; on a machine without a PipeWire daemon (a CI runner) the chooser rightly falls back.
    private static void RequirePreferredPlayer()
    {
        if (!PlaybackEngineChooser.IsAvailable(PlaybackEngineDefaults.Preferred, out string? problem))
            Assert.Ignore("The preferred player cannot run here: " + problem);
    }

    private static bool Available(PlaybackEngineKind kind, out string? problem) { problem = null; return true; }

    private static bool Unavailable(PlaybackEngineKind kind, out string? problem) { problem = $"no {kind} device"; return false; }

    private static PlaybackEngineChooser.Availability OnlyAvailable(PlaybackEngineKind available) =>
        (PlaybackEngineKind kind, out string? problem) =>
        {
            problem = kind == available ? null : $"no {kind} device";
            return kind == available;
        };

    // The Linux outputs only survive loading the settings on Linux, and WASAPI only elsewhere.
    private static (PlaybackEngineKind Chosen, PlaybackEngineKind Fallback)? FallbackPair() =>
        OperatingSystem.IsLinux() ? (PlaybackEngineKind.PipeWire, PlaybackEngineKind.Alsa) : null;

    [Test]
    public async Task SavedSoundFont_IsReadFromTheSettings()
    {
        string bank = Path.Combine(directory, "bank.sf2");
        using (JsonApplicationSettingsStore store = new(SettingsPath)) await store.SaveAsync(ApplicationPreferences.Default with { SoundFontPath = bank });

        Assert.That(PlaybackEngineChooser.SavedSoundFont(SettingsPath), Is.EqualTo(bank));
        Assert.That(PlaybackEngineChooser.SavedSoundFont(Path.Combine(directory, "none.json")), Is.Null);
    }

    [Test]
    public void Offered_ListsTheOutputsOfThisSystem() =>
        Assert.That(PlaybackEngineChooser.Offered, Is.EqualTo(OperatingSystem.IsLinux()
            ? new[] { PlaybackEngineKind.PipeWire, PlaybackEngineKind.Alsa }
            : new[] { PlaybackEngineKind.Wasapi }));

    [Test]
    public async Task Choose_SavedPlayerThatIsAvailable_IsUsed()
    {
        PlaybackEngineKind saved = PlaybackEngineChooser.Offered[^1];
        await Save(saved);

        Assert.That(PlaybackEngineChooser.Choose(SettingsPath, directory, Available), Is.EqualTo(saved));
        Assert.That(File.Exists(LogPath), Is.False);
    }

    [Test]
    public async Task Choose_SavedPlayerThatCannotRun_FallsBackToTheOtherOutputAndLogsWhy()
    {
        if (FallbackPair() is not var (chosen, fallback)) { Assert.Ignore("Only Linux has a second output to fall back to."); return; }
        await Save(chosen);

        Assert.That(PlaybackEngineChooser.Choose(SettingsPath, directory, OnlyAvailable(fallback)), Is.EqualTo(fallback));
        Assert.That(File.ReadAllText(LogPath), Does.Contain("Using ALSA because PipeWire is unavailable").And.Contain("no PipeWire device"));
        using JsonApplicationSettingsStore store = new(SettingsPath);
        Assert.That((await store.LoadAsync()).PlaybackEngine, Is.EqualTo(chosen), "the saved choice is left as the user made it");
    }

    [Test]
    public async Task Choose_NoPlayerCanRun_KeepsTheSavedOneAndLogsWhy()
    {
        PlaybackEngineKind saved = PlaybackEngineChooser.Offered[0];
        await Save(saved);

        Assert.That(PlaybackEngineChooser.Choose(SettingsPath, directory, Unavailable), Is.EqualTo(saved));
        Assert.That(File.ReadAllText(LogPath), Does.Contain("No player can run here").And.Contain($"no {saved} device"));
    }

    [Test]
    public void Choose_NoSettingsFile_UsesThePreferredPlayer()
    {
        RequirePreferredPlayer();
        // With nothing chosen, the platform's own choice is used: PipeWire on Linux, WASAPI on Windows.
        Assert.That(PlaybackEngineChooser.Choose(SettingsPath, directory, Available), Is.EqualTo(PlaybackEngineDefaults.Preferred));
    }

    [Test]
    public void Choose_CorruptSettingsFile_UsesThePreferredPlayer()
    {
        RequirePreferredPlayer();
        File.WriteAllText(SettingsPath, "{ this is not json");

        Assert.That(PlaybackEngineChooser.Choose(SettingsPath, directory, Available), Is.EqualTo(PlaybackEngineDefaults.Preferred));
    }

    [Test]
    public async Task Choose_UnwritableLogFolder_StillFallsBack()
    {
        if (FallbackPair() is not var (chosen, fallback)) { Assert.Ignore("Only Linux has a second output to fall back to."); return; }
        await Save(chosen);
        string blocker = Path.Combine(directory, "not-a-folder");
        File.WriteAllText(blocker, "a file where the profile folder should be");

        // The reason cannot be written down, but the fallback to another player still happens.
        PlaybackEngineKind result = PlaybackEngineChooser.Choose(SettingsPath, blocker, OnlyAvailable(fallback));

        Assert.That(result, Is.EqualTo(fallback));
    }
}
