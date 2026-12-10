using Aibell.Desktop.ViewModels;
using Aibell.Domain.Radio;
using NUnit.Framework;

namespace Aibell.Desktop.Tests.ViewModels;

[TestFixture]
public sealed class RadioFormatNoticeTests
{
    private static readonly Uri Direct = new("https://radio.example.invalid/live.aac");

    [Test]
    public void NoFormat_NoNotice() => Assert.That(RadioFormatNotice.For(null), Is.Null);

    // The built-in player decodes HE-AAC now, so a catalog entry still marked HE-AAC is not flagged.
    [Test]
    public void HeAac_IsNotFlagged() => Assert.That(RadioFormatNotice.For("HE-AAC"), Is.Null);

    [TestCase("Opus")]
    [TestCase("fMP4")]
    public void OtherFormats_AreFlagged(string format) =>
        Assert.That(RadioFormatNotice.For(format), Is.EqualTo(new RadioFormatNotice(format)));

    [Test]
    public void Card_ShowsTheChipAndItsTip()
    {
        RadioStation station = new(Guid.NewGuid(), "Test FM", Direct, "Pop", "", "");
        RadioCardViewModel card = new(station, true, false, 0, RadioFormatNotice.For("Opus"));
        Assert.That(card.HasNotice, Is.True);
        Assert.That(card.NoticeText, Is.EqualTo("Opus · not supported"));
        Assert.That(card.NoticeTip, Does.Contain("cannot play Opus"));
        Assert.That(new RadioCardViewModel(station, true, false, 0).HasNotice, Is.False);
    }
}
