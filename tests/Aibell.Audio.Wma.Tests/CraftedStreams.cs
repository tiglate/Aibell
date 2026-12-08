using System.Buffers.Binary;
using System.Text;

namespace Aibell.Audio.Wma.Tests;

/// <summary>
/// Writes random but well-formed WMA Standard streams (ASF) for the branches no encoder at hand produces: substituted noise bands and their gains,
/// LSP envelopes, short blocks reusing an envelope, v1 with variable blocks (FFmpeg reads v1 short blocks with noise mode differently: see
/// docs/modernization/wma.md), mid/side with one channel coded. The bitstream follows this
/// decoder's reading of clause 6, so decoding the files with an independent decoder (for example <c>ffmpeg -i x.wma -f f32le x.f32</c>) and
/// running <see cref="ReferenceComparisonTests"/> on the folder checks that reading. Explicit: it only writes files, into AIBELL_WMA_CRAFT_DIR.
/// </summary>
public class CraftedStreams
{
    internal sealed record Config(string Name, int Tag, int Channels, int Rate, int BitRate, int Options);

    internal static readonly Config[] Configs =
    [
        new("v2_mono_22k_noise", WmaFormat.TagStandardV2, 1, 22050, 20000, 0x0001),
        new("v2_stereo_22k_noise", WmaFormat.TagStandardV2, 2, 22050, 28000, 0x0001),
        new("v2_stereo_44k_noise_var", WmaFormat.TagStandardV2, 2, 44100, 32000, 0x000D),
        new("v2_mono_44k_lsp", WmaFormat.TagStandardV2, 1, 44100, 64000, 0x0000),
        new("v2_mono_22k_lsp_var_noise", WmaFormat.TagStandardV2, 1, 22050, 20000, 0x0004),
        new("v1_stereo_44k_var", WmaFormat.TagStandardV1, 2, 44100, 128000, 0x0005),
        new("v1_mono_22k_var_noise", WmaFormat.TagStandardV1, 1, 22050, 16000, 0x0005),
        new("v1_stereo_16k_noise", WmaFormat.TagStandardV1, 2, 16000, 24000, 0x0001),
        new("v2_stereo_44k_var_ms", WmaFormat.TagStandardV2, 2, 44100, 128000, 0x0015),
    ];

    /// <summary>
    /// The crafted streams committed as fixtures (tests/fixtures/wma, decoded by FFmpeg there): v1 without noise mode, whose envelope pointer
    /// starts at the first coded bin, and variable blocks without the reservoir, whose block lengths carry from frame to frame.
    /// </summary>
    internal static readonly (Config Config, int Frames, int Seed)[] Fixtures =
    [
        (new("crafted_v1_mono_44k_diff", WmaFormat.TagStandardV1, 1, 44100, 64000, 0x0001), 6, 31),
        (new("crafted_v2_stereo_44k_var", WmaFormat.TagStandardV2, 2, 44100, 128000, 0x0015), 8, 32),
    ];

    private const int PacketBytes = 3000;

