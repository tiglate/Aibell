using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AibellTools;

/// <summary>Creates auditable candidate archives (not releases) from a self-contained publish folder.</summary>
internal static partial class Packager
{
    internal static readonly string[] Rids = ["linux-x64", "win-x64"];
    private static readonly string[] NoticeWords = ["license", "notice", "copying"];
    private static readonly string[] JsonFiles = ["Aibell.Desktop.deps.json", "Aibell.Desktop.runtimeconfig.json"];
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int Run(string[] args)
    {
        string root = RepositoryRoot.Find();
        Options options = new(args, new HashSet<string>(), new HashSet<string> { "--rid", "--publish-dir", "--output" });
        string rid = options.Value("--rid") ?? throw new ToolException("--rid is required.");
        (_, string revision, _) = RepositoryRoot.Run("git", ["rev-parse", "HEAD"], root);
        (_, string status, _) = RepositoryRoot.Run("git", ["status", "--porcelain", "--untracked-files=normal"], root);
        try
        {
            (string archive, string checksum) = Package(Path.GetFullPath(options.Value("--publish-dir") ?? Path.Combine(root, "artifacts", rid)),
                Path.GetFullPath(options.Value("--output") ?? Path.Combine(root, "artifacts/packages")), rid, revision.Trim(), status.Trim().Length > 0,
                Path.Combine(root, "LICENSE"), null);
            Console.WriteLine(archive);
            Console.WriteLine(checksum);
            return 0;
        }
        catch (Exception exception) when (exception is PackagingException or IOException or KeyNotFoundException or JsonException or InvalidDataException or System.Xml.XmlException)
        {
            throw new ToolException(exception.Message, exception);
        }
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new PackagingException(message);
    }

    private static bool Executable(string path) => !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    private static bool Regular(string path) => File.Exists(path) && !RepositoryRoot.IsLink(path) && !new FileInfo(path).Attributes.HasFlag(FileAttributes.Device);

    internal static List<string> PayloadFiles(string source, string rid)
    {
        Require(Directory.Exists(source) && !RepositoryRoot.IsLink(source), "Publish input must be an ordinary directory.");
        bool windows = rid.StartsWith("win-", StringComparison.Ordinal);
        HashSet<string> hosts = windows ? ["Aibell.Desktop.exe", "createdump.exe"] : ["Aibell.Desktop", "createdump"];
        List<string> files = [];
        foreach (string path in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(source, path).Replace('\\', '/');
            Require(!RepositoryRoot.IsLink(path) && !relative.Split('/').Any(part => part.StartsWith('.')), $"Hidden files and symbolic links are not publish payload: {relative}");
            if (Directory.Exists(path)) continue;
            Require(Regular(path), $"Only regular publish files are allowed: {relative}");
            string extension = Path.GetExtension(path).ToLowerInvariant();
            bool allowed = extension is ".dll" or ".so" or ".pdb" || JsonFiles.Contains(relative) || hosts.Contains(relative);
            Require(allowed, $"Unexpected publish file (profiles, media and runtime downloads do not belong here): {relative}");
            files.Add(path);
        }
        HashSet<string> present = files.Select(path => Path.GetRelativePath(source, path).Replace('\\', '/')).ToHashSet();
        string[] required = windows ? ["Aibell.Desktop.dll", .. JsonFiles, "Aibell.Desktop.exe", "coreclr.dll"] : ["Aibell.Desktop.dll", .. JsonFiles, "Aibell.Desktop", "libcoreclr.so"];
        string[] missing = [.. required.Where(name => !present.Contains(name))];
        Require(missing.Length == 0, "Incomplete self-contained publish: " + string.Join(", ", missing.Order(StringComparer.Ordinal)));
        string host = Path.Combine(source, windows ? "Aibell.Desktop.exe" : "Aibell.Desktop");
        byte[] magic = new byte[4];
        using (FileStream stream = File.OpenRead(host)) _ = stream.Read(magic);
        Require(windows ? magic[0] == 'M' && magic[1] == 'Z' : magic[0] == 0x7F && magic[1] == 'E' && magic[2] == 'L' && magic[3] == 'F', "The application host does not match the requested platform.");
        Require(windows || OperatingSystem.IsWindows() || (File.GetUnixFileMode(host) & UnixFileMode.UserExecute) != 0, "The Linux application host must be executable.");
        return files;
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]+$")]
    private static partial Regex SafeName();

