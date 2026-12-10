namespace Aibell.Audio.Aac.Tests;

/// <summary>
/// AAC LTP streams (object type 4) written by <see cref="SyntheticStream"/>: FFmpeg's encoder writes no LTP data, so these exercise the tool. The
/// .aac files in tests/fixtures/aac-ltp are exactly what <see cref="Build"/> returns (a test checks it); generate-aac-ltp.sh decodes them with
/// FFmpeg and faad2 (black boxes) for the reference PCM.
/// </summary>
internal static class LtpSyntheticFixtures
{
    public static readonly string[] Names = ["ltp_mono", "ltp_stereo", "ltp_tns", "ltp_windows"];

    public static string Directory => Path.Combine(AppContext.BaseDirectory, "fixtures", "aac-ltp");

    private const int Frames = 48;

    // Lags reaching into the past output, the pending aliased half and the zero half (4.6.7.3).
    private static readonly int[] Lags = [700, 1024, 40, 2047, 1500, 300, 900, 1200];

    private static SyntheticStream.Ltp? LtpOf(int frame, int salt) =>
        frame < 3 ? null : new SyntheticStream.Ltp(Lags[(frame + salt) % Lags.Length], (frame + salt) % 8, sfb => (sfb + frame + salt) % 4 != 0);

    // Strong spectra first, then small residuals, as a predictor would leave.
    private static int[] Spectrum(int frame, int seed) =>
        frame < 3 ? SyntheticStream.Spectrum(seed + frame, 30) : [.. SyntheticStream.Spectrum(seed + frame, 30).Select(v => v / 3)];

    public static byte[] Build(string name)
    {
        using MemoryStream file = new();
        int channels = name == "ltp_mono" || name == "ltp_tns" ? 1 : 2;
        for (int frame = 0; frame < Frames; frame++)
        {
            SyntheticStream block = new();
            switch (name)
            {
                case "ltp_mono":
                    block.Add(0, 3); block.Add(0, 4);
                    block.IndividualChannelStream(150, 30, Spectrum(frame, 10), ltp: LtpOf(frame, 0), ltpStream: true);
                    break;
                case "ltp_tns":
                    block.Add(0, 3); block.Add(0, 4);
                    block.IndividualChannelStream(150, 30, Spectrum(frame, 30), tns: frame % 2 == 1, ltp: LtpOf(frame, 3), ltpStream: true);
                    break;
                case "ltp_stereo":
                    block.ChannelPairCommon(0, 148, Spectrum(frame, 50), 146, Spectrum(frame, 70), 30, 0, kaiser: false,
                        LtpOf(frame, 1), frame % 3 == 0 ? null : LtpOf(frame, 5), msAll: frame % 4 == 2);
                    break;
                default: // ltp_windows: long start and long stop windows, KBD shapes, a pair without a common window.
                    {
                        int sequence = (frame % 4) switch { 1 => 1, 2 => 3, _ => 0 };
                        bool kaiser = frame % 3 == 1;
                        block.Add(1, 3); block.Add(0, 4); block.Add(0, 1);
                        block.IndividualChannelStream(148, 30, Spectrum(frame, 90), kaiser, sequence: sequence, ltp: LtpOf(frame, 2), ltpStream: true);
                        block.IndividualChannelStream(146, 30, Spectrum(frame, 110), kaiser, sequence: sequence, ltp: LtpOf(frame, 6), ltpStream: true);
                        break;
                    }
            }
            block.End();
            // ADTS profile 3: AAC LTP (object type 4).
            file.Write(HeStreams.SetProfile(SyntheticStream.AdtsFrame(channels, block.ToBytes()), 3));
        }
        return file.ToArray();
    }
}
