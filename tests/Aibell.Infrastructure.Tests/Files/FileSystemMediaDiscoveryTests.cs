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
}
