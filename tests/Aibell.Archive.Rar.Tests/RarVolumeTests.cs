using System.Buffers.Binary;

namespace Aibell.Archive.Rar.Tests;

[TestFixture]
public class RarVolumeTests
{
    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "fixtures", "rar");

    private static readonly string[] Sources = ["text.txt", "binary.bin", "tone.wav", "code.bin", "empty.txt", "sub/nested.txt"];

    private string directory = "";

    [SetUp]
    public void CreateDirectory()
    {
        directory = Path.Combine(Path.GetTempPath(), $"aibell-rar-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
    }

    [TearDown]
    public void DeleteDirectory() => Directory.Delete(directory, recursive: true);

    private static byte[] Source(string name) => File.ReadAllBytes(Path.Combine(Fixtures, "source", name));

    private static void AssertReproducesEveryFile(RarArchive rar, bool reverse = false)
    {
        var files = rar.Entries.Where(e => !e.IsDirectory).ToList();
        Assert.That(files.Select(e => e.Name), Is.EquivalentTo(Sources));
        if (reverse) files.Reverse();
        foreach (RarEntry entry in files) Assert.That(rar.Extract(entry), Is.EqualTo(Source(entry.Name)), entry.Name);
    }

    // RAR 5 sets made by RAR 7 (-v8k), three volumes each: the files' data runs over the volume boundaries.
    [TestCase("r5_volumes", false)]
    [TestCase("r5_volumes_solid", false)]
    [TestCase("r5_volumes_solid", true)]
    public void Rar5Set_OpenedFromItsFirstVolumeFile_ReproducesEveryFile(string set, bool reverse)
    {
        using FileStream first = File.OpenRead(Path.Combine(Fixtures, set + ".part1.rar"));
        RarArchive rar = RarArchive.Open(first);

        Assert.That(rar.Entries.Where(e => !e.IsDirectory).Sum(e => e.PackedSize), Is.GreaterThan(new FileInfo(first.Name).Length));
        AssertReproducesEveryFile(rar, reverse);
    }

    [Test]
    public void Rar5Set_WithItsVolumesFromACallback_ReproducesEveryFile()
    {
        int[] asked = new int[4];
        RarArchive rar = RarArchive.Open(new MemoryStream(File.ReadAllBytes(Path.Combine(Fixtures, "r5_volumes.part1.rar"))), index =>
        {
            asked[index]++;
            string path = Path.Combine(Fixtures, $"r5_volumes.part{index + 1}.rar");
            return File.Exists(path) ? new MemoryStream(File.ReadAllBytes(path)) : null;
        });

        AssertReproducesEveryFile(rar);
        Assert.That(asked, Is.EqualTo(new[] { 0, 1, 1, 0 }), "the last volume says no volume follows");
    }

    [Test]
    public void Rar5Set_WithAVolumeMissing_ListsEveryFile_AndRefusesOnlyTheSplitOne()
    {
        foreach (string part in new[] { "part1", "part2" })
            File.Copy(Path.Combine(Fixtures, $"r5_volumes.{part}.rar"), Path.Combine(directory, $"set.{part}.rar"));
        using FileStream first = File.OpenRead(Path.Combine(directory, "set.part1.rar"));
        RarArchive rar = RarArchive.Open(first);

        RarArchive whole = RarArchive.Open(File.OpenRead(Path.Combine(Fixtures, "r5_volumes.part1.rar")));
        Assert.That(rar.Entries.Select(e => e.Name), Is.EqualTo(whole.Entries.Where(e => rar.Entries.Any(r => r.Name == e.Name)).Select(e => e.Name)));
        RarEntry cut = rar.Entries[^1];
        Assert.That(() => rar.Extract(cut), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("missing"));
        foreach (RarEntry entry in rar.Entries.Where(e => !e.IsDirectory && e != cut))
            Assert.That(rar.Extract(entry), Is.EqualTo(Source(entry.Name)), entry.Name);
    }

    [Test]
    public void Rar5Set_FromAStreamThatIsNotAFile_ReadsTheFirstVolumeOnly()
    {
        RarArchive rar = RarArchive.Open(new MemoryStream(File.ReadAllBytes(Path.Combine(Fixtures, "r5_volumes.part1.rar"))));

        Assert.That(() => rar.Extract(rar.Entries[^1]), Throws.InstanceOf<InvalidDataException>());
    }

    [Test]
    public void Rar5Set_OpenedFromALaterVolume_IsRefused()
    {
        using FileStream second = File.OpenRead(Path.Combine(Fixtures, "r5_volumes.part2.rar"));

        Assert.That(() => RarArchive.Open(second), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("first volume"));
    }

    [Test]
    public void Rar5Set_WithVolumesOutOfOrder_IsRefused()
    {
        byte[] third = File.ReadAllBytes(Path.Combine(Fixtures, "r5_volumes.part3.rar"));

        Assert.Throws<InvalidDataException>(() =>
            RarArchive.Open(File.OpenRead(Path.Combine(Fixtures, "r5_volumes.part1.rar")), index => index == 1 ? new MemoryStream(third) : null));
    }

    // RAR 7 cannot write RAR 4 volumes, so these sets are made here from single archives that RAR 6 made: the largest file's packed data is
    // cut in two, its header repeated in the second volume with the split flags (0x02, then 0x01; the first part's CRC covers its packed data),
    // each volume ending with an end header that says whether another follows. UnRAR 7 (a black box) extracts such sets and checks their CRCs.
    [TestCase("r4_normal", "set.part1.rar", "set.part2.rar")]
    [TestCase("r4_solid", "set.part01.rar", "set.part02.rar")]
    [TestCase("r4_ppm", "set.rar", "set.r00")]
    [TestCase("r4_store", "SET.RAR", "SET.R00")]
    public void Rar4Set_ReproducesEveryFile(string archive, string firstName, string secondName)
    {
        (byte[] first, byte[] second) = Split4(File.ReadAllBytes(Path.Combine(Fixtures, archive + ".rar")), firstName.Contains(".part", StringComparison.Ordinal));
        File.WriteAllBytes(Path.Combine(directory, firstName), first);
        File.WriteAllBytes(Path.Combine(directory, secondName), second);

        using FileStream stream = File.OpenRead(Path.Combine(directory, firstName));
        AssertReproducesEveryFile(RarArchive.Open(stream));
    }

    [Test]
    public void Rar4Set_SecondVolumeAlone_IsRefused()
    {
        (_, byte[] second) = Split4(File.ReadAllBytes(Path.Combine(Fixtures, "r4_normal.rar")), newNumbering: true);

        Assert.Throws<InvalidDataException>(() => RarArchive.Parse(second));
    }

    [TestCase("a/set.part1.rar", 1, "a/set.part2.rar")]
    [TestCase("a/set.part1.rar", 11, "a/set.part12.rar")]
    [TestCase("set.part001.rsn", 9, "set.part010.rsn")]
    [TestCase("set.part9.rar", 1, "set.part10.rar")]
    [TestCase("set.rar", 0, "set.rar")]
    [TestCase("set.rar", 1, "set.r00")]
    [TestCase("set.rar", 100, "set.r99")]
    [TestCase("set.rar", 101, "set.s00")]
    [TestCase("SET.RAR", 2, "SET.R01")]
    [TestCase("my.party.rar", 1, "my.party.r00")]
    [TestCase("game.rsn", 1, "game.r00")]
    public void VolumeName_FollowsBothNamings(string first, int index, string expected) =>
        Assert.That(RarArchive.VolumeName(first, index), Is.EqualTo(expected));

    [Test]
    public void Rar5EncryptedFile_IsRefused()
    {
        RarArchive rar = RarArchive.Open(File.OpenRead(Path.Combine(Fixtures, "r5_encrypted.rar")));

        Assert.That(() => rar.Extract(rar.Entries.First(e => !e.IsDirectory)), Throws.InstanceOf<NotSupportedException>().With.Message.Contains("Encrypted"));
    }

    // Two volumes of a RAR 4 archive, split in the middle of its largest file's packed data. The main header says volume (0x01), first
    // volume (0x100) and, for name.partN.rar names, new numbering (0x10).
    internal static (byte[] First, byte[] Second) Split4(byte[] archive, bool newNumbering)
    {
        int numbering = newNumbering ? 0x10 : 0;
        var headers = new List<(int Offset, int Type, int Size, long Data)>();
        int position = 7;
        while (position + 7 <= archive.Length)
        {
            int type = archive[position + 2];
            int flags = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(position + 3));
            int size = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(position + 5));
            long added = (flags & 0x8000) != 0 || type == 0x74 ? BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(position + 7)) : 0;
            if (type == 0x7B) break;
            headers.Add((position, type, size, added));
            position += size + (int)added;
        }
        int main = headers.FindIndex(h => h.Type == 0x73);
        int split = headers.Select((h, i) => (h, i)).Where(x => x.h.Type == 0x74).MaxBy(x => x.h.Data).i;
        (int offset, _, int headerSize, long packed) = headers[split];
        int cut = (int)packed / 2;
        byte[] data = archive.AsSpan(offset + headerSize, (int)packed).ToArray();

        var first = new MemoryStream();
        var second = new MemoryStream();
        first.Write(archive, 0, 7);
        second.Write(archive, 0, 7);
        first.Write(Header(archive, headers[main], or: 0x0101 | numbering));
        second.Write(Header(archive, headers[main], or: 0x0001 | numbering));
        for (int i = 0; i < split; i++)
        {
            if (i != main) first.Write(archive, headers[i].Offset, headers[i].Size + (int)headers[i].Data);
        }
        first.Write(Header(archive, headers[split], or: 0x02, packed: cut, crc: RarCrc32.Compute(data.AsSpan(0, cut))));
        first.Write(data, 0, cut);
        first.Write(End(0x01));
        second.Write(Header(archive, headers[split], or: 0x01, packed: data.Length - cut));
        second.Write(data, cut, data.Length - cut);
        for (int i = split + 1; i < headers.Count; i++) second.Write(archive, headers[i].Offset, headers[i].Size + (int)headers[i].Data);
        second.Write(End(0));
        return (first.ToArray(), second.ToArray());
    }

    private static byte[] Header(byte[] archive, (int Offset, int Type, int Size, long Data) header, int or, long packed = -1, uint? crc = null)
    {
        byte[] bytes = archive.AsSpan(header.Offset, header.Size).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(3), (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(3)) | or));
        if (packed >= 0) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(7), (uint)packed);
        if (crc is { } value) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), value);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)RarCrc32.Compute(bytes.AsSpan(2)));
        return bytes;
    }

    private static byte[] End(int flags)
    {
        byte[] bytes = [0, 0, 0x7B, (byte)flags, 0, 7, 0];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)RarCrc32.Compute(bytes.AsSpan(2)));
        return bytes;
    }
}
