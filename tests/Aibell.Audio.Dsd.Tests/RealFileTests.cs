namespace Aibell.Audio.Dsd.Tests;

/// <summary>
/// Real DSD files stay out of the repository. Point AIBELL_DSD_DIR at a folder of .dsf and .dff files to decode each one in full: its length
/// must match the header, every sample must be finite, and a seek must give the samples of a plain decode. Every frame of a DST-compressed
/// .dff must decode (the player would play a damaged one as silence); with AIBELL_DST_PLAIN_DIR set, the decoded DSD is also written there as a
/// plain .dff, for comparing against another decoder's output of the original (ffmpeg, as a black box: the PCM of both must be identical).
/// </summary>
public class RealFileTests
{
    private static IEnumerable<string> Files()
    {
        string? folder = Environment.GetEnvironmentVariable("AIBELL_DSD_DIR");
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder).Where(f => f.EndsWith(".dsf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dff", StringComparison.OrdinalIgnoreCase)).Order();
    }

    [Test]
    public void EveryFile_DecodesInFullAndSeeks()
    {
        List<string> files = [.. Files()];
        if (files.Count == 0) Assert.Ignore("Set AIBELL_DSD_DIR to a folder of DSD files to run this test.");
        foreach (string path in files)
        {
            using Stream stream = File.OpenRead(path);
            using DsdDecoder decoder = path.EndsWith(".dsf", StringComparison.OrdinalIgnoreCase) ? DsfDecoder.Open(stream) : DffDecoder.Open(stream);
            float[] block = new float[decoder.Channels * 4096];
            long frames = 0;
            float[] middle = new float[decoder.Channels * 64];
            long target = decoder.TotalFrames / 2;
            int got;
            while ((got = decoder.Read(block, 4096)) > 0)
            {
                for (int i = 0; i < got * decoder.Channels; i++) Assert.That(float.IsFinite(block[i]), Is.True, path);
                if (target >= frames && target + 64 <= frames + got) Array.Copy(block, (target - frames) * decoder.Channels, middle, 0, middle.Length);
                frames += got;
            }
            TestContext.Out.WriteLine($"{Path.GetFileName(path)}: {decoder.Channels} ch, {decoder.DsdRate} Hz → {decoder.SampleRate} Hz, {frames} frames");
            Assert.That(frames, Is.EqualTo(decoder.TotalFrames), path);
            Assert.That(decoder.Seek(target), Is.True);
            float[] again = new float[middle.Length];
            Assert.That(decoder.Read(again, 64), Is.EqualTo(64));
            Assert.That(again, Is.EqualTo(middle), path);
        }
    }

    [Test]
    public void EveryDstFrame_Decodes()
    {
        List<string> files = [.. Files().Where(f => f.EndsWith(".dff", StringComparison.OrdinalIgnoreCase))];
        if (files.Count == 0) Assert.Ignore("Set AIBELL_DSD_DIR to a folder of DSD files to run this test.");
        int checkedFiles = 0;
        foreach (string path in files)
        {
            byte[] file = File.ReadAllBytes(path);
            if (!TryReadDst(file, out int rate, out string[] ids, out List<(int Offset, int Length)> frames)) continue;
            checkedFiles++;
            int frameLength = rate / 600;
            DstFrameDecoder decoder = new(ids.Length, frameLength);
            byte[][] output = [.. ids.Select(_ => new byte[frameLength])];
            byte[][] all = [.. ids.Select(_ => new byte[(long)frames.Count * frameLength])];
            for (int f = 0; f < frames.Count; f++)
            {
                try
                {
                    decoder.Decode(file.AsSpan(frames[f].Offset, frames[f].Length), output);
                }
                catch (InvalidDataException exception)
                {
                    Assert.Fail($"{Path.GetFileName(path)}: frame {f}: {exception.Message}");
                }
                for (int c = 0; c < ids.Length; c++) output[c].CopyTo(all[c], (long)f * frameLength);
            }
            TestContext.Out.WriteLine($"{Path.GetFileName(path)}: {frames.Count} DST frames, {ids.Length} ch");
            string? plain = Environment.GetEnvironmentVariable("AIBELL_DST_PLAIN_DIR");
            if (!string.IsNullOrEmpty(plain)) File.WriteAllBytes(Path.Combine(plain, Path.GetFileNameWithoutExtension(path) + "_plain.dff"), DsdTestFiles.Dff(rate, all, ids));
        }
        if (checkedFiles == 0) Assert.Ignore("No DST-compressed .dff in AIBELL_DSD_DIR.");
    }

    // A small DSDIFF walk of its own (FRM8 → PROP/SND for FS and CHNL, then "DST " → "DSTF" frames), so the check does not rest on DffDecoder.
    private static bool TryReadDst(byte[] file, out int rate, out string[] ids, out List<(int Offset, int Length)> frames)
    {
        rate = 0;
        ids = [];
        frames = [];
        static long Size(byte[] data, int at) => System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(at + 4));
        static string Id(byte[] data, int at) => System.Text.Encoding.ASCII.GetString(data, at, 4);
        int position = 16;
        while (position + 12 <= file.Length)
        {
            string id = Id(file, position);
            long size = Size(file, position);
            int body = position + 12;
            if (id == "PROP")
            {
                for (int p = body + 4; p + 12 <= body + size;)
                {
                    long length = Size(file, p);
                    if (Id(file, p) == "FS  ") rate = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(p + 12));
                    if (Id(file, p) == "CHNL")
                    {
                        int count = file[p + 12] << 8 | file[p + 13];
                        ids = [.. Enumerable.Range(0, count).Select(c => Id(file, p + 14 + 4 * c))];
                    }
                    p += 12 + (int)length + (int)(length & 1);
                }
            }
            else if (id == "DST ")
            {
                for (int p = body; p + 12 <= body + size;)
                {
                    long length = Size(file, p);
                    if (Id(file, p) == "DSTF") frames.Add((p + 12, (int)length));
                    p += 12 + (int)length + (int)(length & 1);
                }
                return frames.Count > 0;
            }
            position = body + (int)size + (int)(size & 1);
        }
        return false;
    }
}
