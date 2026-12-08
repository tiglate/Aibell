using System.Buffers.Binary;
using System.Text;
using Aibell.Audio.Vorbis;

namespace Aibell.Audio.Midi;

/// <summary>
/// A SoundFont 2 bank (versions 2.00 to 2.04, 16 and 24 bit samples) read from the SoundFont Technical Specification 2.04: the RIFF structure, the nine
/// "hydra" sub-chunks, generators and modulators with their preset/instrument/global-zone precedence. SoundFont 3 banks (the informal format note published
/// with FluidSynth) are read too: their compressed samples (Ogg Vorbis, mono) are decoded into the sample pool when the bank loads. The file is untrusted:
/// every index, offset and size is validated and anything structurally unsound raises <see cref="InvalidDataException"/>. ROM samples, and compressed
/// samples in other codecs or with more than one channel, are skipped with the zones that use them.
/// </summary>
public sealed class SoundFont
{
    /// <summary>Largest sample pool read into memory.</summary>
    public const long MaxSampleBytes = 1_500_000_000;

    private const int MaxChunkBytes = 64 * 1024 * 1024;
    private const int SampleHeaderBytes = 46;
    // The zero points the specification asks for after every sample, kept after decoded samples too so interpolation reads silence past their end.
    private const int GuardPoints = 46;
    // sfSampleType bit marking a compressed sample (SoundFont 3).
    private const int CompressedSample = 0x10;
    private const int RomSample = 0x8000;
    private const int MaxZones = 500_000;
    private const int Gens = Gen.Count;

    private readonly short[] pcm;
    private readonly byte[]? low;
    private readonly Dictionary<int, Preset> presets = [];

    private SoundFont(string name, short[] pcm, byte[]? low)
    {
        Name = name;
        this.pcm = pcm;
        this.low = low;
    }

    /// <summary>The bank name (INAM), or empty.</summary>
    public string Name { get; }

    public int PresetCount => presets.Count;

    internal int SampleCount => pcm.Length;

    /// <summary>One sample point as a float in +/-1 (24 bit when the bank has the sm24 chunk).</summary>
    internal float At(int index)
    {
        if ((uint)index >= (uint)pcm.Length) return 0;
        return low is null ? pcm[index] * (1f / 32768) : (pcm[index] * 256 + low[index]) * (1f / 8388608);
    }

    /// <summary>Reads a bank from a file. Throws <see cref="InvalidDataException"/>, <see cref="NotSupportedException"/> or <see cref="IOException"/>.</summary>
    public static SoundFont Load(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Open(stream);
    }