    internal static WmaFormat Format(Config config)
    {
        byte[] descriptor = new byte[18 + (config.Tag == WmaFormat.TagStandardV1 ? 4 : 6)];
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor, (ushort)config.Tag);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(2), (ushort)config.Channels);
        BinaryPrimitives.WriteInt32LittleEndian(descriptor.AsSpan(4), config.Rate);
        BinaryPrimitives.WriteInt32LittleEndian(descriptor.AsSpan(8), config.BitRate / 8);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(12), PacketBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(14), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(16), (ushort)(descriptor.Length - 18));
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(config.Tag == WmaFormat.TagStandardV1 ? 20 : 22), (ushort)config.Options);
        return WmaFormat.Parse(descriptor);
    }

    /// <summary>
    /// Codec packets of one frame each (no reservoir), <paramref name="frames"/> of them. <paramref name="longLast"/> ends the stream on one
    /// full-length block: after a shorter last block FFmpeg's final drain repeats stale samples from earlier frames where that block's tail ends.
    /// </summary>
    internal static byte[] Generate(Config config, int frames, int seed, bool longLast = false)
    {
        WmaFormat format = Format(config);
        WmaStandardDecoder geometry = new(format);
        Random random = new(seed);
        int f = geometry.FrameLength;
        int channels = config.Channels;
        bool[] envelopeValid = new bool[channels];
        byte[] output = new byte[frames * PacketBytes];
        List<int> indices = [];
        // Block sizes of all frames first: the next index of a frame's last block is the next frame's first.
        List<int>[] frameBlocks = new List<int>[frames];
        for (int k = 0; k < frames; k++)
        {
            frameBlocks[k] = [];
            Split(0, geometry.MaxBlockIndex, random, frameBlocks[k]);
            if (longLast && k == frames - 1) frameBlocks[k] = [0];
            indices.AddRange(frameBlocks[k]);
        }
        int position = 0;
        for (int k = 0; k < frames; k++)
        {
            StringBuilder bits = new();
            // Without the reservoir only the stream start sends the block length state in full; later frames carry it.
            bool reset = k == 0;
            foreach (int h in frameBlocks[k])
            {
                if (geometry.MaxBlockIndex > 0)
                {
                    if (reset) bits.Append(Bits(position > 0 ? indices[position - 1] : 0, geometry.BlockIndexBits)).Append(Bits(h, geometry.BlockIndexBits));
                    reset = false;
                    bits.Append(Bits(position + 1 < indices.Count ? indices[position + 1] : 0, geometry.BlockIndexBits));
                }
                Block(bits, geometry, h, random, envelopeValid);
                position++;
            }
            if (bits.Length > PacketBytes * 8) throw new InvalidOperationException("Frame too long.");
            for (int i = 0; i < bits.Length; i++)
            {
                if (bits[i] == '1') output[k * PacketBytes + (i >> 3)] |= (byte)(0x80 >> (i & 7));
            }
        }
        return output;
    }

    private static void Split(int h, int max, Random random, List<int> blocks)
    {
        if (h < max && random.NextDouble() < (h == 0 ? 0.5 : 0.35))
        {
            Split(h + 1, max, random, blocks);
            Split(h + 1, max, random, blocks);
        }
        else
        {
            blocks.Add(h);
        }
    }

    private static string Bits(int value, int width) => width == 0 ? "" : Convert.ToString(value, 2).PadLeft(width, '0');

    private static string Code(uint[] codes, byte[] lengths, int symbol) => Bits((int)codes[symbol], lengths[symbol]);

    private static void Block(StringBuilder bits, WmaStandardDecoder g, int h, Random random, bool[] envelopeValid)
    {
        int channels = g.Channels;
        (int[] edges, int codedEnd, int[] noiseStart, int[] noiseEnd) = g.Layout(h);
        bool ms = channels == 2 && random.NextDouble() < 0.5;
        if (channels == 2) bits.Append(ms ? '1' : '0');
        bool[] coded = new bool[channels];
        for (int c = 0; c < channels; c++)
        {
            coded[c] = random.NextDouble() < 0.8;
            bits.Append(coded[c] ? '1' : '0');
        }
        if (!coded.Any(x => x)) return;

        int gain = random.Next(30, 70);
        bits.Append(Bits(gain - 1, 7));

        bool[][] marked = new bool[channels][];
        for (int c = 0; c < channels; c++) marked[c] = new bool[noiseStart.Length];
        if (g.NoiseMode)
        {
            for (int c = 0; c < channels; c++)
            {
                if (!coded[c]) continue;
                for (int j = 0; j < noiseStart.Length; j++)
                {
                    marked[c][j] = random.NextDouble() < 0.5;
                    bits.Append(marked[c][j] ? '1' : '0');
                }
            }
            var table = WmaTables.NoiseGain;
            for (int c = 0; c < channels; c++)
            {
                if (!coded[c]) continue;
                bool first = true;
                for (int j = 0; j < noiseStart.Length; j++)
                {
                    if (!marked[c][j]) continue;
                    if (first)
                    {
                        bits.Append(Bits(random.Next(30, 60), 7));
                        first = false;
                    }
                    else
                    {
                        int symbol;
                        do symbol = random.Next(table.Deltas.Length); while (Math.Abs(table.Deltas[symbol]) > 6);
                        bits.Append(Code(table.Codes, table.Lengths, symbol));
                    }
                }
            }
        }

        bool needed = false;
        for (int c = 0; c < channels; c++) needed |= coded[c] && !envelopeValid[c];
        bool refresh = h == 0 || needed || random.NextDouble() < 0.5;
        if (h != 0) bits.Append(refresh ? '1' : '0');
        if (refresh)
        {
            for (int c = 0; c < channels; c++)
            {
                if (!coded[c]) continue;
                envelopeValid[c] = true;
                if (g.DifferentialExponents)
                {
                    var table = WmaTables.Exponent;
                    int value;
                    if (g.Version == 1)
                    {
                        value = 10 + random.Next(8, 28);
                        bits.Append(Bits(value - 10, 5));
                    }
                    else
                    {
                        value = 36;
                    }
                    for (int band = g.Version == 1 ? 1 : 0; band + 1 < edges.Length; band++)
                    {
                        int delta;
                        do delta = random.Next(-4, 5); while (value + delta < 20 || value + delta > 70);
                        value += delta;
                        bits.Append(Code(table.Codes, table.Lengths, Array.IndexOf(table.Deltas, (sbyte)delta)));
                    }
                }
                else
                {
                    for (int j = 0; j < 10; j++) bits.Append(Bits(random.Next(1 << (j is 0 or 8 or 9 ? 3 : 4)), j is 0 or 8 or 9 ? 3 : 4));
                }
            }
        }

        int frameBits = 0;
        while ((1 << (frameBits + 1)) <= g.FrameLength) frameBits++;
        int magnitudeBits = gain < 15 ? 13 : gain < 32 ? 12 : gain < 40 ? 11 : gain < 45 ? 10 : 9;
        for (int c = 0; c < channels; c++)
        {
            if (coded[c])
            {
                int fill = codedEnd - g.CodedStart;
                for (int j = 0; j < noiseStart.Length; j++)
                {
                    if (marked[c][j]) fill -= noiseEnd[j] - noiseStart[j];
                }
                var table = WmaTables.Spectral[2 * g.Bank + (ms && c == 1 ? 1 : 0)];
                int cursor = 0;
                while (cursor < fill)
                {
                    if (random.NextDouble() < 0.02)
                    {
                        bits.Append(Code(table.Codes, table.Lengths, 1));
                        break;
                    }
                    if (random.NextDouble() < 0.05)
                    {
                        int run = random.Next(0, Math.Min(8, fill - cursor));
                        bits.Append(Code(table.Codes, table.Lengths, 0)).Append(Bits(random.Next(1, 200), magnitudeBits)).Append(Bits(run, frameBits));
                        bits.Append(random.Next(2) == 0 ? '1' : '0');
                        cursor += run + 1;
                        continue;
                    }
                    int symbol = -1;
                    for (int attempt = 0; attempt < 20; attempt++)
                    {
                        int candidate = random.Next(2, Math.Min(table.Runs.Length, 80));
                        if (cursor + table.Runs[candidate] < fill)
                        {
                            symbol = candidate;
                            break;
                        }
                    }
                    if (symbol < 0)
                    {
                        bits.Append(Code(table.Codes, table.Lengths, 1));
                        break;
                    }
                    bits.Append(Code(table.Codes, table.Lengths, symbol)).Append(random.Next(2) == 0 ? '1' : '0');
                    cursor += table.Runs[symbol] + 1;
                }
            }
            if (g.Version == 1 && channels == 2)
            {
                while (bits.Length % 8 != 0) bits.Append('0');
            }
        }
    }

    [Test, Explicit("Writes crafted streams into AIBELL_WMA_CRAFT_DIR for an external decoder.")]
    public void Write()
    {
        string? directory = Environment.GetEnvironmentVariable("AIBELL_WMA_CRAFT_DIR");
        if (string.IsNullOrEmpty(directory)) Assert.Ignore("AIBELL_WMA_CRAFT_DIR is not set.");
        Directory.CreateDirectory(directory);
        for (int i = 0; i < Configs.Length; i++)
        {
            Config config = Configs[i];
            byte[] packets = Generate(config, 24, 1000 + i);
            File.WriteAllBytes(Path.Combine(directory, config.Name + ".wma"), AsfBuilderTests.Build(Format(config), packets, new AsfBuilderTests.Options(4096)));
        }
    }

    [Test, Explicit("Writes the crafted fixture streams into AIBELL_WMA_CRAFT_DIR (tests/fixtures/generate-wma.sh).")]
    public void WriteFixtures()
    {
        string? directory = Environment.GetEnvironmentVariable("AIBELL_WMA_CRAFT_DIR");
        if (string.IsNullOrEmpty(directory)) Assert.Ignore("AIBELL_WMA_CRAFT_DIR is not set.");
        Directory.CreateDirectory(directory);
        foreach ((Config config, int frames, int seed) in Fixtures)
        {
            byte[] packets = Generate(config, frames, seed, longLast: true);
            File.WriteAllBytes(Path.Combine(directory, config.Name + ".wma"), AsfBuilderTests.Build(Format(config), packets, new AsfBuilderTests.Options(4096)));
        }
    }
}