    [GeneratedRegex(@"^[A-Za-z0-9_.+-]+$")]
    private static partial Regex SafeVersion();

    internal static List<Dictionary<string, object?>> DependencyNotices(JsonElement libraries, string cache, string stage)
    {
        List<Dictionary<string, object?>> inventory = [];
        foreach (JsonProperty library in libraries.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            int split = library.Name.LastIndexOf('/');
            string name = library.Name[..split], version = library.Name[(split + 1)..];
            string? type = library.Value.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
            Dictionary<string, object?> item = new()
            {
                ["name"] = name,
                ["version"] = version,
                ["type"] = type,
                ["sha512"] = library.Value.TryGetProperty("sha512", out JsonElement hash) ? hash.GetString() : null
            };
            inventory.Add(item);
            if (type is not ("package" or "runtimepack")) continue;
            string packageName = name.StartsWith("runtimepack.", StringComparison.Ordinal) ? name["runtimepack.".Length..] : name;
            Require(SafeName().IsMatch(packageName) && SafeVersion().IsMatch(version), "Unsafe package identity in dependency graph.");
            string archivePath = Path.Combine(cache, packageName.ToLowerInvariant(), version.ToLowerInvariant(), $"{packageName.ToLowerInvariant()}.{version.ToLowerInvariant()}.nupkg");
            Require(File.Exists(archivePath), $"Restore the package before collecting its notice metadata: {library.Name}");
            string destination = Path.Combine(stage, "dependency-notices", packageName, version);
            Directory.CreateDirectory(destination);
            using ZipArchive package = ZipFile.OpenRead(archivePath);
            List<ZipArchiveEntry> specs = [.. package.Entries.Where(entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal))];
            Require(specs.Count == 1 && specs[0].Length <= 1024 * 1024, $"Invalid package metadata: {library.Name}");
            byte[] metadata = ReadEntry(specs[0]);
            File.WriteAllBytes(Path.Combine(destination, "package.nuspec"), metadata);
            XElement spec = XDocument.Parse(Encoding.UTF8.GetString(metadata).TrimStart('﻿')).Root!;
            XElement? license = spec.Descendants().FirstOrDefault(element => element.Name.LocalName == "license");
            string? licenseType = (string?)license?.Attribute("type");
            item["license"] = license is null ? null : new Dictionary<string, string?> { ["type"] = licenseType, ["value"] = license.Value };
            item["licenseUrl"] = spec.Descendants().FirstOrDefault(element => element.Name.LocalName == "licenseUrl")?.Value;
            item["authors"] = spec.Descendants().FirstOrDefault(element => element.Name.LocalName == "authors")?.Value;
            if (licenseType == "file") Require(package.Entries.Any(entry => entry.FullName == license!.Value), $"Declared license file is missing from package: {library.Name}");
            List<string> notices = [];
            foreach (ZipArchiveEntry entry in package.Entries)
            {
                bool declared = licenseType == "file" && entry.FullName == license!.Value;
                string extension = Path.GetExtension(entry.FullName).ToLowerInvariant();
                if (entry.FullName.EndsWith('/') || (!declared && extension is not ("" or ".txt" or ".md" or ".html"))) continue;
                string fileName = Path.GetFileName(entry.FullName).ToLowerInvariant();
                if (!declared && !NoticeWords.Any(fileName.Contains)) continue;
                Require(!Path.IsPathRooted(entry.FullName) && !entry.FullName.Contains(':') && !entry.FullName.Split('/').Contains("..") && !entry.FullName.Contains('\\') && entry.Length <= 4 * 1024 * 1024,
                    $"Invalid notice path or size in package: {library.Name}");
                string target = Path.Combine(destination, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, ReadEntry(entry));
                notices.Add(Path.GetRelativePath(stage, target).Replace('\\', '/'));
            }
            item["noticeFiles"] = notices;
        }
        return inventory;
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using MemoryStream copy = new();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex FullSha();

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.-]+)?$")]
    private static partial Regex SafeAppVersion();

    internal static (string Archive, string Checksum) Package(string source, string output, string rid, string revision, bool dirty, string licensePath,
        string? packageCache)
    {
        Require(Rids.Contains(rid) && FullSha().IsMatch(revision), "Use a supported RID and a full lowercase Git commit SHA.");
        bool windows = rid.StartsWith("win-", StringComparison.Ordinal);
        Require(!RepositoryRoot.IsLink(source), "Publish input must not be a symbolic link.");
        source = Path.GetFullPath(source);
        output = Path.GetFullPath(output);
        Require(output != source && !output.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.Ordinal), "Archive output must be outside the publish input.");
        List<string> files = PayloadFiles(source, rid);
        using JsonDocument depsDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(source, "Aibell.Desktop.deps.json")));
        JsonElement deps = depsDocument.RootElement;
        string runtimeTarget = deps.GetProperty("runtimeTarget").GetProperty("name").GetString() ?? "";
        Require(runtimeTarget.EndsWith("/" + rid, StringComparison.Ordinal), "Publish dependency graph does not match the requested RID.");
        using JsonDocument runtimeDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(source, "Aibell.Desktop.runtimeconfig.json")));
        bool selfContained = runtimeDocument.RootElement.GetProperty("runtimeOptions").TryGetProperty("includedFrameworks", out JsonElement included)
            && included.EnumerateArray().Any(framework => framework.TryGetProperty("name", out JsonElement n) && n.GetString() == "Microsoft.NETCore.App");
        Require(selfContained, "Publish must include the self-contained .NET runtime.");
        string[] versions = [.. deps.GetProperty("libraries").EnumerateObject().Where(item => item.Name.StartsWith("Aibell.Desktop/", StringComparison.Ordinal)).Select(item => item.Name["Aibell.Desktop/".Length..])];
        Require(versions.Length == 1 && SafeAppVersion().IsMatch(versions[0]), "Cannot determine a safe compiled application version.");
        string version = versions[0];
        string candidate = $"aibell-{version.Split('+')[0]}-dev.{revision[..12]}" + (dirty ? ".dirty" : "") + $"-{rid}";
        string archiveName = candidate + (windows ? ".zip" : ".tar.gz");
        Directory.CreateDirectory(output);
        string archive = Path.Combine(output, archiveName), checksum = Path.Combine(output, archiveName + ".sha256");
        if (File.Exists(archive) || File.Exists(checksum)) throw new IOException("Candidate output already exists; choose a fresh output directory.");
        List<string> created = [];
        string temporary = Path.Combine(output, ".aibell-package-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            string stage = Path.Combine(temporary, candidate);
            Directory.CreateDirectory(stage);
            foreach (string path in files)
            {
                string destination = Path.Combine(stage, Path.GetRelativePath(source, path));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(path, destination);
                SetMode(destination, Executable(path));
            }
            File.Copy(licensePath, Path.Combine(stage, "LICENSE"));
            string opusNotice = Path.Combine(Path.GetDirectoryName(licensePath)!, "external", "libaibell", "src", "Aibell.Audio.Opus", "COPYING.Opus");
            if (File.Exists(opusNotice)) File.Copy(opusNotice, Path.Combine(stage, "COPYING.Opus"));
            string rarNotice = Path.Combine(Path.GetDirectoryName(licensePath)!, "external", "libaibell", "src", "Aibell.Archive.Rar", "COPYING.Rar");
            if (File.Exists(rarNotice)) File.Copy(rarNotice, Path.Combine(stage, "COPYING.Rar"));
            string alacDirectory = Path.Combine(Path.GetDirectoryName(licensePath)!, "external", "libaibell", "src", "Aibell.Audio.Alac");
            if (File.Exists(Path.Combine(alacDirectory, "LICENSE.Alac"))) File.Copy(Path.Combine(alacDirectory, "LICENSE.Alac"), Path.Combine(stage, "LICENSE.Alac"));
            if (File.Exists(Path.Combine(alacDirectory, "NOTICE"))) File.Copy(Path.Combine(alacDirectory, "NOTICE"), Path.Combine(stage, "NOTICE.Alac"));
            File.WriteAllText(Path.Combine(stage, "CANDIDATE.txt"),
                "Aibell candidate build — not a signed release or installer.\n" +
                $"Revision: {revision}\nCompiled application version: {version}\nRID: {rid}\n" +
                $"Source worktree dirty: {(dirty ? "True" : "False")}\n\n" +
                "The .NET runtime is included. Aibell decodes and plays audio itself and needs no\n" +
                "other media player: PipeWire or ALSA on Linux, WASAPI on Windows.\n" +
                "Run Aibell.Desktop (Linux) or Aibell.Desktop.exe (Windows).\n" +
                "To isolate evaluation, set AIBELL_DATA_DIRECTORY to an absolute temporary\n" +
                "directory. No user profile or media is included in this archive.\n\n" +
                "Signing, installers, native runtime distribution, full third-party notice\n" +
                "review and release acceptance remain open gates. LICENSE\n" +
                "covers the project. dependency-notices/ retains available NuGet license/notice\n" +
                "files and metadata. dependency-inventory.json is not a license clearance.\n");
            string cache = packageCache ?? Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget/packages");
            List<Dictionary<string, object?>> inventory = DependencyNotices(deps.GetProperty("libraries"), cache, stage);
            File.WriteAllText(Path.Combine(stage, "dependency-inventory.json"), JsonSerializer.Serialize(inventory, Indented) + "\n");
            var entries = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(path => new
            {
                path = Path.GetRelativePath(stage, path).Replace('\\', '/'),
                bytes = new FileInfo(path).Length,
                sha256 = RepositoryRoot.Sha256(path),
                executable = Executable(path)
            }).ToList();
            var manifest = new
            {
                schemaVersion = 1,
                candidate,
                applicationVersion = version,
                revision,
                sourceDirty = dirty,
                rid,
                runtimeTarget,
                selfContained = true,
                files = entries
            };
            File.WriteAllText(Path.Combine(stage, "candidate-manifest.json"), JsonSerializer.Serialize(manifest, Indented) + "\n");
            string stagedArchive = Path.Combine(temporary, archiveName);
            if (windows) WriteZip(stagedArchive, stage, candidate);
            else WriteTarGz(stagedArchive, stage, candidate);
            string stagedChecksum = Path.Combine(temporary, archiveName + ".sha256");
            File.WriteAllText(stagedChecksum, $"{RepositoryRoot.Sha256(stagedArchive)}  {archiveName}\n", Encoding.ASCII);
            try
            {
                // Same-filesystem moves publish complete files without replacing an existing candidate.
                foreach ((string staged, string final) in new[] { (stagedArchive, archive), (stagedChecksum, checksum) })
                {
                    File.Move(staged, final, overwrite: false);
                    created.Add(final);
                }
            }
            catch
            {
                foreach (string path in created) File.Delete(path);
                throw;
            }
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
        return (archive, checksum);
    }

    private static void SetMode(string path, bool executable)
    {
        if (OperatingSystem.IsWindows()) return;
        UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        if (executable) mode |= UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(path, mode);
    }

    private static void WriteZip(string archive, string stage, string candidate)
    {
        using FileStream file = File.Create(archive);
        using ZipArchive zip = new(file, ZipArchiveMode.Create);
        foreach (string path in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            ZipArchiveEntry entry = zip.CreateEntry(candidate + "/" + Path.GetRelativePath(stage, path).Replace('\\', '/'), CompressionLevel.Optimal);
            entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            entry.ExternalAttributes = (0x8000 | (Executable(path) ? 0x1ED : 0x1A4)) << 16; // regular file, 0755 or 0644
            using Stream target = entry.Open();
            using FileStream source = File.OpenRead(path);
            source.CopyTo(target);
        }
    }

    private static void WriteTarGz(string archive, string stage, string candidate)
    {
        using FileStream file = File.Create(archive);
        using GZipStream gzip = new(file, CompressionLevel.Optimal);
        using TarWriter tar = new(gzip, TarEntryFormat.Ustar, leaveOpen: false);
        foreach (string path in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            UstarTarEntry entry = new(TarEntryType.RegularFile, candidate + "/" + Path.GetRelativePath(stage, path).Replace('\\', '/'))
            {
                ModificationTime = DateTimeOffset.UnixEpoch,
                Uid = 0,
                Gid = 0,
                UserName = "",
                GroupName = "",
                Mode = (UnixFileMode)(Executable(path) ? 0x1ED : 0x1A4)
            };
            entry.DataStream = File.OpenRead(path);
            tar.WriteEntry(entry);
            entry.DataStream.Dispose();
        }
    }
}

/// <summary>An input that must not be packaged (such as a rejected publish folder).</summary>
internal sealed class PackagingException(string message) : Exception(message);
