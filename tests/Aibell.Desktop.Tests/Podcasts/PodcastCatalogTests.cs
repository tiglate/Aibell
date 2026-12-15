using Aibell.Desktop.ViewModels;
using Aibell.Domain.Podcasts;
using NUnit.Framework;

namespace Aibell.Desktop.Tests.Podcasts;

public sealed class PodcastCatalogTests
{
    [Test]
    public void Recommendations_CoverEveryRequestedTopicAndLanguage_AndRespectTheEditorialCap()
    {
        string[] topics = ["Technology", "Games", "History", "Science", "Investments", "News"];
        string[] languages = ["pt-BR", "en", "it"];
        Assert.That(PodcastCatalog.All, Is.Not.Empty);
        foreach (string category in topics)
        foreach (string language in languages)
            Assert.That(PodcastCatalog.All.Count(show => show.Category == category && show.Language == language), Is.InRange(1, 5), $"{category}/{language}");
        Assert.That(PodcastCatalog.All.GroupBy(show => (show.Category, show.Language)).All(group => group.Count() <= 5), Is.True);
        Assert.That(PodcastCatalog.All.Select(show => show.Language).Distinct(), Is.EquivalentTo(languages));
    }

    [Test]
    public void Recommendations_HaveUniqueIdentitiesAndFeeds_AndIncludeTheFourRequestedShows()
    {
        Assert.That(PodcastCatalog.All.Select(show => show.Id), Is.Unique);
        Assert.That(PodcastCatalog.All.Select(show => show.FeedUrl), Is.Unique);
        foreach (PodcastRecommendation show in PodcastCatalog.All)
        {
            Assert.That(PodcastLocation.IsSupported(show.FeedUrl), Is.True, show.Title);
            Assert.That(show.ArtworkUrl.Scheme, Is.EqualTo("https"), show.Title);
            Assert.That(show.SourceUrl.Scheme, Is.EqualTo("https"), show.Title);
            Assert.That(show.Title, Is.Not.Empty); Assert.That(show.Author, Is.Not.Empty); Assert.That(show.Description, Is.Not.Empty);
        }
        Assert.That(PodcastCatalog.All.Where(show => show.Category == "Interviews").Select(show => show.Title),
            Is.SupersetOf(new[] { "Inteligência Ltda.", "Flow Podcast", "The Joe Rogan Experience", "Lex Fridman Podcast" }));
    }
}
