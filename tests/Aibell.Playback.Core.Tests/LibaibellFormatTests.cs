using Aibell.Application.Playback;
using Aibell.Playback.Core;
using NUnit.Framework;
using static Aibell.Playback.Core.Tests.EngineTestSupport;

namespace Aibell.Playback.Core.Tests;

/// <summary>The formats libaibell 1.1.0 added, reached through <see cref="AudioSourceFactory"/> and the library's own dispatcher.</summary>
[TestFixture]
public sealed class LibaibellFormatTests
{
    [TestCase("caf/s16le_stereo_44k.caf")]
    [TestCase("caf/s24le_6ch_48k.caf")]
    [TestCase("caf/ima4_stereo_44k.caf")]
    [TestCase("caf/mp3_stereo_44k.caf")]
    [TestCase("caf/flac_stereo_44k.caf")]
    [TestCase("caf/opus_stereo_48k.caf")]
    [TestCase("au/s16_stereo_22k.au")]
    [TestCase("au/mulaw_mono_8k.au")]
    [TestCase("au/g721_mono_8k.au")]
    [TestCase("qcelp/fixed.qcp")]
    [TestCase("qcelp/mp4a.3g2")]
    [TestCase("latm/ms_22k_stereo.latm")]
    public async Task Factory_PlaysTheNewFormatsWithTheManagedDecoder(string file)
    {
        using HttpClient client = new();
        using IPcmSource source = await new AudioSourceFactory(client).OpenAsync(new Uri(Fixture(file)), 48000, CancellationToken.None);
        Assert.That(source, Is.InstanceOf<ManagedPcmSource>());
        float[] buffer = new float[2 * 2400];
        int read = source.Read(buffer, 2400);
        Assert.That(read, Is.GreaterThan(0));
        Assert.That(buffer.AsSpan(0, read * 2).ToArray().Max(Math.Abs), Is.GreaterThan(0.001f));
        Assert.That(source.Seek(0), Is.True);
    }

    [Test]
    public async Task Factory_RefusesAnEncryptedFileWithAMessageSayingSo()
    {
        using HttpClient client = new();
        await Assert.ThatAsync(() => new AudioSourceFactory(client).OpenAsync(new Uri(Fixture("mp4-encrypted/aac-cenc-ffmpeg.m4a")), 48000, CancellationToken.None),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("encrypted"));
    }

    [Test]
    public void TryOpen_ClosesTheMidiFileOnceItIsRead()
    {
        // The MIDI decoder reads the whole file and leaves the stream to its caller; the source owns it, so it must close it.
        TrackingStream stream = new(MinimalMidi());
        using ManagedPcmSource? source = ManagedPcmSource.TryOpen(stream, 48000);
        Assert.That(source, Is.Not.Null);
        Assert.That(stream.Disposed, Is.True);
    }

    // One track: a note on and off, a beat apart.
    private static byte[] MinimalMidi() =>
    [
        .. "MThd"u8, 0, 0, 0, 6, 0, 0, 0, 1, 0, 96,
        .. "MTrk"u8, 0, 0, 0, 12,
        0x00, 0x90, 60, 100,
        0x60, 0x80, 60, 0,
        0x00, 0xFF, 0x2F, 0x00
    ];

    private sealed class TrackingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
