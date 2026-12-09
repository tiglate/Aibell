using System.Security.Cryptography;

namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// Pins the exact PCM of every AAC-LC fixture, hashed before the HE-AAC plumbing (S2) touched the decoder. The conformance tests compare
/// against FFmpeg with a tolerance and would not see a one-LSB drift; these hashes do. Regenerate only for an intended LC change: set
/// AIBELL_PRINT_LC_HASHES=1 and copy the printed table.
/// </summary>
[TestFixture]
public sealed class LcBaselineTests
{
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["adts:aac/is_44k_stereo.aac"] = "1053BCFBCE6A68ED57B0859481DACBD4B8C6D29102F774CB95D95E2E4E232F62",
        ["adts:aac/long_noise_48k_stereo.aac"] = "E1782968426C1E8C1C482E3BA5E6B32B7FBD5139BE7FDBF097CE2610084CFB1A",
        ["adts:aac/long_sweep_44k_stereo.aac"] = "58737A741465ED518A981BADE8C127FC29EA0D467FDEB8862F19390D105BBF07",
        ["adts:aac/ms_22k_stereo.aac"] = "6E6C004D2B81CB03B09994001A0C111645983C3F3111A08670ADB313A8D156E2",
        ["adts:aac/pns_22k_stereo.aac"] = "0DB234D652D013D9BE9C621FA062157BE1D709918019EA87F8F3B28D26DE6A72",
        ["adts:aac/rate_11025_mono.aac"] = "A247AE37E2C2726EE8208111F3A5D9628E01EF8EF524D26CB1E0E11832AD5E42",
        ["adts:aac/rate_12000_mono.aac"] = "CA92B5BF3A3602B3C2ED2F9023A44046574901A1324FAAF0E7E2A3054B44FD94",
        ["adts:aac/rate_16000_mono.aac"] = "B3B863F6B6C0D360315EDF7FFFDF10F62854DBFAC2EAE5710410B1C55439E4A2",
        ["adts:aac/rate_22050_mono.aac"] = "939E6E8775620795E00A0BAE119CA4F7F43AA96FC06D1D06A7801E248F5F0E32",
        ["adts:aac/rate_24000_mono.aac"] = "E4F9180FC28AF6736220DD6F8D9F44898081623C65C8288AFB72A2C97A7F491E",
        ["adts:aac/rate_32000_mono.aac"] = "96CD7D41470C3BB4F2BFBDDF73748B66A6A3BCA6196DF62A63ECA2CE7E541FF9",
        ["adts:aac/rate_44100_mono.aac"] = "CC513E8770EE912D48A40FDFB8B69E99654FE9447D70FF6257A0033187ED96FC",
        ["adts:aac/rate_48000_mono.aac"] = "33F56FF83067A56B8E463C4787D81D4E30F751298C5215EBCE00B74C39D3FCA8",
        ["adts:aac/rate_64000_mono.aac"] = "E176CD66CBFBBF3EA96BE197562A2B98B9884808DCD9EDC9430CFC321C5332B4",
        ["adts:aac/rate_7350_mono.aac"] = "F1D5B89DB66B7C9A0BD191B9C9ECCB72B525A46F35449F62FB8EF5E1E9C97910",
        ["adts:aac/rate_8000_mono.aac"] = "E878BD6FE958FC7D6C625D72D7035D039D0EF6DB17EAC00468EEE3EA14D76A25",
        ["adts:aac/rate_88200_mono.aac"] = "AC3EB983B4F17664F9A6AAFF06CC8BE5037BF66E9DAE085C6C98A1AF5386980A",
        ["adts:aac/rate_96000_mono.aac"] = "4F1A8BF0090458B413867E502FC64482C691A574FD8B38CEFE8C139586CE9339",
        ["adts:aac/short_clicks_22k_stereo.aac"] = "F9CB9FB6F1621E5655C562832BFD2D84DD96A61DCB046C6E4EFCFEE83B2F7EDB",
        ["adts:aac-synthetic/cce_dependent_after_tns_signed.aac"] = "6A6F090E65B5C2FD0539C92FE59DD614415BD7EEF57C5A4C4A408EF702508104",
        ["adts:aac-synthetic/cce_dependent_before_tns.aac"] = "C48468BCA316D0671EFE8D6D6A5A32329D02E334110B6AC65DD8DF6420FDC983",
        ["adts:aac-synthetic/cce_independent.aac"] = "B8FAB7B19866691E4ABE969D71CB957C57088321035A1296C070E35D00302F78",
        ["adts:aac-synthetic/cce_shared_list.aac"] = "4B9468D234D7994B476218A9FD729944341178F4322669316F050BB0E42BB205",
        ["adts:aac/tns_long_44k_mono.aac"] = "AAB84FBC4E8EB9E788325A96CDAB6D6BA40C196B238C53ED1FD5D45C6742F60A",
        ["adts:aac/tns_short_44k_mono.aac"] = "BBC4B21497F56F54C2A0A6A2E07FE7D04B97217CF49D478F9BB5E3BC152E98D6",
        ["mix:aac/is_44k_stereo.aac"] = "0D3B745F94B6F6A988A53E9F069CE46E7E3D936E62410450D33E77C256588173",
        ["mix:aac/long_noise_48k_stereo.aac"] = "45A06731C01476902448A6AD455981F9FF193788D708B2940312E72C138332F4",
        ["mix:aac/long_sweep_44k_stereo.aac"] = "B1B0594B45AA0E0425BEB80EA198BF9F3AA57552024F07B8A38AA0DBB854004F",
        ["mix:aac/ms_22k_stereo.aac"] = "A0112D05CBA0EFBFC20E8ABB88FA4EDAE5BB860F45B72FE19A8111665382A7B1",
        ["mix:aac/pns_22k_stereo.aac"] = "2267B75F42A91D173129613F230F5C35E46918B2B4933179862CC7C4C802CFEE",
        ["mix:aac/rate_11025_mono.aac"] = "B0FA1E327F5E3D181095C513FB29F74A8130F349EF6D9B07F3894AE732888E5A",
        ["mix:aac/rate_12000_mono.aac"] = "F78E2A49FC6E4694D8E2729D717DDFC308DB2BCC38DF1F22A4AC660E4D5E526A",
        ["mix:aac/rate_16000_mono.aac"] = "95BDD98BF82F86286C5F061F1A09707B2A3666DF84242D24DD041AA48D8C2B09",
        ["mix:aac/rate_22050_mono.aac"] = "7662CC10E0EC3743937A982CB43EBE20F7A35EE1DA927A70C40E4DF9405B1DFA",
        ["mix:aac/rate_24000_mono.aac"] = "29C45923B821A4E366D64547C723595B890E8554F708C10BFA4BEEF861EB3856",
        ["mix:aac/rate_32000_mono.aac"] = "99E3430D50CE9DDFA62EFCAC5586F5136366864AB37151B7BC0469DAC002AC4B",
        ["mix:aac/rate_44100_mono.aac"] = "586334D55AC7B110BD105B7747B278BBB5463659CB2A3AAC12898AEF8DEF8762",
        ["mix:aac/rate_48000_mono.aac"] = "99AB13952C5ADE17B72939C482E61238988964CD9432E4DDA582B60A3DC2F42D",
        ["mix:aac/rate_64000_mono.aac"] = "911803097C2650F7134C12D01132A9B8CA9A31C3543BD46DBB2898C770BB3805",
        ["mix:aac/rate_7350_mono.aac"] = "4715F9AE80DE78478D75D4D67E17D8630F7223D35B74283FB32BF9631AA7E696",
        ["mix:aac/rate_8000_mono.aac"] = "799B5E74A485DD06BB30D3B42DC038952DCACCA2A8DFA4335191BCC59442367C",
        ["mix:aac/rate_88200_mono.aac"] = "272B257333F70F101DF1F8CE6FC01C6F3649AF151988FED02601A31A9F70DF28",
        ["mix:aac/rate_96000_mono.aac"] = "646AF67CB77F423EF846BA7C388F4F0B8180C83CCA35A65E1E983E5303F025AF",
        ["mix:aac/short_clicks_22k_stereo.aac"] = "FC04ABEDD91FA14205AA9F1B7D2D0FB0705A0F486CAD00BE16931A059031C8B3",
        ["mix:aac-synthetic/cce_dependent_after_tns_signed.aac"] = "737DD140FF7D65FFC1182B226E3EDCB182E77D18A36AEFA5AC683D89D09254AC",
        ["mix:aac-synthetic/cce_dependent_before_tns.aac"] = "22015DB23659D9F68A33176D7FE559219DCE285EC6A255E92F9E9D8242E2283A",
        ["mix:aac-synthetic/cce_independent.aac"] = "8B841F4C03EAF787C44AD91933E7D019226C94FD875FEC25899B8F45DDF00327",
        ["mix:aac-synthetic/cce_shared_list.aac"] = "C7D419BC09C76799D79F4E23DB1227A4B25DD6F5BC52BF0AD2CB9C638C391039",
        ["mix:aac/tns_long_44k_mono.aac"] = "41961B7ABF464A9BB7EDBC6B39AE30683D2E32C5B6A552F77F45D0B70BD990AB",
        ["mix:aac/tns_short_44k_mono.aac"] = "F1B149CA1BEFF5B8A9356DC6C3290ACD2EF79C0FDE7BCC4E21F25306A67106CC",
        ["mp4:aac-mp4/faststart_stereo_44k.m4a"] = "7C0E500629CF1DDB54FA896E17090BE9B6AAD0D47C725D8B091C39D23D13E4C9",
        ["mp4:aac-mp4/frag_base_stereo_44k.m4a"] = "C595F10319E14298CCC976B58D27DCD35725076A5630C387BFEE9F642E8D05E8",
        ["mp4:aac-mp4/frag_moof_stereo_44k.m4a"] = "C595F10319E14298CCC976B58D27DCD35725076A5630C387BFEE9F642E8D05E8",
        ["mp4:aac-mp4/fragmented.m4a"] = "CE6A603818126B307077CBA2ABF730D3ECF98C3143D7517B2B9E921623FB1FCE",
        ["mp4:aac-mp4/mono_48k.m4a"] = "9A1DB36C37FAC556C349B8E061338A2BDADD7632F66CBE880599C59F9C9FB913",
        ["mp4:aac-mp4/noedit_stereo_44k.m4a"] = "C595F10319E14298CCC976B58D27DCD35725076A5630C387BFEE9F642E8D05E8",
        ["mp4:aac-mp4/offset_stereo_44k.m4a"] = "ABBD4169C457652B324C6F64903C1887CA5266536CF9F3DF7D96E8D8FAD2D1CC",
        ["mp4:aac-mp4/stereo_44k.m4a"] = "7C0E500629CF1DDB54FA896E17090BE9B6AAD0D47C725D8B091C39D23D13E4C9",
        ["mp4:aac-mp4/surround_48k.m4a"] = "01CBFE2BB31DD4B781270111DCEE540A450E7C945506B3B8325B695834288E7B",
        ["rdb2:aac/long_sweep_44k_stereo.aac"] = "58737A741465ED518A981BADE8C127FC29EA0D467FDEB8862F19390D105BBF07",
        ["rdb4crc:aac/ms_22k_stereo.aac"] = "6E6C004D2B81CB03B09994001A0C111645983C3F3111A08670ADB313A8D156E2",
    };

    private static string FixtureDirectory(string folder) => Path.Combine(AppContext.BaseDirectory, "fixtures", folder);

    private static IEnumerable<string> Cases()
    {
        foreach (string folder in new[] { "aac", "aac-synthetic" })
        {
            foreach (string path in Directory.GetFiles(FixtureDirectory(folder), "*.aac").Order(StringComparer.Ordinal))
            {
                yield return $"adts:{folder}/{Path.GetFileName(path)}";
                yield return $"mix:{folder}/{Path.GetFileName(path)}";
            }
        }
        yield return "rdb2:aac/long_sweep_44k_stereo.aac";
        yield return "rdb4crc:aac/ms_22k_stereo.aac";
        foreach (string path in Directory.GetFiles(FixtureDirectory("aac-mp4"), "*.m4a").Order(StringComparer.Ordinal))
        {
            yield return $"mp4:aac-mp4/{Path.GetFileName(path)}";
        }
    }

    private static string Hash(string key)
    {
        string kind = key[..key.IndexOf(':')];
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", key[(kind.Length + 1)..]);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] data = File.ReadAllBytes(path);
        if (kind == "mp4")
        {
            using Mp4AacDecoder decoder = Mp4AacDecoder.Open(new MemoryStream(data));
            float[] buffer = new float[1000 * decoder.Channels];
            int read;
            while ((read = decoder.Read(buffer, 1000)) > 0) hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(buffer.AsSpan(0, read * decoder.Channels)));
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        List<byte[]> frames0 = [];
        AdtsFrameReader reader = new();
        data.CopyTo(reader.GetWriteBuffer());
        reader.Advance(data.Length);
        reader.Complete();
        while (reader.TryRead(out _, out _)) frames0.Add(reader.LastFrame.ToArray());
        List<byte[]> frames = kind switch
        {
            "rdb2" => AacTestData.Regroup(frames0, 2, false),
            "rdb4crc" => AacTestData.Regroup(frames0, 4, true),
            _ => frames0
        };
        AacDecoder aac = new();
        float[] mix = new float[2 * AacDecoder.FrameLength];
        foreach (byte[] frame in frames)
        {
            if (!AdtsHeader.TryParse(frame, out AdtsHeader header)) throw new InvalidDataException("bad header");
            int offset = header.HeaderLength;
            for (int block = 0; block < header.RawBlocks; block++)
            {
                aac.DecodeBlock(frame, header, block, ref offset, out _);
                if (kind == "mix")
                {
                    aac.MixToStereo(mix);
                    hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(mix.AsSpan()));
                    continue;
                }
                for (int c = 0; c < aac.Channels; c++) hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(aac.GetChannel(c)));
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    [Test]
    public void LcPcm_IsUnchanged([ValueSource(nameof(Cases))] string key)
    {
        string actual = Hash(key);
        if (Environment.GetEnvironmentVariable("AIBELL_PRINT_LC_HASHES") == "1") TestContext.Out.WriteLine($"LCHASH        [\"{key}\"] = \"{actual}\",");

        Assert.That(Expected.TryGetValue(key, out string? expected) ? expected : "(missing)", Is.EqualTo(actual));
    }
}
