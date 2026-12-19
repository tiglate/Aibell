using NUnit.Framework;
using Aibell.Infrastructure.Files;

namespace Aibell.Infrastructure.Tests.Files;

public class FileSystemMediaDiscoveryTests
{
    private static readonly string[] Files = ["a.ogg", "b.oga", "c.opus", "notes.txt"];
    private static readonly string[] AudioFiles = ["a.ogg", "b.oga", "c.opus"];

    [Test]
    public async Task OggAudioFiles_AreFound_WhicheverOggExtensionTheyUse()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("aibell-discovery-");
        try
        {
            foreach (string name in Files) await File.WriteAllBytesAsync(Path.Combine(directory.FullName, name), [0]);
            List<string> found = [];
            await foreach (Uri file in new FileSystemMediaDiscovery().DiscoverAsync([directory.FullName])) found.Add(Path.GetFileName(file.LocalPath));
            Assert.That(found, Is.EquivalentTo(AudioFiles));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestCase("a.caf")]
    [TestCase("b.au")]
    [TestCase("c.snd")]
    [TestCase("d.qcp")]
    [TestCase("e.3g2")]
    [TestCase("f.latm")]
    [TestCase("g.loas")]
    [TestCase("h.mp2")]
    [TestCase("i.rf64")]
    public async Task FormatsLibaibellAdded_AreFound(string name)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("aibell-discovery-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, name), [0]);
            List<string> found = [];
            await foreach (Uri file in new FileSystemMediaDiscovery().DiscoverAsync([directory.FullName])) found.Add(Path.GetFileName(file.LocalPath));
            Assert.That(found, Is.EqualTo(new[] { name }));
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
