namespace Aibell.Audio.Core.Tests;

public class ChannelMixerTests
{
    [Test]
    public void Mono_IsDuplicated()
    {
        float[] stereo = new float[4];
        new ChannelMixer(1).ToStereo([0.25f, -0.5f], stereo, 2);
        Assert.That(stereo, Is.EqualTo(new[] { 0.25f, 0.25f, -0.5f, -0.5f }));
    }

    [Test]
    public void Stereo_IsCopied()
    {
        float[] stereo = new float[4];
        new ChannelMixer(2).ToStereo([1f, 2f, 3f, 4f], stereo, 2);
        Assert.That(stereo, Is.EqualTo(new[] { 1f, 2f, 3f, 4f }));
    }

    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    [TestCase(7)]
    [TestCase(8)]
    [TestCase(10)]
    public void FullScaleInput_NeverExceedsFullScale(int channels)
    {
        float[] source = new float[channels];
        Array.Fill(source, 1f);
        float[] stereo = new float[2];
        new ChannelMixer(channels).ToStereo(source, stereo, 1);
        Assert.That(stereo[0], Is.InRange(0.5f, 1.0001f));
        Assert.That(stereo[1], Is.InRange(0.5f, 1.0001f));
    }

    [Test]
    public void Surround_KeepsFrontChannelsOnTheirSide()
    {
        // 5.1: FL FR FC LFE BL BR. Only the front left plays: nothing reaches the right output.
        float[] stereo = new float[2];
        new ChannelMixer(6).ToStereo([1f, 0, 0, 0, 0, 0], stereo, 1);
        Assert.That(stereo[0], Is.GreaterThan(0.3f));
        Assert.That(stereo[1], Is.EqualTo(0f));
    }

    [Test]
    public void Lfe_IsDropped()
    {
        float[] stereo = new float[2];
        new ChannelMixer(6).ToStereo([0, 0, 0, 1f, 0, 0], stereo, 1);
        Assert.That(stereo, Is.EqualTo(new[] { 0f, 0f }));
    }

    [Test]
    public void Mask_PlacesACentreAndBackCentre()
    {
        // FL FR FC BC (AAC configuration 4): without the mask four channels are quad, which would put the centre on the left only.
        ChannelMixer mixer = new(4, 0x107);
        float[] centre = new float[2], back = new float[2];
        mixer.ToStereo([0, 0, 1f, 0], centre, 1);
        mixer.ToStereo([0, 0, 0, 1f], back, 1);
        Assert.That(centre[0], Is.GreaterThan(0.2f).And.EqualTo(centre[1]));
        Assert.That(back[0], Is.GreaterThan(0.1f).And.EqualTo(back[1]));
        Assert.That(mixer.Mask, Is.EqualTo(0x107));
    }

    [Test]
    public void Mask_KeepsFrontCentrePairOnTheirSides()
    {
        // FL FR FC LFE BL BR FLC FRC (7.1 wide): the front left of centre plays left, the LFE nowhere.
        ChannelMixer mixer = new(8, 0xFF);
        float[] stereo = new float[2];
        mixer.ToStereo([0, 0, 0, 0, 0, 0, 1f, 0], stereo, 1);
        Assert.That(stereo[0], Is.GreaterThan(0.2f));
        Assert.That(stereo[1], Is.Zero);
        mixer.ToStereo([0, 0, 0, 1f, 0, 0, 0, 0], stereo, 1);
        Assert.That(stereo, Is.EqualTo(new[] { 0f, 0f }));
    }

    [Test]
    public void Mask_OfAnotherCount_IsIgnored()
    {
        float[] withMask = new float[2], without = new float[2];
        new ChannelMixer(4, 0x3F).ToStereo([0, 0, 1f, 0], withMask, 1);
        new ChannelMixer(4).ToStereo([0, 0, 1f, 0], without, 1);
        Assert.That(withMask, Is.EqualTo(without));
    }

    [Test]
    public void ZeroChannels_Throws() => Assert.Throws<ArgumentOutOfRangeException>(() => new ChannelMixer(0));
}
