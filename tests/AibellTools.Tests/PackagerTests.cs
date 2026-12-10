using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NUnit.Framework;

namespace AibellTools.Tests;

[TestFixture]
public sealed class PackagerTests
{
    private const string Revision = "abc1230000000000000000000000000000000000";
    private static readonly string HostRid = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
    private static readonly string[] TestRids = OperatingSystem.IsWindows() ? ["win-x64"] : ["linux-x64", "win-x64"];

    private TempFolder folder = null!;
    private string source = "", cache = "", license = "";

    [SetUp]
    public void Create()
    {
        folder = new TempFolder();
        source = folder.Combine("publish");
        Directory.CreateDirectory(source);
        cache = folder.Combine("nuget");
        string package = Path.Combine(cache, "example", "2.0.0", "example.2.0.0.nupkg");
        Directory.CreateDirectory(Path.GetDirectoryName(package)!);
        using (ZipArchive archive = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            Add(archive, "Example.nuspec", "<package><metadata><authors>Synthetic Author</authors><license type=\"file\">LICENSE.txt</license></metadata></package>");
            Add(archive, "LICENSE.txt", "Synthetic dependency license");
        }
        license = folder.Combine("LICENSE");
        File.WriteAllText(license, "Synthetic license fixture");
    }

    [TearDown]
    public void Remove() => folder.Dispose();

    private static void Add(ZipArchive archive, string name, string text)
    {
        using StreamWriter writer = new(archive.CreateEntry(name).Open());
        writer.Write(text);
    }