    /// <summary>Reads a bank from a seekable stream.</summary>
    public static SoundFont Open(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!StreamLength.TryGet(stream, out long length)) throw new NotSupportedException("A SoundFont must be read from a stream that can seek.");
        var file = new Reader(stream, length);
        return Parse(file);
    }

    internal Preset? FindPreset(int bank, int program, bool percussion)
    {
        if (presets.TryGetValue(bank << 8 | program, out Preset? exact)) return exact;
        int home = percussion ? 128 : 0;
        if (presets.TryGetValue(home << 8 | program, out Preset? sameProgram)) return sameProgram;
        return presets.GetValueOrDefault(home << 8);
    }

    private static SoundFont Parse(Reader file)
    {
        byte[] header = file.Bytes(12);
        if (!header.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !header.AsSpan(8, 4).SequenceEqual("sfbk"u8)) throw new InvalidDataException("This is not a SoundFont file.");
        long riffEnd = Math.Min(8L + BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)), file.Length);

        string name = "";
        int major = 0, minor = 0;
        long smplOffset = -1, smplSize = 0;
        byte[]? sm24 = null;
        var hydra = new Dictionary<string, byte[]>();
        while (file.Position + 12 <= riffEnd)
        {
            (string id, long size) = file.ChunkHeader(riffEnd);
            long end = file.Position + size;
            if (id != "LIST")
            {
                file.SkipTo(end + (size & 1), riffEnd);
                continue;
            }
            if (size < 4) throw new InvalidDataException("A SoundFont LIST chunk is too small.");
            string form = Encoding.ASCII.GetString(file.Bytes(4));
            switch (form)
            {
                case "INFO":
                    while (file.Position + 8 <= end)
                    {
                        (string sub, long subSize) = file.ChunkHeader(end);
                        long subEnd = file.Position + subSize;
                        if (sub == "ifil")
                        {
                            if (subSize != 4) throw new InvalidDataException("The SoundFont version chunk is damaged.");
                            byte[] v = file.Bytes(4);
                            major = BinaryPrimitives.ReadUInt16LittleEndian(v);
                            minor = BinaryPrimitives.ReadUInt16LittleEndian(v.AsSpan(2));
                        }
                        else if (sub == "INAM" && subSize <= 256)
                        {
                            name = ZeroString(file.Bytes((int)subSize));
                        }
                        file.SkipTo(subEnd + (subSize & 1), end);
                    }
                    break;
                case "sdta":
                    while (file.Position + 8 <= end)
                    {
                        (string sub, long subSize) = file.ChunkHeader(end);
                        long subEnd = file.Position + subSize;
                        if (sub == "smpl")
                        {
                            // Read once the version is known: SoundFont 2 holds 16-bit points here, SoundFont 3 compressed streams as well.
                            if (subSize > MaxSampleBytes) throw new InvalidDataException("The SoundFont sample data is too large.");
                            smplOffset = file.Position;
                            smplSize = subSize;
                        }
                        else if (sub == "sm24" && subSize <= MaxSampleBytes)
                        {
                            sm24 = file.Bytes((int)subSize);
                        }
                        file.SkipTo(subEnd + (subSize & 1), end);
                    }
                    break;
                case "pdta":
                    while (file.Position + 8 <= end)
                    {
                        (string sub, long subSize) = file.ChunkHeader(end);
                        long subEnd = file.Position + subSize;
                        if (subSize > MaxChunkBytes) throw new InvalidDataException("A SoundFont articulation chunk is too large.");
                        hydra[sub] = file.Bytes((int)subSize);
                        file.SkipTo(subEnd + (subSize & 1), end);
                    }
                    break;
            }
            file.SkipTo(end + (size & 1), riffEnd);
        }

        if (major == 0) throw new InvalidDataException("The SoundFont has no version chunk.");
        if (major is not (2 or 3)) throw new NotSupportedException($"SoundFont {major}.{minor:00} is not supported (only versions 2 and 3).");
        byte[] shdr = Need(hydra, "shdr", SampleHeaderBytes, 2);
        short[] pcm;
        SampleHeader?[] samples;
        if (major == 2)
        {
            pcm = ReadPoints(file, smplOffset, smplSize);
            // sm24 counts only for 2.04 or later and when it is exactly half the size of smpl (plus one byte when that is odd).
            if (sm24 is not null && (minor < 4 || sm24.Length != pcm.Length && !((pcm.Length & 1) == 1 && sm24.Length == pcm.Length + 1))) sm24 = null;
            samples = new SampleHeader?[shdr.Length / SampleHeaderBytes - 1];
            for (int i = 0; i < samples.Length; i++) samples[i] = ReadSample(shdr.AsSpan(i * SampleHeaderBytes, SampleHeaderBytes), pcm.Length);
        }
        else (pcm, sm24, samples) = ReadCompressedBank(file, smplOffset, smplSize, sm24, shdr);

        var font = new SoundFont(name, pcm, sm24);
        font.BuildPresets(hydra, samples);
        return font;
    }

    private static byte[] Need(Dictionary<string, byte[]> hydra, string id, int record, int minRecords)
    {
        if (!hydra.TryGetValue(id, out byte[]? data) || data.Length % record != 0 || data.Length / record < minRecords)
            throw new InvalidDataException($"The SoundFont '{id}' chunk is missing or damaged.");
        return data;
    }

    // The smpl chunk as 16-bit points (SoundFont 2).
    private static short[] ReadPoints(Reader file, long offset, long size)
    {
        if (offset < 0) return [];
        file.SeekTo(offset);
        short[] pcm = new short[size / 2];
        file.Fill(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcm.AsSpan()));
        if (!BitConverter.IsLittleEndian) for (int i = 0; i < pcm.Length; i++) pcm[i] = BinaryPrimitives.ReverseEndianness(pcm[i]);
        return pcm;
    }

    /// <summary>
    /// A SoundFont 3 sample pool: the 16-bit samples (which come first in smpl) are kept as they are, and each compressed sample is decoded and appended,
    /// followed by the guard points. For a compressed sample the header's start and end are the offsets of the first and last byte of its stream in
    /// smpl, and its loop points count from the start of the decoded sample; the returned headers are rewritten to absolute positions in the pool.
    /// </summary>
    private static (short[] Pcm, byte[]? Low, SampleHeader?[] Samples) ReadCompressedBank(Reader file, long offset, long size, byte[]? sm24, byte[] shdr)
    {
        byte[] smpl = [];
        if (offset >= 0)
        {
            file.SeekTo(offset);
            smpl = file.Bytes((int)size);
        }
        int count = shdr.Length / SampleHeaderBytes - 1;
        var samples = new SampleHeader?[count];

        // The 16-bit samples: the pool starts with the points they use.
        int pcmPoints = 0;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> r = shdr.AsSpan(i * SampleHeaderBytes, SampleHeaderBytes);
            if ((Type(r) & CompressedSample) != 0) continue;
            SampleHeader? sample = ReadSample(r, smpl.Length / 2);
            samples[i] = sample;
            if (sample is { } s) pcmPoints = Math.Max(pcmPoints, s.End + GuardPoints);
        }
        pcmPoints = Math.Min(pcmPoints, smpl.Length / 2);
        var pool = new List<short>(pcmPoints);
        for (int i = 0; i < pcmPoints; i++) pool.Add(BinaryPrimitives.ReadInt16LittleEndian(smpl.AsSpan(i * 2)));

        // Linked samples may share one stream; it is decoded once.
        var decoded = new Dictionary<(long, long), (int Start, int Length, int Rate)>();
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> r = shdr.AsSpan(i * SampleHeaderBytes, SampleHeaderBytes);
            int type = Type(r);
            if ((type & CompressedSample) == 0 || (type & RomSample) != 0) continue;
            long first = BinaryPrimitives.ReadUInt32LittleEndian(r[20..]);
            long last = BinaryPrimitives.ReadUInt32LittleEndian(r[24..]);
            if (first >= smpl.Length || last < first) continue;
            // The end points at the last byte of the stream; a writer that stores one past it only adds a byte the Ogg reader skips.
            long end = Math.Min(last + 1, smpl.Length);
            if (!decoded.TryGetValue((first, end), out (int Start, int Length, int Rate) at))
            {
                at = (-1, 0, 0);
                if (Decode(smpl, (int)first, (int)(end - first), MaxSampleBytes / 2 - pool.Count - GuardPoints) is { } stream)
                {
                    at = (pool.Count, stream.Points.Length, stream.Rate);
                    pool.AddRange(stream.Points);
                    for (int g = 0; g < GuardPoints; g++) pool.Add(0);
                }
                decoded[(first, end)] = at;
            }
            if (at.Start < 0 || at.Length == 0) continue;
            long loopStart = BinaryPrimitives.ReadUInt32LittleEndian(r[28..]);
            long loopEnd = BinaryPrimitives.ReadUInt32LittleEndian(r[32..]);
            samples[i] = Header(r, at.Start, at.Start + at.Length, at.Start + (int)Math.Min(loopStart, at.Length), at.Start + (int)Math.Min(loopEnd, at.Length), at.Rate);
        }

        short[] pcm = [.. pool];
        // sm24 still carries the low bytes of the 16-bit samples; the decoded samples have none.
        byte[]? low = null;
        if (sm24 is not null && sm24.Length >= pcmPoints)
        {
            low = new byte[pcm.Length];
            sm24.AsSpan(0, pcmPoints).CopyTo(low);
        }
        return (pcm, low, samples);
    }

    private static int Type(ReadOnlySpan<byte> record) => BinaryPrimitives.ReadUInt16LittleEndian(record[44..]);

    /// <summary>
    /// Decodes one compressed sample into 16-bit points, with the stream's own sample rate. Null when it is not a mono Ogg Vorbis stream or cannot be
    /// decoded; such a sample is unusable, which is not fatal to the bank. Throws when the decoded audio would go past <paramref name="maxPoints"/>.
    /// </summary>
    private static (short[] Points, int Rate)? Decode(byte[] smpl, int offset, int count, long maxPoints)
    {
        bool tooLarge = false;
        try
        {
            using var stream = new MemoryStream(smpl, offset, count, writable: false);
            using VorbisDecoder decoder = VorbisDecoder.Open(stream);
            if (decoder.Channels != 1) return null;
            var points = new List<short>(decoder.TotalFrames > 0 ? (int)Math.Min(decoder.TotalFrames, maxPoints) : 4096);
            float[] block = new float[4096];
            int got;
            while ((got = decoder.Read(block, block.Length)) > 0)
            {
                if (points.Count + got > maxPoints)
                {
                    tooLarge = true;
                    break;
                }
                for (int i = 0; i < got; i++) points.Add((short)Math.Clamp((int)MathF.Round(block[i] * 32768f), short.MinValue, short.MaxValue));
            }
            if (!tooLarge) return ([.. points], decoder.SampleRate);
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or EndOfStreamException)
        {
            return null;
        }
        throw new InvalidDataException("The SoundFont sample data is too large.");
    }

    private static string ZeroString(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? bytes : bytes[..end]).Trim();
    }

    private void BuildPresets(Dictionary<string, byte[]> h, SampleHeader?[] samples)
    {
        byte[] phdr = Need(h, "phdr", 38, 2), pbag = Need(h, "pbag", 4, 1), pmod = Need(h, "pmod", 10, 1), pgen = Need(h, "pgen", 4, 1);
        byte[] inst = Need(h, "inst", 22, 2), ibag = Need(h, "ibag", 4, 1), imod = Need(h, "imod", 10, 1), igen = Need(h, "igen", 4, 1);
        int sampleTotal = samples.Length;

        var instruments = ReadObjects(inst, 22, 20, ibag, imod, igen, instrument: true, count: inst.Length / 22 - 1, limit: sampleTotal);
        int presetTotal = phdr.Length / 38 - 1;
        var headers = new List<(string Name, int Program, int Bank, int Bag)>();
        for (int i = 0; i <= presetTotal; i++)
        {
            ReadOnlySpan<byte> r = phdr.AsSpan(i * 38, 38);
            headers.Add((ZeroString(r[..20]), BinaryPrimitives.ReadUInt16LittleEndian(r[20..]), BinaryPrimitives.ReadUInt16LittleEndian(r[22..]), BinaryPrimitives.ReadUInt16LittleEndian(r[24..])));
        }
        var presetObjects = ReadObjects(phdr, 38, 20, pbag, pmod, pgen, instrument: false, count: presetTotal, limit: instruments.Length);

        int zoneTotal = 0;
        for (int p = 0; p < presetTotal; p++)
        {
            (string pname, int program, int bank, _) = headers[p];
            if (program > 127 || bank > 128) continue;
            var zones = new List<SampleZone>();
            RawObject preset = presetObjects[p];
            foreach (RawZone pz in preset.Zones)
            {
                RawObject instrumentObject = instruments[pz.Index];
                foreach (RawZone iz in instrumentObject.Zones)
                {
                    SampleHeader? sample = samples[iz.Index];
                    if (sample is null) continue;
                    SampleZone? zone = Combine(preset.Global, pz, instrumentObject.Global, iz, sample.Value);
                    if (zone is null) continue;
                    if (++zoneTotal > MaxZones) throw new InvalidDataException("The SoundFont has too many zones.");
                    zones.Add(zone);
                }
            }
            // The first preset with a given bank and program is the active one.
            presets.TryAdd(bank << 8 | program, new Preset(pname, [.. zones]));
        }
    }

    private static SampleHeader? ReadSample(ReadOnlySpan<byte> r, int total)
    {
        long start = BinaryPrimitives.ReadUInt32LittleEndian(r[20..]);
        long end = BinaryPrimitives.ReadUInt32LittleEndian(r[24..]);
        long loopStart = BinaryPrimitives.ReadUInt32LittleEndian(r[28..]);
        long loopEnd = BinaryPrimitives.ReadUInt32LittleEndian(r[32..]);
        // ROM samples cannot be played; samples that do not lie inside the sample pool are skipped, not fatal.
        if ((Type(r) & RomSample) != 0 || start >= end || end > total) return null;
        return Header(r, (int)start, (int)end, (int)Math.Min(loopStart, int.MaxValue), (int)Math.Min(loopEnd, int.MaxValue), 44100);
    }

    // The header with its points at the given (absolute) positions; a missing sample rate falls back to <paramref name="fallbackRate"/>.
    private static SampleHeader Header(ReadOnlySpan<byte> r, int start, int end, int loopStart, int loopEnd, int fallbackRate)
    {
        int rate = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(r[36..]), 192000u);
        int pitch = r[40];
        int correction = (sbyte)r[41];
        if (rate <= 0) rate = fallbackRate > 0 ? fallbackRate : 44100;
        if (pitch is > 127) pitch = 60;
        return new SampleHeader(start, end, loopStart, loopEnd, rate, pitch, correction);
    }

    // ---- hydra: presets and instruments share one layout ----

    private sealed class RawZone
    {
        public readonly bool[] Has = new bool[Gens];
        public readonly int[] Amount = new int[Gens];
        public int KeyLo, KeyHi = 127, VelLo, VelHi = 127;
        public bool HasKey, HasVel;
        public int Index = -1;
        public List<Modulator> Mods = [];
    }

    private sealed class RawObject
    {
        public RawZone? Global;
        public readonly List<RawZone> Zones = [];
    }

    private static RawObject[] ReadObjects(byte[] headers, int recordSize, int nameSize, byte[] bags, byte[] mods, byte[] gens, bool instrument, int count, int limit)
    {
        int bagTotal = bags.Length / 4, modTotal = mods.Length / 10, genTotal = gens.Length / 4;
        int Bag(int i) => BinaryPrimitives.ReadUInt16LittleEndian(headers.AsSpan(i * recordSize + (instrument ? 20 : 24)));
        var objects = new RawObject[count];
        int previousBag = 0;
        for (int i = 0; i <= count; i++)
        {
            int bag = Bag(i);
            if (bag < previousBag || bag > bagTotal - 1) throw new InvalidDataException("A SoundFont bag index is out of order or out of range.");
            previousBag = bag;
        }
        if (Bag(count) != bagTotal - 1) throw new InvalidDataException("The SoundFont bag list does not match its terminal record.");
        // Bag records must increase monotonically in their generator and modulator indices, ending at the terminal counts.
        int g = 0, m = 0;
        for (int b = 0; b < bagTotal; b++)
        {
            int gi = BinaryPrimitives.ReadUInt16LittleEndian(bags.AsSpan(b * 4)), mi = BinaryPrimitives.ReadUInt16LittleEndian(bags.AsSpan(b * 4 + 2));
            if (gi < g || mi < m || gi > genTotal - 1 || mi > modTotal - 1) throw new InvalidDataException("A SoundFont generator or modulator index is out of order or out of range.");
            g = gi;
            m = mi;
        }
        if (g != genTotal - 1 || m != modTotal - 1) throw new InvalidDataException("The SoundFont generator or modulator list does not match its terminal record.");

        for (int i = 0; i < count; i++)
        {
            var obj = new RawObject();
            int first = Bag(i), last = Bag(i + 1);
            for (int b = first; b < last; b++)
            {
                RawZone? zone = ReadZone(bags, b, gens, mods, instrument, limit);
                if (zone is null) continue;
                if (zone.Index >= 0) obj.Zones.Add(zone);
                else if (b == first && obj.Global is null) obj.Global = zone;
            }
            objects[i] = obj;
        }
        return objects;
    }

    private static RawZone? ReadZone(byte[] bags, int bag, byte[] gens, byte[] mods, bool instrument, int limit)
    {
        int g0 = BinaryPrimitives.ReadUInt16LittleEndian(bags.AsSpan(bag * 4)), g1 = BinaryPrimitives.ReadUInt16LittleEndian(bags.AsSpan(bag * 4 + 4));
        int m0 = BinaryPrimitives.ReadUInt16LittleEndian(bags.AsSpan(bag * 4 + 2)), m1 = BinaryPrimitives.ReadUInt16LittleEndian(bags.AsSpan(bag * 4 + 6));
        int terminal = instrument ? Gen.SampleId : Gen.Instrument;
        var zone = new RawZone();
        bool sawKey = false;
        for (int i = g0; i < g1; i++)
        {
            int op = BinaryPrimitives.ReadUInt16LittleEndian(gens.AsSpan(i * 4));
            byte lo = gens[i * 4 + 2], hi = gens[i * 4 + 3];
            short value = BinaryPrimitives.ReadInt16LittleEndian(gens.AsSpan(i * 4 + 2));
            if (op == Gen.KeyRange)
            {
                if (i != g0) continue;
                zone.KeyLo = lo;
                zone.KeyHi = Math.Min((int)hi, 127);
                zone.HasKey = sawKey = true;
            }
            else if (op == Gen.VelRange)
            {
                if (i != g0 && !(sawKey && i == g0 + 1)) continue;
                zone.VelLo = lo;
                zone.VelHi = Math.Min((int)hi, 127);
                zone.HasVel = true;
            }
            else if (op == terminal)
            {
                int index = BinaryPrimitives.ReadUInt16LittleEndian(gens.AsSpan(i * 4 + 2));
                if (index >= limit) throw new InvalidDataException("A SoundFont zone points at a missing instrument or sample.");
                zone.Index = index;
                break; // generators after the terminal one are ignored
            }
            else if (op is Gen.Instrument or Gen.SampleId)
            {
                continue; // an index generator at the wrong level
            }
            else if (op < Gen.Count && op != 60 && op is not (14 or 18 or 19 or 20 or 42 or 49 or 55 or 59))
            {
                zone.Has[op] = true;
                zone.Amount[op] = value;
            }
        }
        for (int i = m0; i < m1; i++)
        {
            ReadOnlySpan<byte> r = mods.AsSpan(i * 10, 10);
            var mod = new Modulator(BinaryPrimitives.ReadUInt16LittleEndian(r), BinaryPrimitives.ReadUInt16LittleEndian(r[2..]),
                BinaryPrimitives.ReadInt16LittleEndian(r[4..]), BinaryPrimitives.ReadUInt16LittleEndian(r[6..]), BinaryPrimitives.ReadUInt16LittleEndian(r[8..]));
            if (!mod.IsUsable) continue;
            int duplicate = zone.Mods.FindIndex(x => x.IsIdenticalTo(mod));
            if (duplicate >= 0) zone.Mods[duplicate] = mod; // a second modulator with the same enumerators replaces the first
            else zone.Mods.Add(mod);
        }
        // A zone other than the first with no terminal generator is ignored; a global zone with nothing in it too.
        if (zone.Index < 0 && g1 == g0 && m1 == m0) return null;
        return zone;
    }

    // Section 9.4 and 8.5: instrument generators are absolute (default < global zone < local zone), preset generators add to them
    // (global zone < local zone), ranges intersect, and the generators that only exist at the instrument level are ignored in presets.
    private static SampleZone? Combine(RawZone? presetGlobal, RawZone presetZone, RawZone? instrumentGlobal, RawZone instrumentZone, SampleHeader sample)
    {
        int keyLo = Math.Max(Range(presetGlobal, presetZone, true, true), Range(instrumentGlobal, instrumentZone, true, true));
        int keyHi = Math.Min(Range(presetGlobal, presetZone, true, false), Range(instrumentGlobal, instrumentZone, true, false));
        int velLo = Math.Max(Range(presetGlobal, presetZone, false, true), Range(instrumentGlobal, instrumentZone, false, true));
        int velHi = Math.Min(Range(presetGlobal, presetZone, false, false), Range(instrumentGlobal, instrumentZone, false, false));
        if (keyLo > keyHi || velLo > velHi) return null;

        int[] value = Gen.Defaults();
        for (int g = 0; g < Gens; g++)
        {
            if (instrumentGlobal is not null && instrumentGlobal.Has[g]) value[g] = instrumentGlobal.Amount[g];
            if (instrumentZone.Has[g]) value[g] = instrumentZone.Amount[g];
            if (Gen.InstrumentOnly(g) || Gen.IsRangeOrIndex(g)) continue;
            if (presetZone.Has[g]) value[g] += presetZone.Amount[g];
            else if (presetGlobal is not null && presetGlobal.Has[g]) value[g] += presetGlobal.Amount[g];
        }

        // Modulators: the defaults, replaced by identical instrument ones (global, then local), then preset ones add to identical entries.
        var mods = new List<Modulator>(Modulator.Defaults());
        foreach (RawZone? z in new[] { instrumentGlobal, instrumentZone })
        {
            if (z is null) continue;
            foreach (Modulator m in z.Mods)
            {
                int at = mods.FindIndex(x => x.IsIdenticalTo(m));
                if (at >= 0) mods[at] = m;
                else mods.Add(m);
            }
        }
        var presetMods = new List<Modulator>(presetGlobal?.Mods ?? []);
        foreach (Modulator m in presetZone.Mods)
        {
            int at = presetMods.FindIndex(x => x.IsIdenticalTo(m));
            if (at >= 0) presetMods[at] = m;
            else presetMods.Add(m);
        }
        foreach (Modulator m in presetMods)
        {
            int at = mods.FindIndex(x => x.IsIdenticalTo(m));
            if (at >= 0) mods[at] = mods[at] with { Amount = mods[at].Amount + m.Amount };
            else mods.Add(m);
        }
        return new SampleZone(keyLo, keyHi, velLo, velHi, value, sample, [.. mods]);
    }

    // The zone's own range if it has one, else the global zone's, else everything.
    private static int Range(RawZone? global, RawZone local, bool key, bool lo)
    {
        RawZone? z = (key ? local.HasKey : local.HasVel) ? local : global is not null && (key ? global.HasKey : global.HasVel) ? global : null;
        if (z is null) return lo ? 0 : 127;
        return key ? lo ? z.KeyLo : z.KeyHi : lo ? z.VelLo : z.VelHi;
    }

    // ---- RIFF reading with bounds ----

    private sealed class Reader(Stream stream, long length)
    {
        public long Length { get; } = length;

        public long Position { get; private set; }

        public byte[] Bytes(int count)
        {
            if (count < 0 || Position + count > Length) throw new InvalidDataException("The SoundFont is truncated.");
            var buffer = new byte[count];
            Fill(buffer);
            return buffer;
        }

        public void Fill(Span<byte> destination)
        {
            if (Position + destination.Length > Length) throw new InvalidDataException("The SoundFont is truncated.");
            stream.ReadExactly(destination);
            Position += destination.Length;
        }

        public (string Id, long Size) ChunkHeader(long limit)
        {
            if (Position + 8 > limit) throw new InvalidDataException("A SoundFont chunk header is truncated.");
            byte[] h = Bytes(8);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(4));
            if (Position + size > Math.Min(limit, Length)) throw new InvalidDataException("A SoundFont chunk is larger than its container.");
            return (Encoding.ASCII.GetString(h, 0, 4), size);
        }

        public void SeekTo(long target)
        {
            if (target < 0 || target > Length) throw new InvalidDataException("The SoundFont is truncated.");
            stream.Seek(target, SeekOrigin.Begin);
            Position = target;
        }

        public void SkipTo(long target, long limit)
        {
            target = Math.Min(target, limit);
            if (target < Position) throw new InvalidDataException("A SoundFont chunk overlaps another.");
            stream.Seek(target, SeekOrigin.Begin);
            Position = target;
        }
    }

    // ---- model ----

    internal readonly record struct SampleHeader(int Start, int End, int StartLoop, int EndLoop, int SampleRate, int OriginalPitch, int PitchCorrection);

    internal sealed record SampleZone(int KeyLo, int KeyHi, int VelLo, int VelHi, int[] Gen, SampleHeader Sample, Modulator[] Modulators)
    {
        public int ExclusiveClass => Gen[Midi.Gen.ExclusiveClass];
    }

    internal sealed record Preset(string Name, SampleZone[] Zones);
}