    private void Fixture(string rid)
    {
        foreach (string path in Directory.EnumerateFileSystemEntries(source)) { if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path); }
        bool windows = rid.StartsWith("win-", StringComparison.Ordinal);
        string host = Path.Combine(source, windows ? "Aibell.Desktop.exe" : "Aibell.Desktop");
        File.WriteAllBytes(host, windows ? "MZfixture"u8.ToArray() : [0x7F, (byte)'E', (byte)'L', (byte)'F', .. "fixture"u8]);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(host, (UnixFileMode)0x1ED);
        File.WriteAllText(Path.Combine(source, windows ? "coreclr.dll" : "libcoreclr.so"), "runtime fixture");
        File.WriteAllText(Path.Combine(source, "Aibell.Desktop.dll"), "managed fixture");
        File.WriteAllText(Path.Combine(source, "Aibell.Desktop.deps.json"),
            "{\"runtimeTarget\":{\"name\":\".NETCoreApp,Version=v10.0/" + rid + "\"},\"libraries\":{\"Aibell.Desktop/1.0.0\":{\"type\":\"project\"},\"Example/2.0.0\":{\"type\":\"package\",\"sha512\":\"fixture\"}}}");
        File.WriteAllText(Path.Combine(source, "Aibell.Desktop.runtimeconfig.json"), "{\"runtimeOptions\":{\"includedFrameworks\":[{\"name\":\"Microsoft.NETCore.App\",\"version\":\"10.0.12\"}]}}");
    }

    private (string Archive, string Checksum) Package(string? rid = null, string? output = null, string revision = Revision) =>
        Packager.Package(source, output ?? folder.Combine("packages"), rid ?? HostRid, revision, false, license, cache);

    private string Extract(string archive, string name)
    {
        string destination = folder.Combine(name);
        Directory.CreateDirectory(destination);
        if (archive.EndsWith(".zip", StringComparison.Ordinal)) ZipFile.ExtractToDirectory(archive, destination);
        else
        {
            using GZipStream gzip = new(File.OpenRead(archive), CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gzip, destination, overwriteFiles: false);
        }
        return Directory.GetDirectories(destination).Single();
    }

    private static JsonDocument Manifest(string candidate) => JsonDocument.Parse(File.ReadAllText(Path.Combine(candidate, "candidate-manifest.json")));

    private static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    [Test]
    public void Package_ArchivesRoundTripManifestHashesDependenciesAndTheExecuteBit()
    {
        foreach (string rid in TestRids)
        {
            Fixture(rid);
            Dictionary<string, byte[]> original = Directory.GetFiles(source).ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes);

            (string archive, string checksum) = Package(rid, folder.Combine(rid));

            Assert.That(File.ReadAllText(checksum).Split(' ')[0], Is.EqualTo(Sha(archive)), rid);
            string candidate = Extract(archive, "extracted-" + rid);
            using JsonDocument manifest = Manifest(candidate);
            JsonElement root = manifest.RootElement;
            Assert.That(root.GetProperty("revision").GetString(), Is.EqualTo(Revision));
            Assert.That(root.GetProperty("rid").GetString(), Is.EqualTo(rid));
            Assert.That(root.TryGetProperty("libVlcBundled", out _), Is.False);
            Assert.That(root.GetProperty("sourceDirty").GetBoolean(), Is.False);
            foreach (JsonElement entry in root.GetProperty("files").EnumerateArray())
            {
                string payload = Path.Combine(candidate, entry.GetProperty("path").GetString()!);
                Assert.That(new FileInfo(payload).Length, Is.EqualTo(entry.GetProperty("bytes").GetInt64()));
                Assert.That(Sha(payload), Is.EqualTo(entry.GetProperty("sha256").GetString()));
            }
            foreach ((string name, byte[] contents) in original)
            {
                Assert.That(File.ReadAllBytes(Path.Combine(candidate, name)), Is.EqualTo(contents));
                Assert.That(File.ReadAllBytes(Path.Combine(source, name)), Is.EqualTo(contents), "the input is never modified");
            }
            using JsonDocument inventory = JsonDocument.Parse(File.ReadAllText(Path.Combine(candidate, "dependency-inventory.json")));
            JsonElement dependency = inventory.RootElement.EnumerateArray().Single(item => item.GetProperty("name").GetString() == "Example");
            Assert.That(dependency.GetProperty("license").GetProperty("value").GetString(), Is.EqualTo("LICENSE.txt"));
            string notice = dependency.GetProperty("noticeFiles")[0].GetString()!;
            Assert.That(File.ReadAllText(Path.Combine(candidate, notice)), Is.EqualTo("Synthetic dependency license"));
            if (rid.StartsWith("linux-", StringComparison.Ordinal) && !OperatingSystem.IsWindows())
            {
                Assert.That(File.GetUnixFileMode(Path.Combine(candidate, "Aibell.Desktop")) & UnixFileMode.UserExecute, Is.EqualTo(UnixFileMode.UserExecute));
                using GZipStream gzip = new(File.OpenRead(archive), CompressionMode.Decompress);
                using TarReader reader = new(gzip);
                TarEntry? entry;
                while ((entry = reader.GetNextEntry()) is not null)
                {
                    Assert.That(entry.EntryType, Is.EqualTo(TarEntryType.RegularFile));
                    Assert.That((entry.Uid, entry.Gid, entry.ModificationTime), Is.EqualTo((0, 0, DateTimeOffset.UnixEpoch)));
                }
            }
        }
    }

    [Test]
    public void Package_CandidateText_SaysNoOtherPlayerIsNeeded()
    {
        Fixture(HostRid);

        string candidate = Extract(Package().Archive, "extracted-candidate");

        Assert.That(File.ReadAllText(Path.Combine(candidate, "CANDIDATE.txt")), Does.Contain("needs no\nother media player").And.Not.Contain("VLC"));
        Assert.That(Directory.Exists(Path.Combine(candidate, "dependency-notices", "LibVLC")), Is.False);
    }

    [TestCase("library.db")]
    [TestCase("settings.json")]
    [TestCase("song.flac")]
    [TestCase(".secret")]
    [TestCase("nested/profile.db")]
    public void Package_RejectsProfilesMediaAndHiddenFiles_WithoutOutput(string name)
    {
        Fixture(HostRid);
        string extra = Path.Combine(source, name);
        Directory.CreateDirectory(Path.GetDirectoryName(extra)!);
        File.WriteAllText(extra, "private fixture");

        Assert.Throws<PackagingException>(() => Package());

        Assert.That(Directory.Exists(folder.Combine("packages")), Is.False);
    }

    [Test]
    public void Package_RejectsSymbolicLinksInThePublishFolder()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Symbolic links need a privileged account on Windows.");
        Fixture(HostRid);
        File.CreateSymbolicLink(Path.Combine(source, "linked.dll"), license);

        Assert.Throws<PackagingException>(() => Package());
    }

    [Test]
    public void Package_WrongRidIncompleteRuntimeAndUnsafeRevision_AreRejected()
    {
        Fixture(HostRid);
        Assert.Throws<PackagingException>(() => Package(HostRid == "win-x64" ? "linux-x64" : "win-x64"));
        Assert.Throws<PackagingException>(() => Package("linux-x64", revision: "../../unsafe"));
        File.WriteAllText(Path.Combine(source, "Aibell.Desktop.runtimeconfig.json"), "{\"runtimeOptions\":{\"framework\":{\"name\":\"Microsoft.NETCore.App\"}}}");
        Assert.Throws<PackagingException>(() => Package());
    }

    [Test]
    public void Package_IsDeterministic_NeverOverwritesAndNeverPackagesItself()
    {
        Fixture(HostRid);

        (string first, _) = Package(output: folder.Combine("first"));
        (string second, _) = Package(output: folder.Combine("second"));

        Assert.That(File.ReadAllBytes(first), Is.EqualTo(File.ReadAllBytes(second)));
        Assert.Throws<IOException>(() => Package(output: folder.Combine("first")));
        Assert.That(File.ReadAllBytes(first), Is.EqualTo(File.ReadAllBytes(second)));
        Assert.Throws<PackagingException>(() => Package(output: Path.Combine(source, "packages")));
    }
}
